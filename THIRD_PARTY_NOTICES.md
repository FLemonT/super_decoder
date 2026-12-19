# Third-Party Notices & Provenance Summary / 第三方声明与来源说明

This document supplements [LICENSE](LICENSE) and [third_party/NOTICE.txt](third_party/NOTICE.txt) for **Super Decoder v2.2.0**. Original Super Decoder code is licensed under the MIT License (`Copyright (c) 2026 FLemonT`). Third-party components and bundled runtimes remain under their own licenses and are **not** relicensed.

本文档补充 [LICENSE](LICENSE) 与 [third_party/NOTICE.txt](third_party/NOTICE.txt)（对应 **Super Decoder v2.2.0**）。Super Decoder 原创代码采用 MIT 许可证（`Copyright (c) 2026 FLemonT`）；第三方组件及随附运行时保留各自原有许可证，不被重新授权。

> **Disclaimer / 免责声明**: This summary reflects a source-tree audit only and is not legal advice or a legal guarantee. / 本说明仅基于当前仓库源码与构建脚本的审计记录，不构成法律意见或法律保证。

## 1. Vendored Third-Party Source / 随仓库收录的第三方源码

| Component / 组件 | Upstream / 上游来源 | License / 许可证 | Copyright / 版权 | Local Path / 仓库路径 | Packaged Path / 打包路径 | Modifications / 修改说明 |
| --- | --- | --- | --- | --- | --- | --- |
| `ft8_lib` | <https://github.com/kgoba/ft8_lib> (`commit 9fec6ca39886edbf96f4f5e71edc76da5074e871`) | MIT (`SPDX-License-Identifier: MIT`) | Copyright (c) 2018 Kārlis Goba | `third_party/ft8_lib/` | `App/licenses/ft8_lib-LICENSE.txt`, `App/licenses/ft8_lib-PATCHES.md` | Portability & safety fixes in `ft8/message.c` and `common/monitor.c`; see [third_party/ft8_lib/PATCHES.md](third_party/ft8_lib/PATCHES.md) |
| `KISS FFT` (via `ft8_lib`) | <https://github.com/mborgerding/kissfft> (vendored via `ft8_lib` commit above) | BSD-3-Clause (`SPDX-License-Identifier: BSD-3-Clause`) | Copyright (c) 2003-2010, Mark Borgerding (`kiss_fftr.{c,h}`: 2003-2004). All rights reserved. | `third_party/ft8_lib/fft/` | `App/licenses/kissfft-BSD-3-Clause.txt` | None (unmodified upstream files) / 无本地修改 |

## 2. Bundled Runtime & Native Build Toolchain / 随附运行时与原生构建工具链

| Component / 组件 | Upstream / 上游来源 | License / 许可证 | Notes / 说明 |
| --- | --- | --- | --- |
| .NET 8 Runtime & Windows Desktop Runtime | <https://github.com/dotnet/runtime> / <https://github.com/dotnet/windowsdesktop> | MIT (`Copyright (c) .NET Foundation and Contributors`) | Bundled via `dotnet publish --self-contained true` (`build.ps1`). No third-party NuGet packages are referenced in any repo `.csproj`. / 通过自包含发布随包分发；仓库 `.csproj` 未引用第三方 NuGet 包。 |
| `SuperDecoder.Ftx.dll` (`zig cc` target `*-windows-gnu`) | Zig 0.14.1 / MinGW-w64 runtime headers & libs (bundled in `.local/zig-x86_64-windows-0.14.1/`) | Zig: MIT (`Copyright (c) Zig contributors`); MinGW-w64: ZPL-2.1 (`Copyright (c) 2009 - 2013 by the mingw-w64 project`, with exception for parts marked Public Domain, BSD, or LGPL) | `build-native.ps1` compiles `SuperDecoder.Ftx.dll` with `zig cc -shared -target *-windows-gnu`. Full MinGW-w64 ZPL-2.1 conditions and disclaimer from the bundled toolchain `lib/libc/mingw/COPYING` are reproduced in `App/NOTICE.txt`. / `build-native.ps1` 使用 `zig cc -shared -target *-windows-gnu` 编译 `SuperDecoder.Ftx.dll`；随附工具链 `lib/libc/mingw/COPYING` 中的 ZPL-2.1 条款与免责声明已完整收录于 `App/NOTICE.txt`。 |
| `SuperDecoder.Dsp.dll` | Freestanding C (`native/*.c`) | MIT (project original) | Built with `clang -ffreestanding -nostdlib` and `lld-link /noentry /nodefaultlib`. / 独立无 C 运行时实现。 |

## 3. Compatibility Stubs & Protocol Implementations / 兼容桩与协议实现

- **`compat/Common/Api.cs`, `compat/Radio/Api.cs`**: Minimal compile-time interface stubs for `SDRSharp.Common` / `SDRSharp.Radio` (`Private="false"`). `build.ps1` removes any `SDRSharp*` DLLs from `App/` before packaging. These stubs contain interface signatures only and are not copied from SDR# binaries. / 仅包含编译期接口签名，打包时会从 `App/` 移除任何 `SDRSharp*` 文件，未复制 SDR# 二进制或源码。
- **CW (`src/Digital/CwDecoder.cs`), RadioFax (`src/Imaging/FaxDecoder.cs`, `native/timing.c`), NAVTEX (`src/Digital/NavtexDecoder.cs`), BPSK (`src/Digital/PskDecoder.cs`)**: No third-party copyright headers, URLs, or copied-code markers were found in source scans. The CW decoder implementation (`src/Digital/CwDecoder.cs`) was inspired by **Maverick**'s project (no exact project URL or license is recorded in this repository). Other public references noted in `docs/open-source.md` include ITU-R M.476/M.625, ITU-R M.540, ITU-R F.473, and conceptual documentation. Provenance beyond repository contents and commit history was not independently verified. / 源码扫描未发现第三方版权头或复制代码标记；**CW 解码实现（`src/Digital/CwDecoder.cs`）受 Maverick 项目的启发**（仓库内未记录确切项目 URL 与许可证）；其余参考公开协议标准（ITU-R M.476/M.625、ITU-R M.540、ITU-R F.473）与公开文档思路（见 `docs/open-source.md`），未做仓库外部独立来源核验。
- **Copyleft check / Copyleft 检查**: No GPL, LGPL, AGPL, MPL, or Apache-2.0 source code headers were found inside `src/`, `native/`, `bridge/`, `compat/`, `shared/`, or `third_party/`.

## 4. Packaged License Paths / 打包许可证路径

Packaged and SHA-256 verified by `src/SuperDecoder.csproj` and `build.ps1`:
- `LICENSE` → `App/LICENSE`
- `THIRD_PARTY_NOTICES.md` → `App/THIRD_PARTY_NOTICES.md`
- `third_party/NOTICE.txt` → `App/NOTICE.txt`
- `third_party/ft8_lib/LICENSE` → `App/licenses/ft8_lib-LICENSE.txt`
- `third_party/ft8_lib/PATCHES.md` → `App/licenses/ft8_lib-PATCHES.md`
- `third_party/ft8_lib/fft/BSD-3-Clause.txt` → `App/licenses/kissfft-BSD-3-Clause.txt`
