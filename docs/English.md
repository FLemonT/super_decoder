# Super Decoder v2.0.0 for SDR#

[Download Windows x64](https://github.com/FLemonT/super_decoder/releases/download/v2.0.0/SuperDecoder-Windows-x64.zip) · [x86](https://github.com/FLemonT/super_decoder/releases/download/v2.0.0/SuperDecoder-Windows-x86.zip) · [ARM64](https://github.com/FLemonT/super_decoder/releases/download/v2.0.0/SuperDecoder-Windows-arm64.zip) · [Releases](https://github.com/FLemonT/super_decoder/releases) · [中文说明](../README.md) · [Validation](validation.md) · [Architecture](architecture.md) · [Bridge protocol](protocol.md)

![Standalone desktop application in English decoding a synthetic Martin 1 signal](panel-en.png)

*Standalone desktop application screenshot showing a decoded synthetic Martin 1 signal with simulated tuning metadata.*

Super Decoder v2 is an offline Windows decoding suite for SDR#, split into two cooperating components.

- **Super Decoder Connector** (`SDRSharp.SuperDecoderConnector.dll`) — a thin AnyCPU SDR# plug-in that reads `FilteredAudioOutput` without modifying host buffers and streams retuned audio or RAW I/Q over a current-user named pipe (`SDB2`). No virtual audio cable is required.
- **Super Decoder** (`SuperDecoder.exe`) — a standalone desktop application that owns sessions, resampling, protocol decoders, timing recovery, rolling audio memory, card storage, the reception archive and live diagnostics. It launches automatically when the plug-in panel opens, or runs standalone for local recordings.

Core DSP and timing kernels live in a freestanding native C DLL (`SuperDecoder.Dsp.dll`) built for x64, x86 and ARM64. The plug-in and desktop app never load each other's assemblies.

## Install and start

1. Close SDR#. Download `SuperDecoder-Windows-x64.zip`, `SuperDecoder-Windows-x86.zip` or `SuperDecoder-Windows-arm64.zip` and extract the archive completely, keeping all root files and the `App` folder together.
2. Run **Install.cmd** from the extracted folder and select the SDR# executable you use (`SDRSharp.exe`, `SDRSharp.dotnet8.exe`, `SDRSharp.dotnet9.exe` or `SDRSharp.dotnet10.exe`, build 1921 or newer).
3. The installer reads the plug-in folder from `SDRSharp.config`, stages files first, verifies SHA-256 checksums (`App.sha256` and `SDRSharp.SuperDecoderConnector.dll.sha256`), runs a headless startup DSP self-test (`SuperDecoder.exe --self-test`) on the staged app and then swaps into `%LOCALAPPDATA%\SuperDecoder\App` and the SDR# plug-in folder. Any failure rolls back automatically.
4. Start SDR# and open **Super Decoder Connector** from the plug-in menu. Opening the panel launches the desktop app with `--source <SDR# PID>` (or click Launch App). You can also launch **Super Decoder** from the Start menu and drop a WAV file into the window to decode it offline.

**v1 coexistence**　The installer manages only `SDRSharp.SuperDecoderConnector.dll` and leaves any legacy v1 `SDRSharp.SuperDecoder.dll` untouched. Legacy v1 does not implement `SDB2` and cannot feed the v2 desktop app.

**Offline operation and manual updates**　Super Decoder runs completely offline with no background network requests or auto-updater. To check for a new release on demand, select **Updates**. The app asks the GitHub API for the latest stable release and compares versions. Select **Open Releases Page** to open [GitHub Releases](https://github.com/FLemonT/super_decoder/releases/latest) in your browser.

- **Core-only update**　Manually download and extract a fresh release ZIP, close the Super Decoder desktop app and run **Update.cmd**. This requires an existing Super Decoder installation and replaces only `%LOCALAPPDATA%\SuperDecoder\App`, preserving the SDR# connector, cards and preferences (pass `-AllowDowngrade` if rolling back).
- **When the Connector changes**　Close SDR# and re-run **Install.cmd** whenever a release updates the Connector or you need to install or refresh the SDR# plug-in.

**Integrity and signing**　Release binaries and scripts are not Authenticode-signed, so Windows SmartScreen may prompt on first run. Verify downloaded archives with the published `.sha256` sidecars; installation and updates also enforce staged SHA-256 verification and the startup DSP self-test.

**Compatibility and uninstall**　The Connector is a managed AnyCPU DLL targeting .NET 8, and the desktop app is published self-contained per architecture with no separate .NET runtime needed. The Connector targets desktop SDR# 1921 and newer and has been checked for plug-in loading, panel creation and audio hook registration on local SDR# 1921/1922 installs without live RF hardware. ARM64 packages are cross-built and structurally verified only, with no native ARM64 hardware testing. ARM32 is unsupported. Optional switches include `-AppOnly`, `-DesktopShortcut`, `-Quiet`, `-InstallRoot` and `-Uninstall` (cards and settings are preserved); run `Install.cmd -Help` for details.

## Reception and features

| Decoder | Coverage |
| --- | --- |
| Analog SSTV | Martin M1/M2, Scottie S1/S2/DX, Robot 36/72 and PD 50/90/120/160/180/240/290 |
| RadioFax / WEFAX | IOC 576 at 60, 90, 120 and 240 LPM, black 1500 Hz and white 2300 Hz |
| Telegraphy | International Morse (automatic 5–50 WPM and pitch tracking) and ITA2 RTTY at 45.45, 50 or 75 baud with reverse detection |
| Digital | BPSK31/63 around 1000 Hz, AX.25 Bell 202 AFSK 1200 with FCS check, 16-key DTMF |
| Inputs | SDR# audio and narrowband RAW I/Q over the pipe, plus local WAV, raw audio and interleaved I/Q files |

- **Auto mode and timing recovery**　Auto mode combines candidate sync, real output, confidence and a 256-bin spectrum with signal-family scoring, staying in search when evidence is weak. SSTV checks VIS first and falls back to multi-line sync consensus with buffer replay. Native C kernels perform robust regression, PLL tracking, dropout detection and anti-tear line reconstruction for SSTV and WEFAX, with Adaptive, Stable and Manual alignment. FT8, DMR and live digital TV are not implemented.
- **Diagnostics and tuning-change prompt**　The desktop window displays a 256-bin spectrum, alignment drift and lock telemetry, CW pitch/WPM/SNR and signal-family rankings. **SDR# Source** lists local SDR# processes to connect or disconnect. When SDR# frequency or detector changes while a saveable live result exists, the app prompts to save the previous reception under the old tuning metadata.
- **Settings and archive**　**Advanced Settings** persists alignment, anti-tear, headerless, CW, spectral gate, minimum confidence and audio retention (10–900 s, default 300 s) to `%LOCALAPPDATA%\SuperDecoder\studio-settings.json` and applies changes live. **Archive** browses `%LOCALAPPDATA%\SuperDecoder\Cards` with previews, built-in WAV playback and one-click **Decode Again**.
- **Performance tiers**　Eco reduces image interpolation and post-processing, Balanced suits general use and Detail adds reconstruction work. If dropped blocks increase, switch to Eco and pick a single known protocol.

## Files and cards

WAV accepts mono or stereo PCM 8, 16, 24, 32 and float32; raw mono accepts little-endian PCM16 and float32 from 8 to 384 kHz. Interleaved I/Q supports unsigned IQ8, signed IQ16 and float32 for FM, and signed IQ16 for USB or LSB, up to 2.4 MS/s on channel-centered recordings.

Choose **Save as** and **Style**, then click **Save Card**. Cards are stored under `%LOCALAPPDATA%\SuperDecoder\Cards`. Empty results, Auto search and unsupported live digital TV cannot be saved.

| Studio | Midnight | Field log |
| --- | --- | --- |
| ![Studio SSTV](cards/studio.png) | ![Midnight SSTV](cards/midnight.png) | ![Field SSTV](cards/field.png) |
| ![Studio RTTY](cards/studio-text.png) | ![Midnight RTTY](cards/midnight-text.png) | ![Field RTTY](cards/field-text.png) |

- **HTML file** — offline page with frequency (when known), detector, mode, UTC timestamp, notes and decoded text or an embedded PNG.
- **HTML + WAV folder** — offline player in `index.html` alongside `audio.wav` (mono 12 kHz 16-bit PCM from the rolling in-memory buffer, held after ~2 s of silence). Keep the folder together when sharing.
- **PNG image** — single image with frequency, detector, mode, UTC time and decoded output only, without notes or audio.

Unsaved audio stays in memory only. Startup, pre-save and periodic maintenance clean abandoned staging folders and stale temporary files.

## Build

Requires Windows with the .NET 8 SDK plus `clang.exe` and `lld-link.exe` on PATH for the freestanding native DLL. You can extract the .NET 8 SDK ZIP into `.local/dotnet8` with no global install or external NuGet packages.

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
```

The build script compiles x64, x86 and ARM64 native DLLs, builds the Release Connector and checks, publishes self-contained apps, writes `App.sha256` and `SDRSharp.SuperDecoderConnector.dll.sha256`, and packages `artifacts/SuperDecoder-Windows-{x64,x86,arm64}.zip` with `.sha256` sidecars. Optional flags are `-Arch x64|x86|arm64|all` and `-SkipTests`. To verify against Airspy VDK reference assemblies with a local .NET 10 SDK and `.local/vdk`, run the following commands.

```powershell
$env:DOTNET_ROOT = (Resolve-Path .local\dotnet).Path
.\.local\dotnet\dotnet.exe build bridge -c Release -p:UseVDK=true
```
