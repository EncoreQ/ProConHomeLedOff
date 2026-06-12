using HidSharp;

namespace ProConHomeLedOff;

/// <summary>
/// 单个 Pro 手柄的监控器:连接后关闭 HOME 灯环,然后持续读取输入报告做空闲检测,
/// 超过阈值未检测到按键/摇杆变化时发送子命令 0x06(参数 0x00)让手柄断开蓝牙并休眠。
///
/// 活动判定按报告类型区分:
/// - 0x3F(简单 HID 模式,手柄连 PC 的默认模式):仅状态变化时才推送,但仍按内容比对兜底
/// - 0x30~0x33(完整模式,Steam 等软件可能切过去):60Hz 持续推送,必须按内容比对
/// 摇杆模拟值带容差比较,静置噪声不算操作。
/// </summary>
internal sealed class DeviceMonitor
{
    // 摇杆抖动容差:超过才算真实拨动
    const int StickTolerance12Bit = 180;   // 0x30 系报告,12 位摇杆(0~4095)
    const int StickTolerance16Bit = 4096;  // 0x3F 报告,16 位轴(0~65535)

    readonly HidDevice _device;
    readonly TimeSpan _idleTimeout;
    readonly Action<DeviceMonitor> _onExit;
    readonly Dictionary<byte, InputSnapshot> _lastSnapshots = new();

    // 托盘 UI 的操作请求:置标志位,由监控线程在自己的循环里执行,避免跨线程操作 HID 流
    volatile bool _disconnectRequested;
    volatile bool _resendLedRequested;

    // 关灯命令的重发调度:未获 ACK 时一直重发;连接后的稳定窗口内即使已获 ACK 也周期性重发
    DateTime _nextLedRetryUtc = DateTime.MinValue;
    DateTime _settleUntilUtc;

    public string DevicePath => _device.DevicePath;

    /// <summary>灯环关闭命令是否已收到手柄 ACK(托盘状态显示用)</summary>
    public bool LedAcked { get; private set; }

    /// <summary>最后一次检测到操作的时间(托盘显示剩余时间用)</summary>
    public DateTime LastActivityUtc { get; private set; } = DateTime.UtcNow;

    public void RequestDisconnect() => _disconnectRequested = true;

    public void RequestLedOff() => _resendLedRequested = true;

    public DeviceMonitor(HidDevice device, TimeSpan idleTimeout, Action<DeviceMonitor> onExit)
    {
        _device = device;
        _idleTimeout = idleTimeout;
        _onExit = onExit;
    }

    public void Start() => Task.Run(Run);

    void Run()
    {
        try
        {
            using var stream = Program.OpenWithRetry(_device);
            if (stream is null)
                return; // 打开失败,注销自己,由兜底重扫稍后重试

            Thread.Sleep(500); // 蓝牙刚建立连接时手柄会丢弃早到的子命令,稍等再进入确认式发送
            LedAcked = Program.SendSubcommandWithAck(stream, _device, Program.SubcmdHomeLight); // 参数全 0 = 熄灭
            Console.WriteLine(LedAcked
                ? $"[{DateTime.Now:HH:mm:ss}] 已关闭 HOME 灯环(手柄已确认): {_device.DevicePath}"
                : $"[{DateTime.Now:HH:mm:ss}] HOME 灯环命令未收到手柄确认,可能未生效: {_device.DevicePath}");

            // 即使禁用了空闲断开,读循环也保持运行:托盘状态显示和手动断开依赖它
            MonitorIdle(stream);
        }
        catch (Exception ex)
        {
            // 手柄断开(包括我们自己发的断开命令生效)时 Read/Write 抛异常,属正常收尾
            Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] 设备监控结束({ex.Message}): {_device.DevicePath}");
        }
        finally
        {
            _onExit(this);
        }
    }

    void MonitorIdle(HidStream stream)
    {
        // 2 秒超时兼顾两件事:空闲期无报告时仍能及时响应托盘的操作请求,且不空转太勤
        stream.ReadTimeout = 2000;
        int bufferSize;
        try
        {
            bufferSize = Math.Max(_device.GetMaxInputReportLength(), 64);
        }
        catch
        {
            bufferSize = 64;
        }
        var buffer = new byte[bufferSize];
        LastActivityUtc = DateTime.UtcNow;
        _settleUntilUtc = DateTime.UtcNow.AddSeconds(30);

        Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] 空闲监控已启动(阈值 {_idleTimeout.TotalMinutes:0} 分钟): {_device.DevicePath}");

        while (true)
        {
            try
            {
                int count = stream.Read(buffer);
                if (count > 0 && IsActivity(buffer, count))
                    LastActivityUtc = DateTime.UtcNow;
            }
            catch (TimeoutException)
            {
                // 周期内无报告,正常:简单 HID 模式下手柄只在状态变化时才推送
            }

            if (_resendLedRequested)
            {
                _resendLedRequested = false;
                LedAcked = Program.SendSubcommandWithAck(stream, _device, Program.SubcmdHomeLight);
                Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] 重发关灯命令,{(LedAcked ? "手柄已确认" : "未收到确认")}: {_device.DevicePath}");
            }

            if (_disconnectRequested)
            {
                _disconnectRequested = false;
                Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] 按托盘请求断开手柄: {_device.DevicePath}");
                Program.SendSubcommand(stream, _device, Program.SubcmdSetHciState, 0x00);
            }

            // 关灯命令重发,每 3 秒一次,两种触发条件:
            // - 未获 ACK:一直重试(按 A 键唤醒等场景手柄就绪晚,首轮发送被丢弃)
            // - 已获 ACK 但仍在连接后 30 秒稳定窗口内:实测手柄可能在应答之后的连接
            //   收尾阶段自行重新点亮灯环,把我们的设置覆盖掉,需要周期性压回去
            if ((!LedAcked || DateTime.UtcNow < _settleUntilUtc) && DateTime.UtcNow >= _nextLedRetryUtc)
            {
                bool acked = Program.SendSubcommandWithAck(stream, _device, Program.SubcmdHomeLight, attempts: 1);
                if (acked && !LedAcked)
                {
                    LedAcked = true;
                    Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] 重试后手柄已确认关闭 HOME 灯环: {_device.DevicePath}");
                }
                _nextLedRetryUtc = DateTime.UtcNow.AddSeconds(3);
            }

            if (Program.IdleDisconnectPaused)
            {
                LastActivityUtc = DateTime.UtcNow; // 暂停期间滑动计时,恢复后重新计满一个窗口
                continue;
            }

            if (_idleTimeout > TimeSpan.Zero && DateTime.UtcNow - LastActivityUtc >= _idleTimeout)
            {
                Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] 无操作超过 {_idleTimeout.TotalMinutes:0} 分钟,发送断开命令: {_device.DevicePath}");
                Program.SendSubcommand(stream, _device, Program.SubcmdSetHciState, 0x00); // 0x00 = 断开并休眠
                // 蓝牙下手柄随即断开,下次 Read 抛异常、走外层收尾;
                // 不响应该命令的场景(如 USB)重置计时,避免每个循环重发
                LastActivityUtc = DateTime.UtcNow;
            }
        }
    }

    bool IsActivity(byte[] report, int length)
    {
        byte reportId = report[0];
        switch (reportId)
        {
            // 完整模式:按键在 [3..6),双摇杆各 3 字节 12 位打包在 [6..12)
            case 0x30 or 0x31 or 0x32 or 0x33 when length >= 12:
            {
                var buttons = report[3..6];
                var sticks = new[]
                {
                    report[6] | ((report[7] & 0x0F) << 8),
                    (report[7] >> 4) | (report[8] << 4),
                    report[9] | ((report[10] & 0x0F) << 8),
                    (report[10] >> 4) | (report[11] << 4),
                };
                return DetectChange(reportId, buttons, sticks, StickTolerance12Bit);
            }

            // 简单 HID 模式:按键+方向键在 [1..4),4 轴 16 位小端在 [4..12)
            case 0x3F when length >= 12:
            {
                var buttons = report[1..4];
                var axes = new[]
                {
                    report[4] | (report[5] << 8),
                    report[6] | (report[7] << 8),
                    report[8] | (report[9] << 8),
                    report[10] | (report[11] << 8),
                };
                return DetectChange(reportId, buttons, axes, StickTolerance16Bit);
            }

            default:
                return false; // 0x21 子命令应答等,不算操作
        }
    }

    bool DetectChange(byte reportId, byte[] exactPart, int[] analogPart, int tolerance)
    {
        if (!_lastSnapshots.TryGetValue(reportId, out var prev))
        {
            _lastSnapshots[reportId] = new InputSnapshot(exactPart, analogPart);
            return false; // 首帧只建立基线
        }

        bool changed = !prev.Exact.AsSpan().SequenceEqual(exactPart);
        if (!changed)
        {
            for (int i = 0; i < analogPart.Length; i++)
            {
                if (Math.Abs(analogPart[i] - prev.Analog[i]) > tolerance)
                {
                    changed = true;
                    break;
                }
            }
        }

        // 仅在判定为操作时更新基线:缓慢推杆累积超过容差后仍能被识别
        if (changed)
            _lastSnapshots[reportId] = new InputSnapshot(exactPart, analogPart);
        return changed;
    }

    sealed record InputSnapshot(byte[] Exact, int[] Analog);
}
