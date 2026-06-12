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

    /// <summary>
    /// 手柄图标:优先用系统图标字体的标准手柄字形(U+E7FC,Win11 Segoe Fluent Icons /
    /// Win10 Segoe MDL2 Assets)按状态着色渲染,与系统图标同一设计语言;
    /// 字体缺失时退回简易手绘形状。句柄随进程生命周期常驻。
    /// </summary>
    static Icon CreateGamepadIcon(Color color)
    {
        using var bitmap = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bitmap))
        {
            using var brush = new SolidBrush(color);
            using var font = CreateGlyphFont();
            if (font is not null)
            {
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                using var format = new StringFormat
                {
                    Alignment = StringAlignment.Center,
                    LineAlignment = StringAlignment.Center,
                };
                // U+E7FC = Segoe Fluent/MDL2 的 "Game" 手柄字形
                g.DrawString("", font, brush, new RectangleF(0, 0, 32, 32), format);
            }
            else
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.FillEllipse(brush, 0, 7, 18, 19);   // 左握把
                g.FillEllipse(brush, 14, 7, 18, 19);  // 右握把
                g.FillRectangle(brush, 9, 9, 14, 14); // 中间
                using var home = new SolidBrush(Color.White);
                g.FillEllipse(home, 13, 13, 7, 7);    // HOME 键
            }
        }
        return Icon.FromHandle(bitmap.GetHicon());
    }

    /// <summary>按可用性返回图标字体;GDI+ 对缺失字体会静默回退,须校验解析结果。</summary>
    static Font? CreateGlyphFont()
    {
        foreach (var name in new[] { "Segoe Fluent Icons", "Segoe MDL2 Assets" })
        {
            var font = new Font(name, 30, FontStyle.Regular, GraphicsUnit.Pixel);
            if (string.Equals(font.Name, name, StringComparison.OrdinalIgnoreCase))
                return font;
            font.Dispose();
        }
        return null;
    }
}
