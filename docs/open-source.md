# 开源声明与开源项目使用说明

本文档说明 Super Decoder v2.2.0 的原创许可、使用的第三方开源组件、随附运行时与构建工具链、源码位置、构建方式和分发合规要求。

> **免责声明**：本文档及 [THIRD_PARTY_NOTICES.md](../THIRD_PARTY_NOTICES.md) 仅反映当前仓库源码与构建脚本的审计记录，不构成法律意见或法律保证。

## 0. 项目原创许可

Super Decoder 的原创源码与文档（托管应用、`SuperDecoder.Dsp.dll` 对应的 `native/audio.c`、`native/runtime.c`、`native/timing.c` 等，以及文档）采用 **MIT 许可证**（`Copyright (c) 2026 FLemonT`），全文见仓库根目录 [`LICENSE`](../LICENSE)（安装包路径 `App/LICENSE`）。该 MIT 许可仅适用于项目原创内容，不对任何第三方组件或随附运行时重新授权。

## 1. 使用的开源项目与随附组件

| 项目 | 版本 / 来源 | 许可证 | 在项目中的用途 | 源码位置 | 随 App 分发的许可证 |
| --- | --- | --- | --- | --- | --- |
| `ft8_lib` | commit `9fec6ca39886edbf96f4f5e71edc76da5074e871`，<https://github.com/kgoba/ft8_lib> | MIT（`SPDX-License-Identifier: MIT`），Copyright (c) 2018 Kārlis Goba | 提供 FT8/FT4 瀑布图、候选搜索、LDPC/CRC 校验与消息解包；编译进 `SuperDecoder.Ftx.dll` | `third_party/ft8_lib/` | `App/licenses/ft8_lib-LICENSE.txt`、`App/licenses/ft8_lib-PATCHES.md` |
| `KISS FFT` | 随 `ft8_lib` 提交 `9fec6ca39886edbf96f4f5e71edc76da5074e871` 内嵌，上游 <https://github.com/mborgerding/kissfft> | BSD-3-Clause，Copyright (c) 2003-2010, Mark Borgerding (`kiss_fftr.{c,h}`: 2003-2004). All rights reserved. | 为 `ft8_lib` 提供 FFT 计算；编译进 `SuperDecoder.Ftx.dll` | `third_party/ft8_lib/fft/` | `App/licenses/kissfft-BSD-3-Clause.txt` |
| `.NET 8 Runtime` / `Windows Desktop Runtime` | <https://github.com/dotnet/runtime>、<https://github.com/dotnet/windowsdesktop> | MIT（`Copyright (c) .NET Foundation and Contributors`） | 通过 `dotnet publish --self-contained true` 随包自包含分发；仓库 `.csproj` 未引用第三方 NuGet 包 | 构建时由 SDK 提供 | 汇总于 `App/THIRD_PARTY_NOTICES.md`、`App/NOTICE.txt` |
| `Zig 0.14.1` / `MinGW-w64` | 本地工具链 `.local/zig-x86_64-windows-0.14.1/` | Zig：MIT；MinGW-w64：ZPL-2.1（含 Public Domain/BSD/LGPL 例外条款） | `build-native.ps1` 使用 `zig cc -shared -target *-windows-gnu` 编译 `SuperDecoder.Ftx.dll` | 工具链本地目录 | ZPL-2.1 条款与免责声明完整收录于 `App/NOTICE.txt` |

`compat/` 下仅为编译期接口桩（minimal compile-time API stubs，`Private="false"`），用于让 Connector 在没有宿主程序集时编译，`build.ps1` 打包时会移除 `App/` 中任何 `SDRSharp*` 文件，并非从 SDR# 或其他项目复制的运行时代码。源码扫描未在 `src/`、`native/`、`bridge/`、`compat/`、`shared/`、`third_party/` 中发现 GPL、LGPL、AGPL、MPL 或 Apache-2.0 源码头。

协议实现（NAVTEX/SITOR-B、BPSK125/250、RadioFax 分块时序估计等）在源码扫描中未发现第三方版权头或复制代码标记。**CW 解码实现（`src/Digital/CwDecoder.cs`）受 Maverick 项目的启发**（仓库内未记录确切项目 URL 与许可证）；其余公开参考包括 ITU-R M.476/M.625（SITOR/CCIR 476）、ITU-R M.540（NAVTEX）、ITU-R F.473（气象传真），以及 fldigi WEFAX/NAVTEX 用户文档与 `darauble/radio_fax_decoder` 关于斜率估计的公开说明。仓库内容与提交历史之外的来源未经独立核验。

双语第三方来源说明见 [`THIRD_PARTY_NOTICES.md`](../THIRD_PARTY_NOTICES.md)（安装包 `App/THIRD_PARTY_NOTICES.md`），完整版权与许可声明汇总见 [`third_party/NOTICE.txt`](../third_party/NOTICE.txt)（安装包 `App/NOTICE.txt`）。

## 2. 本地修改与补丁说明

对 `ft8_lib` 的全部本地修改记录在 [`third_party/ft8_lib/PATCHES.md`](../third_party/ft8_lib/PATCHES.md)：

- `ft8/message.c`：用可移植 C 实现替换 POSIX `stpcpy`；初始化 scratch 缓冲并在解包失败时清空 offsets；拒绝越界网格/信号报告并限制字段边界。
- `common/monitor.c`：补充 `<string.h>`，降低常规日志级别，补充空指针/尺寸/分配失败检查和幂等清理。

`KISS FFT` 的 `fft/*.c`、`*.h` 未作本地修改。仓库只收录了构建 `SuperDecoder.Ftx.dll` 所需的 `common/monitor.*`、`common/common.h`、`ft8/*` 与 `fft/*` 子集（未包含上游的示例程序、音频设备代码和测试 WAV）。

## 3. 如何使用这些开源项目构建

1. 第三方源码以 vendored 形式存放在 `third_party/ft8_lib/`，构建不联网、不下载额外依赖。
2. `native/ftx/adapter.c` 是项目自有的适配层，导出 `sd_ftx_decode` 与 `sd_ftx_tones`，调用 `ft8_lib` 的 `monitor_init/monitor_process/ftx_find_candidates/ftx_decode_candidate/ftx_message_decode` 等接口。
3. `build-native.ps1` 在 Windows 上使用项目本地 Zig（`.local\zig-x86_64-windows-0.14.1\zig.exe`，或 PATH 中的 `zig.exe`）将以下源码编译为 `SuperDecoder.Ftx.dll`（x64/x86/ARM64）：
   - `native/ftx/adapter.c`
   - `third_party/ft8_lib/ft8/*.c`
   - `third_party/ft8_lib/fft/*.c`
   - `third_party/ft8_lib/common/monitor.c`
4. `src/SuperDecoder.csproj` 将以下 6 个文件作为内容文件复制到发布目录：
   - `LICENSE` → `App/LICENSE`
   - `THIRD_PARTY_NOTICES.md` → `App/THIRD_PARTY_NOTICES.md`
   - `third_party/NOTICE.txt` → `App/NOTICE.txt`
   - `third_party/ft8_lib/LICENSE` → `App/licenses/ft8_lib-LICENSE.txt`
   - `third_party/ft8_lib/PATCHES.md` → `App/licenses/ft8_lib-PATCHES.md`
   - `third_party/ft8_lib/fft/BSD-3-Clause.txt` → `App/licenses/kissfft-BSD-3-Clause.txt`
5. `build.ps1` 在打包时校验 `SuperDecoder.Ftx.dll` 与原生构建产物哈希一致，并校验上述 6 个文件与源码树一致；`installer/Install.ps1` 将这 6 个文件列入强制清单并在替换前校验 `App.sha256`。

## 4. 分发与合规要求

- **保留声明**：源码分发和二进制分发（`artifacts/SuperDecoder-Windows-{x64,x86,arm64}.zip` 内的 `App/`）都必须保留 `App/LICENSE`、`App/THIRD_PARTY_NOTICES.md`、`App/NOTICE.txt`、`App/licenses/ft8_lib-LICENSE.txt`、`App/licenses/ft8_lib-PATCHES.md` 与 `App/licenses/kissfft-BSD-3-Clause.txt`。请勿在打包、精简或二次分发时删除这些文件。
- **修改披露**：如继续修改 `third_party/ft8_lib/` 下的文件，请同步更新 `third_party/ft8_lib/PATCHES.md`，并保留原始版权与许可声明；MIT/BSD 允许修改与再分发，但要求保留版权与许可文本。
- **不得暗示背书**：不得使用 `ft8_lib`、KISS FFT、MinGW-w64 或其作者名义为衍生版本背书；BSD-3-Clause 与 ZPL-2.1 明确禁止未经书面许可使用版权人或贡献者名称进行推广。
- **无担保**：项目原创代码与第三方软件均按“原样”提供，完整免责声明见各许可证原文。
- **新增开源组件**：若以后引入新的第三方代码，请在本文件、`THIRD_PARTY_NOTICES.md`、`third_party/NOTICE.txt` 和 `third_party/` 中补充来源、版本、许可证全文、修改说明，并更新 `src/SuperDecoder.csproj` / `build.ps1` / `installer/Install.ps1` 的许可证文件清单与校验。

## 5. English summary

Super Decoder v2.2.0 original source code and documentation are licensed under the MIT License (`Copyright (c) 2026 FLemonT`), see [`LICENSE`](../LICENSE) (`App/LICENSE`). It bundles **ft8_lib** (MIT, commit `9fec6ca39886edbf96f4f5e71edc76da5074e871`) and its bundled **KISS FFT** (BSD-3-Clause) under `third_party/ft8_lib/`, compiled into `SuperDecoder.Ftx.dll` by `build-native.ps1` via `native/ftx/adapter.c` and Zig 0.14.1 (`*-windows-gnu`, MinGW-w64 ZPL-2.1 runtime terms reproduced in `App/NOTICE.txt`), alongside the self-contained .NET 8 / Windows Desktop Runtime (MIT). Local modifications to `ft8_lib` are documented in [`third_party/ft8_lib/PATCHES.md`](../third_party/ft8_lib/PATCHES.md). Every package ships `App/LICENSE`, `App/THIRD_PARTY_NOTICES.md`, `App/NOTICE.txt`, `App/licenses/ft8_lib-LICENSE.txt`, `App/licenses/ft8_lib-PATCHES.md`, and `App/licenses/kissfft-BSD-3-Clause.txt`; do not remove them when redistributing. `build.ps1` and `installer/Install.ps1` verify all six files by SHA-256. No third-party copyright headers were found in CW, NAVTEX/SITOR-B, BPSK125/250, or the RadioFax block timing estimator. The CW decoder implementation (`src/Digital/CwDecoder.cs`) was inspired by **Maverick**'s project (no exact project URL or license is recorded in this repository). Other public references include ITU-R M.476/M.625/M.540, ITU-R F.473, and conceptual docs (provenance beyond repository contents and commit history was not independently verified). No GPL/LGPL/AGPL/MPL/Apache-2.0 source headers were found in the repo scan. This note is not legal advice.
