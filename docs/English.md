# Super Decoder for SDR#

[中文说明](../README.md) · [Validation](validation.md)

![English dark theme with a decoded synthetic Martin 1 color bar pattern](panel-en.png)

## Install

1. Close SDR#. Extract the [latest Windows installer](https://github.com/FLemonT/super_decoder/releases/latest/download/SuperDecoder-Windows-AnyCPU.zip). Keep all four files together.
2. Run **Install.cmd** in the installer directory. Select the SDR# executable you normally use. The script checks the PE architecture and DLL checksum, reads the configured Plugins folder and places one AnyCPU library there. An upgrade retains the previous DLL as a .bak.
3. Start SDR#, open **Super Decoder** from the plugin menu and start receiving. Select English with the language button if needed. The receiver taps the host audio stream directly. No virtual cable is required.

The package targets desktop SDR# 1921 and 1922. The same managed DLL runs in x86 and x64 processes. On Windows on ARM, select an SDR# build supported by your Windows emulation environment. Native ARM64 operation is unverified. ARM32 is unsupported. You need a working SDR# installation. There are no additional runtime packages for the plugin.

Run `Install.cmd -Uninstall` from a command prompt and select the same executable to remove the plugin. Cards and preferences are preserved.

## Receive

Tune the selected channel and choose an appropriate detector and filter. USB is a common starting point for HF SSTV. NFM is useful for 1200 baud packet. Auto compares candidates, checks framing and confidence, and can resume searching when a new signal follows inactivity. Scores are heuristic. A short, weak or mistuned recording may produce no result or a wrong candidate.

| Decoder | Coverage |
| --- | --- |
| Analog SSTV | Martin M1/M2, Scottie S1/S2/DX, Robot 36/72 and PD 50/90/120/160/180/240/290 |
| RadioFax | IOC 576 at 60, 90, 120 and 240 LPM. Black at 1500 Hz and white at 2300 Hz |
| Telegraphy | International Morse and ITA2 RTTY at 45.45, 50 or 75 baud, 2125/2295 Hz with reverse detection |
| Digital | BPSK31/63 around 1000 Hz, AX.25 Bell 202 AFSK 1200 with FCS validation, 16-key DTMF |

SSTV can acquire after missing a VIS header using repeated sync intervals and a rolling sample history. A timing loop follows line-rate drift and bridges short sync gaps. WEFAX also examines phasing bars, margins and neighboring rows. Mid-image acquisition cannot recover material before the buffer or the absolute row number.

Start with Balanced. Eco reduces image processing and Detail adds reconstruction work. Select a single protocol to reduce search costs. Watch the dropped-block counter. Pause retains the result. Start, Reset, retuning and changing mode or quality start a new reception. Save a result before changing settings.

## Files and cards

WAV accepts mono or stereo PCM 8, 16, 24, 32 and float32. Raw mono accepts signed PCM16 and float32. Audio rates range from 8 to 384 kHz. For headerless data choose the actual layout and sample rate. Auto determines the protocol after conversion. Interleaved I then Q input accepts unsigned IQ8, signed IQ16 or float32 for FM, and signed IQ16 for USB or LSB, up to 2.4 MS/s. Multi-byte formats are little-endian. Use channel-centered recordings. Live SDR# RAW uses a heuristic to choose between narrow FM and a real projection of IQ. Wideband channel discovery is outside this implementation.

Choose **Save as** and **Style**, then press **Save Card**. The panel remembers your selections. Cards stay in `%LOCALAPPDATA%\SuperDecoder\Cards`. Empty results and live digital TV are blocked at both UI and storage layers. Digital television demodulation is not implemented.

| Studio | Midnight | Field log |
| --- | --- | --- |
| ![Studio SSTV](cards/studio.png) | ![Midnight SSTV](cards/midnight.png) | ![Field SSTV](cards/field.png) |
| ![Studio RTTY](cards/studio-text.png) | ![Midnight RTTY](cards/midnight-text.png) | ![Field RTTY](cards/field-text.png) |

- **HTML file** keeps frequency where known, detector, mode, UTC save time, notes and decoded text or an embedded PNG.
- **HTML + WAV folder** includes an offline player in `index.html` alongside `audio.wav`. Keep both files together. The audio is the latest five minutes or less of the mono 12 kHz, 16-bit PCM decoder input. After about two seconds without new output, the clip is held until another result arrives. It can include other sounds from the same session. Listen before sharing.
- **PNG image** contains frequency, detector, decoded mode, time and the result. Notes and audio are excluded. Use HTML if a long message exceeds the single-image limit.

## Build

Use Windows with the .NET 8 SDK. For a self-contained development environment extract the Windows SDK ZIP into `.local/dotnet8` under the checkout. Run `powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\build.ps1` from the repository root. This builds, tests and packages the installer into `artifacts/SuperDecoder-Windows-AnyCPU.zip`. No external NuGet packages are required. Never install the compile-time assemblies in compat.
