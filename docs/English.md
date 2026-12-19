# Super Decoder v2.2.0

[简体中文说明](../README.md) · [Architecture](architecture.md) · [SDB2 pipe protocol](protocol.md) · [Open-source notices](open-source.md) · [Validation record](validation.md) · [Releases](https://github.com/FLemonT/super_decoder/releases)

Super Decoder is a standalone Windows desktop receiver and decoder for live SDR# reception and local recording analysis. The complete feature set runs in the separate `SuperDecoder.exe` app; SDR# only loads the lightweight **Super Decoder Connector** bridge plugin. Building on v2.1.0 (FT8/FT4 and analog TV reception, category/variant mode selection, free-run provisional image preview before sync, RadioFax black-bar Quick Align and time-based Quick Crop, improved CW tracking, six card templates, and live replay), v2.2.0 adds **NAVTEX (SITOR-B)** reception, **BPSK125/BPSK250**, a **`Lock: <mode>`** button for auto/family-auto modes, and a block-wise robust RadioFax timing/slant estimator that removes adaptive jitter and fixed-mode parallelogram skew.

- **Standalone app**: .NET 8 WinForms, self-contained, with Simplified Chinese / English switching. Resampling/filtering, timing adaptation, and image reconstruction kernels live in the freestanding C native library `SuperDecoder.Dsp.dll`; CW, signal classification, and auto arbitration are managed; FT8/FT4 are decoded by `SuperDecoder.Ftx.dll` built from `ft8_lib`; both native libraries are loaded only by the app.
- **Lightweight Connector**: installed as `SDRSharp.SuperDecoderConnector.dll`. It reads SDR# `FilteredAudioOutput` (narrowband audio/RAW) and, when available, wideband `RawIQ` (analog TV), and sends samples with metadata to the app over local named pipes using the SDB2 protocol. No virtual sound card or audio routing is required.
- **No software tuning control**: set frequency, detector, bandwidth, and RAW mode in SDR#. The app only receives data and sends no tuning, filter, or script commands to SDR#.
- **Two input paths**: launch the app directly for local WAV, raw audio, and I/Q/composite-video files, or connect to a running SDR# with `--source <SDR# process ID>` (or open it from the Connector). The app owns sessions, resampling, protocol state, cache, archive, cards, replay, and the user interface.

```text
SDR# + Super Decoder Connector ──SDB2 / local named pipe──▶ Super Decoder (SuperDecoder.exe)
                                                              ├─ SuperDecoder.Dsp.dll (freestanding C)
                                                              └─ SuperDecoder.Ftx.dll (ft8_lib + KISS FFT)
```

Neither side loads the other's assemblies, and the native DSP libraries are never loaded into SDR#. The pipe carries data in one direction only. See [protocol.md](protocol.md) for the frame layout, naming rules, and timing constraints.

### Interface preview

| Simplified Chinese | English |
| --- | --- |
| ![简体中文界面](panel-zh.png) | ![English interface](panel-en.png) |

## Download and install

Select the package for your **Windows architecture**, not for whether SDR# is 32-bit or 64-bit: the Connector is an AnyCPU bridge DLL, while the standalone app and native DLLs must match Windows.

| Windows architecture | v2.2.0 package |
| --- | --- |
| x64 | [SuperDecoder-Windows-x64.zip](https://github.com/FLemonT/super_decoder/releases/download/v2.2.0/SuperDecoder-Windows-x64.zip) |
| x86 | [SuperDecoder-Windows-x86.zip](https://github.com/FLemonT/super_decoder/releases/download/v2.2.0/SuperDecoder-Windows-x86.zip) |
| ARM64 | [SuperDecoder-Windows-arm64.zip](https://github.com/FLemonT/super_decoder/releases/download/v2.2.0/SuperDecoder-Windows-arm64.zip) |

The ARM64 package is a working cross-build and has not been validated on real ARM64 hardware. On ARM64 Windows, the x64 app package requires Windows 11; otherwise choose the package matching Windows.

1. Close SDR# and any running Super Decoder. Extract the downloaded ZIP and keep its directory structure intact.
2. Run **Install.cmd** and select the SDR# executable you normally use (build 1921 or newer). The installer checks that the app package matches the Windows architecture, verifies every entry in `App.sha256` (including `SuperDecoder.Ftx.dll` and the license files) and the Connector SHA-256, runs a headless `--self-test` on the staged app, and only then swaps files in; failed upgrades roll back.
3. The app is installed at `%LOCALAPPDATA%\SuperDecoder\App\SuperDecoder.exe`. The Connector is installed as `SDRSharp.SuperDecoderConnector.dll` in SDR#'s plugin folder, which is read from `core.pluginsDirectory` in `SDRSharp.config` and defaults to `Plugins` beside SDR#.
4. Start the app from its shortcut, Explorer, or the SDR# plugins menu. Installation is per-user, writes no registry entries, and performs no network access.

**Updating from earlier versions**:

- **v2.1.x → v2.2.0**: Close SDR# and Super Decoder, extract the v2.2.0 ZIP, and run `Update.cmd` (equivalent to `Install.cmd -AppOnly -UpdateOnly`) to update only the app core while keeping the Connector, cards, and settings; or run the full `Install.cmd` to refresh the Connector as well.
- **v2.0.x → v2.2.0**: Close SDR# and Super Decoder, extract the v2.2.0 ZIP, and run the full **`Install.cmd`** (do not use `Update.cmd` alone). v2.1+ introduced the `.tv` wideband pipe for analog TV and the `SuperDecoder.Ftx.dll` / license manifest, which require updating **both** the standalone app and `SDRSharp.SuperDecoderConnector.dll`. Your archive, cards, and user settings are preserved.

**Legacy plugin**: the installer only manages its own `SDRSharp.SuperDecoderConnector.dll` and standalone app. It does not modify or remove the legacy v1 plugin (`SDRSharp.SuperDecoder.dll`). That plugin decodes inside SDR# and does not implement SDB2, so it cannot feed v2. If resources are constrained, do not capture with the legacy plugin and the Connector at the same time.

Common `Install.cmd` options:

| Command | Effect |
| --- | --- |
| `.\Install.cmd` | Select SDR# and install the app and Super Decoder Connector. |
| `.\Install.cmd -SdrSharp "<path to SDR#>"` | Use the specified SDR# executable without showing a file picker. |
| `.\Install.cmd -AppOnly` | Install only the app; SDR# is not required and the plugin folder is untouched. Combined with `-Uninstall`, removes only the app. |
| `.\Install.cmd -DesktopShortcut` | Also create or update the current user's desktop shortcut. |
| `.\Install.cmd -UpdateOnly [-AllowDowngrade]` | Upgrade only an existing marked app install while preserving the Connector, cards, and settings. |
| `.\Install.cmd -Uninstall` | Remove the app, the Connector, and the installer-created shortcut; keep the archive, cards, and user settings. |

To uninstall, run `Install.cmd -Uninstall` from the extracted package and select the same SDR# executable. To remove only the app, use `Install.cmd -Uninstall -AppOnly`; the Connector and any legacy plugin are left untouched.

## Workflow

### Direct launch: offline files

- Double-click `%LOCALAPPDATA%\SuperDecoder\App\SuperDecoder.exe` or its shortcut. SDR# and the Connector are not required.
- Open local WAV, headerless RAW (raw audio), interleaved I/Q, or analog-TV composite/raw-I/Q files. Files are decoded in the background and can be cancelled; completed results are kept for the archive, replay with current settings, or card export.
- Switch the interface between Simplified Chinese and English at any time.

### Live connection: `--source`

1. Start SDR#, with Super Decoder Connector installed. In SDR#, tune to the target frequency and choose a suitable detector, filter, and bandwidth; for example HF SSTV commonly starts with USB, FT8/FT4 uses USB audio around 12 kHz, 1200 baud packet can start with NFM, and analog TV needs wideband RawIQ (1–12 MS/s). The app does not tune SDR# for you.
2. Open Super Decoder Connector from the SDR# plugins menu, or run manually:

   ```powershell
   & "$env:LOCALAPPDATA\SuperDecoder\App\SuperDecoder.exe" --source <PID>
   ```

   The plugin passes `--source <SDR# process ID>` when launching or connecting the app; the PID distinguishes multiple SDR# processes running under the same user.
3. Narrowband modes read SDB2 data from the named pipe `SuperDecoder.v2.<PID>` (demodulated audio or narrowband RAW I/Q). When an analog-TV mode is selected, the app switches to the wideband named pipe `SuperDecoder.v2.<PID>.tv` carrying center-frequency I/Q with detector `"ATV"`. The Connector has no full-band data.
4. Live retuning, changing the source or decoder mode, changing detector settings, or a discontinuity in block sequence, dropped-block count, or sample rate makes the app rebuild its time-domain state and start a new reception session. When only mode/quality/tuning settings change on the same channel, the recent 30 seconds of cached audio are replayed into the new decoder (also while paused) so switching does not miss the start of a signal. Save the current result first; paused results and completed file results are not cleared by a new background connection.

## Category selection and modes

The receiver controls use two drop-downs: **category** and **variant/parameter**:

- Selecting a **category** immediately starts decoding with that family's default auto mode (clearing the current buffer). Selecting **SSTV** runs `SstvAuto` to match all SSTV sub-modes; selecting **RadioFax** runs `FaxAuto` to try 60/90/120/240 LPM and automatically match the line rate; RTTY and BPSK also have family auto modes.
- The **variant** drop-down optionally fixes specific parameters or modes: RadioFax 60/90/120/240 LPM, specific SSTV modes, RTTY 45.45/50/75 Bd, BPSK31/63/125/250, NAVTEX/SITOR-B, FT8/FT4, or analog-TV 625/525 lines. Auto and manual can be switched at any time; switching clears the current buffer.
- **Auto (All)** is the global heuristic search over the classic SSTV/RadioFax/CW/RTTY/BPSK/AX.25/DTMF/NAVTEX decoders (it does not include separately selected FT8/FT4/analog TV, and does not enable free-running image preview).
- **Lock button after auto recognition**: while a global Auto or family-auto mode is active, once a concrete mode is decoded the receiver card shows a `Lock: <mode>` button. Clicking it switches the category/variant selectors and receiver directly to that concrete mode, stopping further auto mode changes. The button stays hidden while no mode is recognized and for manual selections.

| Category | Supported scope | Card export |
| --- | --- | --- |
| SSTV | `SstvAuto`; manual Martin M1/M2, Scottie S1/S2/DX, Robot 36/72, PD 50/90/120/160/180/240/290 | Image cards |
| RadioFax / WEFAX | `FaxAuto`; manual 60/90/120/240 LPM, IOC 576, black 1500 Hz / white 2300 Hz; black-bar Quick Align and time-based Quick Crop | Image cards |
| CW | International Morse; automatic pitch/speed tracking, unlock and re-acquire after long silence at a new pitch/speed, usable at low gain; manual pitch/WPM | Text cards |
| RTTY | `RttyAuto`; manual 45.45/50/75 Bd at 2125/2295 Hz with automatic reverse attempt | Text cards |
| BPSK | `BpskAuto`; manual BPSK31/63/125/250 (31.25–250 Bd, center near 1000 Hz) | Text cards |
| NAVTEX (SITOR-B) | `Navtex`: 100 Bd, 170 Hz FSK (mark 1615 Hz / space 1785 Hz), CCIR 476 constant-ratio code, phasing acquisition, DX/RX time-diversity recovery, `ZCZC`…`NNNN` bulletin formatting, automatic audio tuning search (±220 Hz) | Text cards |
| AX.25 Packet | Bell 202 AFSK 1200 Bd, FCS validated, shows callsigns, path, and information | Text cards |
| DTMF | 16-key dual-tone multi-frequency | Text cards |
| FT8 / FT4 | Receive-only text, 12 kHz USB audio, rolling windows without UTC slot alignment and duplicate suppression; output only after CRC/LDPC validation; quality affects oversampling and search cost. Known limitation: FT8 frames with substantial mid-slot recording gaps can remain undecodable | Not supported |
| Analog TV (ATV) | `AnalogTv` auto 625/525; manual `Tv625` (PAL/SECAM 625/50) and `Tv525` (NTSC 525/59.94); monochrome, 1–12 MS/s raw I/Q (AM envelope or FM discriminator) and composite video, H/V sync with automatic standard detection, free-running raster and auto levels; no color or audio | Not supported |

### Immediate decoding (free-run before sync)

To avoid missing weak or mid-transmission signals, image modes start scanning immediately and show a **provisional preview** before sync lock (the viewer displays a "Free-run preview · not locked" badge and `Snapshot.Provisional = true`):

- `FaxAuto` free-runs a provisional Fax 120 image until the correct LPM (60/90/120/240) is locked, then switches to the real result.
- `SstvAuto` free-runs a provisional Martin M1 image before VIS/sync detection; fixed SSTV modes free-run the selected mode. Once the primary decoder confirms a valid image at or above the confidence gate, the display switches seamlessly to the confirmed result.
- Fixed RadioFax modes free-run at the selected line rate; analog TV keeps outputting a free-running raster even without any sync (marked provisional).
- The `ImmediateImage` advanced toggle disables provisional image preview for image modes; global Auto remains in search mode. FT8/FT4 and text modes do not use free-run preview and decode under their own frame/text rules.
- **RadioFax timing**: all alignment modes use a block-wise robust slant estimator over adjacent scanlines plus multi-quarter sub-pixel correlation, instead of nudging every line from a single noisy measurement. Adaptive/Stable track clock skew and hold phase without jitter; `Manual` with `ClockPpm=0` automatically estimates clock skew during acquisition while keeping the phase fixed afterwards (including any `PhaseMs` offset); setting an explicit non-zero `ClockPpm` fixes the line period exactly for calibrated sources. This prevents both adaptive jitter and fixed-mode parallelogram skew on long pages.

### RadioFax quick tools

- **Quick Align (RadioFax only)**: locates the stationary full-height WEFAX black margin strip (nominally about 4.2% of line width; accepted strip widths are 2.2%–7.5% of line width, allowing circular wrap and noise), rotates all decoded rows left so the strip starts at the left edge, and applies the accumulated shift to following scanlines until a new page begins. If no reliable unique black bar is found it reports "RadioFax black bar not found" and leaves the image untouched. It corrects horizontal phase only; line rate is still determined by auto-LPM detection or the manual variant.
- **Quick Crop**: useful when the start signal was missed. Drag the crop line and click Quick Crop to delete decoded rows above it while keeping subsequent rows streaming below the cropped top. In RadioFax modes, right-click the Crop button (or click/double-click the crop-line label) to enter **relative seconds from the current top image row**, rounded to the nearest complete scanline at the active LPM. Cropping affects image rows only, not the cached WAV; a provisional image replaced by a confirmed lock uses the new confirmed image. Repeated crops and continued streaming are supported, and the offset resets on a new page/frame.

## Detector settings (`src/Professional.cs`)

Timing adaptation, CW, immediate image preview, quick crop, TV polarity, and auto-acceptance thresholds are defined by the immutable `Tuning` session contract in `src/Professional.cs` and apply to both file and live decoding. Changed settings apply to the current session.

| Field | Allowed values | Default | Purpose |
| --- | --- | --- | --- |
| `Alignment` (`AlignmentMode`) | `Adaptive` / `Stable` / `Manual` | `Adaptive` | Timing alignment mode; Manual phase stays fixed after initial acquisition |
| `ClockPpm` | -6000 to 6000 | 0 | Clock error compensation (ppm); in Manual, 0 auto-estimates skew while non-zero fixes the period |
| `PhaseMs` | -100 to 100 | 0 | Phase offset (ms, manual mode) |
| `LoopGain` | 0.1 to 2 | 1 | Timing loop gain |
| `HoldoverLines` | 1 to 40 | 8 | Lines held through a short timing loss |
| `Headerless` | `true` / `false` | `true` | Allow headerless acquisition |
| `AntiTear` | `true` / `false` | `true` | Image anti-tear processing |
| `QuickCrop` | `true` / `false` | `true` | Show the draggable quick-crop line |
| `ImmediateImage` | `true` / `false` | `true` | Free-run provisional image preview before sync |
| `TvFm` | `true` / `false` | `false` | FM discriminator for raw-I/Q TV input (otherwise negative-modulation AM envelope) |
| `TvInvert` | `true` / `false` | `false` | Invert TV video polarity (positive AM or inverted composite baseband) |
| `CwPitchHz` | 0 (auto) or 250 to 1400 | 0 (auto) | CW pitch (Hz) |
| `CwWpm` | 0 (auto) or 5 to 50 | 0 (auto) | CW speed (WPM) |
| `CwSnrDb` | 3 to 24 | 7 | CW SNR threshold (dB) |
| `GateDb` | -120 to -20 | -85 | Spectral gate (dBFS) |
| `MinConfidence` | 0.35 to 0.95 | 0.55 | Minimum confidence for auto/family candidate acceptance |
| `AudioHistorySeconds` | 10 to 900 | 300 | In-memory audio cache and card WAV duration limit |

The `Diagnostics` record exposes `DriftPpm`, `ErrorMs`, `Missed`, `Locked`, `TrackedMode`, `PitchHz`, `Wpm`, `SnrDb`, `Spectrum`, and `Candidates` for inspecting timing error, lock state, CW measurements, spectrum, and candidate scores.

## File input, archive, and cards

### File input

- **WAV**: reads the header automatically and accepts mono or stereo PCM 8/16/24/32-bit and Float32. Stereo is mixed to mono. Audio sample rates range from 8 to 384 kHz.
- **Raw audio**: mono PCM16 or Float32. Headerless RAW input requires an explicit numeric format and sample rate. Multi-byte values are little-endian.
- **Narrowband interleaved I/Q**: stored as I then Q and already tuned to the target channel. FM accepts unsigned IQ8, signed IQ16, and IQ Float32; USB/LSB accept signed IQ16; up to 2.4 MS/s.
- **Analog TV file input**: in analog-TV modes, import 1–12 MS/s raw interleaved I/Q (`IQ8Fm`/`IQ16Fm`/`IQFloatFm`, optionally with `TvFm`) or normalized mono composite video (`Pcm16`/`Float32`). Analog-TV modes reject ordinary WAV and low-rate audio files.
- Files are processed in the background and can be cancelled; completed results are kept. If a file has no reliable tuning metadata, cards mark the frequency as unknown.

### Archive and cards

The app owns the reception cache, archive, and card export. Completed results are kept in the app archive and can be exported as cards on demand. The archive, saved cards, and user settings live outside the program directory and are kept across upgrades and uninstall.

**Only saveable image and text results support cards**: SSTV, RadioFax, CW, RTTY, BPSK31/63/125/250, NAVTEX (SITOR-B), AX.25, and DTMF can be saved. FT8, FT4, analog TV (`AnalogTv`/`Tv625`/`Tv525`), `LiveDigitalTv`, auto-search/family-auto states, and empty results are rejected in the UI and in the save layer without leaving partial files.

| Save format | Contents |
| --- | --- |
| Single HTML file (default) | Offline page with reception details such as frequency, optional notes, and text or an embedded image. |
| HTML + WAV folder | One folder per card; open `index.html` to view the result and play `audio.wav`. Send the whole folder when sharing. |
| PNG image | Single image showing only frequency, detector, decoder mode, UTC time, and the decoded result. Notes, file paths, and audio are omitted. Use HTML when a long message needs the full text. |

For cards with audio, `audio.wav` is the mono audio actually fed to the decoder (12 kHz, 16-bit PCM), keeping at most the most recent five minutes (adjustable to 10–900 seconds). After about two seconds without a new result, the previous clip is held so long silence does not overwrite the signal; the latest segment is used once results resume. The audio cache stays in memory and is written to disk only when a card format containing audio is saved.

### Card templates and previews

Six templates are built in: `Studio`, `Midnight`, `Field`, `Blueprint`, `Washi`, and `Copper`. PNG and HTML cards share the same template palette and decorations, and the "Style" drop-down exposes all six. The previews below use a simulated Martin 1 color bar image and RTTY text:

| Studio | Midnight | Field log |
| --- | --- | --- |
| ![Studio image card](cards/studio.png) | ![Midnight image card](cards/midnight.png) | ![Field log image card](cards/field.png) |
| ![Studio text card](cards/studio-text.png) | ![Midnight text card](cards/midnight-text.png) | ![Field log text card](cards/field-text.png) |

| Blueprint | Washi | Copper |
| --- | --- | --- |
| ![Blueprint image card](cards/blueprint.png) | ![Washi image card](cards/washi.png) | ![Copper image card](cards/copper.png) |
| ![Blueprint text card](cards/blueprint-text.png) | ![Washi text card](cards/washi-text.png) | ![Copper text card](cards/copper-text.png) |

### Archive browser

The **Archive** button browses the card directory with HTML/PNG/HTML+WAV listing, in-app text and image previews, WAV playback, open in Explorer, and one-click re-decode of a saved `audio.wav` with the current advanced settings.

## Architecture and deployment

- **Process isolation**: SDR# loads only `SDRSharp.SuperDecoderConnector.dll`. The standalone .NET 8 WinForms app owns resampling, protocol state, automatic recognition, cache, archive, cards, replay, and the user interface; `SuperDecoder.Dsp.dll` and `SuperDecoder.Ftx.dll` are loaded only by the app.
- **Capture never blocks the host**: inside audio/RawIQ callbacks, the Connector only copies samples and metadata into a preallocated bounded queue; a background thread writes SDB2 to the named pipe. Callbacks perform no file I/O, no pipe writes, no waiting for the app, and keep no host pointers. When the queue is full, data is counted and skipped.
- **Time base and protocol checks**: each frame starts with a fixed 48-byte header. The reader fills and validates the entire header before reading the payload. Reconnects, source switches, sequence gaps, dropped-block count changes, and frequency, detector, or sample-rate changes make the app rebuild its time-domain state to avoid cross-timebase false locks. The protocol carries no tuning control.
- **Two pipes**: narrowband audio/RAW uses `SuperDecoder.v2.<PID>` (8–384 kHz); analog-TV wideband RawIQ uses `SuperDecoder.v2.<PID>.tv` (1–12 MS/s, detector `"ATV"`, frequency is the SDR center frequency).
- **Separate deployment**: the Connector is an AnyCPU bridge DLL installed in SDR#'s plugin folder. The standalone app and both native libraries are published separately as self-contained x64, x86, and ARM64 packages for Windows.

See [architecture.md](architecture.md) for process boundaries, concurrency constraints, and signal conditions, and [protocol.md](protocol.md) for the wire protocol.

## Open-source license and third-party components

- **Inspiration & acknowledgements**: the CW decoder implementation (`src/Digital/CwDecoder.cs`) was inspired by **Maverick**'s project (no exact project URL or license is recorded in this repository). See [open-source.md](open-source.md), [THIRD_PARTY_NOTICES.md](../THIRD_PARTY_NOTICES.md), and [third_party/NOTICE.txt](../third_party/NOTICE.txt) for full notices and acknowledgements.
- **Project license**: original Super Decoder source code and documentation are licensed under the **MIT License** (`Copyright (c) 2026 FLemonT`); see [LICENSE](../LICENSE) (`App/LICENSE`). Third-party components and bundled runtimes remain under their own licenses and are not relicensed.
- **Third-party notices**: full open-source notices, provenance details, local patch records, and redistribution requirements are in [open-source.md](open-source.md), [THIRD_PARTY_NOTICES.md](../THIRD_PARTY_NOTICES.md), and [third_party/NOTICE.txt](../third_party/NOTICE.txt).
- **ft8_lib** (MIT, Copyright (c) 2018 Kārlis Goba, commit `9fec6ca39886edbf96f4f5e71edc76da5074e871`) and its bundled **KISS FFT** (BSD-3-Clause, Copyright (c) 2003-2010, Mark Borgerding) are compiled into `SuperDecoder.Ftx.dll` for FT8/FT4 decoding. Local portability and safety patches to `ft8_lib` are recorded in [third_party/ft8_lib/PATCHES.md](../third_party/ft8_lib/PATCHES.md); KISS FFT sources are unmodified.
- **Runtime and build toolchain**: packages bundle the self-contained `.NET 8 / Windows Desktop Runtime` (MIT); `SuperDecoder.Ftx.dll` is built with Zig 0.14.1 (MIT), and the MinGW-w64 ZPL-2.1 runtime terms and disclaimer are reproduced in `App/NOTICE.txt`.
- Every package's `App/` folder ships six license/notice files: `LICENSE`, `THIRD_PARTY_NOTICES.md`, `NOTICE.txt`, `licenses/ft8_lib-LICENSE.txt`, `licenses/ft8_lib-PATCHES.md`, and `licenses/kissfft-BSD-3-Clause.txt` (from [LICENSE](../LICENSE), [THIRD_PARTY_NOTICES.md](../THIRD_PARTY_NOTICES.md), [third_party/NOTICE.txt](../third_party/NOTICE.txt), [third_party/ft8_lib/LICENSE](../third_party/ft8_lib/LICENSE), [third_party/ft8_lib/PATCHES.md](../third_party/ft8_lib/PATCHES.md), and [third_party/ft8_lib/fft/BSD-3-Clause.txt](../third_party/ft8_lib/fft/BSD-3-Clause.txt)). Do not remove these files when redistributing. `build.ps1` and `installer/Install.ps1` verify all six files against the source tree/manifest.

## Build

On Windows, install the .NET 8 SDK and `clang.exe`/`lld-link.exe` on PATH, plus Zig (project-local `.local\zig-x86_64-windows-0.14.1\zig.exe` or `zig.exe` on PATH). `build.ps1` builds the freestanding C native DSP, compiles `SuperDecoder.Ftx.dll` with Zig, builds the managed Connector and check program, runs the repository checks unless `-SkipTests` is given, then publishes the self-contained .NET 8 WinForms app and creates the packages.

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\build-native.ps1 -Arch all
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -Arch x64
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -Arch x86
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -Arch arm64
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -Arch all
```

- `-Arch` accepts `x64`, `x86`, `arm64`, or `all`; the default is `all`.
- Each architecture produces `artifacts\SuperDecoder-Windows-<arch>.zip` and a matching `.sha256` file. The package contains `App/SuperDecoder.exe`, `App/SuperDecoder.Dsp.dll`, `App/SuperDecoder.Ftx.dll`, license files, the self-contained runtime files, `Install.cmd`, `Install.ps1`, `Update.cmd`, `SDRSharp.SuperDecoderConnector.dll`, and its `.sha256`.
- `-SkipTests` skips running the repository checks and builds only the selected architecture.
- ARM64 is currently a working cross-build target but has not been validated on real ARM64 hardware; a successful cross-build is not the same as ARM64 hardware validation.
