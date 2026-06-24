# AirPods Quick Connect for Windows

一个面向 Windows 10/11 的 AirPods 一键连接工具：点击任务栏图标，后台连接任意已配对、名称中包含 `AirPods` 的耳机，将它设为默认音频输出，并启动不可闻的 WASAPI 保活流，减少短提示音、词典发音和 Anki 音频的首段吞音。

## 功能

- 支持 AirPods、AirPods Pro、AirPods Max 等名称中包含 `AirPods` 的已配对设备，不绑定蓝牙地址。
- 无窗口连接；不会打开 Windows 设置页。
- 使用与 Windows 蓝牙设置和 ToothTrayCli 相同的驱动级 `KSPROPERTY_ONESHOT_RECONNECT` 请求连接；即使 AirPods 此前连接了 iPhone，也会让 Windows 主动尝试取得音频链路。
- 自动选择新生成的 AirPods Stereo 端点，并设为默认播放、媒体和通信设备。
- 连接后持续运行单实例 WASAPI 保活流。
- 保活流使用当前设备的采样率与声道数，每秒插入 50 次正负交替的约 −90 dBFS 非零采样；听起来是静音，但不会被驱动当成全零流优化掉。
- 不需要管理员权限，不包含第三方可执行文件。

## 系统要求

- Windows 10 或 Windows 11（x64）。
- PowerShell 7。
- .NET 6 SDK（安装脚本用于本地编译）；运行时需要 .NET 6 Desktop Runtime。
- AirPods 已在 Windows 蓝牙设置中完成配对。

## 安装

在 PowerShell 7 中运行：

```powershell
Set-ExecutionPolicy -Scope Process Bypass
.\Install-AirPodsConnector.ps1
```

安装脚本会：

1. 编译无窗口启动器；
2. 安装到 `%LOCALAPPDATA%\AirPodsConnector`；
3. 在桌面生成 `连接 AirPods.lnk`。

将桌面快捷方式拖到任务栏即可。

## 使用

点击任务栏图标即可连接。若电脑配对了多副 AirPods，默认连接系统枚举到的第一副；可通过设备名称指定目标：

```powershell
& "$env:LOCALAPPDATA\AirPodsConnector\AirPodsLauncher.exe" --device-name "Alice's AirPods Pro"
```

如果耳机被重命名且名称中不再包含 `AirPods`，也可以使用 `--device-name` 指定新名称。

停止保活进程：

```powershell
& "$env:LOCALAPPDATA\AirPodsConnector\AirPodsLauncher.exe" --stop-keepalive
```

持续保持蓝牙音频链路会增加 AirPods 耗电，这是低延迟模式本身的代价。

## 工作原理

Windows 仅切换默认音频端点，或者禁用/启用已注册的 A2DP 服务，都不等于在设置页点击“连接”。本工具枚举目标 AirPods 的音频拓扑，通过底层蓝牙音频驱动的 `IKsControl` 接口发送 `KSPROPERTY_ONESHOT_RECONNECT` 请求；只有在旧版蓝牙栈没有响应时，才重建 A2DP Audio Sink 服务并再次发送请求。随后动态等待活动音频端点，将其设为默认设备。

连接完成后，后台进程通过 WASAPI Shared Mode 持续提供极低幅度的非零音频流。相比真正的全零静音，这种方式更不容易被音频驱动或蓝牙栈优化掉，从而避免耳机进入 audio standby。

## 日志

- 最近一次连接：`%LOCALAPPDATA%\AirPodsConnector\last-run.log`
- 保活状态：`%LOCALAPPDATA%\AirPodsConnector\keepalive.log`

日志只保存在本机，不会上传。

## 构建

```powershell
dotnet publish .\Launcher\AirPodsLauncher.csproj -c Release --self-contained false
```

## 参考与许可

- [shunf4/ToothTrayCli](https://github.com/shunf4/ToothTrayCli)
- [Stabledog/windows-bluetooth-hack](https://github.com/Stabledog/windows-bluetooth-hack)
- [Deimz/SoundKeeper](https://github.com/Deimz/SoundKeeper)
- [vrubleg/soundkeeper](https://github.com/vrubleg/soundkeeper)
- [NAudio](https://github.com/naudio/NAudio)

项目使用 [MIT License](LICENSE)。第三方许可见 [OPEN_SOURCE_NOTICES.md](OPEN_SOURCE_NOTICES.md)。
