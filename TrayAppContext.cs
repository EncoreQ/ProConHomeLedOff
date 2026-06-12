using System.Drawing.Drawing2D;

namespace ProConHomeLedOff;

/// <summary>
/// 系统托盘图标:悬停 tooltip 显示手柄连接/灯环/空闲断开状态,右键菜单提供
/// 立即断开、重发关灯、暂停空闲断开、开机自启开关和退出。
/// 所有设备操作都通过 DeviceMonitor 的请求标志位转交监控线程执行,UI 线程不碰 HID 流。
/// </summary>
internal sealed class TrayAppContext : ApplicationContext
{
    readonly NotifyIcon _notifyIcon;
    readonly Icon _connectedIcon = CreateGamepadIcon(Color.FromArgb(76, 175, 80));
    readonly Icon _disconnectedIcon = CreateGamepadIcon(Color.FromArgb(150, 150, 150));
    readonly System.Windows.Forms.Timer _refreshTimer;
    readonly ToolStripMenuItem _statusItem;
    readonly ToolStripMenuItem _disconnectItem;
    readonly ToolStripMenuItem _relightItem;
    readonly ToolStripMenuItem _pauseItem;
    readonly ToolStripMenuItem _autoStartItem;

    public TrayAppContext()
    {
        _statusItem = new ToolStripMenuItem("状态获取中…") { Enabled = false };
        _disconnectItem = new ToolStripMenuItem("立即断开手柄", null,
            (_, _) => ForEachMonitor(m => m.RequestDisconnect()));
        _relightItem = new ToolStripMenuItem("重新关闭灯环", null,
            (_, _) => ForEachMonitor(m => m.RequestLedOff()));
        _pauseItem = new ToolStripMenuItem("暂停空闲断开", null, (_, _) =>
        {
            Program.IdleDisconnectPaused = !Program.IdleDisconnectPaused;
            RefreshStatus();
        })
        {
            // 空闲断开被 --idle-minutes 0 禁用时该项无意义
            Visible = Program.IdleTimeout > TimeSpan.Zero,
        };
        _autoStartItem = new ToolStripMenuItem("开机自启", null, (_, _) =>
        {
            if (Program.IsStartupInstalled())
                Program.UninstallStartup();
            else
                Program.InstallStartup();
        });

        var menu = new ContextMenuStrip();
        menu.Items.Add(_statusItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_disconnectItem);
        menu.Items.Add(_relightItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_pauseItem);
        menu.Items.Add(_autoStartItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("退出", null, OnExit));
        menu.Opening += (_, _) => RefreshMenu();

        _notifyIcon = new NotifyIcon
        {
            Icon = _disconnectedIcon,
            ContextMenuStrip = menu,
            Visible = true,
            Text = "ProConHomeLedOff",
        };

        _refreshTimer = new System.Windows.Forms.Timer { Interval = 5000 };
        _refreshTimer.Tick += (_, _) => RefreshStatus();
        _refreshTimer.Start();
        RefreshStatus();
    }

    void OnExit(object? sender, EventArgs e)
    {
        _notifyIcon.Visible = false;
        ExitThread();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _refreshTimer.Dispose();
            _notifyIcon.Dispose();
        }
        base.Dispose(disposing);
    }

    static void ForEachMonitor(Action<DeviceMonitor> action)
    {
        foreach (var monitor in Program.SnapshotMonitors())
            action(monitor);
    }

    void RefreshStatus()
    {
        var monitors = Program.SnapshotMonitors();
        _notifyIcon.Icon = monitors.Count > 0 ? _connectedIcon : _disconnectedIcon;

        string text = BuildStatusText(monitors);
        // Shell 对 tooltip 有 127 字符上限,超长直接抛异常
        _notifyIcon.Text = text.Length <= 127 ? text : text[..127];
    }

    void RefreshMenu()
    {
        RefreshStatus();
        var monitors = Program.SnapshotMonitors();
        bool connected = monitors.Count > 0;

        _statusItem.Text = BuildStatusText(monitors).Replace("\n", " · ");
        _disconnectItem.Enabled = connected;
        _relightItem.Enabled = connected;
        _pauseItem.Checked = Program.IdleDisconnectPaused;
        _autoStartItem.Checked = Program.IsStartupInstalled();
    }

    static string BuildStatusText(List<DeviceMonitor> monitors)
    {
        if (monitors.Count == 0)
            return "Pro 手柄:未连接";

        var first = monitors[0];
        string head = monitors.Count > 1 ? $"Pro 手柄 ×{monitors.Count}:已连接" : "Pro 手柄:已连接";
        string led = first.LedAcked ? "灯环已关" : "灯环未确认";

        string idle;
        if (Program.IdleTimeout <= TimeSpan.Zero)
            idle = "空闲断开:已禁用";
        else if (Program.IdleDisconnectPaused)
            idle = "空闲断开:已暂停";
        else
        {
            var remaining = Program.IdleTimeout - (DateTime.UtcNow - first.LastActivityUtc);
            idle = $"空闲断开:约 {Math.Max(0, Math.Ceiling(remaining.TotalMinutes)):0} 分钟后";
        }

        return $"{head},{led}\n{idle}";
    }

    /// <summary>16×16 手柄轮廓小图标,代码绘制,不引美术资源。句柄随进程生命周期常驻。</summary>
    static Icon CreateGamepadIcon(Color color)
    {
        using var bitmap = new Bitmap(16, 16);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var body = new SolidBrush(color);
            g.FillEllipse(body, 0, 3, 9, 10);   // 左握把
            g.FillEllipse(body, 7, 3, 9, 10);   // 右握把
            g.FillRectangle(body, 4, 4, 8, 8);  // 中间
            using var home = new SolidBrush(Color.White);
            g.FillEllipse(home, 6, 6, 4, 4);    // HOME 键
        }
        return Icon.FromHandle(bitmap.GetHicon());
    }
}
