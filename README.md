# VideoFirst

VideoFirst 是 Windows 托盘工具。当 Windows 音频会话检测到其他应用持续出声，且网易云音乐也在播放时，VideoFirst 会尝试暂停网易云。QQ 音乐、浏览器、视频播放器和游戏等都可以触发。触发需要累计约 0.5 秒的声音，可过滤短提示音。Windows 系统声音会话也会跳过。

## 测试

1. 双击免安装版，确认「启用自动暂停」已勾选。
2. 在网易云播放一首歌，点「测试暂停网易云」，确认曲目进度停住。
3. 如果显示 Windows 暂停不可用，打开网易云「设置 → 快捷键」，启用全局快捷键，确认全局「播放／暂停」组合。再在 VideoFirst 勾选备用快捷键并填写相同组合，重新测试。表单预填的是 Ctrl+Alt+P。
4. 网易云继续播放后，在 QQ 音乐播放歌曲，或在浏览器打开有声视频。确认网易云暂停，另一应用继续播放。也可以先启动另一应用的声音，再播放网易云。

「其他应用停止出声后自动恢复网易云」默认关闭。开启后，只有 VideoFirst 自动暂停的那次网易云播放才会恢复。其他应用都无声约 3 秒后，VideoFirst 会检查本轮出过声的应用是否仍上报正在播放。只要有一个应用仍上报正在播放，就会继续等待。无法读取播放状态的应用以连续无声为依据。如果 QQ 音乐和浏览器同时出声，可以依次暂停它们，验证网易云在两者都停止后才续播。

关闭窗口后工具留在系统托盘。右键托盘图标可停用或退出。

## 构建

使用 .NET 10 SDK。在项目目录执行：

    dotnet publish VideoFirst.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=embedded

音频检测使用 NAudio 的 Core Audio 会话电平，播放器控制使用 Windows 系统媒体会话和可选的网易云全局快捷键。
