# 架构说明（v2.2.0）

[简体中文 README](../README.md) · [English guide](English.md) · [SDB2 管道协议](protocol.md) · [开源声明](open-source.md) · [验证记录](validation.md)

## 设计边界

v2 将完整接收与解码链路从 SDR# 进程移到独立桌面应用。SDR# 保留调谐、滤波和检波（或 RAW 模式下的窄带 I/Q 抽取与宽频 RawIQ），只加载轻量桥接插件；会话、重采样、协议状态、原生 DSP、缓存、归档、卡片和界面都由独立应用负责。直接启动应用即可处理本地文件，不需要 SDR#。

| 组件 | 位置 | 职责 |
| --- | --- | --- |
| SDR# | 宿主进程 | 调谐、滤波、检波，或在 RAW/RawIQ 模式下输出已调谐的 I/Q |
| Super Decoder Connector | SDR# 插件目录中的 `SDRSharp.SuperDecoderConnector.dll` | 只读采集 `FilteredAudioOutput` 与可选 `RawIQ`，预分配有界队列，SDB2 管道写入（窄带音频/RAW 与 `.tv` 宽频两条管道） |
| Super Decoder | `%LOCALAPPDATA%\SuperDecoder\App\SuperDecoder.exe`，.NET 8 WinForms 自包含应用 | 会话、重采样、协议状态、族/模式选择、自动候选仲裁、自由扫描预览、快捷裁剪/对齐、缓存、归档、卡片、回放、双语界面 |
| `SuperDecoder.Dsp.dll` | 应用目录中的 freestanding C 原生库 | 高级 DSP、SSTV/传真时序自适应与图像重建内核；只在应用进程内加载 |
| `SuperDecoder.Ftx.dll` | 应用目录中的 Zig 构建原生库 | `ft8_lib` + KISS FFT 的 FT8/FT4 帧搜索、LDPC 和 CRC 校验；只在应用进程内加载 |
| `third_party/` | 源码树随附许可 | `ft8_lib`（MIT）、KISS FFT（BSD-3-Clause）、`NOTICE.txt` 与本地补丁说明 |

- 两端不加载对方的程序集。原生库不进入 SDR# 进程，也不通过管道传递代码或对象。
- 管道只传数据，没有调谐、滤波、模式切换命令或脚本执行接口。应用不提供软件调谐控制。
- 不经过虚拟声卡、音频路由或网络端口。
- 旧版 1.x 插件（`SDRSharp.SuperDecoder.dll`）在 SDR# 内直接解码，不实现 SDB2，不能作为 v2 的数据源。安装器不修改或删除旧插件。

## 进程与数据流

```text
SDR# 进程
  FilteredAudioOutput（只读） ──▶ Connector AudioTap 队列 ──▶ SDB2 管道 SuperDecoder.v2.<PID>
  RawIQ（宽频，只读，可选）   ──▶ Connector IqTap 队列    ──▶ SDB2 管道 SuperDecoder.v2.<PID>.tv
                                                              │
Super Decoder 应用（独立进程，.NET 8 WinForms 自包含）       ▼
  管道读端客户端 → 校验帧 → StudioSession/Receiver 会话 → 重采样/模态路由
    ├─ 窄带音频：Bank → Results（自动仲裁 / 族自动模式 / 自由扫描预览）
    ├─ 模拟电视：AnalogTvDecoder（AM/FM、同步、自由扫描光栅）
    └─ 归档 / 卡片（仅图像与文本模式）/ 界面 / 回放
  SuperDecoder.Dsp.dll（freestanding C）：高级 DSP / 时序自适应 / 图像重建
  SuperDecoder.Ftx.dll（ft8_lib + KISS FFT）：FT8 / FT4 解码
```

### SDR# 侧

- Connector 只读访问 `FilteredAudioOutput`（常规检波为音频；RAW 为窄带 I/Q）以及可用时的 `RawIQ` 回调（1–12 MS/s 宽频 I/Q），不改写宿主数据。
- 窄带帧中的接收频率是 SDR# 界面选中的 VFO 频率；宽频 TV 帧中的频率是 SDR 设备中心频率，检波字段固定为 `"ATV"`。
- 回调只把临时缓冲区和必要元数据复制到预分配的有界队列，然后返回。回调内不写文件、不写管道、不等待应用回复、不访问控件，也不保留宿主音频指针。
- 队列满时计数并跳过数据；下一块会带有时间不连续的时基信息。后台线程负责从队列取数并写入管道，因此应用繁忙、断开或未启动时，SDR# 的接收链路仍可独立继续。
- 从插件打开时，Connector 以 `--source <SDR# 进程 ID>` 启动或连接独立应用。用户也可以直接启动 `SuperDecoder.exe` 处理离线文件，或手动传入 `--source <PID>`。

### 命名管道

- 窄带管道：`SuperDecoder.v2.<十进制 SDR# PID>`（检波字段为 SDR# 检波方式，采样率 8–384 kHz）。
- 宽频 TV 管道：`SuperDecoder.v2.<十进制 SDR# PID>.tv`（检波字段固定 `"ATV"`，采样率 1–12 MS/s）。
- Connector 是写端服务器，应用是读端客户端；每条连接只传一个方向的数据。
- 使用本机管道和 `CurrentUserOnly` 限制其他 Windows 用户接入。PID 用于区分同一用户启动的多个 SDR# 进程，不是身份认证。
- 协议版本不兼容时，应用停止处理该连接。断开重连或切换来源时重建会话；后台新连接不应清空用户已暂停的结果或正在查看的文件结果。切换模式导致窄带/TV 管道种类变化时，`StudioSession` 递增 generation 并取消旧读者，防止在途帧误入新会话。

## SDB2 帧处理

完整字段定义见 [protocol.md](protocol.md)。每帧由固定 48 字节头和 `8N` 字节载荷组成，除 ASCII 字段外均使用小端：

- 帧头包含 `SDB2` 魔数、版本 2、头长度 48、每声道采样率（非 ATV 为 8000–384000 Hz；ATV 为 1000000–12000000 Hz）、双声道帧数 N（1–4096）、频率 Hz、块序号、桥接端累计丢块数，以及 8 字节检波方式字符串（如 `USB`、`RAW` 或 `ATV`）。
- 载荷是 `N` 个双声道 float32 帧，按 L/R 或 I/Q 交错排列；一帧最大 32816 字节。
- 读端不能假设一次 `Read` 就是一个完整数据包。必须先读满整个头并校验，再按 N 读取载荷。
- 以下事件会使时域状态失效并触发重建：重连、切换源、块序号不连续、累计丢块数变化、频率/检波方式/采样率变化；模拟电视保持在采集会话内以保持同步。混用不同时间基准会造成错误锁定，也会污染缓存音频。
- 检波方式字段只描述数据语义，来自 SDR#；它不是应用向宿主下发的控制命令。

## 模式族、自由扫描与快捷工具

- `Contracts.cs` 的 `Mode` 包含 `SstvAuto`、`FaxAuto`、`RttyAuto`、`BpskAuto` 四个族自动模式，以及 `Bpsk125`、`Bpsk250`、`Navtex`、`Ft8`、`Ft4`、`AnalogTv`、`Tv625`、`Tv525` 等具体模式。`ModeRules` 集中定义 TV 判定、族判定、`ForResults` 归一化，以及“仅图像/文本模式可保存卡片”的显式白名单（NAVTEX 与 BPSK125/250 属于可保存文本模式）。
- UI 使用“类别 + 子模式/参数”两个下拉框：选择类别立即 `SetOptions` 到该类别的默认自动模式；子模式可固定具体参数（BPSK 族含 Auto/31/63/125/250，NAVTEX 为独立类别）。切换清空当前缓冲。全局 Auto 或族自动识别出具体模式后，接收控制卡片显示锁定按钮；点击后同步更新类别/子模式下拉框并 `SetOptions` 到该具体模式，避免后续自动切换。
- `Bank` 只实例化所选族/模式的解码器。`RttyAuto` 与 `BpskAuto` 只接受本族回调，互不串扰；`NavtexDecoder` 在 `Mode.Auto` 或 `Mode.Navtex` 时实例化；FT8/FT4 仅在手动选择时实例化 `FtxDecoder`。
- `ImageAcquisition` 为 `FaxAuto`、`SstvAuto` 和固定 SSTV 模式提供独立暂定预览通道：默认 `ImmediateImage=true` 时，`FaxAuto` 以 120 LPM 自由扫描，SSTV 以 Martin 1（或所选固定模式）`freeRun` 扫描；主解码器确认图像且满足置信度门限后停用暂定通道，显示正式结果。高 `MinConfidence` 下不会过早切到空白。
- 固定 RadioFax 模式由 `FaxDecoder` 直接自由扫描；`AnalogTvDecoder` 在无同步时也生成自由扫描光栅（标为 `Provisional`）。原生 `sd_fax_align_update`（`native/timing.c`）按分块中位数估计行周期偏差，块末只更新一次周期与残余相位，配合 `FaxDecoder.FractionalCorrelation` 的多四分量子像素相关和慢速页边修正，消除逐行抖动与长页斜率；Manual 在 `ClockPpm=0` 时自动估计斜率、初始捕获后固定相位。
- `Results` 负责 Fax/SSTV 的 `QuickCrop` 与 Fax 的 `QuickAlignFax`：裁剪/对齐通过复制或压缩缓冲保持旧快照不可变、递增 `ImageRevision`，并支持重复裁剪、对齐后继续流式写入、清空后同页续写和新页/新帧重置。`FaxImageAnalyzer.TryFindBlackBarStart` 在像素域定位稳定的全高黑边条并拒绝模糊/重复/倾斜/局部暗块。
- `LiveViewerControl` 隐藏 TV 模式下的裁剪/对齐工具；仅 RadioFax 显示 Quick Align。RadioFax 的 Quick Crop 支持右键或标签输入相对秒数并吸附到扫描行。

## 时序适配与解码会话

`src/Professional.cs` 定义了不可变的 `Tuning` 会话契约和 `Diagnostics` 诊断结构。同一契约同时作用于文件解码和在线解码，避免两条路径行为分叉。时序自适应与图像重建内核由应用进程内的 freestanding C 原生 DSP 库实现；FT8/FT4 由 `SuperDecoder.Ftx.dll` 实现；托管侧负责会话、重采样、协议状态、CW 解码、信号分类、自动候选仲裁和界面。

| 字段 | 允许值 | 默认 |
| --- | --- | --- |
| `Alignment` | `Adaptive` / `Stable` / `Manual` | `Adaptive` |
| `ClockPpm` | -6000 至 6000 | 0 |
| `PhaseMs` | -100 至 100 | 0 |
| `LoopGain` | 0.1 至 2 | 1 |
| `HoldoverLines` | 1 至 40 | 8 |
| `Headerless` | `true` / `false` | `true` |
| `AntiTear` | `true` / `false` | `true` |
| `QuickCrop` | `true` / `false` | `true` |
| `ImmediateImage` | `true` / `false` | `true` |
| `TvFm` | `true` / `false` | `false` |
| `TvInvert` | `true` / `false` | `false` |
| `CwPitchHz` | 0（自动）或 250 至 1400 | 0 |
| `CwWpm` | 0（自动）或 5 至 50 | 0 |
| `CwSnrDb` | 3 至 24 | 7 |
| `GateDb` | -120 至 -20 dBFS | -85 |
| `MinConfidence` | 0.35 至 0.95 | 0.55 |
| `AudioHistorySeconds` | 10 至 900 | 300 |

`Diagnostics` 暴露 `DriftPpm`、`ErrorMs`、`Missed`、`Locked`、`TrackedMode`、`PitchHz`、`Wpm`、`SnrDb`、`Spectrum` 和 `Candidates`。

### 在线回放

切换模式/质量/调优参数且在线的同一通道时，`Receiver` 把旧 `Bank.History` 的最近 30 秒 PCM16 记录回放到新 `Bank`（`Replay.Seed`），再继续接收实时样本；暂停会话也会回放历史但保持暂停，不接收新块。重连、换源、序号/丢块/采样率/调谐不连续、`Reset` 或断开时不会回放旧音频，而是清空并开始新会话。模拟电视模式不创建窄带回放 Bank。

## 现实信号与运行条件

- **调谐和检波由 SDR# 决定**：应用只处理 SDR# 输出的已检波音频、窄带 I/Q 或宽频 RawIQ。调错频率、检波方式不合适、目标音调落在通带外、信号过弱、同频干扰、语音或持续载波、片段过短，都可能导致无法锁定、漏报或错误候选。应用不能替用户修正 SDR# 的调谐、滤波器或带宽设置。
- **自动识别是启发式仲裁**：自动和族自动模式比较候选解码器得分，分数不是概率保证，缺少可靠证据时停留在搜索状态是正常行为；图像模式仍可显示自由扫描暂定预览。
- **CW/RTTY/BPSK/NAVTEX 条件**：需要基本正确的调谐；CW 支持自动音调和速度跟踪、长静默后重新获取新音调，以及低增益信号；手工音高/WPM 可减少搜索。BPSK 支持 31.25/62.5/125/250 Bd。NAVTEX 使用 100 Bd、170 Hz FSK（mark 1615 Hz / space 1785 Hz）、CCIR 476 恒比码与 DX/RX 时间分集；接收器通过双音匹配滤波、符号时钟跟踪、相位前导与 `ZCZC`/`NNNN` 帧结构解码，并搜索约 ±220 Hz 的音频中心偏差。
- **FT8/FT4 条件**：使用 12 kHz 单声道音频；解码器以滚动窗口每 1.5 秒（FT8）/0.72 秒（FT4）搜索，容忍任意起始偏移，输出前必须通过 LDPC 与 CRC 校验并做文本解包；重复重叠窗口去重，下一完整时段可重复输出。`Eco/Balanced/Detail` 对应递增的时间/频率过采样、候选数和 LDPC 迭代次数，Detail CPU 开销更高。
- **模拟电视条件**：单色复合视频，仅 PAL 625/50 与 NTSC 525/59.94；宽频输入需 SDR# `RawIQ` 1–12 MS/s 或同范围原始 I/Q/复合视频文件。默认按负调制 AM 包络解调；`TvFm` 切换为 FM 鉴频，`TvInvert` 反转极性。不提供彩色解码、伴音或数字电视；实时帧与文件结果均不能保存为卡片。
- **RAW 不是宽带扫描**：窄带 RAW 只覆盖 SDR# 当前调谐并抽取的信道；宽频 TV 管道只覆盖中心频率附近约 6–8 MHz 的 1–12 MS/s 流，不是全频段扫描器。
- **图像模式的中途接入**：SSTV 优先校验 VIS，丢失文件头后可根据重复同步间隔、缓存回放和时序跟踪接入；WEFAX 利用相位条、页边和相邻行信息估计行速。自由扫描预览可在未锁定时先显示图像，用户可裁剪掉噪声段；正式锁定后切回同步对齐的正式图像。
- **时基变化会重置会话**：序号、丢块数、频率、检波方式或采样率变化时，应用有意重建时域状态，而不是跨时基继续解码。这会丢失当前会话进度，重要结果应先保存。
- **传输载荷与性能边界**：按协议格式计算，48 kHz 双声道 float32 的载荷约为 384 kB/s，384 kHz 约为 3.072 MB/s；1–12 MS/s 宽频交错 float32 RawIQ 载荷约 8–96 MB/s。这是线协议的载荷速率，不是端到端吞吐、CPU 占用或延迟的实测或承诺。

## 并发、归档与卡片

- 应用统一持有会话状态、重采样缓存、音频缓存、归档和结果快照。后台接收/解码、界面显示和归档导出彼此分离，Connector 回调不直接接触界面或磁盘。
- 结果快照记录频率（若元数据可靠）、检波方式、解码模式、UTC 时间和有效载荷。文件没有可靠调谐元数据时不伪造频率，卡片将其标为未知。
- 保存层只接受可保存的完整结果，拒绝自动搜索状态、族自动模式、无有效载荷、FT8/FT4、模拟电视、数字实时电视，以及尺寸不一致的图像结果。
- 六套卡片模板（Studio、Midnight、Field、Blueprint、Washi、Copper）同时用于 PNG 和 HTML 卡片；HTML 与 PNG 共用接收信息，PNG 不写备注、路径或音频。
- 卡片导出先写临时文件或临时目录，成功后整体替换，避免留下半张卡片。
- 含音频的卡片使用送入解码器的单声道音频缓存（12 kHz，16 位 PCM，默认最多保留最近 5 分钟，可配置 10–900 秒）。约 2 秒没有新结果时保留上一段，避免静默覆盖；新结果出现后使用最新片段。缓存只在内存中，选择含音频的保存方式并实际保存后才写入磁盘。

## 部署与安装边界

- 安装以 `installer/Install.ps1` 为准，`Install.cmd` 是其入口，`Update.cmd` 调用 `-AppOnly -UpdateOnly` 更新应用核心。安装器按用户安装，不写注册表、不访问网络。
- 独立应用解压/安装到 `%LOCALAPPDATA%\SuperDecoder\App\SuperDecoder.exe`，同目录包含 `SuperDecoder.Dsp.dll`、`SuperDecoder.Ftx.dll`、`NOTICE.txt`、`licenses/` 和自包含 .NET 运行时文件。
- Connector 以 `SDRSharp.SuperDecoderConnector.dll` 安装到 SDR# 插件目录。插件目录读取自 `SDRSharp.config` 的 `core.pluginsDirectory`，未配置时为 SDR# 目录下的 `Plugins`。安装前校验 `App.sha256`（必须包含两个原生 DLL 与许可证文件）和 Connector 的 `.sha256`，先暂存、运行 `--self-test`，再替换，失败时回滚。
- 安装器要求 SDR# 主程序为 1921 或更新版。Connector 是 AnyCPU 桥接 DLL；安装包必须按 Windows 架构选择（x64、x86、ARM64），而不是按 SDR# 位数选择。安装器会对照 Windows 架构校验应用包。
- `-AppOnly` 只安装或卸载应用，不接触 SDR# 和插件目录；`-DesktopShortcut` 创建或更新当前用户的桌面快捷方式；`-Uninstall` 移除应用、Connector 和安装器创建的快捷方式，保留归档、卡片和用户设置。安装器不会触碰旧版 v1 插件。
- ARM64 包是可工作的交叉构建产物，尚未在真实 ARM64 设备上验证。

## 构建与产物

构建需要 Windows、.NET 8 SDK、PATH 中的 `clang.exe` 和 `lld-link.exe`，以及 Zig（项目本地 `.local\zig-x86_64-windows-0.14.1\zig.exe` 或 PATH 中的 `zig.exe`）。`build.ps1` 的流程是：通过 `build-native.ps1` 编译 freestanding C 原生 DSP 并用 Zig 构建 `SuperDecoder.Ftx.dll`，构建托管 Connector 和检查程序，按需运行仓库检查，发布 .NET 8 WinForms 自包含应用，核对产物后按架构打包。

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\build-native.ps1 -Arch all
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -Arch x64
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -Arch x86
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -Arch arm64
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -Arch all
```

- `-Arch` 支持 `x64`、`x86`、`arm64` 和 `all`，默认 `all`；加 `-SkipTests` 可跳过运行仓库检查。
- 每个架构生成 `artifacts\SuperDecoder-Windows-<arch>.zip` 及同名 `.sha256`。打包前脚本检查 `App/SuperDecoder.exe`、`App/SuperDecoder.Dsp.dll`、`App/SuperDecoder.Ftx.dll`、许可证、`App/coreclr.dll`、安装脚本、Connector DLL 及校验文件是否齐全，并确认原生 DLL 与本次原生构建一致。
- 压缩包根目录包含 `App/`、`Install.cmd`、`Install.ps1`、`Update.cmd`、`SDRSharp.SuperDecoderConnector.dll` 和 `SDRSharp.SuperDecoderConnector.dll.sha256`。
- ARM64 是当前可用的交叉构建目标，尚未在真实 ARM64 设备上验证；构建脚本能生成产物不等于完成 ARM64 实机验证。

## 扩展约束

- SDB2 是跨进程契约。修改帧头、字段含义或校验规则时必须提升版本，并同时更新 Connector、应用和 `docs/protocol.md`，不能让新旧两端静默混用。
- 解码模式、自动仲裁、卡片名称和双语标签的改动放在应用侧；不要把协议专用逻辑塞进 Connector 回调，也不要让桥接端承担 DSP。
- 时序配置通过 `Tuning` 不可变契约进入会话。新增字段应同时定义合法范围、默认值、文件/在线两条路径的行为、持久化和诊断可见性。
- 新增模式必须同步更新 `ModeRules` 卡片白名单、`UiStrings` 类别/标签、`DecoderPanel` 导入规则、`Results` 仲裁/显示和策略测试；FT8/FT4/模拟电视不允许保存为卡片。
- 旧版 v1 插件保持隔离；v2 不依赖它的文件或状态，也不向它发送数据。

## 参考

- [docs/protocol.md](protocol.md)：SDB2 线协议、双管道、帧布局和管道规则。
- [docs/validation.md](validation.md)：当前构建、测试和真实现实样本验证记录。
- [installer/Install.ps1](../installer/Install.ps1)：安装、升级回滚和卸载规则。
- [build.ps1](../build.ps1)：原生构建、托管构建、检查、自包含发布和打包流程。
- [src/Professional.cs](../src/Professional.cs)：`Tuning` 与 `Diagnostics` 定义。
- [docs/open-source.md](open-source.md)：开源声明、许可证原文位置与本地补丁说明。
- [third_party/NOTICE.txt](../third_party/NOTICE.txt) 与 [third_party/ft8_lib/PATCHES.md](../third_party/ft8_lib/PATCHES.md)：第三方许可与本地补丁。
- [docs/English.md](English.md) 与 [README.md](../README.md)：用户安装、模式、设置与卡片说明。
