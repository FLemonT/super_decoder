# Super Decoder · SDR#

[下载 Windows 安装包](https://github.com/FLemonT/super_decoder/releases/latest/download/SuperDecoder-Windows-AnyCPU.zip) · [更新记录](https://github.com/FLemonT/super_decoder/releases) · [English guide](docs/English.md) · [架构与测试](docs/architecture.md) · [验证记录](docs/validation.md)

一个运行在 SDR# 内的 Windows 接收插件。通过 SDR# 音频钩子直接取样，支持在线接收和本地录音分析。首次打开面板启动，默认使用自动识别和均衡档。无需虚拟声卡或额外音频路由。

![中文浅色面板，合成 Martin 1 彩条信号](docs/panel-zh.png)
![英文深色面板，同一信号](docs/panel-en.png)

两张面板预览使用测试程序产生的 Martin 1 波形和模拟调谐信息。

## 卡片模板预览

在 **保存记录** 中选择 **保存为** 和 **模板**，再点 **一键保存**。插件会记住两项选择。下面是三个模板的 PNG 实际输出，分别使用模拟接收的 Martin 1 彩条和 RTTY 电文。点击图片可以看原图。

| 简白 · Studio | 夜航 · Midnight | 野外日志 · Field log |
| --- | --- | --- |
| ![简白图像卡](docs/cards/studio.png) | ![夜航图像卡](docs/cards/midnight.png) | ![野外日志图像卡](docs/cards/field.png) |
| ![简白电报卡](docs/cards/studio-text.png) | ![夜航电报卡](docs/cards/midnight-text.png) | ![野外日志电报卡](docs/cards/field-text.png) |

| 保存方式 | 内容 |
| --- | --- |
| HTML 单文件（默认） | 离线网页，含接收信息、可选备注、文本或内嵌图像。 |
| HTML + WAV 文件夹 | 每张卡片一个目录。打开 `index.html` 查看结果和播放 `audio.wav`。分享时请将整个目录一起发送。 |
| PNG 图片 | 单张图片，只显示频率、检波方式、解码模式、UTC 时间和解码结果。不会写入备注、文件路径或音频。电文过长时可改用 HTML 保留全文。 |

WAV 来自实际送入解码器的单声道音频（12 kHz，16 位 PCM），最多保留最近 5 分钟。约 2 秒没有新结果时保留上一段录音，避免长时间静默覆盖信号。重新出现结果后使用最新片段。缓存只在内存中，选择含音频的方式并保存后才写入磁盘。录音可能包含同一接收会话中的其他声音，分享前建议试听。

## 安装

1. 关闭 SDR#。[下载最新安装包](https://github.com/FLemonT/super_decoder/releases/latest/download/SuperDecoder-Windows-AnyCPU.zip) 并解压，保留全部四个文件。
2. 双击 **Install.cmd**（源码仓库中位于 [installer](installer)），选择平时启动的 SDRSharp.dotnet8.exe、SDRSharp.dotnet9.exe 或 SDRSharp.exe。脚本按可执行文件判断架构，读取 SDRSharp.config 中的插件目录并核对 DLL 的 SHA-256。升级时保留上一版 .bak 文件。
3. 启动 SDR#，打开插件菜单中的 **Super Decoder**，启动接收。面板右上角可切换中英文。先调到目标频率并选择合适的检波方式。比如短波 SSTV 可从 USB 开始，分组无线电可从 NFM 开始，确保接收带宽包含目标音调。

**兼容范围**　同一个纯托管 AnyCPU DLL 用于 x86 和 x64。已在 [Airspy 官方包](https://airspy.com/download/) 的 1921 x86/x64（.NET 8）和 1922 x64（.NET 10）进行加载测试。Windows on ARM 应选择系统可运行的 SDR# x86 或 x64 宿主。安装器识别 ARM64 PE，尚无原生 ARM64 宿主或 ARM 设备实测。没有 ARM32 构建。安装包要求 SDR# 自身已能运行，不修改系统 .NET 或 PowerShell 配置。

卸载时在安装包解压目录运行以下命令并选择同一个程序。接收卡片和偏好设置保留。

```powershell
.\Install.cmd -Uninstall
```

## 接收模式

| 类别 | 已实现的范围 |
| --- | --- |
| SSTV | Martin M1/M2，Scottie S1/S2/DX，Robot 36/72，PD 50/90/120/160/180/240/290 |
| RadioFax / WEFAX | IOC 576，60/90/120/240 LPM，黑 1500 Hz、白 2300 Hz |
| 电报 | CW 国际摩尔斯，RTTY ITA2 45.45/50/75 Bd，2125/2295 Hz，自动尝试反相 |
| 数字 | BPSK31/63 文本，中心约 1000 Hz。Bell 202 AFSK 1200 AX.25，检查 FCS 后显示呼号、路径和信息。DTMF 16 键 |
| 输入 | SDR# 已检波音频、RAW 窄带 I/Q、WAV、裸音频及交错 I/Q 文件 |

自动模式比较多个候选解码器的同步、有效输出和置信度。分数是启发式指标。无可靠证据时允许停留在搜索状态。选定模式可减少搜索开销。CW、RTTY 和 PSK 需要正确调谐，弱信号、持续载波、语音、同频干扰和太短的片段都可能导致漏报或误判。未实现 FT8、DMR、数字实时电视等协议。

**从中途接收图像**　SSTV 优先校验 VIS，丢头后使用多行同步间隔识别模式，回放缓存并用锁相环追踪行时钟。短时间漏同步时按已估计的周期继续，减少斜切和撕裂。传真利用相位条、页边和相邻行相关性估计行速。中途加入无法恢复已经错过的内容或绝对行号。图像内容变化太少时可手选模式。

**性能**　节能档减少插值和后处理，均衡档适合日常接收，精细档增加图像重建开销。档位主要作用于图像。若丢块计数上升，先选节能档和已知协议。切换模式、档位或在线调谐会清除当前结果，先保存需要的内容。暂停保留结果，开始会创建新的接收会话。

## 录音和卡片

- WAV 自动读取头部，支持单/双声道 PCM 8/16/24/32 位及 Float32。双声道会混为单声道。裸音频可用 PCM16 或 Float32。音频采样率范围为 8–384 kHz。
- 无文件头的 RAW 需要指定数值格式和采样率，协议仍可自动识别。多字节数值按小端存储。I/Q 交错顺序为 I、Q，输入须已调到目标信道。FM 支持无符号 IQ8、有符号 IQ16 和 IQ Float32，USB/LSB 支持有符号 IQ16。I/Q 输入最高 2.4 MS/s。SDR# 的实时 RAW 钩子在窄带 FM 和实部投影间作启发式选择，不扫描整个射频频段。
- 文件在后台计算，可取消。完成后保留结果。文件没有可靠调谐元数据时卡片将频率标为未知。
- 卡片放在 `%LOCALAPPDATA%\SuperDecoder\Cards`，可点面板中的目录按钮。自动搜索、无结果和数字实时电视均不可保存。

## 构建

在 Windows 上使用 .NET 8 SDK。可将 [Microsoft SDK ZIP](https://dotnet.microsoft.com/download/dotnet/8.0) 解压到 `.local/dotnet8`，无需全局安装。构建脚本优先选择此目录，将 CLI 和 NuGet 缓存重定向到 .local。无需第三方 NuGet 依赖或 SDR# 安装。

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
```

脚本先编译并运行测试，成功后更新 installer 的 DLL 和校验值，并生成 `artifacts/SuperDecoder-Windows-AnyCPU.zip`。该压缩包可独立分发。兼容性声明和 Airspy 参考程序集仅用于编译，不能安装到插件目录。
