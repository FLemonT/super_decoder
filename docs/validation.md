# Super Decoder v2.1.0 验证记录

2026-12-19，Windows 11，Intel Core i9-13980HX。应用使用 .NET 8 自包含发布。默认检查使用合成信号；FT8 额外用真实 WSJT-X 录制 WAV 做可选验证。未连接天线或射频硬件。

## 构建、启动与桥接

| 检查 | 结果 |
| --- | --- |
| 原生构建 | `build-native.ps1 -Arch all` 生成 x64/x86/ARM64 的 `SuperDecoder.Dsp.dll` 与 `SuperDecoder.Ftx.dll` |
| Release 检查（x64） | 0 项失败（日志 386 行 `PASS`，含 3 项实时性基准） |
| Release 检查（x86） | 0 项失败（日志 385 行 `PASS`；x86 进程下跳过仅 x64 运行的跨架构发送端测试） |
| 真实 FT8 WAV（可选环境变量） | `191111_110130.wav` Balanced 解出 4 条消息（`CQ R7IW LN35`、`CQ TA6CQ KN70`、`OH3NIV ZS6S -03`、`CQ DX R6WA LN32`）；`191111_110145.wav` Detail 解出 `GJ0KYZ RK9AX MO05` 等 2 条消息。注：`191111_110115.wav` 含同频重叠强信号，上游 `ft8_lib` 直接搜索同样无法解出，不作为回归夹具 |
| 完整打包 | `build.ps1 -Arch all` 通过全部检查并生成 `artifacts/SuperDecoder-Windows-{x64,x86,arm64}.zip` 及 `.sha256`；包内 `App/` 含 `NOTICE.txt`、`licenses/ft8_lib-LICENSE.txt`、`licenses/ft8_lib-PATCHES.md`、`licenses/kissfft-BSD-3-Clause.txt` 且与源码树哈希一致 |
| 安装与更新隔离测试 | `PackageChecks.ps1 -Arch x64` 与 `-Arch x86` 全部通过；覆盖安装、`Update.cmd` 更新应用、拒绝缺失/篡改/多余/越界文件、卸载并保留卡片/设置/旧版 v1 插件 |
| 启动自检 | 安装器对暂存应用执行 `SuperDecoder.exe --self-test`，验证 `SuperDecoder.Dsp.dll` 导出、重采样与频谱峰值，以及 `SuperDecoder.Ftx.dll` 加载和静音槽解码为 0 条消息 |

ARM64 仅做交叉编译、PE 架构与归档校验，尚未在原生 ARM64 设备上验证。

## 算法与功能

- **CW**　固定种子构成 8/12/18/25/30/35 WPM × 430/700/1060 Hz × 两档噪声的 36 组输入，36 组全文匹配，576 个字符的编辑距离合计为 0（`CW sweep: exact 36/36, edits 0/576`）。实时检查覆盖无 `Flush` 流式输出、任意分块（小到 1 采样）、低增益 0.002 与 0.0001、音高/速度跳变重捕获、长静默（>3.5 s）解锁后在新音调/新速度重新捕获、手动音高 +18 Hz 偏移、纯噪声拒绝，以及桥接低增益 0.5% 实时 CW 与遥测。
- **图像自动识别与对齐**　SSTV 自动模式覆盖带/无 VIS 的 Martin、Scottie、Robot、PD；固定 SSTV 与 `SstvAuto` 的 `ImmediateImage` 暂定自由扫描在无 Flush 时立即产出真实像素/噪声预览，正式锁定后切回；高 `MinConfidence` 下保持暂定图不空白。Martin M1 1000 ppm 拉伸与中途漏同步组合下三档质量的红边均落在第 160 列。
- **RadioFax 族自动模式**　`FaxAuto` 对带相位条和无相位条（headerless）的 60/90/120/240 LPM 信号均能锁定正确模式并输出 32 行测试图；无同步时先显示 120 LPM 暂定图。
- **RadioFax 快捷对齐**　真实气象图风格、对齐 x=0、跨行缝回绕、含静态突发噪声和软边缘的测试图均可定位黑边条（误差 ≤ 3 像素）；拒绝宽暗区、过宽暗块、重复等强暗条、周期竖纹、局部暗块、倾斜/阶梯移动暗条、双细线、平滑渐变、低对比度、纯黑/纯白和宽带噪声；16384×16 宽图在 1 秒内完成。
- **快速裁剪**　Fax/SSTV 重复裁剪、旧快照不可变、递增 `ImageRevision`、裁剪后继续流式写入、忽略已裁掉旧行、全部裁空后同页续写、新页/新帧重置、对齐+裁剪组合、缓冲容量收缩上限（Fax 256→64 行）均有回归检查。
- **数字模式**　RTTY 45.45/50/75 Bd（含反相）、BPSK31/63、AX.25 FCS 通过/损坏拒绝、DTMF 16 键、CW 及自动仲裁；族模式 `RttyAuto`/`BpskAuto` 隔离异族信号（RTTY↔BPSK↔CW、SSTV↔WEFAX）。
- **FT8/FT4**　原生测试音向量（79/105）、连续相位 FSK 合成 `CQ K1ABC FN42` 任意分块与起始偏移流式解码（无 `Flush`、无重复）、部分窗口 `Flush`、下一时段重复发射、Balanced/Detail 静音与白噪声拒绝（0 条消息）。FT8 60 秒音频吞吐粗测：Eco ≈ 277× 实时、Balanced ≈ 48×、Detail ≈ 18×（仅本机该 CPU）。
- **模拟电视**　PAL 625 与 NTSC 525 流式无 Flush 输出正确几何与图案；自动 625/525 识别含 +2000 ppm 行频偏移；纯噪声自由扫描光栅（暂定）；负调制 AM 包络、正调制 AM + `TvInvert`、FM 鉴频；自动电平攻/释；帧不可变与 `ImageRevision` 递增。桥接 `RawIQ` 独立 `.tv` 管道、1–12 MS/s 协议校验、TV 实时帧及文件结果禁存卡片、离开 TV 后恢复音频管道解码均通过。
- **模式选择与策略**　面板分类/子模式两个下拉框覆盖 SSTV、RadioFax、Analog TV、FT8 与 Auto 类别切换和导入格式/采样率校验（6 个下拉框均有效）；`Snapshot.CanSave`、`Cards.Save`、`TuningChangeMonitor` 和面板保存逻辑拒绝 FT8/FT4/TV/`LiveDigitalTv`/Auto 与族自动模式（含伪造非空快照，99 组组合无残留文件），并接受有效文本与 Fax/SSTV 图像。
- **卡片**　6 套模板（Studio、Midnight、Field、Blueprint、Washi、Copper）的单文件 HTML、PNG、HTML+WAV 三种格式均可保存回读，背景互不相同；6 套模板的图像卡和文本卡 PNG 预览位于 `docs/cards/`，中英文主界面截图位于 `docs/panel-*.png`。HTML 转义、自包含图片、WAV 回放嵌入、5 分钟时长上限与截断提示、音频保持与恢复、禁存模式无残留文件均通过。
- **会话与回放**　在线切换调优/模式/质量回放最近 30 秒（含暂停状态保持暂停且拒绝新数据），重连/换源/序号或丢块不连续/换频/重置/断开时不回放旧音频；文件导入后修改模式/质量/调优重跑，取消导入后不被设置或选项重新打开；桥接元数据、重连、x86 发送端→x64 解码端跨进程测试通过。

## 性能样本

对 12 kHz 单声道、每块 1200 采样推入 60 秒固定噪声，预热后计时；自动模式含录音缓存。数值仅涵盖解码线程，不代表完整应用或射频前端。

| 架构 | 节能 | 均衡 | 精细 | 每档线程分配 |
| --- | ---: | ---: | ---: | ---: |
| x64 | 0.281 s（213×） | 0.238 s（252×） | 0.297 s（202×） | 1,441,440 B |
| x86 | 0.217 s（277×） | 0.260 s（231×） | 0.271 s（222×） | 1,440,720 B |

两次运行存在正常调度波动，均远快于实时要求。

## 复测

在仓库根目录运行（本地工具链位于 `.local`）：

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -Arch all
powershell.exe -NoProfile -ExecutionPolicy Bypass -File tests\PackageChecks.ps1 -Arch x64
powershell.exe -NoProfile -ExecutionPolicy Bypass -File tests\PackageChecks.ps1 -Arch x86
```

发布包附带 SHA-256 清单，未做 Authenticode 签名；校验用于检查完整性，来源请通过项目发布渠道确认。
