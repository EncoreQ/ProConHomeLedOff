# ProConHomeLedOff

Nintendo Switch Pro 手柄的 Windows 常驻小工具:自动关闭 HOME 键灯环 + 无操作自动断开。

## 背景

Pro 手柄通过普通蓝牙连接 Windows 时有两个烦恼:

1. **HOME 键灯环常亮**。Switch 主机连接后会主动发送 HID 子命令 `0x38`(HOME Light)关掉它,Windows 不会。
2. **不会自动断开**。Switch 主机上手柄闲置会自动休眠省电,连 PC 时只能手动关。

本工具监听 HID 设备连接事件,每当 Pro 手柄(VID `057E` / PID `2009`)出现:

- 自动补发一条"亮度 0"的 `0x38` 子命令,熄灭灯环;
- 持续读取输入报告做空闲检测,超过阈值(默认 30 分钟)没有按键/摇杆操作时,
  发送子命令 `0x06`(Set HCI state,参数 `0x00`)让手柄断开蓝牙并休眠——
  与 Switch 主机"断开手柄"菜单用的是同一机制。摇杆静置漂移带容差过滤,不算操作。

灯环设置只在手柄本次连接期间有效,断开重连会复位——所以工具默认以监听模式常驻。断开后按 HOME 键即可重连,重连后会再次自动关灯。

## 托盘图标

监听模式下显示系统托盘图标(WinForms `NotifyIcon`,运行时自带,无新增依赖):

- 图标颜色区分手柄已连接(绿)/未连接(灰)
- 悬停 tooltip:连接状态、灯环是否已被手柄确认关闭、距空闲断开剩余时间
- 右键菜单:立即断开手柄 / 重新关闭灯环 / 暂停空闲断开(暂停期间计时挂起,恢复后重新计满一个窗口)/ 开机自启开关 / 退出

## 使用

```text
ProConHomeLedOff [--idle-minutes N]   常驻监听(默认):连接自动关灯,
                                      无操作 N 分钟自动断开(默认 30,0 = 禁用)
ProConHomeLedOff --once               对当前已连接的手柄关一次灯后退出
ProConHomeLedOff --install-startup [--idle-minutes N]
                                      注册当前用户开机自启(HKCU Run,无需管理员)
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

- 只处理蓝牙直连场景。USB 有线连接下手柄需要额外握手才接受子命令,且该场景下灯环不常亮、也无省电需求,故不处理(断开命令会被手柄忽略,无副作用)。
- 若 BetterJoy(配合 HidHide)或 Steam 独占接管了手柄,本工具可能打不开设备;那种情况下请直接用它们自带的设置(BetterJoy 的 `HomeLEDOn` / 空闲断开选项、Steam 的灯环亮度滑条)。
- 空闲检测只看手柄物理输入(按键、摇杆、方向键),不看游戏是否在前台——看视频时手柄放着不动 30 分钟同样会断开,按 HOME 键即可重连。
- 无配置文件、无设置窗口、无日志文件——刻意保持最小。
