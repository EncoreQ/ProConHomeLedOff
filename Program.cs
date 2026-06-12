using System.Runtime.InteropServices;
using HidSharp;
using Microsoft.Win32;

namespace ProConHomeLedOff;

/// <summary>
/// 关闭 Nintendo Switch Pro 手柄 HOME 键灯环的常驻小工具。
///
/// 原理:Switch 主机连接手柄后会发送 HID 子命令 0x38(HOME Light)配置灯环,
/// Windows 不发这条命令,所以蓝牙直连时灯环常亮。本工具监听 HID 设备列表变化,
/// 每当 Pro 手柄出现就补发一条"亮度 0"的 0x38 子命令把灯环熄灭。
/// 该设置只在手柄本次连接期间有效,断开重连会复位,因此默认以 watch 模式常驻。
/// </summary>
internal static class Program
{
    const int VendorIdNintendo = 0x057E;
    const int ProductIdProCon = 0x2009;

    const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string RunValueName = "ProConHomeLedOff";

    // 子命令包要求 0x0~0xF 循环的 packet counter,全局递增即可
    static byte _packetCounter;

    // 本次连接已处理过的设备路径;设备消失后移除,重连时重新触发
    static readonly HashSet<string> _handled = new(StringComparer.OrdinalIgnoreCase);
    static readonly object _gate = new();

    static int _rescanQueued;

    [DllImport("kernel32.dll")]
    static extern bool AttachConsole(int processId);

    static int Main(string[] args)
    {
        AttachConsole(-1); // 从终端启动时把 stdout 接回父控制台;开机自启时静默失败,无副作用

        switch (args.FirstOrDefault()?.ToLowerInvariant())
        {
            case "--once":
                return RescanOnce() ? 0 : 1;

            case "--install-startup":
                return InstallStartup();

            case "--uninstall-startup":
                return UninstallStartup();

            case "--help" or "-h" or "/?":
                PrintUsage();
                return 0;

            case null or "--watch":
                return Watch();

            default:
                Console.Error.WriteLine($"未知参数: {args[0]}");
                PrintUsage();
                return 2;
        }
    }

    static void PrintUsage()
    {
        Console.WriteLine("""
            ProConHomeLedOff — 自动关闭 Switch Pro 手柄 HOME 键灯环

            用法:
              ProConHomeLedOff                  常驻监听,手柄每次连接自动关灯(默认)
              ProConHomeLedOff --once           对当前已连接的手柄关一次灯后退出
              ProConHomeLedOff --install-startup    注册当前用户开机自启(HKCU Run)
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

        Console.WriteLine("监听中:Pro 手柄连接后将自动关闭 HOME 灯环。按 Ctrl+C 或结束进程退出。");
        Rescan();
        DeviceList.Local.Changed += (_, _) => QueueRescan();
        new ManualResetEvent(false).WaitOne(); // 常驻
        return 0;
    }

    static bool RescanOnce()
    {
        var devices = FindProControllers();
        if (devices.Count == 0)
        {
            Console.Error.WriteLine("未找到已连接的 Pro 手柄(VID 057E / PID 2009)。");
            return false;
        }
        bool anyOk = false;
        foreach (var device in devices)
            anyOk |= TryTurnOffHomeLed(device);
        return anyOk;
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
            devices = FindProControllers();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"枚举 HID 设备失败: {ex.Message}");
            return;
        }

        List<HidDevice> pending = new();
        lock (_gate)
        {
            // 已断开的设备从 handled 集合移除,这样重连会再次触发
            var present = devices.Select(d => d.DevicePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            _handled.RemoveWhere(path => !present.Contains(path));

            foreach (var device in devices)
                if (!_handled.Contains(device.DevicePath))
                    pending.Add(device);
        }

        foreach (var device in pending)
        {
            if (TryTurnOffHomeLed(device))
            {
                lock (_gate)
                    _handled.Add(device.DevicePath);
            }
        }
    }

    static List<HidDevice> FindProControllers() =>
        DeviceList.Local.GetHidDevices(VendorIdNintendo, ProductIdProCon).ToList();

    /// <summary>
    /// 发送子命令 0x38(HOME Light),参数全 0 = 基础亮度 0、无呼吸循环,即熄灭。
    /// 包格式:0x01 报告 ID + packet counter + 8 字节中立 rumble 数据 + 子命令 ID + 参数。
    /// </summary>
    static bool TryTurnOffHomeLed(HidDevice device)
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
        packet[0] = 0x01;                                  // 输出报告 ID:rumble + 子命令
        packet[1] = (byte)(_packetCounter++ & 0x0F);
        byte[] neutralRumble = { 0x00, 0x01, 0x40, 0x40, 0x00, 0x01, 0x40, 0x40 };
        neutralRumble.CopyTo(packet, 2);
        packet[10] = 0x38;                                 // 子命令:HOME 键灯环设置
        // packet[11..] 保持 0:0 个 mini cycle、基础亮度 0 → 灯环熄灭

        // 刚连接时 HID 接口可能尚未就绪,重试几次
        for (int attempt = 1; attempt <= 6; attempt++)
        {
            try
            {
                using var stream = device.Open();
                stream.Write(packet);
                Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] 已发送 HOME 灯环关闭命令: {device.DevicePath}");
                return true;
            }
            catch (Exception ex)
            {
                if (attempt == 6)
                {
                    Console.Error.WriteLine(
                        $"[{DateTime.Now:HH:mm:ss}] 发送失败({ex.Message})。" +
                        "若 BetterJoy/HidHide 等独占了手柄,请改用其自带的 HomeLEDOn 设置。");
                    return false;
                }
                Thread.Sleep(500);
            }
        }
        return false;
    }

    static int InstallStartup()
    {
        var exePath = Environment.ProcessPath;
        if (exePath is null)
        {
            Console.Error.WriteLine("无法确定当前可执行文件路径,自启注册失败。");
            return 1;
        }
        using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath);
        key.SetValue(RunValueName, $"\"{exePath}\"");
        Console.WriteLine($"已注册开机自启: {exePath}");
        Console.WriteLine("注意:注册的是当前 exe 的路径,移动文件后需重新执行 --install-startup。");
        return 0;
    }

    static int UninstallStartup()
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
