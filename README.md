# Super Decoder v2.0.0 · SDR# Connector + 桌面解码器

[下载 Windows x64](https://github.com/FLemonT/super_decoder/releases/download/v2.0.0/SuperDecoder-Windows-x64.zip) · [x86](https://github.com/FLemonT/super_decoder/releases/download/v2.0.0/SuperDecoder-Windows-x86.zip) · [ARM64](https://github.com/FLemonT/super_decoder/releases/download/v2.0.0/SuperDecoder-Windows-arm64.zip) · [Releases](https://github.com/FLemonT/super_decoder/releases) · [English guide](docs/English.md) · [验证记录](docs/validation.md) · [架构说明](docs/architecture.md) · [桥接协议](docs/protocol.md)

一个为 SDR# 设计的离线 Windows 接收解码套件，v2 起拆分为两个独立组件。

- **Super Decoder Connector**（`SDRSharp.SuperDecoderConnector.dll`）—— 安装到 SDR# 的轻量 AnyCPU 插件，只读访问 SDR# 滤波音频钩子，通过本机命名管道把已调谐音频或 RAW I/Q 实时传给桌面应用，不修改宿主数据，不依赖虚拟声卡。
- **Super Decoder**（`SuperDecoder.exe`）—— 独立桌面应用，负责会话管理、重采样、协议解码、时序对齐、内存录音缓存、卡片存档、档案库和实时诊断界面。可由插件自动启动，也可单独运行解码本地文件。

核心 DSP 与对齐算法由无 CRT 的原生 C 动态库 `SuperDecoder.Dsp.dll`（x64 / x86 / ARM64）实现，涵盖半带抽取、多相重采样、SSTV 与传真时序回归及抗撕裂重建。插件与应用之间使用 `SDB2` 二进制协议，双方不加载彼此的程序集。

![中文独立桌面界面，合成 Martin 1 信号](docs/panel-zh.png)
![英文独立桌面界面，合成 Martin 1 信号](docs/panel-en.png)

两张截图为独立桌面应用的实际界面，使用合成 Martin 1 彩条信号和模拟调谐元数据。

## 安装与启动

1. 关闭 SDR#。下载与本机匹配的 `SuperDecoder-Windows-x64.zip`、`SuperDecoder-Windows-x86.zip` 或 `SuperDecoder-Windows-arm64.zip` 并完整解压，保留根目录脚本、插件文件与 `App` 文件夹。
2. 运行解压目录中的 **Install.cmd**，在文件选择框中选中平时启动的 `SDRSharp.exe`、`SDRSharp.dotnet8.exe`、`SDRSharp.dotnet9.exe` 或 `SDRSharp.dotnet10.exe`（需 1921 及以上版本）。
3. 脚本会读取 `SDRSharp.config` 中的插件目录，在暂存目录核对 `App.sha256` 与 `SDRSharp.SuperDecoderConnector.dll.sha256`，并对暂存应用执行无界面启动 DSP 自检（`SuperDecoder.exe --self-test`），全部通过后才依次切换至 `%LOCALAPPDATA%\SuperDecoder\App` 与 SDR# 插件目录，失败时自动回滚。
4. 启动 SDR#，在插件菜单打开 **Super Decoder Connector**。首次打开会自动启动桌面应用并传入 `--source <SDR# PID>`；也可在连接器面板点击“启动应用”，或从 Windows 开始菜单启动 **Super Decoder**，直接拖入 WAV 录音离线解码。

**v1 共存**　安装器只管理 `SDRSharp.SuperDecoderConnector.dll`，不会覆盖或删除旧版 `SDRSharp.SuperDecoder.dll`。旧版 v1 插件不支持 `SDB2`，无法向 v2 桌面应用供流。

**离线运行与手动更新**　软件默认完全离线，不后台联网，也不自动下载文件。需要检查新版本时，可在桌面应用中手动点击 **检查更新**，应用会通过 GitHub API 查询最新稳定版并与当前版本比较。点击“打开下载页面”才会在浏览器打开 [GitHub Releases](https://github.com/FLemonT/super_decoder/releases/latest)。

- **仅更新桌面核心**　手动下载新版压缩包并解压，关闭 Super Decoder 桌面应用，然后运行 **Update.cmd**。该脚本要求本机已存在 Super Decoder 安装，仅替换 `%LOCALAPPDATA%\SuperDecoder\App`，保留 SDR# 插件、卡片和设置（如需回退旧版可加 `-AllowDowngrade`）。
- **插件有变更时**　如新版本更新了连接器或需要重新配置 SDR# 插件，请先关闭 SDR#，再重新运行 **Install.cmd**。

**完整性与签名说明**　发行包与脚本未做代码签名（无 Authenticode 签名），首次运行可能触发 Windows SmartScreen 提示。发布页提供每个 ZIP 对应的 `.sha256` 校验文件，安装与更新阶段也会校验暂存文件的 SHA-256 并运行启动 DSP 自检。

**兼容范围与卸载**　连接器为纯托管 AnyCPU DLL（.NET 8 编译），桌面应用按架构自包含发布，目标机器无需额外安装 .NET 运行时。连接器面向 Windows 桌面版 SDR# 1921 及更新版本，已在本地 SDR# 1921/1922 环境中完成插件加载、面板创建与音频钩子注册检查（未连接实机天线或射频硬件）。ARM64 包仅完成交叉编译与包结构校验，尚无原生 ARM64 硬件实测，不支持 ARM32。支持 `Install.cmd -AppOnly`、`-DesktopShortcut`、`-Quiet`、`-InstallRoot` 等参数，卸载运行 `Install.cmd -Uninstall`（保留卡片和设置），详情见 `Install.cmd -Help`。

## 卡片模板预览

在 **保存记录** 中选择 **保存为** 和 **模板** 后点击 **一键保存**，软件会记住选择。下方为三个模板的实际 PNG 输出示例（合成 Martin 1 彩条与 RTTY 电文）。

| 简白 · Studio | 夜航 · Midnight | 野外日志 · Field log |
| --- | --- | --- |
| ![简白图像卡](docs/cards/studio.png) | ![夜航图像卡](docs/cards/midnight.png) | ![野外日志图像卡](docs/cards/field.png) |
| ![简白电报卡](docs/cards/studio-text.png) | ![夜航电报卡](docs/cards/midnight-text.png) | ![野外日志电报卡](docs/cards/field-text.png) |

| 保存方式 | 内容 |
| --- | --- |
| HTML 单文件（默认） | 离线网页，包含接收信息、可选备注、解码文本或内嵌 PNG 图像。 |
| HTML + WAV 文件夹 | 每张卡片独立目录，打开 `index.html` 可查看结果并播放 `audio.wav`，分享时需整个目录一起发送。 |
| PNG 图片 | 单张图片，只显示频率、检波方式、解码模式、UTC 时间和解码结果，不包含备注、路径或音频。 |

WAV 录自送入解码器的 12 kHz 单声道 16 位 PCM，默认保留最近 5 分钟，可在高级设置调整为 10–900 秒。约 2 秒无新输出时锁定保留上一段录音，避免静默覆盖有效信号。未保存音频仅驻留内存；启动、保存前和定时维护会自动清理过期暂存与临时文件。

## 接收模式与功能

| 类别 | 已实现范围 |
| --- | --- |
| SSTV | Martin M1/M2，Scottie S1/S2/DX，Robot 36/72，PD 50/90/120/160/180/240/290 |
| RadioFax / WEFAX | IOC 576，60/90/120/240 LPM，黑 1500 Hz、白 2300 Hz |
| 电报 | CW 国际摩尔斯（5–50 WPM 自动音调与速度跟踪），RTTY ITA2 45.45/50/75 Bd（自动尝试反相与多组移频） |
| 数字 | BPSK31/63（中心约 1000 Hz），Bell 202 AFSK 1200 AX.25（FCS 校验），DTMF 16 键 |
| 输入源 | SDR# 已检波音频与 RAW 窄带 I/Q（经管道），本地 WAV、裸音频及交错 I/Q 文件 |

- **自动识别与对齐**　自动模式综合候选解码器同步质量、有效输出、置信度与 512 点 FFT 的 256 个频谱分量及信号族评分，证据不足时保持搜索状态。SSTV 优先校验 VIS，丢头时采用多行同步共识与缓存回放；SSTV 与传真均由原生内核执行稳健回归、PLL 跟踪、丢点检测和抗撕裂行重建，支持自适应、稳定和手动对齐。未实现 FT8、DMR 或数字实时电视。
- **实时诊断与调谐提示**　界面右侧展示实时频谱、时序漂移与锁定状态、CW 音调/键速/SNR 及信号族排行。顶部 **SDR# 信号源** 可切换或断开本机 SDR# 进程。在线接收中切换 SDR# 频率或检波方式且上一段存在可保存结果时，应用会弹窗提示按旧频率元数据保存卡片。
- **高级设置与档案库**　**高级设置** 保存于 `%LOCALAPPDATA%\SuperDecoder\studio-settings.json` 并即时作用于当前实时或文件会话。**档案库** 浏览 `%LOCALAPPDATA%\SuperDecoder\Cards` 中的卡片，支持预览、内置 WAV 播放及一键按当前设置重新解码。
- **文件导入**　WAV 支持单/双声道 PCM 8/16/24/32 位及 Float32，裸音频支持小端 PCM16/Float32（8–384 kHz）。交错 I/Q 支持 FM（无符号 IQ8、有符号 IQ16、IQ Float32）与 USB/LSB（有符号 IQ16），最高 2.4 MS/s，输入需已调谐到目标信道。
- **性能档位**　提供节能、均衡、精细三档，主要影响图像插值与重建开销。如丢帧上升，可切到节能档并手动指定已知协议。

## 构建

需要 Windows、.NET 8 SDK 以及 PATH 中的 `clang.exe` 和 `lld-link.exe`（用于编译无 CRT 原生 DLL）。可将 .NET 8 SDK ZIP 解压到 `.local/dotnet8`，无需全局安装或第三方 NuGet 包。

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
```

脚本构建三架构原生 `SuperDecoder.Dsp.dll`、Release 连接器与检查程序，发布自包含桌面应用，生成 `App.sha256`、`SDRSharp.SuperDecoderConnector.dll.sha256`、`artifacts/SuperDecoder-Windows-{arch}.zip` 及对应 `.sha256` 校验文件，支持 `-Arch x64|x86|arm64|all` 与 `-SkipTests`。如需用本地 .NET 10 SDK 与 `.local/vdk` 复核 VDK 参考程序集编译，可执行以下命令。

```powershell
$env:DOTNET_ROOT = (Resolve-Path .local\dotnet).Path
.\.local\dotnet\dotnet.exe build bridge -c Release -p:UseVDK=true
```
