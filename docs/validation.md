# 验证记录 / Validation

2026-12-18 · Windows 11 · Intel Core i9-13980HX · .NET SDK 8.0.428 · Release AnyCPU

## 运行结果

| 检查 | 结果 |
| --- | --- |
| .NET 8 x64 控制台 | 82 次断言通过，0 失败 |
| .NET 8 x86 控制台 | 82 次断言通过，0 失败 |
| .NET 10 官方 VDK 参考程序集编译 | 0 错误，0 警告 |
| SDR# 1921 x86 / x64，.NET 8 | 分别安装、加载、构造面板和注册音频钩子成功 |
| SDR# 1922 x64，.NET 10 | 安装、加载、构造面板和注册音频钩子成功 |
| v1.1.0 DLL SHA-256 | `76369F2C56C433A8B7546D8D95A9E4DA2403FBBDC62963D787BD86C03A6FE198` |

宿主检查在 [Airspy 发行包](https://airspy.com/download/) 的项目本地副本中完成。测试辅助插件用真实 ISharpControl 初始化被测插件并请求延迟加载面板，确认返回 DecoderPanel，读回 103000000 Hz 和 WFM，检查 PluginError.log 与 crash.txt。没有连接天线或射频硬件。此项覆盖插件生命周期，不代表已在这些宿主内接收到空中信号。控制台测试另行向同一音频钩子提供交错浮点数据，验证输出、频率、丢块计数和宿主缓冲区不变。

## 合成信号

- 14 种 SSTV 和四种传真行速分别用独立时序生成。全帧 Martin M1 检查了颜色顺序和末行。另一个样本在首个同步脉冲之前加入非图像音调，不发 VIS，将时间拉长 0.1%，删去一个行同步脉冲并加入有界噪声。在本次三个档位中，20 行测试边缘均位于像素 160。信道多径、严重衰落和真实设备时钟非线性未覆盖。
- RTTY 包含反相信号，BPSK31 包含 4 Hz 偏移，AX.25 包含破坏 FCS 的反例。自动模式测试了静默后切换协议、纯音和噪声，不能据此估计野外误报率。
- 导入测试覆盖立体声 WAV、截断 WAV、裸浮点音频和五种交错 IQ 布局。测试了实时 RAW 窄带 FM 到 ITA2 的链路。用 8/12/44.1/48/192 kHz 测试重采样，用 13.9 kHz 输入检查混叠抑制。
- 测试还覆盖卡片 HTML 转义、嵌入 PNG、禁止实时电视保存、传真换页、280 与 360 像素宽度的面板布局。预览图由合成彩条信号解码结果生成。
- 三套模板各导出三种格式。录音回读测试从裸 Float32 解码 RTTY，保存后重新导入卡片目录的 WAV 并核对文本和协议。另测了静默保持、下一段信号恢复、五分钟上限、缓冲区回绕、单图长文本保护和出错时无残留文件。

## 自动模式微基准

单线程预热后重复送入一段 100 ms 的固定伪随机噪声，共 60 秒，采样率 12 kHz。以下为一次运行耗时，单位为秒。小幅差异受调度、JIT 和处理器频率影响。

| 进程 | 节能 | 均衡 | 精细 |
| --- | ---: | ---: | ---: |
| x64 | 0.116 | 0.139 | 0.160 |
| x86 | 0.265 | 0.356 | 0.365 |

v1.1.0 的 Bank.Push 微基准包含协议搜索和录音缓存。每 60 秒工作线程分配 1,441,440 字节（x64）或 1,440,720 字节（x86），对应 60 页 PCM。未包含创建解码器、输入重采样、有效图像重建、卡片编码、控件重绘或其他 SDR 软件的负荷。不能从中推断整机 CPU 使用率。低功耗 Windows 平板、ARM 设备和多软件并行运行仍需实测。

## 重现

```powershell
. ./local.ps1
& $dotnet run --project tests -c Release
# 可选，将 .NET 8 x86 桌面和基础运行时 ZIP 解压到同一目录
& ./.local/runtime86/dotnet.exe tests/bin/Release/net8.0-windows/Checks.dll
```

参考资料包括 [SSTV 时序规格](https://www.classicsstv.com/downloads/daytonpaper.pdf)、[SSTV Handbook](https://www.sstv-handbook.com/download/sstv-handbook.pdf) 和 [ARRL 的 PSK31 规格](https://www.arrl.org/psk31-spec)。
