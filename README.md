# Super Decoder v2.2.0

[English guide](docs/English.md) · [架构说明](docs/architecture.md) · [SDB2 管道协议](docs/protocol.md) · [开源声明](docs/open-source.md) · [验证记录](docs/validation.md) · [发布记录](https://github.com/FLemonT/super_decoder/releases)

Super Decoder 是面向 Windows 的独立桌面接收解码应用，支持 SDR# 实时接收和本地录音分析。完整功能在独立的 `SuperDecoder.exe` 中运行；SDR# 只加载轻量桥接插件 **Super Decoder Connector**。v2.2.0 在 v2.1.0（FT8/FT4 与模拟电视接收、类别/子模式选择、图像同步前自由扫描预览、RadioFax 黑条快捷对齐与按时间裁剪、改进的 CW 追踪、六套卡片模板和在线回放）的基础上，新增 **NAVTEX（SITOR-B）** 接收、**BPSK125/BPSK250**、自动/族自动模式识别后的**“锁定：<模式>”**按钮，以及分块稳健的 RadioFax 时序/斜率估计以消除自适应抖动和固定模式平行四边形倾斜。

- **独立应用**：.NET 8 WinForms 自包含发布，界面可切换简体中文和 English。重采样/滤波、时序自适应和图像重建内核位于 freestanding C 原生库 `SuperDecoder.Dsp.dll`；CW、信号分类与自动仲裁由托管实现；FT8/FT4 由基于 `ft8_lib` 的 `SuperDecoder.Ftx.dll` 实现；两个原生库都只由应用加载。
- **轻量 Connector**：安装为 `SDRSharp.SuperDecoderConnector.dll`。它只读 SDR# 的 `FilteredAudioOutput`（窄带音频/RAW）和可用时的宽频 `RawIQ`（模拟电视），将样本与元数据通过本机命名管道以 SDB2 协议发送给应用，不需要虚拟声卡或音频路由。
- **不提供软件调谐控制**：频率、检波方式、带宽和 RAW 模式都在 SDR# 中设置。应用只接收数据，不向 SDR# 发送调谐、滤波或脚本指令。
- **双向数据入口**：直接启动应用可分析本地 WAV、裸音频和 I/Q/复合视频文件；通过 `--source <SDR# 进程 ID>`（或从 Connector 打开）可连接正在运行的 SDR#。应用负责会话、重采样、协议状态、缓存、归档、卡片、回放和界面。

```text
SDR# + Super Decoder Connector ──SDB2／本机命名管道──▶ Super Decoder（SuperDecoder.exe）
                                                          ├─ SuperDecoder.Dsp.dll（freestanding C）
                                                          └─ SuperDecoder.Ftx.dll（ft8_lib + KISS FFT）
```

两端不加载对方的程序集，原生 DSP 库不会跨进程加载到 SDR#。管道只传输单向数据，帧布局、命名规则和时基约束见 [docs/protocol.md](docs/protocol.md)。

### 界面预览

| 简体中文 | English |
| --- | --- |
| ![简体中文界面](docs/panel-zh.png) | ![English interface](docs/panel-en.png) |

## 下载与安装

按 **Windows 架构** 选择安装包，不要按 SDR# 是 32 位还是 64 位选包：Connector 是 AnyCPU 桥接 DLL，独立应用及原生 DLL 必须匹配 Windows 架构。

| Windows 架构 | v2.2.0 安装包 |
| --- | --- |
| x64 | [SuperDecoder-Windows-x64.zip](https://github.com/FLemonT/super_decoder/releases/download/v2.2.0/SuperDecoder-Windows-x64.zip) |
| x86 | [SuperDecoder-Windows-x86.zip](https://github.com/FLemonT/super_decoder/releases/download/v2.2.0/SuperDecoder-Windows-x86.zip) |
| ARM64 | [SuperDecoder-Windows-arm64.zip](https://github.com/FLemonT/super_decoder/releases/download/v2.2.0/SuperDecoder-Windows-arm64.zip) |

ARM64 包是可用的交叉构建产物，尚未在真实 ARM64 设备上验证。在 ARM64 Windows 上，x64 应用包要求 Windows 11；其他情况请选择与 Windows 一致的架构。

1. 关闭 SDR# 和正在运行的 Super Decoder。解压下载的 ZIP，保留完整目录结构。
2. 双击 **Install.cmd**，在文件选择框中选择平时启动的 SDR# 主程序（要求 1921 或更新版）。安装器会校验应用包与 Windows 架构是否匹配、核对 `App.sha256` 中所有文件（包括 `SuperDecoder.Ftx.dll` 和许可证文件）及 Connector 的 SHA-256，对暂存应用运行无界面 `--self-test`，通过后再替换；升级失败时会回滚。
3. 应用安装到 `%LOCALAPPDATA%\SuperDecoder\App\SuperDecoder.exe`。Connector 以 `SDRSharp.SuperDecoderConnector.dll` 安装到 SDR# 的插件目录；该目录由 `SDRSharp.config` 中的 `core.pluginsDirectory` 指定，默认是 SDR# 目录下的 `Plugins`。
4. 从桌面快捷方式、资源管理器或 SDR# 插件菜单启动。安装器按用户安装，不写注册表，也不访问网络。

**从旧版本升级**：

- **v2.1.x → v2.2.0**：关闭 SDR# 和 Super Decoder，解压 v2.2.0 ZIP 后可运行 `Update.cmd`（等价于 `Install.cmd -AppOnly -UpdateOnly`）仅更新应用核心，保留 Connector、卡片和设置；也可以运行完整 `Install.cmd` 一并刷新 Connector。
- **v2.0.x → v2.2.0**：关闭 SDR# 和 Super Decoder，解压 v2.2.0 ZIP 后请运行完整 **`Install.cmd`**（不要仅运行 `Update.cmd`）。v2.1+ 引入了模拟电视 `.tv` 宽频管道与 `SuperDecoder.Ftx.dll`/许可证清单，需要同时更新独立应用和 `SDRSharp.SuperDecoderConnector.dll`。归档、卡片和用户设置会被保留。

**旧版插件**：安装器只管理自己的 `SDRSharp.SuperDecoderConnector.dll` 和独立应用，不会修改或删除旧版 v1 插件（`SDRSharp.SuperDecoder.dll`）。旧插件在 SDR# 内直接解码，不实现 SDB2，不能作为 v2 的数据源；资源有限时，不要同时用旧插件和 Connector 采集。

`Install.cmd` 常用选项：

| 命令 | 作用 |
| --- | --- |
| `.\Install.cmd` | 选择 SDR#，安装应用和 Super Decoder Connector。 |
| `.\Install.cmd -SdrSharp "<SDR# 路径>"` | 直接指定 SDR# 主程序，不显示文件选择框。 |
| `.\Install.cmd -AppOnly` | 只安装应用，不需要 SDR#，也不改动插件目录。与 `-Uninstall` 连用只卸载应用。 |
| `.\Install.cmd -DesktopShortcut` | 同时创建或更新当前用户的桌面快捷方式。 |
| `.\Install.cmd -UpdateOnly [-AllowDowngrade]` | 仅升级已安装的应用核心，保留 Connector、卡片和设置。 |
| `.\Install.cmd -Uninstall` | 卸载应用、Connector 和安装器创建的快捷方式；保留归档、卡片和用户设置。 |

卸载时从解压目录运行 `Install.cmd -Uninstall`，并选择同一个 SDR# 主程序。只想移除应用时使用 `Install.cmd -Uninstall -AppOnly`，Connector 与旧版插件都不会被改动。

## 使用流程

### 直接启动：离线文件

- 双击 `%LOCALAPPDATA%\SuperDecoder\App\SuperDecoder.exe` 或快捷方式即可打开应用，不需要 SDR# 和 Connector。
- 打开本地 WAV、无文件头 RAW（裸音频）、交错 I/Q 或模拟电视复合视频/原始 I/Q 文件。文件在后台解码，可取消；完成后保留结果，可继续归档、按当前设置回放或保存卡片。
- 界面可随时在简体中文与 English 之间切换。

### 实时连接：`--source`

1. 启动 SDR#，确认已安装 Super Decoder Connector。先在 SDR# 中调到目标频率，并选择检波方式、滤波器和带宽；例如短波 SSTV 通常从 USB 开始，FT8/FT4 使用 12 kHz 左右的 USB 音频，1200 Bd 分组无线电可从 NFM 开始，模拟电视需要宽频 RawIQ（1–12 MS/s）。应用不会替用户调谐。
2. 从 SDR# 插件菜单打开 Super Decoder Connector，或手动运行：

   ```powershell
   & "$env:LOCALAPPDATA\SuperDecoder\App\SuperDecoder.exe" --source <PID>
   ```

   插件会传入 `--source <SDR# 进程 ID>` 启动或连接应用；PID 用于区分同一用户下的多个 SDR# 进程。
3. 窄带模式从命名管道 `SuperDecoder.v2.<PID>` 读取 `FilteredAudioOutput`（常规检波为音频，RAW 为窄带 I/Q）；选择模拟电视时，应用改从宽频命名管道 `SuperDecoder.v2.<PID>.tv` 读取中心频率 I/Q（检波字段 `"ATV"`）。Connector 没有全频段数据。
4. 在线调谐、切换来源或模式、改变检测器设置，以及块序号、丢块计数或采样率出现不连续时，应用会重建时域状态并开始新的接收会话；同一通道内切换模式/质量/调谐参数时，会先把缓存中的最近音频重新送入新解码器（最多 30 秒，暂停状态也适用），避免刚切模式就丢信号。请先保存当前结果；已暂停的结果和已完成的文件结果不会被后台新连接清空。

## 分类选择与接收模式

接收控制采用“**类别 + 子模式/参数**”两个下拉框：

- 选择某个**类别**会立即按该大类的默认自动模式开始解码（并清空当前缓冲）。例如选择 **SSTV** 立即使用 `SstvAuto` 尝试匹配所有 SSTV 子模式；选择 **RadioFax** 立即使用 `FaxAuto` 尝试 60/90/120/240 LPM 并自动匹配行速；RTTY/BPSK 也有各自的自动子模式。
- **子模式**下拉框可进一步手动指定具体参数，例如 RadioFax 的 60/90/120/240 LPM、SSTV 的 Martin/Scottie/Robot/PD 具体模式、RTTY 的 45.45/50/75 Bd、BPSK31/63/125/250、NAVTEX/SITOR-B、FT8/FT4 或模拟电视的 625/525 行。自动与手动可随时切换；切换会清空当前接收缓冲。
- **Auto (All)** 是全局启发式搜索，覆盖传统 SSTV/RadioFax/CW/RTTY/BPSK/AX.25/DTMF/NAVTEX 解码器（不包含独立选中的 FT8/FT4/模拟电视，也不启用图像自由扫描预览）。
- **自动识别后的锁定按钮**：在全局 Auto 或族自动模式下，一旦识别出具体模式，接收控制卡片会显示 `锁定：<模式>` 按钮。点击后左侧类别与子模式选择器及接收器会直接跳转到该具体模式，停止后续自动切换；未识别或已手动选择模式时按钮隐藏。

| 类别 | 已实现范围 | 卡片保存 |
| --- | --- | --- |
| SSTV | `SstvAuto` 自动识别；手动：Martin M1/M2、Scottie S1/S2/DX、Robot 36/72、PD 50/90/120/160/180/240/290 | 支持图像卡片 |
| RadioFax / WEFAX | `FaxAuto` 自动匹配；手动：60/90/120/240 LPM，IOC 576，黑 1500 Hz / 白 2300 Hz；支持黑条快捷对齐与按时间裁剪 | 支持图像卡片 |
| CW | 国际摩尔斯电码；自动音调/速度跟踪，长静默后自动解锁并重新捕获新的音调/速度，低增益可用；可手动指定音高/WPM | 支持文本卡片 |
| RTTY | `RttyAuto` 自动波特率；手动 45.45/50/75 Bd，2125/2295 Hz，自动尝试反相 | 支持文本卡片 |
| BPSK | `BpskAuto` 自动速率；手动 BPSK31/63/125/250（31.25–250 Bd，中心约 1000 Hz） | 支持文本卡片 |
| NAVTEX (SITOR-B) | `Navtex`：100 Bd、170 Hz FSK（mark 1615 Hz / space 1785 Hz）、CCIR 476 恒比码、相位同步捕获、DX/RX 时间分集合并、`ZCZC`…`NNNN` 公报格式化，支持约 ±220 Hz 自动音频调谐搜索 | 支持文本卡片 |
| AX.25 Packet | Bell 202 AFSK 1200 Bd，校验 FCS 后显示呼号、路径和信息 | 支持文本卡片 |
| DTMF | 16 键双音多频 | 支持文本卡片 |
| FT8 / FT4 | 仅接收（RX）文本，12 kHz USB 音频，无需 UTC 整点对齐的滚动窗口和重复去重；CRC/LDPC 校验通过才输出；质量档影响过采样与搜索开销。已知限制：时隙中部存在明显录音缺口/中断的 FT8 帧可能无法解码 | 不支持卡片 |
| 模拟电视 (ATV) | `AnalogTv` 自动 625/525 行；手动 `Tv625`（PAL/SECAM 625/50）、`Tv525`（NTSC 525/59.94）；单色，支持 1–12 MS/s 原始 I/Q（AM 包络或 FM 鉴频）和复合视频，含同步/行场自由扫描、自动电平；不支持彩色或伴音 | 不支持卡片 |

### 立即解码（无同步自由扫描）

为避免漏掉微弱信号或中途切入的信号，图像模式默认会立刻开始扫描并在同步锁定前显示 **暂定预览**（界面显示“自由预览 · 未锁定同步”徽标，`Snapshot.Provisional = true`）：

- `FaxAuto` 在锁定正确 LPM 前以 120 LPM 自由扫描显示暂定气象图；锁定 60/90/120/240 LPM 后自动切换到正式结果。
- `SstvAuto` 在识别 VIS/同步前以 Martin M1 自由扫描显示暂定图像；固定 SSTV 模式则按所选模式自由扫描。主解码器一旦确认有效图像并达到置信度门限，就无缝切换到正式结果。
- 固定 RadioFax 模式直接按所选行速自由扫描；模拟电视即使没有任何同步信号也会持续输出自由扫描光栅（标为暂定）。
- 可在“高级设置”的 `ImmediateImage` 关闭图像暂定预览；关闭后图像模式在锁定前不显示，全局 Auto 始终保持搜索状态。FT8/FT4/文本模式不适用自由扫描预览，按各自帧/文本条件解码。
- **RadioFax 时序改进**：所有对齐模式均使用分块稳健斜率估计、相邻行多四分量子像素相关和慢速边条绝对相位修正，不再逐行追随单次含噪相关测量。Adaptive/Stable 可无抖动跟踪时钟偏差；`Manual` 在 `ClockPpm=0` 时于初始捕获阶段自动估计时钟斜率、之后固定采样相位（保留 `PhaseMs` 偏移）；填写非零 `ClockPpm` 时则严格按设定周期固定校正。长页测试中可同时消除自适应抖动与固定模式平行四边形倾斜。

### RadioFax 快捷工具

- **快速对齐（Quick Align，仅 RadioFax）**：自动查找 WEFAX 扫描线上位置固定、贯穿高度的大致 4.2% 宽黑色边条（允许 2.2%–7.5% 宽度变化、跨行缝回绕和一定噪声），将当前所有已解码行循环左移到黑条从左侧开始，并把累计平移量应用到后续扫描行直到新页面开始；无法找到可靠且唯一的黑条时提示“未找到 RadioFax 黑条”，不会破坏图像。该工具只用于黑边相位校正，不替代行速自动识别。
- **快速裁剪（Quick Crop）**：用于未收到开始信号时手动裁掉图像上方内容。拖动图像上的裁剪线后点击“快速裁剪”，删除裁剪线上方已解码行并保持后续行继续追加到裁剪后的图像；在 RadioFax 模式下可右键裁剪按钮（或点击/双击裁剪线标签）输入**距当前顶部图像行的相对秒数**，按当前 LPM 四舍五入吸附到完整扫描行。裁剪只修改图像行，不裁剪已缓存 WAV；暂定图被正式锁定替换时会以新的正式图像为准。裁剪/对齐后可继续流式接收，新页面/新帧到来时自动重置偏移。

## 检测器设置（`src/Professional.cs`）

时序自适应、CW、图像自由扫描、快捷裁剪、电视极性和自动识别门限由 `src/Professional.cs` 中的不可变 `Tuning` 会话契约定义，同时作用于文件解码和在线解码；改动配置后立即应用于当前会话。

| 字段 | 允许值 | 默认 | 说明 |
| --- | --- | --- | --- |
| `Alignment`（`AlignmentMode`） | `Adaptive` / `Stable` / `Manual` | `Adaptive` | 时序对齐模式；Manual 初始捕获后保持固定相位 |
| `ClockPpm` | -6000 至 6000 | 0 | 时钟误差补偿（ppm）；Manual 下 0 表示自动估计斜率，非零表示固定周期校正 |
| `PhaseMs` | -100 至 100 | 0 | 相位偏移（ms，手动模式） |
| `LoopGain` | 0.1 至 2 | 1 | 时序环路增益 |
| `HoldoverLines` | 1 至 40 | 8 | 短时失锁时保持的行数 |
| `Headerless` | `true` / `false` | `true` | 允许无文件头接入 |
| `AntiTear` | `true` / `false` | `true` | 图像抗撕裂处理 |
| `QuickCrop` | `true` / `false` | `true` | 显示可拖动快速裁剪线 |
| `ImmediateImage` | `true` / `false` | `true` | 图像模式同步前自由扫描预览 |
| `TvFm` | `true` / `false` | `false` | 原始 I/Q 电视输入使用 FM 鉴频（否则为负调制 AM 包络） |
| `TvInvert` | `true` / `false` | `false` | 反转电视视频极性（正调制 AM 或反相复合视频） |
| `CwPitchHz` | 0（自动）或 250 至 1400 | 0 | CW 音高（Hz） |
| `CwWpm` | 0（自动）或 5 至 50 | 0 | CW 速度（WPM） |
| `CwSnrDb` | 3 至 24 | 7 | CW 信噪比门限（dB） |
| `GateDb` | -120 至 -20 | -85 | 频谱门限（dBFS） |
| `MinConfidence` | 0.35 至 0.95 | 0.55 | 自动/族模式接受候选的最低置信度 |
| `AudioHistorySeconds` | 10 至 900 | 300 | 内存音频缓存与卡片 WAV 时长上限 |

`Diagnostics` 诊断结构提供 `DriftPpm`、`ErrorMs`、`Missed`、`Locked`、`TrackedMode`、`PitchHz`、`Wpm`、`SnrDb`、`Spectrum` 和 `Candidates`，用于观察时序偏差、锁定状态、CW 测量、频谱及候选得分。

## 文件输入、归档与卡片

### 文件输入

- **WAV**：自动读取文件头，支持单声道或双声道 PCM 8/16/24/32 位及 Float32；双声道混为单声道。音频采样率范围为 8–384 kHz。
- **裸音频**：单声道 PCM16 或 Float32；无文件头的 RAW 需要指定数值格式和采样率。多字节数值按小端存储。
- **交错 I/Q（窄带）**：按 I、Q 顺序存放，输入须已调到目标信道。FM 支持无符号 IQ8、有符号 IQ16 和 IQ Float32；USB/LSB 支持有符号 IQ16；最高 2.4 MS/s。
- **模拟电视文件输入**：在模拟电视模式下导入 1–12 MS/s 的原始交错 I/Q（`IQ8Fm`/`IQ16Fm`/`IQFloatFm`，可用 `TvFm` 选择 FM 鉴频）或归一化单声道复合视频（`Pcm16`/`Float32`）。模拟电视模式拒绝普通 WAV 和低采样率音频文件。
- 文件在后台处理，可取消；完成后保留结果。文件缺少可靠调谐元数据时，卡片将频率标为未知。

### 归档与卡片

应用负责接收会话的缓存、归档和卡片导出。完成的接收结果保留在应用归档中，可按需生成卡片；归档、卡片和用户设置在程序目录之外，升级或卸载应用不会删除。

**只有可保存的图像和文本接收结果支持卡片**：SSTV、RadioFax、CW、RTTY、BPSK31/63/125/250、NAVTEX（SITOR-B）、AX.25、DTMF 可保存；FT8、FT4、模拟电视（`AnalogTv`/`Tv625`/`Tv525`）、`LiveDigitalTv`、自动搜索/族自动模式以及无有效载荷结果在界面和保存层都会被拒绝，不产生残留文件。

| 保存方式 | 内容 |
| --- | --- |
| HTML 单文件（默认） | 离线网页，包含频率等接收信息、可选备注，以及文本或内嵌图像。 |
| HTML + WAV 文件夹 | 每张卡片一个目录；打开 `index.html` 查看结果并播放 `audio.wav`。分享时请发送整个目录。 |
| PNG 图片 | 单张图片，只显示频率、检波方式、解码模式、UTC 时间和解码结果；不写入备注、文件路径或音频。电文过长时可改用 HTML 保留全文。 |

含音频卡片的 WAV 来自实际送入解码器的单声道音频（12 kHz，16 位 PCM），最多保留最近 5 分钟（可调整 10–900 秒）。约 2 秒没有新结果时保留上一段录音，避免长时间静默覆盖信号；重新出现结果后使用最新片段。音频缓存只在内存中，选择含音频的保存方式并保存后才写入磁盘。

### 卡片模板与预览

内置 **6 套**模板：简白 `Studio`、夜航 `Midnight`、野外日志 `Field`、蓝图 `Blueprint`、和纸 `Washi`、铜版 `Copper`。PNG 和 HTML 卡片共用同一套模板配色与装饰，界面“模板/Style”下拉框可选全部六套。以下预览使用模拟接收的 Martin 1 彩条图像和 RTTY 电文：

| 简白 · Studio | 夜航 · Midnight | 野外日志 · Field log |
| --- | --- | --- |
| ![简白图像卡](docs/cards/studio.png) | ![夜航图像卡](docs/cards/midnight.png) | ![野外日志图像卡](docs/cards/field.png) |
| ![简白电报卡](docs/cards/studio-text.png) | ![夜航电报卡](docs/cards/midnight-text.png) | ![野外日志电报卡](docs/cards/field-text.png) |

| 蓝图 · Blueprint | 和纸 · Washi | 铜版 · Copper |
| --- | --- | --- |
| ![蓝图图像卡](docs/cards/blueprint.png) | ![和纸图像卡](docs/cards/washi.png) | ![铜版图像卡](docs/cards/copper.png) |
| ![蓝图电报卡](docs/cards/blueprint-text.png) | ![和纸电报卡](docs/cards/washi-text.png) | ![铜版电报卡](docs/cards/copper-text.png) |

### 档案库

“📚 档案库”浏览卡片目录，支持 HTML/PNG/HTML+WAV 条目的文本与图像预览、内置 WAV 播放、在资源管理器中打开，以及将保存的 `audio.wav` 一键重新送入当前解码器；适用于用当前高级设置复测已保存的录音。

## 架构与部署要点

- **进程隔离**：SDR# 只加载 `SDRSharp.SuperDecoderConnector.dll`；独立 .NET 8 WinForms 应用负责重采样、协议状态、自动识别、缓存、归档、卡片、回放和界面，`SuperDecoder.Dsp.dll` 与 `SuperDecoder.Ftx.dll` 只在应用中加载。
- **采集不阻塞宿主**：Connector 在音频/RawIQ 回调中只把样本和元数据复制到预分配的有界队列，随后由后台线程写入 SDB2 命名管道。回调不写文件、不写管道、不等待应用，也不持有宿主指针；队列满时计数并跳过数据。
- **时基与协议校验**：每帧以 48 字节固定头开始，读端先读满并校验帧头，再读取载荷。重连、切换源、序号不连续、丢块数变化或频率/检波方式/采样率变化时，应用重建时域状态，避免跨时基误锁定。协议不包含任何调谐控制。
- **双管道**：窄带音频/RAW 走 `SuperDecoder.v2.<PID>`（8–384 kHz）；模拟电视宽带 RawIQ 走 `SuperDecoder.v2.<PID>.tv`（1–12 MS/s，`"ATV"`，频率为 SDR 中心频率）。
- **部署分离**：Connector 是 AnyCPU 桥接 DLL，按 SDR# 插件目录部署；独立应用和两个原生库按 Windows 架构分别发布为 x64、x86、ARM64 自包含包。

完整的进程边界、并发约束和信号条件见 [docs/architecture.md](docs/architecture.md)，线协议见 [docs/protocol.md](docs/protocol.md)。

## 开源许可与第三方组件

- **开源致谢与灵感来源**：CW 解码实现（`src/Digital/CwDecoder.cs`）受 **Maverick** 项目的启发（仓库内未记录确切项目 URL 与许可证）。完整开源声明与致谢见 [docs/open-source.md](docs/open-source.md)、[THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) 与 [third_party/NOTICE.txt](third_party/NOTICE.txt)。
- **项目原创许可**：Super Decoder 原创源码与文档采用 **MIT 许可证**（`Copyright (c) 2026 FLemonT`），全文见 [LICENSE](LICENSE)（安装包 `App/LICENSE`）。第三方组件与随附运行时仍适用各自原有许可证，不被重新授权。
- **第三方组件与说明**：完整的开源声明、来源说明、本地补丁和分发合规要求见 [docs/open-source.md](docs/open-source.md)、[THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) 与 [third_party/NOTICE.txt](third_party/NOTICE.txt)。
- **ft8_lib**（MIT，Copyright (c) 2018 Kārlis Goba，commit `9fec6ca39886edbf96f4f5e71edc76da5074e871`）及其内嵌的 **KISS FFT**（BSD-3-Clause，Copyright (c) 2003-2010, Mark Borgerding），编译进 `SuperDecoder.Ftx.dll` 用于 FT8/FT4 解码。`ft8_lib` 的本地可移植性与安全检查补丁记录在 [third_party/ft8_lib/PATCHES.md](third_party/ft8_lib/PATCHES.md)；KISS FFT 源码未修改。
- **运行时与构建工具链**：安装包随附自包含 `.NET 8 / Windows Desktop Runtime`（MIT）；`SuperDecoder.Ftx.dll` 由 Zig 0.14.1（MIT）编译，涉及的 MinGW-w64 ZPL-2.1 条款与免责声明完整收录于 `App/NOTICE.txt`。
- 每个发布包的 `App/` 目录均随附 6 个许可/声明文件：`LICENSE`、`THIRD_PARTY_NOTICES.md`、`NOTICE.txt`、`licenses/ft8_lib-LICENSE.txt`、`licenses/ft8_lib-PATCHES.md`、`licenses/kissfft-BSD-3-Clause.txt`（对应源码树 [LICENSE](LICENSE)、[THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)、[third_party/NOTICE.txt](third_party/NOTICE.txt)、[third_party/ft8_lib/LICENSE](third_party/ft8_lib/LICENSE)、[third_party/ft8_lib/PATCHES.md](third_party/ft8_lib/PATCHES.md) 与 [third_party/ft8_lib/fft/BSD-3-Clause.txt](third_party/ft8_lib/fft/BSD-3-Clause.txt)），请勿在二次分发时删除。`build.ps1` 和 `installer/Install.ps1` 会校验这 6 个文件与源码树/清单一致。

## 构建

在 Windows 上准备 .NET 8 SDK、PATH 中的 `clang.exe` 和 `lld-link.exe`，以及 Zig 编译器（项目本地 `.local\zig-x86_64-windows-0.14.1\zig.exe`，或 PATH 中的 `zig.exe`）。`build.ps1` 会编译 freestanding C 原生 DSP、用 Zig 编译 `SuperDecoder.Ftx.dll`、构建托管 Connector 和检查程序；未指定 `-SkipTests` 时运行仓库检查，随后发布 .NET 8 WinForms 自包含应用并生成安装包。

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\build-native.ps1 -Arch all
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -Arch x64
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -Arch x86
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -Arch arm64
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -Arch all
```

- `-Arch` 支持 `x64`、`x86`、`arm64` 和 `all`，默认 `all`。
- 每个架构输出 `artifacts\SuperDecoder-Windows-<arch>.zip` 及同名 `.sha256` 校验文件。包内包含 `App/SuperDecoder.exe`、`App/SuperDecoder.Dsp.dll`、`App/SuperDecoder.Ftx.dll`、许可证文件、自包含运行时文件、`Install.cmd`、`Install.ps1`、`Update.cmd`、`SDRSharp.SuperDecoderConnector.dll` 及其 `.sha256`。
- `-SkipTests` 可跳过运行仓库检查，只生成所选架构的产物。
- ARM64 目前是可工作的交叉构建目标，但尚未在真实 ARM64 设备上验证；交叉构建成功不等同于 ARM64 实机验证。
