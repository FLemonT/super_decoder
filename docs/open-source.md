# 开源声明与开源项目使用说明

本文档说明 Super Decoder v2.1.0 使用的第三方开源组件、许可证、源码位置、构建方式和分发合规要求。

## 1. 使用的开源项目

| 项目 | 版本 / 来源 | 许可证 | 在项目中的用途 | 源码位置 | 随 App 分发的许可证 |
| --- | --- | --- | --- | --- | --- |
| `ft8_lib` | commit `9fec6ca39886edbf96f4f5e71edc76da5074e871`，<https://github.com/kgoba/ft8_lib> | MIT（`SPDX-License-Identifier: MIT`），Copyright (c) 2018 Kārlis Goba | 提供 FT8/FT4 瀑布图、候选搜索、LDPC/CRC 校验与消息解包；编译进 `SuperDecoder.Ftx.dll` | `third_party/ft8_lib/` | `App/licenses/ft8_lib-LICENSE.txt`、`App/licenses/ft8_lib-PATCHES.md` |
| `KISS FFT` | 随 `ft8_lib` 提交 `9fec6ca39886edbf96f4f5e71edc76da5074e871` 内嵌，上游 <https://github.com/mborgerding/kissfft> | BSD-3-Clause，Copyright (c) 2003-2010, Mark Borgerding. All rights reserved. | 为 `ft8_lib` 提供 FFT 计算；编译进 `SuperDecoder.Ftx.dll` | `third_party/ft8_lib/fft/` | `App/licenses/kissfft-BSD-3-Clause.txt` |

本项目其余代码（托管应用、`SuperDecoder.Dsp.dll` 对应的 `native/audio.c`、`native/runtime.c`、`native/timing.c` 等）为项目自有实现。`compat/` 下仅为编译期接口桩（minimal compile-time API stubs），用于让 Connector 在没有宿主程序集时编译，并非从 SDR# 或其他项目复制的运行时代码。当前仓库不包含 GPL/LGPL/AGPL 等 copyleft 源码。

第三方组件的完整版权与许可声明汇总在根目录外的 [`third_party/NOTICE.txt`](../third_party/NOTICE.txt)，该文件在安装包中对应 `App/NOTICE.txt`。

## 2. 本地修改与补丁说明

对 `ft8_lib` 的全部本地修改记录在 [`third_party/ft8_lib/PATCHES.md`](../third_party/ft8_lib/PATCHES.md)：

- `ft8/message.c`：用可移植 C 实现替换 POSIX `stpcpy`；初始化 scratch 缓冲并在解包失败时清空 offsets；拒绝越界网格/信号报告并限制字段边界。
- `common/monitor.c`：降低常规日志级别，补充空指针/尺寸/分配失败检查和幂等清理。

`KISS FFT` 的 `fft/*.c`、`*.h` 未作本地修改。仓库只收录了构建 `SuperDecoder.Ftx.dll` 所需的 `common/monitor.*`、`common/common.h`、`ft8/*` 与 `fft/*` 子集（未包含上游的示例程序、音频设备代码和测试 WAV）。

## 3. 如何使用这些开源项目构建

1. 第三方源码以 vendored 形式存放在 `third_party/ft8_lib/`，构建不联网、不下载额外依赖。
2. `native/ftx/adapter.c` 是项目自有的适配层，导出 `sd_ftx_decode` 与 `sd_ftx_tones`，调用 `ft8_lib` 的 `monitor_init/monitor_process/ftx_find_candidates/ftx_decode_candidate/ftx_message_decode` 等接口。
3. `build-native.ps1` 在 Windows 上使用项目本地 Zig（`.local\zig-x86_64-windows-0.14.1\zig.exe`，或 PATH 中的 `zig.exe`）将以下源码编译为 `SuperDecoder.Ftx.dll`（x64/x86/ARM64）：
   - `native/ftx/adapter.c`
   - `third_party/ft8_lib/ft8/*.c`
   - `third_party/ft8_lib/fft/*.c`
   - `third_party/ft8_lib/common/monitor.c`
4. `SuperDecoder.csproj` 将 `third_party/NOTICE.txt`、`ft8_lib/LICENSE`、`PATCHES.md` 和 `fft/BSD-3-Clause.txt` 作为内容文件复制到发布目录的 `NOTICE.txt` 与 `licenses/` 下。
5. `build.ps1` 在打包时校验 `SuperDecoder.Ftx.dll` 与原生构建产物哈希一致，并校验 `NOTICE.txt`、`licenses/ft8_lib-LICENSE.txt`、`licenses/ft8_lib-PATCHES.md`、`licenses/kissfft-BSD-3-Clause.txt` 与源码树文件一致；`installer/Install.ps1` 将这些文件列入强制清单并在替换前校验 `App.sha256`。

## 4. 分发与合规要求

- **保留声明**：源码分发和二进制分发（`SuperDecoder-Windows-*.zip` 内的 `App/`）都必须保留 `App/NOTICE.txt`、`App/licenses/ft8_lib-LICENSE.txt`、`App/licenses/kissfft-BSD-3-Clause.txt`。请勿在打包、精简或二次分发时删除这些文件。
- **修改披露**：如继续修改 `third_party/ft8_lib/` 下的文件，请同步更新 `third_party/ft8_lib/PATCHES.md`，并保留原始版权与许可声明；MIT/BSD 允许修改与再分发，但要求保留版权与许可文本。
- **不得暗示背书**：不得使用 `ft8_lib`、KISS FFT 或其作者名义为衍生版本背书；BSD-3-Clause 明确禁止未经书面许可使用版权人或贡献者名称进行推广。
- **无担保**：第三方软件按“原样”提供，完整免责声明见各许可证原文。
- **新增开源组件**：若以后引入新的第三方代码，请在本文件、`third_party/NOTICE.txt` 和 `third_party/` 中补充来源、版本、许可证全文、修改说明，并更新 `build.ps1` / `installer/Install.ps1` 的许可证文件清单与校验。

## 5. English summary

Super Decoder v2.1.0 bundles **ft8_lib** (MIT, commit `9fec6ca39886edbf96f4f5e71edc76da5074e871`) and its bundled **KISS FFT** (BSD-3-Clause) under `third_party/ft8_lib/`, compiled into `SuperDecoder.Ftx.dll` by `build-native.ps1` via `native/ftx/adapter.c`. Local modifications to `ft8_lib` are documented in `third_party/ft8_lib/PATCHES.md`. The full notices are shipped in every package as `App/NOTICE.txt`, `App/licenses/ft8_lib-LICENSE.txt`, `App/licenses/ft8_lib-PATCHES.md`, and `App/licenses/kissfft-BSD-3-Clause.txt`; do not remove them when redistributing. `build.ps1` and `installer/Install.ps1` verify these files by SHA-256 during packaging and installation.
