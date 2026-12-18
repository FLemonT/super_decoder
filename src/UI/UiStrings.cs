using System.Globalization;

namespace SuperDecoder;

internal enum UiLanguage
{
    En,
    ZhHans
}

/// <summary>
/// Bilingual (Simplified Chinese + English) localization catalog and signal telemetry formatters.
/// </summary>
internal static class UiStrings
{
    public static readonly Mode[] SelectableModes = Enum
        .GetValues<Mode>()
        .Where(static m => m != Mode.LiveDigitalTv)
        .ToArray();

    public static readonly Quality[] AllQualities = Enum.GetValues<Quality>();

    public static readonly InputKind[] AllInputKinds = Enum.GetValues<InputKind>();

    public static UiLanguage DetectDefaultLanguage()
    {
        try
        {
            string iso = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
            if (string.Equals(iso, "zh", StringComparison.OrdinalIgnoreCase))
            {
                return UiLanguage.ZhHans;
            }
        }
        catch
        {
            // Fall back to English if culture probing fails.
        }

        return UiLanguage.En;
    }

    public static bool IsZh(UiLanguage lang) => lang == UiLanguage.ZhHans;

    public static string Pick(UiLanguage lang, string en, string zh) =>
        lang == UiLanguage.ZhHans ? zh : en;

    public static string AppTitle(UiLanguage lang) => Pick(lang, "SUPER DECODER", "超级解码器");
    public static string LangSwitchLabel(UiLanguage lang) => Pick(lang, "中文", "EN");
    public static string LangSwitchTooltip(UiLanguage lang) =>
        Pick(lang, "Switch interface to Simplified Chinese", "切换界面语言为英文 (English)");

    // Telemetry & Status
    public static string StatusLive(UiLanguage lang) => Pick(lang, "LIVE", "实时接收");
    public static string StatusPaused(UiLanguage lang) => Pick(lang, "PAUSED", "已暂停");
    public static string StatusImporting(UiLanguage lang) => Pick(lang, "IMPORTING", "正在导入");
    public static string StatusError(UiLanguage lang) => Pick(lang, "ERROR", "异常");
    public static string StatusUnsupported(UiLanguage lang) => Pick(lang, "UNSUPPORTED", "不支持");
    public static string StatusOffline(UiLanguage lang) => Pick(lang, "OFFLINE", "离线");
    public static string OfflineNotice(UiLanguage lang) =>
        Pick(lang, "Offline · no bridge connected", "离线 · 未连接桥接");
    public static string TooltipOffline(UiLanguage lang) =>
        Pick(lang,
            "Reception bridge is not connected. You can still start receiving or import a file.",
            "接收桥接尚未连接。仍可开始接收或导入文件。");
    public static string AutoSearching(UiLanguage lang) => Pick(lang, "Auto · Listening", "自动 · 监听识别中");

    public static string LevelShort(UiLanguage lang) => Pick(lang, "LVL", "电平");
    public static string ProgressShort(UiLanguage lang) => Pick(lang, "PRG", "进度");
    public static string SourceShort(UiLanguage lang) => Pick(lang, "SRC", "源");
    public static string DetectorShort(UiLanguage lang) => Pick(lang, "DET", "检波");
    public static string DropsShort(UiLanguage lang) => Pick(lang, "DRP", "丢帧");

    // Receiver Controls Section
    public static string SectionReceiver(UiLanguage lang) => Pick(lang, "RECEIVER", "接收与模式");
    public static string BtnStart(UiLanguage lang) => Pick(lang, "▶ Start", "▶ 开始");
    public static string BtnPause(UiLanguage lang) => Pick(lang, "⏸ Pause", "⏸ 暂停");
    public static string BtnReset(UiLanguage lang) => Pick(lang, "↺ Reset", "↺ 重置");
    public static string LabelMode(UiLanguage lang) => Pick(lang, "Mode", "模式");
    public static string LabelQuality(UiLanguage lang) => Pick(lang, "Quality", "质量");
    public static string TooltipModeClears(UiLanguage lang) =>
        Pick(lang, "Select decode mode (changing mode clears current buffer)", "选择解码模式（切换将清空当前接收缓冲）");
    public static string TooltipQualityClears(UiLanguage lang) =>
        Pick(lang, "Select DSP quality (changing quality clears current buffer)", "选择解码质量（切换将清空当前接收缓冲）");

    // Decoded Output Section
    public static string SectionOutput(UiLanguage lang) => Pick(lang, "DECODED OUTPUT", "解码输出");
    public static string BtnCopy(UiLanguage lang) => Pick(lang, "Copy", "复制");
    public static string BtnZoom(UiLanguage lang) => Pick(lang, "Zoom", "🔍 放大");
    public static string WaitingImage(UiLanguage lang) => Pick(lang, "Waiting for a signal...", "等待信号...");
    public static string WaitingText(UiLanguage lang) => Pick(lang, "Waiting for decoded text...", "等待文本解码...");
    public static string ClickToZoomHint(UiLanguage lang) => Pick(lang, "Click to zoom", "点击放大查看");
    public static string CopiedFeedback(UiLanguage lang) => Pick(lang, "✓ Copied", "✓ 已复制");

    // Save Section
    public static string SectionSave(UiLanguage lang) => Pick(lang, "SAVE RESULT", "保存记录");
    public static string NotesPlaceholder(UiLanguage lang) =>
        Pick(lang, "Optional notes (callsign, RST, QTH...)", "可选备注（呼号、信号报告、台站...）");
    public static string BtnSave(UiLanguage lang) => Pick(lang, "💾 Save Card", "💾 一键保存");
    public static string BtnOpenFolder(UiLanguage lang) => Pick(lang, "📁 Folder", "📁 目录");
    public static string BtnArchive(UiLanguage lang) => Pick(lang, "📚 Archive", "📚 档案库");
    public static string ArchiveAccessibleName(UiLanguage lang) =>
        Pick(lang, "Reception archive", "接收档案库");
    public static string TooltipArchive(UiLanguage lang) =>
        Pick(lang, "Open saved reception archive", "打开已保存的接收档案库");
    public static string TooltipOpenFolder(UiLanguage lang, string dir) =>
        string.IsNullOrWhiteSpace(dir)
            ? Pick(lang, "Open saved cards directory", "打开保存卡片目录")
            : Pick(lang, $"Open folder: {dir}", $"打开目录: {dir}");
    public static string SaveReady(UiLanguage lang) => Pick(lang, "Ready", "可保存");
    public static string SaveUnavailable(UiLanguage lang) => Pick(lang, "Await decode", "等待结果");
    public static string SaveNoAudio(UiLanguage lang) => Pick(lang, "No audio", "无音频");
    public static string TooltipSaveNoAudio(UiLanguage lang) =>
        Pick(lang,
            "HTML + WAV needs recorded decoder audio. Wait for audio or choose HTML file or PNG.",
            "HTML + WAV 需要已录制的解码音频。请等待音频，或选择 HTML 单文件 / PNG。");
    public static string AudioUnavailableError(UiLanguage lang) =>
        Pick(lang,
            "No decoder audio is available for HTML + WAV export yet.",
            "暂无可导出的解码音频，无法保存 HTML + WAV。");
    public static string SavedPrefix(UiLanguage lang, string fileName) =>
        Pick(lang, $"✓ {fileName}", $"✓ {fileName}");

    // Import Section
    public static string SectionImport(UiLanguage lang) => Pick(lang, "FILE IMPORT", "文件导入");
    public static string LabelInputKind(UiLanguage lang) => Pick(lang, "Format", "格式");
    public static string LabelSampleRate(UiLanguage lang) => Pick(lang, "Rate Hz", "采样率");
    public static string BtnImportFile(UiLanguage lang) => Pick(lang, "📂 Import...", "📂 导入文件...");
    public static string BtnCancelImport(UiLanguage lang) => Pick(lang, "✕ Cancel", "✕ 取消");
    public static string ImportDialogTitle(UiLanguage lang) =>
        Pick(lang, "Import Audio or Raw Baseband File", "导入音频或原始基带文件");
    public static string InvalidSampleRateError(UiLanguage lang) =>
        Pick(lang, "Enter a valid sample rate in Hz (e.g. 48000).", "请输入有效的采样率 Hz（例如 48000）。");
    public static string FolderUnavailableError(UiLanguage lang) =>
        Pick(lang, "Cards folder is not available yet.", "卡片保存目录暂不可用。");

    // Zoom Popup
    public static string ZoomWindowTitle(UiLanguage lang, string modeName) =>
        Pick(lang, $"Super Decoder — Inspector ({modeName})", $"超级解码器 — 详情检视 ({modeName})");
    public static string TabImage(UiLanguage lang) => Pick(lang, "Image", "图像");
    public static string TabText(UiLanguage lang) => Pick(lang, "Text", "文本");
    public static string BtnFit(UiLanguage lang) => Pick(lang, "Fit", "适应");
    public static string BtnWrap(UiLanguage lang) => Pick(lang, "Wrap", "换行");
    public static string BtnCopyImage(UiLanguage lang) => Pick(lang, "Copy Image", "复制图像");
    public static string BtnCopyText(UiLanguage lang) => Pick(lang, "Copy Text", "复制文本");
    public static string CharsCount(UiLanguage lang, int count) =>
        Pick(lang, $"{count:N0} chars", $"{count:N0} 字符");

    public static string ModeDisplayName(Mode mode, UiLanguage lang) => mode switch
    {
        Mode.Auto => Pick(lang, "Auto (Detect)", "自动识别 (Auto)"),
        Mode.Martin1 => "SSTV · Martin M1",
        Mode.Martin2 => "SSTV · Martin M2",
        Mode.Scottie1 => "SSTV · Scottie S1",
        Mode.Scottie2 => "SSTV · Scottie S2",
        Mode.ScottieDx => "SSTV · Scottie DX",
        Mode.Robot36 => "SSTV · Robot 36",
        Mode.Robot72 => "SSTV · Robot 72",
        Mode.PD50 => "SSTV · PD 50",
        Mode.PD90 => "SSTV · PD 90",
        Mode.PD120 => "SSTV · PD 120",
        Mode.PD160 => "SSTV · PD 160",
        Mode.PD180 => "SSTV · PD 180",
        Mode.PD240 => "SSTV · PD 240",
        Mode.PD290 => "SSTV · PD 290",
        Mode.Fax60 => Pick(lang, "WEFAX · Fax 60", "气象传真 · Fax 60"),
        Mode.Fax90 => Pick(lang, "WEFAX · Fax 90", "气象传真 · Fax 90"),
        Mode.Fax120 => Pick(lang, "WEFAX · Fax 120", "气象传真 · Fax 120"),
        Mode.Fax240 => Pick(lang, "WEFAX · Fax 240", "气象传真 · Fax 240"),
        Mode.CW => Pick(lang, "CW · Morse", "CW · 莫尔斯电码"),
        Mode.Rtty45 => "RTTY · 45.45 Bd",
        Mode.Rtty50 => "RTTY · 50 Bd",
        Mode.Rtty75 => "RTTY · 75 Bd",
        Mode.Bpsk31 => "PSK · BPSK31",
        Mode.Bpsk63 => "PSK · BPSK63",
        Mode.Ax25 => Pick(lang, "Packet · AX.25", "分组 · AX.25"),
        Mode.Dtmf => Pick(lang, "DTMF · Keypad", "DTMF · 双音多频"),
        Mode.LiveDigitalTv => Pick(lang, "Live Digital TV (Unsupported)", "数字电视 (不支持)"),
        _ => mode.ToString()
    };

    public static string ModeShortName(Mode mode, UiLanguage lang) => mode switch
    {
        Mode.Auto => Pick(lang, "AUTO", "自动"),
        Mode.Martin1 => "Martin M1",
        Mode.Martin2 => "Martin M2",
        Mode.Scottie1 => "Scottie S1",
        Mode.Scottie2 => "Scottie S2",
        Mode.ScottieDx => "Scottie DX",
        Mode.Robot36 => "Robot 36",
        Mode.Robot72 => "Robot 72",
        Mode.PD50 => "PD 50",
        Mode.PD90 => "PD 90",
        Mode.PD120 => "PD 120",
        Mode.PD160 => "PD 160",
        Mode.PD180 => "PD 180",
        Mode.PD240 => "PD 240",
        Mode.PD290 => "PD 290",
        Mode.Fax60 => "Fax 60",
        Mode.Fax90 => "Fax 90",
        Mode.Fax120 => "Fax 120",
        Mode.Fax240 => "Fax 240",
        Mode.CW => "CW",
        Mode.Rtty45 => "RTTY 45",
        Mode.Rtty50 => "RTTY 50",
        Mode.Rtty75 => "RTTY 75",
        Mode.Bpsk31 => "BPSK31",
        Mode.Bpsk63 => "BPSK63",
        Mode.Ax25 => "AX.25",
        Mode.Dtmf => "DTMF",
        Mode.LiveDigitalTv => Pick(lang, "DTV (Unsupported)", "数字电视 (不支持)"),
        _ => mode.ToString()
    };

    public static bool IsTextMode(Mode mode) =>
        mode is Mode.CW or Mode.Rtty45 or Mode.Rtty50 or Mode.Rtty75 or Mode.Bpsk31 or Mode.Bpsk63 or Mode.Ax25 or Mode.Dtmf;

    public static string QualityDisplayName(Quality quality, UiLanguage lang) => quality switch
    {
        Quality.Eco => Pick(lang, "Eco (Low CPU)", "节能 (低占用)"),
        Quality.Balanced => Pick(lang, "Balanced", "均衡 (默认)"),
        Quality.Detail => Pick(lang, "Detail (High)", "精细 (高精度)"),
        _ => quality.ToString()
    };

    public static string InputKindDisplayName(InputKind kind, UiLanguage lang) => kind switch
    {
        InputKind.Wav => Pick(lang, "WAV Audio (.wav)", "WAV 音频 (.wav)"),
        InputKind.Pcm16 => Pick(lang, "Raw PCM 16-bit LE", "原始 PCM 16位"),
        InputKind.Float32 => Pick(lang, "Raw Float 32-bit", "原始 Float 32位"),
        InputKind.IQ16Fm => Pick(lang, "Raw IQ16 → FM", "原始 IQ16 (FM)"),
        InputKind.IQFloatFm => Pick(lang, "Raw IQ Float → FM", "原始 IQ Float (FM)"),
        InputKind.IQ8Fm => Pick(lang, "Raw IQ8 → FM", "原始 IQ8 (FM)"),
        InputKind.IQ16Usb => Pick(lang, "Raw IQ16 → USB", "原始 IQ16 (USB)"),
        InputKind.IQ16Lsb => Pick(lang, "Raw IQ16 → LSB", "原始 IQ16 (LSB)"),
        _ => kind.ToString()
    };

    public static string BuildFileFilter(InputKind kind, UiLanguage lang)
    {
        if (kind == InputKind.Wav)
        {
            return Pick(
                lang,
                "WAV Audio (*.wav)|*.wav|All Files (*.*)|*.*",
                "WAV 音频文件 (*.wav)|*.wav|所有文件 (*.*)|*.*");
        }

        return Pick(
            lang,
            "Raw Audio / IQ (*.raw;*.iq;*.pcm;*.bin;*.dat;*.s16;*.f32;*.cu8;*.cs16)|*.raw;*.iq;*.pcm;*.bin;*.dat;*.s16;*.f32;*.cu8;*.cs16|WAV Audio (*.wav)|*.wav|All Files (*.*)|*.*",
            "原始音频 / IQ 基带 (*.raw;*.iq;*.pcm;*.bin;*.dat;*.s16;*.f32;*.cu8;*.cs16)|*.raw;*.iq;*.pcm;*.bin;*.dat;*.s16;*.f32;*.cu8;*.cs16|WAV 音频 (*.wav)|*.wav|所有文件 (*.*)|*.*");
    }

    public static string FormatFrequency(long hz)
    {
        if (hz <= 0)
        {
            return "— Hz";
        }

        if (hz >= 1_000_000_000L)
        {
            double ghz = hz / 1_000_000_000.0;
            return string.Create(CultureInfo.InvariantCulture, $"{ghz:F6} GHz");
        }

        if (hz >= 1_000_000L)
        {
            long mhzWhole = hz / 1_000_000L;
            long khzPart = (hz % 1_000_000L) / 1_000L;
            long hzPart = hz % 1_000L;
            return string.Create(CultureInfo.InvariantCulture, $"{mhzWhole}.{khzPart:D3} {hzPart:D3} MHz");
        }

        if (hz >= 1_000L)
        {
            long khzWhole = hz / 1_000L;
            long hzPart = hz % 1_000L;
            return string.Create(CultureInfo.InvariantCulture, $"{khzWhole}.{hzPart:D3} kHz");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{hz} Hz");
    }

    public static string FormatExactHz(long hz) =>
        hz <= 0 ? "0 Hz" : string.Create(CultureInfo.InvariantCulture, $"{hz:N0} Hz");

    /// <summary>
    /// Converts linear amplitude/RMS level (0..1+) into a normalized 0..1 meter position over [-60 dBFS, 0 dBFS].
    /// </summary>
    public static double LinearToMeterNormalized(double linearLevel)
    {
        if (!double.IsFinite(linearLevel) || linearLevel <= 1e-4)
        {
            return 0.0;
        }

        double db = 20.0 * Math.Log10(linearLevel);
        return Math.Clamp((db + 60.0) / 60.0, 0.0, 1.0);
    }

    public static string FormatLevelReadout(double linearLevel)
    {
        if (!double.IsFinite(linearLevel) || linearLevel <= 1e-4)
        {
            return "-∞ dBFS";
        }

        double db = 20.0 * Math.Log10(linearLevel);
        if (db < -99.9)
        {
            return "-∞ dBFS";
        }

        return string.Create(CultureInfo.InvariantCulture, $"{db:+0.0;-0.0;0.0} dB");
    }
}
