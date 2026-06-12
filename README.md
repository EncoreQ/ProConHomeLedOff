# ProConHomeLedOff

自动关闭 Nintendo Switch Pro 手柄 HOME 键灯环的 Windows 常驻小工具。

## 背景

Pro 手柄通过普通蓝牙连接 Windows 时,HOME 键周围的 LED 灯环会常亮。Switch 主机连接后会主动发送 HID 子命令 `0x38`(HOME Light)关掉它,但 Windows 不会。本工具监听 HID 设备连接事件,每当 Pro 手柄(VID `057E` / PID `2009`)出现就自动补发一条"亮度 0"的 `0x38` 子命令,把灯环熄灭。

该设置只在手柄本次连接期间有效,断开重连会复位——所以工具默认以监听模式常驻(内存占用极小,无窗口)。

## 使用

```text
ProConHomeLedOff                      常驻监听,手柄每次连接自动关灯(默认)
ProConHomeLedOff --once               对当前已连接的手柄关一次灯后退出
ProConHomeLedOff --install-startup    注册当前用户开机自启(HKCU Run,无需管理员)
ProConHomeLedOff --uninstall-startup  取消开机自启
```

典型用法:把发布出来的 exe 放到固定位置,运行一次 `--install-startup`,之后不用再管。

## 构建

```powershell
dotnet build -c Release
# 或发布为单文件绿色版:
dotnet publish -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true
```

## 限制

- 只处理蓝牙直连场景。USB 有线连接下手柄需要额外握手才接受子命令,且该场景下灯环本来不常亮,故不处理。
- 若 BetterJoy(配合 HidHide)或 Steam 独占接管了手柄,本工具可能打不开设备;那种情况下请直接用它们自带的 HOME 灯设置(BetterJoy 的 `HomeLEDOn`、Steam 的灯环亮度滑条)。
- 无配置、无托盘图标、无日志文件——刻意保持最小。
