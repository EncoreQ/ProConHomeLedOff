using System.Runtime.InteropServices;
using HidSharp;
using Microsoft.Win32;

namespace ProConHomeLedOff;

/// <summary>
/// Nintendo Switch Pro 手柄辅助小工具:
///
/// 1. 关闭 HOME 键灯环 — Switch 主机连接手柄后会发送 HID 子命令 0x38(HOME Light)
///    配置灯环,Windows 不发这条命令,所以蓝牙直连时灯环常亮。本工具监听 HID 设备
///    列表变化,每当 Pro 手柄出现就补发一条"亮度 0"的 0x38 子命令把灯环熄灭。
/// 2. 空闲自动断开 — 持续读取输入报告,超过空闲阈值(默认 30 分钟)未检测到按键/
///    摇杆变化时,发送子命令 0x06(Set HCI state,参数 0x00)让手柄断开蓝牙并休眠,
///    与 Switch 主机"断开手柄"菜单用的是同一机制。
///
/// 灯环设置只在手柄本次连接期间有效,断开重连会复位,因此默认以 watch 模式常驻。
/// </summary>
internal static class Program
{
    internal const int VendorIdNintendo = 0x057E;
    internal const int ProductIdProCon = 0x2009;

    /// <summary>子命令:HOME 键灯环设置(参数全 0 = 熄灭)</summary>
    internal const byte SubcmdHomeLight = 0x38;
    /// <summary>子命令:Set HCI state(参数 0x00 = 断开蓝牙并休眠)</summary>
    internal const byte SubcmdSetHciState = 0x06;

    const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string RunValueName = "ProConHomeLedOff";

    // 子命令包要求 0x0~0xF 循环的 packet counter,全局递增即可
    static int _packetCounter;

    // 每个在场设备一个监控器,设备消失后移除,重连时重新创建
    static readonly Dictionary<string, DeviceMonitor> _monitors = new(StringComparer.OrdinalIgnoreCase);
    static readonly object _gate = new();
    static int _rescanQueued;

    static TimeSpan _idleTimeout = TimeSpan.FromMinutes(30);

    /// <summary>托盘菜单"暂停空闲断开"的全局开关,各监控线程每个循环读取</summary>
    internal static volatile bool IdleDisconnectPaused;

    internal static TimeSpan IdleTimeout => _idleTimeout;

    /// <summary>给托盘 UI 的监控器快照</summary>
    internal static List<DeviceMonitor> SnapshotMonitors()
    {
        lock (_gate)
            return _monitors.Values.ToList();
    }

    [DllImport("kernel32.dll")]
    static extern bool AttachConsole(int processId);

    static int Main(string[] args)
    {
        AttachConsole(-1); // 从终端启动时把 stdout 接回父控制台;开机自启时静默失败,无副作用

        string mode = "--watch";
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--once" or "--watch" or "--install-startup" or "--uninstall-startup":
                    mode = args[i].ToLowerInvariant();
                    break;

                case "--idle-minutes":
                    if (i + 1 >= args.Length || !int.TryParse(args[++i], out int minutes) || minutes < 0)
                    {
                        Console.Error.WriteLine("--idle-minutes 需要一个非负整数(0 = 禁用自动断开)。");
                        return 2;
                    }
                    _idleTimeout = TimeSpan.FromMinutes(minutes);
                    break;

                case "--help" or "-h" or "/?":
                    PrintUsage();
                    return 0;

                default:
                    Console.Error.WriteLine($"未知参数: {args[i]}");
                    PrintUsage();
                    return 2;
            }
        }

        return mode switch
        {
            "--once" => TurnOffAllOnce() ? 0 : 1,
            "--install-startup" => InstallStartup(),
            "--uninstall-startup" => UninstallStartup(),
            _ => Watch(),
        };
    }

    static void PrintUsage()
    {
        Console.WriteLine("""
            ProConHomeLedOff — 自动关闭 Switch Pro 手柄 HOME 键灯环 + 空闲自动断开

            用法:
              ProConHomeLedOff [--idle-minutes N]   常驻监听(默认):手柄连接后自动关灯,
                                                    无操作 N 分钟后自动断开(默认 30,0 = 禁用)
              ProConHomeLedOff --once               对当前已连接的手柄关一次灯后退出
              ProConHomeLedOff --install-startup [--idle-minutes N]
                                                    注册当前用户开机自启(HKCU Run)
              ProConHomeLedOff --uninstall-startup  取消开机自启
            """);
    }

    static int Watch()
    {
        // 单实例守护,避免重复注册自启后跑出多个监听进程
        using var mutex = new Mutex(initiallyOwned: true, @"Local\ProConHomeLedOff", out bool createdNew);
        if (!createdNew)
        {
            Console.Error.WriteLine("已有一个 ProConHomeLedOff 实例在运行,本实例退出。");
            return 1;
        }

        Console.WriteLine(_idleTimeout > TimeSpan.Zero
            ? $"监听中:手柄连接后自动关闭 HOME 灯环,无操作 {_idleTimeout.TotalMinutes:0} 分钟后自动断开。"
            : "监听中:手柄连接后自动关闭 HOME 灯环(空闲自动断开已禁用)。");

        Rescan();
        DeviceList.Local.Changed += (_, _) => QueueRescan();
        // 兜底轮询:系统休眠恢复、监控器异常退出等场景下 Changed 事件可能缺失
        using var fallbackTimer = new System.Threading.Timer(
            _ => Rescan(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));

        // 托盘图标 + 消息泵常驻,退出菜单触发 ExitThread 后 Run 返回
        Application.EnableVisualStyles();
        using var tray = new TrayAppContext();
        Application.Run(tray);
        return 0;
    }

    /// <summary>设备列表变化时延迟合并重扫:连接瞬间事件会连发多次,且接口就绪需要一点时间。</summary>
    static void QueueRescan()
    {
        if (Interlocked.Exchange(ref _rescanQueued, 1) == 1)
            return;
        Task.Run(() =>
        {
            Thread.Sleep(800);
            Interlocked.Exchange(ref _rescanQueued, 0);
            Rescan();
        });
    }

    static void Rescan()
    {
        List<HidDevice> devices;
        try
        {
            devices = DeviceList.Local.GetHidDevices(VendorIdNintendo, ProductIdProCon).ToList();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"枚举 HID 设备失败: {ex.Message}");
            return;
        }

        var toStart = new List<DeviceMonitor>();
        lock (_gate)
        {
            // 已断开的设备从监控表移除,重连时重新触发
            var present = devices.Select(d => d.DevicePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var gone in _monitors.Keys.Where(p => !present.Contains(p)).ToList())
                _monitors.Remove(gone);

            foreach (var device in devices)
            {
                if (_monitors.ContainsKey(device.DevicePath))
                    continue;
                var monitor = new DeviceMonitor(device, _idleTimeout, RemoveMonitor);
                _monitors[device.DevicePath] = monitor;
                toStart.Add(monitor);
            }
        }
        foreach (var monitor in toStart)
            monitor.Start();
    }

    static void RemoveMonitor(DeviceMonitor monitor)
    {
        lock (_gate)
        {
            if (_monitors.TryGetValue(monitor.DevicePath, out var current) && ReferenceEquals(current, monitor))
                _monitors.Remove(monitor.DevicePath);
        }
    }

    static bool TurnOffAllOnce()
    {
        var devices = DeviceList.Local.GetHidDevices(VendorIdNintendo, ProductIdProCon).ToList();
        if (devices.Count == 0)
        {
            Console.Error.WriteLine("未找到已连接的 Pro 手柄(VID 057E / PID 2009)。");
            return false;
        }

        bool anyOk = false;
        foreach (var device in devices)
        {
            using var stream = OpenWithRetry(device);
            if (stream is null)
                continue;
            try
            {
                if (SendSubcommandWithAck(stream, device, SubcmdHomeLight))
                {
                    Console.WriteLine($"已关闭 HOME 灯环(手柄已确认): {device.DevicePath}");
                    anyOk = true;
                }
                else
                {
                    Console.Error.WriteLine($"HOME 灯环命令未收到手柄确认,可能未生效: {device.DevicePath}");
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"发送失败: {ex.Message}");
            }
        }
        return anyOk;
    }

    /// <summary>打开设备,带重试:刚连接时 HID 接口可能尚未就绪。</summary>
    internal static HidStream? OpenWithRetry(HidDevice device, int attempts = 6)
    {
        for (int attempt = 1; attempt <= attempts; attempt++)
        {
            try
            {
                return device.Open();
            }
            catch (Exception ex)
            {
                if (attempt == attempts)
                {
                    Console.Error.WriteLine(
                        $"打开设备失败({ex.Message})。" +
                        "若 BetterJoy/HidHide 等独占了手柄,请改用其自带设置。");
                    return null;
                }
                Thread.Sleep(500);
            }
        }
        return null;
    }

    /// <summary>
    /// 发送子命令。包格式:0x01 输出报告 ID + packet counter + 8 字节中立 rumble 数据
    /// + 子命令 ID + 参数,补零到设备输出报告长度。
    /// </summary>
    internal static void SendSubcommand(HidStream stream, HidDevice device, byte subcommandId, params byte[] subcommandArgs)
    {
        int reportLength;
        try
        {
            reportLength = device.GetMaxOutputReportLength();
        }
        catch
        {
            reportLength = 0;
        }
        if (reportLength <= 0)
            reportLength = 49; // 蓝牙下部分协议栈拿不到长度,Pro 手柄蓝牙输出报告为 49 字节

        var packet = new byte[reportLength];
        packet[0] = 0x01;
        packet[1] = (byte)(Interlocked.Increment(ref _packetCounter) & 0x0F);
        byte[] neutralRumble = { 0x00, 0x01, 0x40, 0x40, 0x00, 0x01, 0x40, 0x40 };
        neutralRumble.CopyTo(packet, 2);
        packet[10] = subcommandId;
        subcommandArgs.CopyTo(packet, 11);
        stream.Write(packet);
    }

    /// <summary>
    /// 发送子命令并等待手柄应答,未确认则重发(最多 5 轮)。
    /// 应答格式:输入报告 0x21,byte[13] bit7 = ACK,byte[14] = 被应答的子命令 ID。
    /// 蓝牙连接刚建立的头一两秒手柄会丢弃到达的子命令,写入成功不等于已生效,
    /// 必须靠应答确认——这正是连接时关灯偶发失效的原因。
    /// </summary>
    internal static bool SendSubcommandWithAck(HidStream stream, HidDevice device, byte subcommandId, params byte[] subcommandArgs)
    {
        int inputLength;
        try
        {
            inputLength = Math.Max(device.GetMaxInputReportLength(), 64);
        }
        catch
        {
            inputLength = 64;
        }
        var buffer = new byte[inputLength];

        int originalTimeout = stream.ReadTimeout;
        stream.ReadTimeout = 250;
        try
        {
            for (int attempt = 1; attempt <= 5; attempt++)
            {
                SendSubcommand(stream, device, subcommandId, subcommandArgs);
                long deadline = Environment.TickCount64 + 1000;
                while (Environment.TickCount64 < deadline)
                {
                    try
                    {
                        int count = stream.Read(buffer);
                        if (count >= 15 && buffer[0] == 0x21 && buffer[14] == subcommandId && (buffer[13] & 0x80) != 0)
                            return true;
                    }
                    catch (TimeoutException)
                    {
                        // 本轮窗口内继续等
                    }
                }
            }
        }
        finally
        {
            stream.ReadTimeout = originalTimeout;
        }
        return false;
    }

    internal static bool IsStartupInstalled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
        return key?.GetValue(RunValueName) is not null;
    }

    internal static int InstallStartup()
    {
        var exePath = Environment.ProcessPath;
        if (exePath is null)
        {
            Console.Error.WriteLine("无法确定当前可执行文件路径,自启注册失败。");
            return 1;
        }
        using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath);
        key.SetValue(RunValueName, $"\"{exePath}\" --idle-minutes {(int)_idleTimeout.TotalMinutes}");
        Console.WriteLine($"已注册开机自启: {exePath}(空闲断开阈值 {(int)_idleTimeout.TotalMinutes} 分钟)");
        Console.WriteLine("注意:注册的是当前 exe 的路径,移动文件后需重新执行 --install-startup。");
        return 0;
    }

    internal static int UninstallStartup()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
        if (key?.GetValue(RunValueName) is null)
        {
            Console.WriteLine("未找到自启项,无需取消。");
            return 0;
        }
        key.DeleteValue(RunValueName);
        Console.WriteLine("已取消开机自启。");
        return 0;
    }
}
