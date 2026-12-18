# 架构与开发说明

## 进程与组件边界

v2 采用“SDR# 连接器 + 独立桌面应用”双进程结构。

- **Super Decoder Connector**（`bridge/`，输出 `SDRSharp.SuperDecoderConnector.dll`）实现 `ISharpPlugin` 与 `ICanLazyLoadGui`（`SuperDecoderConnectorPlugin`），通过 `IRealProcessor` 只读访问 `FilteredAudioOutput`。宿主传入的交错浮点样本（常规模式的 L/R 或 RAW 模式的 I/Q）由 `AudioTap` 写入预分配的 32 槽单生产者/单消费者环形队列，后台线程按 `SDB2` 协议（48 字节头加 float32 载荷，本机命名管道 `SuperDecoder.v2.<PID>`，`CurrentUserOnly`）发送给桌面应用。回调不读控件、不写文件、不等待应用、不持有宿主指针，队列满时计数丢帧。协议细节见 [protocol.md](protocol.md)。
- **Super Decoder 桌面应用**（`src/`，输出 `SuperDecoder.exe`）承担会话管理、重采样、全部协议解码、时序恢复、音频历史缓存、卡片存储、档案库和界面。`StudioSession` 作为命名管道客户端连接目标 PID，`Receiver` 在重连、切源、序号断裂、丢帧变化或频率/检波/采样率变化时重建时域状态。应用也可脱离 SDR# 直接运行以处理本地文件，并通过单实例机制在重复启动时激活已有窗口。
- 两端不互相引用程序集，只共享源码文件 `shared/BridgeProtocol.cs`。原生 `SuperDecoder.Dsp.dll` 只随桌面应用发布，绝不进入 SDR# 插件目录。

兼容性目标是 Windows 桌面版 SDR# 1921 及更新版本。`compat/` 仅声明编译期所需的最小宿主接口子集，运行时实现来自宿主本身，绝不打包或部署到 `Plugins`。`ProcessorType` 按名称解析，避免硬编码枚举值。如需用 Airspy VDK 参考程序集复核编译（`.local/vdk` 与本地 .NET 10 SDK），可执行以下命令。

```powershell
$env:DOTNET_ROOT = (Resolve-Path .local\dotnet).Path
.\.local\dotnet\dotnet.exe build bridge -c Release -p:UseVDK=true
```

## 原生内核与 DSP

`native/` 使用无 CRT 的 freestanding C11 编译为 `SuperDecoder.Dsp.dll`（`build-native.ps1` 调用 `clang` 与 `lld-link`，覆盖 x64、x86 与 ARM64）。

1. `native/audio.c` —— 19 与 31 抽头半带 2 倍抽取、精确有理多相及线性插值多相重采样，含无 libc 缓冲区压缩与边界检查。托管侧 `src/Audio/NativeAudio.cs` 提供轻量 P/Invoke 封装。
2. `native/timing.c` —— SSTV 与传真时序恢复的稳健回归（Theil-Sen 与 Huber IRLS）、保持计数、相位/周期 PLL、突变检测，以及通道提取和抗撕裂行重建内核。托管侧 `src/Audio/NativeTiming.cs` 负责调用，`SstvDecoder` 与 `FaxDecoder` 通过 `Tuning` 传入对齐与抗撕裂参数并发布遥测。
3. `native/runtime.c` —— 提供 `_fltused`、`memcpy`、`memset`、`memmove`，消除对系统 C 运行时的依赖。

托管侧解码与界面模块包括以下部分。

- `SignalAnalyzer` 在解码工作线程上用预分配缓冲区计算 256 点实时频谱（12 kHz 输入对应 0–6 kHz），维护滚动峰值历史并输出 7 个信号族评分；`Results` 将输出证据、信号族先验、频谱与解码器置信度融合仲裁。
- `CwDecoder` 通过窄带 FFT 捕获音调、正交下变频与低通包络提取键控波形，自适应点长归一化（5–50 WPM），支持手动音调、键速和 SNR 门限。
- `AudioHistory` 在内存中按秒分页保存解码前的 12 kHz 单声道 16 位 PCM（可配置 10–900 秒，默认 300 秒），静默约 2 秒后保留上一段有效录音；未保存音频不落盘。`StorageMaintenance` 在启动、保存前和定时维护时清理过期暂存与临时文件。
- `StudioForm` 承载 `DecoderPanel`、`LiveViewerControl`、`DiagnosticsPanel`、`AdvancedSettingsDialog` 与 `ReceptionLibrary`，提供顶部 **SDR# 信号源** 菜单、调谐变更保存提示（`TuningChangeMonitor`）以及手动查询 GitHub 最新稳定版本的检查更新入口。设置经 `StudioSettingsStore` 原子写入 `%LOCALAPPDATA%\SuperDecoder\studio-settings.json`。

## 并发、部署与自检

1. **宿主隔离**　连接器采用单生产者/单消费者预分配环形槽，队列满时计数跳过，后台管道阻塞或桌面繁忙不会阻塞 SDR# 音频回调。
2. **会话隔离**　桌面侧使用连接代次与源令牌丢弃旧管道数据，统一解码工作线程处理在线与文件输入，避免旧任务污染新会话。
3. **保存安全**　保存层拒绝自动搜索、空结果、尺寸不一致快照及不支持的数字实时电视。HTML 对外部文本做转义，卡片写入先落暂存目录再原子改名。
4. **安装与更新完整性**　`build.ps1` 生成 `App.sha256`、`SDRSharp.SuperDecoderConnector.dll.sha256` 及 ZIP 外部 `.sha256`。安装器与 `Update.cmd` 先在暂存目录校验 SHA-256，再调用 `SuperDecoder.exe --self-test`（`LaunchSelfTest`）执行无界面启动 DSP 自检——验证 `SuperDecoder.Dsp.dll` 加载、必需原生时序导出符号以及 48 kHz 到 12 kHz 重采样与 1 kHz 频谱峰值链路，无界面和文件副作用——全部通过后再原子替换目标目录，失败时回滚。`Update.cmd` 要求已有安装且仅替换 `App`，不触碰连接器与用户数据；安装器亦不触碰旧版 `SDRSharp.SuperDecoder.dll`。所有产物未做代码签名。

## 添加模式与测试原则

新增模式时，在 `Contracts.cs` 扩展 `Mode`，实现 `IDecoder` 并通过 `ISink` 上报模式、置信度与输出，在 `Bank.cs` 注册自动和手动路径，同时更新结果仲裁、`Telemetry`、卡片名称和双语标签。

测试侧重独立生成的合成波形（覆盖正常信号、噪声、非整块分片、邻近协议与坏校验和）、协议头与跨进程桥接校验、高级设置与存储维护检查以及原生 DSP 自检。本地宿主检查仅验证插件加载、界面创建与音频钩子注册，不代表完整射频硬件或长期多软件负载表现；微基准数据受硬件、电源计划与调度影响，不应外推为整机 CPU 占用。
