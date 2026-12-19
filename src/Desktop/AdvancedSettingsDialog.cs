using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Windows.Forms;

namespace SuperDecoder;

/// <summary>
/// Bilingual advanced reception settings dialog. Edits a full <see cref="Tuning"/> record,
/// validates ranges, and returns the new value through <see cref="Result"/> on Apply.
/// </summary>
internal sealed class AdvancedSettingsDialog : Form
{
    private readonly UiTheme _theme;
    private readonly UiFontSet _fonts;
    private readonly UiLanguage _lang;
    private readonly ToolTip _toolTip = new() { InitialDelay = 350, ReshowDelay = 150, AutoPopDelay = 15000 };

    private readonly DialogHeader _header;
    private readonly Panel _scroll;
    private readonly Panel _stack;
    private readonly Panel _footer;
    private readonly Label _statusLabel;
    private readonly ActionButton _resetButton;
    private readonly ActionButton _cancelButton;
    private readonly ActionButton _applyButton;

    private readonly ThemedComboBox _alignmentCombo = new();
    private readonly NumericUpDown _clockPpm = CreateNumeric(-6000, 6000, 1, 1);
    private readonly NumericUpDown _phaseMs = CreateNumeric(-100, 100, 1, 0.5m);
    private readonly NumericUpDown _loopGain = CreateNumeric(0.10m, 2.00m, 2, 0.05m);
    private readonly NumericUpDown _holdoverLines = CreateNumeric(1, 40, 0, 1);
    private readonly CheckBox _headerlessCheck = CreateCheck();
    private readonly CheckBox _immediateImageCheck = CreateCheck();
    private readonly CheckBox _antiTearCheck = CreateCheck();
    private readonly CheckBox _quickCropCheck = CreateCheck();
    private readonly CheckBox _tvFmCheck = CreateCheck();
    private readonly CheckBox _tvInvertCheck = CreateCheck();
    private readonly NumericUpDown _cwPitch = CreateNumeric(0, 1400, 0, 10);
    private readonly NumericUpDown _cwWpm = CreateNumeric(0, 50, 0, 1);
    private readonly NumericUpDown _cwSnr = CreateNumeric(3, 24, 1, 0.5m);
    private readonly NumericUpDown _gateDb = CreateNumeric(-120, -20, 1, 1);
    private readonly NumericUpDown _minConfidence = CreateNumeric(0.35m, 0.95m, 2, 0.01m);
    private readonly NumericUpDown _audioSeconds = CreateNumeric(10, 900, 0, 10);

    private readonly List<object> _items = new();
    private bool _built;
    private bool _inLayout;

    public Tuning Result { get; private set; }

    public AdvancedSettingsDialog(UiTheme theme, UiFontSet fonts, UiLanguage lang, Tuning current)
    {
        _theme = theme;
        _fonts = fonts;
        _lang = lang;
        Result = StudioSettingsStore.Sanitize(current);

        AutoScaleMode = AutoScaleMode.Dpi;
        BackColor = theme.BaseBack;
        ForeColor = theme.TextPrimary;
        Font = fonts.Body;
        Text = L("Advanced Settings", "高级设置");
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        MinimizeBox = false;
        MaximizeBox = false;
        FormBorderStyle = FormBorderStyle.Sizable;
        KeyPreview = true;
        DoubleBuffered = true;
        MinimumSize = new Size(560, 460);
        Size = new Size(720, 800);

        _header = new DialogHeader(
            theme,
            fonts,
            L("Advanced reception settings", "高级接收设置"),
            L(
                "Fine-tune timing recovery, analog TV demodulation, signal gating and CW decoding. Changes apply to live SDR# reception and file decoding together.",
                "精细调整时序恢复、模拟电视解调、信号门限与 CW 解码。设置同时应用于 SDR# 实时接收和文件解码。"));

        _scroll = new Panel
        {
            Dock = DockStyle.Fill,
            AutoScroll = true,
            BackColor = theme.BaseBack
        };
        _stack = new Panel
        {
            Location = Point.Empty,
            Margin = Padding.Empty,
            BackColor = theme.BaseBack
        };
        _scroll.Controls.Add(_stack);

        _footer = new Panel
        {
            Dock = DockStyle.Bottom,
            BackColor = theme.CardBack
        };
        _footer.Paint += (_, e) =>
        {
            using var pen = new Pen(_theme.CardBorder, 1f);
            e.Graphics.DrawLine(pen, 0, 0, _footer.Width, 0);
        };

        _statusLabel = new Label
        {
            AutoSize = false,
            BackColor = theme.CardBack,
            ForeColor = theme.TextMuted,
            Font = fonts.Small,
            TextAlign = ContentAlignment.MiddleLeft,
            UseMnemonic = false
        };

        _resetButton = new ActionButton { Kind = ButtonKind.Default };
        _cancelButton = new ActionButton { Kind = ButtonKind.Default };
        _applyButton = new ActionButton { Kind = ButtonKind.Primary };
        foreach (ActionButton button in new[] { _resetButton, _cancelButton, _applyButton })
        {
            button.Font = fonts.SmallBold;
            button.ApplyTheme(theme);
        }

        _resetButton.Text = L("Reset defaults", "恢复默认");
        _cancelButton.Text = L("Cancel", "取消");
        _applyButton.Text = L("Apply", "应用");
        _resetButton.Click += (_, _) => ResetToDefaults();
        _cancelButton.Click += (_, _) => CancelDialog();
        _applyButton.Click += (_, _) => ApplyDialog();

        _footer.Controls.AddRange(new Control[] { _statusLabel, _resetButton, _cancelButton, _applyButton });

        Controls.Add(_scroll);
        Controls.Add(_footer);
        Controls.Add(_header);

        AcceptButton = _applyButton;
        CancelButton = _cancelButton;

        StyleEditors();
        PopulateAlignmentCombo();
        BuildRows();
        SetEditorsFromTuning(Result);

        _statusLabel.ForeColor = theme.TextMuted;
        _statusLabel.Text = L("Adjust values, then click Apply to save.", "调整数值后点击“应用”保存。");

        _header.Dock = DockStyle.Top;
        _header.Height = 82;
        _footer.Height = 64;

        _scroll.ClientSizeChanged += (_, _) => LayoutStack();
        _footer.Resize += (_, _) => LayoutFooter();

        _built = true;

        // Apply localized editor captions and initial geometry.
        OnResize(EventArgs.Empty);
        UpdateFooterTooltip();
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        float s = DeviceDpi / 96f;
        _header.Height = StudioUi.S(82, s);
        _footer.Height = StudioUi.S(64, s);

        Rectangle wa = Screen.FromControl(this).WorkingArea;
        MinimumSize = new Size(
            Math.Min(StudioUi.S(540, s), Math.Max(360, wa.Width)),
            Math.Min(StudioUi.S(460, s), Math.Max(300, wa.Height)));
        int wantW = Math.Min(StudioUi.S(720, s), Math.Max(360, wa.Width - StudioUi.S(24, s)));
        int wantH = Math.Min(StudioUi.S(800, s), Math.Max(300, wa.Height - StudioUi.S(24, s)));
        Size = new Size(Math.Max(MinimumSize.Width, wantW), Math.Max(MinimumSize.Height, wantH));

        LayoutFooter();
        LayoutStack();
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        if (!_built)
        {
            return;
        }

        float s = DeviceDpi / 96f;
        _header.Height = StudioUi.S(82, s);
        _footer.Height = StudioUi.S(64, s);
        LayoutFooter();
        LayoutStack();
        Invalidate(true);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (!_built)
        {
            return;
        }

        LayoutFooter();
        LayoutStack();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Escape)
        {
            CancelDialog();
            e.Handled = true;
            e.SuppressKeyPress = true;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _toolTip.Dispose();
        }

        base.Dispose(disposing);
    }

    private string L(string en, string zh) => UiStrings.Pick(_lang, en, zh);

    private static NumericUpDown CreateNumeric(decimal min, decimal max, int decimals, decimal increment) =>
        new()
        {
            Minimum = min,
            Maximum = max,
            DecimalPlaces = decimals,
            Increment = increment,
            ThousandsSeparator = false,
            TextAlign = HorizontalAlignment.Right,
            BorderStyle = BorderStyle.FixedSingle
        };

    private static CheckBox CreateCheck() =>
        new()
        {
            AutoSize = false,
            FlatStyle = FlatStyle.Flat,
            UseVisualStyleBackColor = false,
            UseMnemonic = false
        };

    private void StyleEditors()
    {
        _alignmentCombo.ApplyTheme(_theme, _fonts.Body);

        NumericUpDown[] numerics =
        {
            _clockPpm, _phaseMs, _loopGain, _holdoverLines,
            _cwPitch, _cwWpm, _cwSnr, _gateDb, _minConfidence, _audioSeconds
        };
        foreach (NumericUpDown numeric in numerics)
        {
            numeric.Font = _fonts.Mono;
            numeric.BackColor = _theme.InputBack;
            numeric.ForeColor = _theme.TextPrimary;
        }

        foreach (CheckBox check in new[] { _headerlessCheck, _immediateImageCheck, _antiTearCheck, _quickCropCheck, _tvFmCheck, _tvInvertCheck })
        {
            check.Font = _fonts.BodyBold;
            check.BackColor = _theme.BaseBack;
            check.ForeColor = _theme.TextPrimary;
        }
    }

    private void PopulateAlignmentCombo()
    {
        _alignmentCombo.BeginUpdate();
        _alignmentCombo.Items.Clear();
        _alignmentCombo.Items.Add(new OptionItem<AlignmentMode>(
            AlignmentMode.Adaptive,
            L("Adaptive — follow drift & phase", "自适应 — 跟踪漂移与相位")));
        _alignmentCombo.Items.Add(new OptionItem<AlignmentMode>(
            AlignmentMode.Stable,
            L("Stable — tight loop filter", "稳定 — 收紧环路滤波")));
        _alignmentCombo.Items.Add(new OptionItem<AlignmentMode>(
            AlignmentMode.Manual,
            L("Manual — fixed offsets", "手动 — 固定偏移")));
        _alignmentCombo.EndUpdate();
    }

    private void BuildRows()
    {
        AddGroup(L("TIMING & ALIGNMENT", "时序与对齐"));

        AddRow(
            L("Alignment mode", "对齐模式"),
            _alignmentCombo,
            L(
                "Adaptive continuously follows drift and phase. Stable uses tighter filtering for clean signals. Manual applies the clock and phase offsets below as fixed corrections.",
                "自适应：持续跟踪漂移与相位；稳定：对纯净信号使用更紧的滤波；手动：将下方时钟与相位偏移作为固定修正。"));

        AddRow(
            L("Clock offset (ppm)", "时钟偏移 (ppm)"),
            _clockPpm,
            L(
                "Range −6000 to +6000 ppm. Used in Manual alignment to correct sample-clock error. 0 ppm means nominal speed.",
                "范围 −6000 至 +6000 ppm。手动对齐时用于修正采样时钟误差；0 ppm 表示标称速率。"));

        AddRow(
            L("Phase offset (ms)", "相位偏移 (ms)"),
            _phaseMs,
            L(
                "Range −100 to +100 ms. Shifts the line sampling phase in Manual alignment. 0 ms is neutral.",
                "范围 −100 至 +100 ms。手动对齐时调整行采样相位；0 ms 为不偏移。"));

        AddRow(
            L("Loop gain (×)", "环路增益 (×)"),
            _loopGain,
            L(
                "Range 0.10 to 2.00×. Higher values lock faster but jitter more; lower values are steadier on noisy signals.",
                "范围 0.10 至 2.00×。数值越高锁定越快但更易抖动；越低在弱信号下越平稳。"));

        AddRow(
            L("Holdover lines (lines)", "保持行数 (行)"),
            _holdoverLines,
            L(
                "Range 1 to 40 lines. How many lines to coast on the last known timing when sync is missed before searching again.",
                "范围 1 至 40 行。丢失同步后按上次时序保持的行数，超过后重新搜索。"));

        AddRow(
            L("Headerless reception (decode without VIS/header)", "无头接收（缺少 VIS/起始头也解码）"),
            _headerlessCheck,
            L(
                "Decode SSTV/Fax images even when the VIS or start header is missing. May increase false detections on noise.",
                "即使缺少 VIS 或起始头也尝试解码 SSTV/传真图像；在噪声中可能增加误检。"),
            checkStyle: true);

        AddRow(
            L("Immediate image preview (free-run before sync)", "即时图像预览（同步前自由扫描）"),
            _immediateImageCheck,
            L(
                "When a specific Fax or SSTV mode is selected, start drawing lines immediately before sync locks so weak or mid-transmission signals stay visible.",
                "手动选择特定传真或 SSTV 模式时，在同步锁定前立即开始绘制扫描行，便于查看弱信号或中途切入的信号。"),
            checkStyle: true);

        AddRow(
            L("Anti-tear reconstruction", "防撕裂重建"),
            _antiTearCheck,
            L(
                "Rebuilds missing or skewed lines using holdover timing and neighboring lines to reduce tearing.",
                "利用保持时序与相邻行重建缺失或倾斜的行，减少画面撕裂。"),
            checkStyle: true);

        AddGroup(L("IMAGE TOOLS", "图像工具"));

        AddRow(
            L("Quick crop line", "快速裁剪线"),
            _quickCropCheck,
            L(
                "Shows a draggable horizontal crop line over received images. Click Quick Crop to delete everything decoded above the line, useful for clearing noise when no image start signal was received.",
                "在接收的图像上显示可上下拖动的裁剪线；点击“快速裁剪”可删除裁剪线上方已解码的图像，适合未收到图像起始信号时清理大量噪声。"),
            checkStyle: true);

        AddGroup(L("ANALOG TV", "模拟电视"));

        AddRow(
            L("FM video demodulation (raw I/Q)", "FM 视频解调（原始 I/Q）"),
            _tvFmCheck,
            L(
                "Demodulate raw I/Q TV inputs as FM video (e.g. amateur ATV) instead of the default negative-modulation AM broadcast TV.",
                "将原始 I/Q 电视输入按 FM 视频解调（如业余电视 ATV），关闭时默认按负调制 AM 广播电视解调。"),
            checkStyle: true);

        AddRow(
            L("Invert TV video polarity", "反转电视图像极性"),
            _tvInvertCheck,
            L(
                "Invert luminance polarity for analog TV (useful for positive-modulation AM or inverted composite baseband video).",
                "反转模拟电视亮度极性（适用于正调制 AM 或反相复合视频基带）。"),
            checkStyle: true);

        AddGroup(L("CW DECODING", "CW 电报解码"));

        AddRow(
            L("CW pitch (Hz)", "CW 音调 (Hz)"),
            _cwPitch,
            L(
                "0 = auto-detect. Manual range 250–1400 Hz. Use the tone you hear in the receiver passband.",
                "0 表示自动检测；手动范围 250–1400 Hz。填写接收通带中实际听到的音调频率。"));

        AddRow(
            L("CW keying speed (WPM)", "CW 键速 (WPM)"),
            _cwWpm,
            L(
                "0 = auto-detect. Manual range 5–50 WPM.",
                "0 表示自动检测；手动范围 5–50 WPM。"));

        AddRow(
            L("CW SNR threshold (dB)", "CW 信噪比阈值 (dB)"),
            _cwSnr,
            L(
                "Range 3 to 24 dB. Tones below this signal-to-noise estimate are ignored. Higher values reject more noise but miss weaker stations.",
                "范围 3 至 24 dB。低于该信噪比估计的音调将被忽略；提高可抑制噪声，但会漏掉更弱的电台。"));

        AddGroup(L("GATE & ACCEPTANCE", "门限与判定"));

        AddRow(
            L("Spectral gate (dBFS)", "频谱门限 (dBFS)"),
            _gateDb,
            L(
                "Range −120 to −20 dBFS. Bins below this level are treated as silence before analysis.",
                "范围 −120 至 −20 dBFS。低于该电平的频点将被视为静音，不参与分析。"));

        AddRow(
            L("Minimum confidence (0–1)", "最低置信度 (0–1)"),
            _minConfidence,
            L(
                "Range 0.35 to 0.95. Minimum auto-mode score needed to accept and display a detected mode.",
                "范围 0.35 至 0.95。自动模式接受并显示识别结果所需的最低分数。"));

        AddGroup(L("AUDIO STORAGE & CLEANUP", "音频留存与清理"));

        AddRow(
            L("Audio retention (seconds)", "音频留存时长（秒）"),
            _audioSeconds,
            L(
                "Range 10 to 900 seconds (default 300). How much recent decoder audio stays in memory for HTML + WAV cards and tuning-change prompts. Unsaved temporary files are cleaned automatically.",
                "范围 10 至 900 秒（默认 300）。决定内存中保留多久的解码音频，用于 HTML + WAV 卡片与调谐变更保存提示；未保存成卡片的临时文件会自动清理。"));
    }

    private void AddGroup(string text)
    {
        var title = new Label
        {
            AutoSize = false,
            Text = text,
            Font = _fonts.SmallBold,
            ForeColor = _theme.Accent,
            BackColor = _theme.BaseBack,
            TextAlign = ContentAlignment.MiddleLeft,
            UseMnemonic = false
        };
        var rule = new Panel { BackColor = _theme.CardBorder };
        _stack.Controls.Add(title);
        _stack.Controls.Add(rule);
        _items.Add(new GroupEntry(title, rule));
    }

    private void AddRow(string labelText, Control editor, string helpText, bool checkStyle = false)
    {
        if (checkStyle && editor is CheckBox check)
        {
            check.Text = labelText;
            check.AccessibleName = labelText;
        }
        else
        {
            editor.AccessibleName = labelText;
        }

        Label? label = null;
        if (!checkStyle)
        {
            label = new Label
            {
                AutoSize = false,
                Text = labelText,
                Font = _fonts.BodyBold,
                ForeColor = _theme.TextPrimary,
                BackColor = _theme.BaseBack,
                TextAlign = ContentAlignment.MiddleLeft,
                UseMnemonic = false
            };
            _stack.Controls.Add(label);
        }

        var help = new Label
        {
            AutoSize = false,
            Text = helpText,
            Font = _fonts.Small,
            ForeColor = _theme.TextMuted,
            BackColor = _theme.BaseBack,
            UseMnemonic = false
        };

        _stack.Controls.Add(editor);
        _stack.Controls.Add(help);
        _items.Add(new RowEntry(label, editor, help, checkStyle));

        _toolTip.SetToolTip(editor, helpText);
        if (label is not null)
        {
            _toolTip.SetToolTip(label, helpText);
        }
    }

    private void SetEditorsFromTuning(Tuning tuning)
    {
        Tuning t = StudioSettingsStore.Sanitize(tuning);

        int alignmentIndex = 0;
        for (int i = 0; i < _alignmentCombo.Items.Count; i++)
        {
            if (_alignmentCombo.Items[i] is OptionItem<AlignmentMode> item && item.Value == t.Alignment)
            {
                alignmentIndex = i;
                break;
            }
        }

        _alignmentCombo.SelectedIndex = alignmentIndex;

        SetNumeric(_clockPpm, t.ClockPpm);
        SetNumeric(_phaseMs, t.PhaseMs);
        SetNumeric(_loopGain, t.LoopGain);
        SetNumeric(_holdoverLines, t.HoldoverLines);
        _headerlessCheck.Checked = t.Headerless;
        _immediateImageCheck.Checked = t.ImmediateImage;
        _antiTearCheck.Checked = t.AntiTear;
        _quickCropCheck.Checked = t.QuickCrop;
        _tvFmCheck.Checked = t.TvFm;
        _tvInvertCheck.Checked = t.TvInvert;
        SetNumeric(_cwPitch, t.CwPitchHz);
        SetNumeric(_cwWpm, t.CwWpm);
        SetNumeric(_cwSnr, t.CwSnrDb);
        SetNumeric(_gateDb, t.GateDb);
        SetNumeric(_minConfidence, t.MinConfidence);
        SetNumeric(_audioSeconds, t.AudioHistorySeconds);
    }

    private static void SetNumeric(NumericUpDown numeric, double value)
    {
        double clamped = Math.Clamp(value, (double)numeric.Minimum, (double)numeric.Maximum);
        decimal rounded = (decimal)Math.Round(clamped, numeric.DecimalPlaces, MidpointRounding.AwayFromZero);
        if (rounded < numeric.Minimum)
        {
            rounded = numeric.Minimum;
        }
        else if (rounded > numeric.Maximum)
        {
            rounded = numeric.Maximum;
        }

        numeric.Value = rounded;
    }

    private void ResetToDefaults()
    {
        SetEditorsFromTuning(new Tuning());
        _statusLabel.ForeColor = _theme.Accent;
        _statusLabel.Text = L("Defaults restored — click Apply to save.", "已恢复默认值 — 点击“应用”保存。");
        UpdateFooterTooltip();
    }

    private void CancelDialog()
    {
        DialogResult = DialogResult.Cancel;
        Close();
    }

    private void ApplyDialog()
    {
        if (!TryBuildTuning(out Tuning tuning, out string? error))
        {
            _statusLabel.ForeColor = _theme.DangerRed;
            _statusLabel.Text = error ?? string.Empty;
            UpdateFooterTooltip();
            return;
        }

        Result = tuning;
        DialogResult = DialogResult.OK;
        Close();
    }

    private bool TryBuildTuning(out Tuning tuning, out string? error)
    {
        error = null;
        tuning = new Tuning();

        int cwPitch = (int)_cwPitch.Value;
        if (cwPitch != 0 && (cwPitch < 250 || cwPitch > 1400))
        {
            error = L(
                "CW pitch must be 0 (auto) or between 250 and 1400 Hz.",
                "CW 音调必须为 0（自动）或 250–1400 Hz。");
            _cwPitch.Focus();
            _cwPitch.Select(0, _cwPitch.Text.Length);
            return false;
        }

        int cwWpm = (int)_cwWpm.Value;
        if (cwWpm != 0 && (cwWpm < 5 || cwWpm > 50))
        {
            error = L(
                "CW keying speed must be 0 (auto) or between 5 and 50 WPM.",
                "CW 键速必须为 0（自动）或 5–50 WPM。");
            _cwWpm.Focus();
            _cwWpm.Select(0, _cwWpm.Text.Length);
            return false;
        }

        AlignmentMode alignment = _alignmentCombo.SelectedItem is OptionItem<AlignmentMode> item
            ? item.Value
            : AlignmentMode.Adaptive;

        tuning = StudioSettingsStore.Sanitize(new Tuning
        {
            Alignment = alignment,
            ClockPpm = (double)_clockPpm.Value,
            PhaseMs = (double)_phaseMs.Value,
            LoopGain = (double)_loopGain.Value,
            HoldoverLines = (int)_holdoverLines.Value,
            Headerless = _headerlessCheck.Checked,
            ImmediateImage = _immediateImageCheck.Checked,
            AntiTear = _antiTearCheck.Checked,
            QuickCrop = _quickCropCheck.Checked,
            TvFm = _tvFmCheck.Checked,
            TvInvert = _tvInvertCheck.Checked,
            CwPitchHz = cwPitch,
            CwWpm = cwWpm,
            CwSnrDb = (double)_cwSnr.Value,
            GateDb = (double)_gateDb.Value,
            MinConfidence = (double)_minConfidence.Value,
            AudioHistorySeconds = (int)_audioSeconds.Value
        });
        return true;
    }

    private void LayoutFooter()
    {
        float s = DeviceDpi / 96f;
        int pad = StudioUi.S(14, s);
        int h = _footer.ClientSize.Height;
        if (h <= 0)
        {
            return;
        }

        int btnH = StudioUi.S(32, s);
        int btnY = (h - btnH) / 2;
        int gap = StudioUi.S(8, s);
        Font btnFont = _fonts.SmallBold;
        int applyW = StudioUi.MeasureButtonWidth(_applyButton.Text, btnFont, s, minLogical: 88, padLogical: 24);
        int cancelW = StudioUi.MeasureButtonWidth(_cancelButton.Text, btnFont, s, minLogical: 80, padLogical: 22);
        int resetW = StudioUi.MeasureButtonWidth(_resetButton.Text, btnFont, s, minLogical: 108, padLogical: 22);

        int x = _footer.ClientSize.Width - pad;
        _applyButton.SetBounds(x - applyW, btnY, applyW, btnH);
        x -= applyW + gap;
        _cancelButton.SetBounds(x - cancelW, btnY, cancelW, btnH);
        x -= cancelW + gap;
        _resetButton.SetBounds(x - resetW, btnY, resetW, btnH);
        x -= resetW + gap;

        int statusH = Math.Min(h - StudioUi.S(8, s), StudioUi.S(44, s));
        _statusLabel.SetBounds(pad, (h - statusH) / 2, Math.Max(StudioUi.S(40, s), x - pad), statusH);
    }

    private void LayoutStack()
    {
        if (!_built || _inLayout)
        {
            return;
        }

        _inLayout = true;
        try
        {
            int viewportW = _scroll.ClientSize.Width;
            if (viewportW <= 0)
            {
                viewportW = Width;
            }

            LayoutStackForWidth(viewportW);
            int afterW = _scroll.ClientSize.Width;
            if (afterW > 0 && afterW != viewportW)
            {
                LayoutStackForWidth(afterW);
            }
        }
        finally
        {
            _inLayout = false;
        }
    }

    private void LayoutStackForWidth(int viewportW)
    {
        float s = DeviceDpi / 96f;
        int pad = StudioUi.S(18, s);
        int stackW = Math.Max(StudioUi.S(300, s), viewportW);
        int innerW = Math.Max(StudioUi.S(200, s), stackW - pad * 2);
        int rowGap = StudioUi.S(14, s);
        int groupRuleH = Math.Max(1, StudioUi.S(1, s));
        int helpGap = StudioUi.S(3, s);
        int y = StudioUi.S(10, s);
        int editorW = StudioUi.S(170, s);

        _stack.SuspendLayout();
        try
        {
            foreach (object entry in _items)
            {
                if (entry is GroupEntry group)
                {
                    if (y > StudioUi.S(10, s))
                    {
                        y += StudioUi.S(6, s);
                    }

                    int titleH = StudioUi.S(24, s);
                    group.Title.SetBounds(pad, y, innerW, titleH);
                    group.Rule.SetBounds(pad, y + titleH, innerW, groupRuleH);
                    y += titleH + groupRuleH + StudioUi.S(8, s);
                }
                else if (entry is RowEntry row)
                {
                    int helpH = MeasureWrappedHeight(row.Help.Text, _fonts.Small, innerW, s) + StudioUi.S(2, s);
                    if (row.CheckStyle)
                    {
                        int checkH = StudioUi.S(26, s);
                        row.Editor.SetBounds(pad, y, innerW, checkH);
                        y += checkH + helpGap;
                        row.Help.SetBounds(pad, y, innerW, helpH);
                        y += helpH + rowGap;
                    }
                    else
                    {
                        int ctrlH = Math.Max(StudioUi.S(26, s), row.Editor.PreferredSize.Height);
                        int ew = ReferenceEquals(row.Editor, _alignmentCombo)
                            ? StudioUi.S(270, s)
                            : editorW;
                        ew = Math.Min(ew, Math.Max(StudioUi.S(140, s), innerW / 2));
                        int labelW = Math.Max(StudioUi.S(100, s), innerW - ew - StudioUi.S(12, s));

                        row.Label!.SetBounds(pad, y, labelW, ctrlH);
                        row.Editor.SetBounds(pad + innerW - ew, y, ew, ctrlH);
                        y += ctrlH + helpGap;
                        row.Help.SetBounds(pad, y, innerW, helpH);
                        y += helpH + rowGap;
                    }
                }
            }

            y += StudioUi.S(10, s);
            _stack.Size = new Size(stackW, y);
            _scroll.AutoScrollMinSize = new Size(0, y);
            _stack.Location = _scroll.AutoScrollPosition;
        }
        finally
        {
            _stack.ResumeLayout(true);
        }
    }

    private static int MeasureWrappedHeight(string text, Font font, int width, float scale)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        Size measured = TextRenderer.MeasureText(
            text,
            font,
            new Size(Math.Max(20, width), 1000),
            TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
        return Math.Max(StudioUi.S(14, scale), measured.Height);
    }

    private void UpdateFooterTooltip()
    {
        _toolTip.SetToolTip(_statusLabel, _statusLabel.Text);
    }

    private sealed record OptionItem<T>(T Value, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed class GroupEntry(Label title, Panel rule)
    {
        public Label Title { get; } = title;
        public Panel Rule { get; } = rule;
    }

    private sealed class RowEntry(Label? label, Control editor, Label help, bool checkStyle)
    {
        public Label? Label { get; } = label;
        public Control Editor { get; } = editor;
        public Label Help { get; } = help;
        public bool CheckStyle { get; } = checkStyle;
    }

    /// <summary>
    /// Gradient dialog header with title and wrapped explanatory subtitle.
    /// </summary>
    private sealed class DialogHeader : Control
    {
        private readonly UiTheme _theme;
        private readonly UiFontSet _fonts;
        private readonly Font _titleFont;
        private readonly string _title;
        private readonly string _subtitle;

        public DialogHeader(UiTheme theme, UiFontSet fonts, string title, string subtitle)
        {
            _theme = theme;
            _fonts = fonts;
            _title = title;
            _subtitle = subtitle;
            _titleFont = StudioUi.CreateFont("Segoe UI", 11.5f, FontStyle.Bold);

            SetStyle(
                ControlStyles.UserPaint |
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw,
                true);
            BackColor = theme.CardBack;
            TabStop = false;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            float s = DeviceDpi / 96f;
            g.Clear(_theme.CardBack);

            using (var gradient = new LinearGradientBrush(
                new Rectangle(0, 0, Math.Max(2, Width), Math.Max(2, Height)),
                UiTheme.Blend(_theme.CardBack, _theme.Accent, 0.10),
                _theme.CardBack,
                LinearGradientMode.Horizontal))
            {
                g.FillRectangle(gradient, ClientRectangle);
            }

            using (var accent = new SolidBrush(_theme.Accent))
            {
                g.FillRectangle(accent, 0, 0, Math.Max(3, StudioUi.S(3, s)), Height);
            }

            using (var bottom = new Pen(_theme.CardBorder, 1f))
            {
                g.DrawLine(bottom, 0, Height - 1, Width, Height - 1);
            }

            int x = StudioUi.S(18, s);
            int w = Math.Max(20, Width - StudioUi.S(36, s));
            int titleY = StudioUi.S(11, s);
            int titleH = StudioUi.S(24, s);
            TextRenderer.DrawText(
                g,
                _title,
                _titleFont,
                new Rectangle(x, titleY, w, titleH),
                _theme.TextPrimary,
                TextFormatFlags.Left |
                TextFormatFlags.VerticalCenter |
                TextFormatFlags.SingleLine |
                TextFormatFlags.EndEllipsis |
                TextFormatFlags.NoPrefix);

            int subY = titleY + titleH + StudioUi.S(2, s);
            int subH = Math.Max(12, Height - subY - StudioUi.S(8, s));
            TextRenderer.DrawText(
                g,
                _subtitle,
                _fonts.Small,
                new Rectangle(x, subY, w, subH),
                _theme.TextMuted,
                TextFormatFlags.Left |
                TextFormatFlags.Top |
                TextFormatFlags.WordBreak |
                TextFormatFlags.EndEllipsis |
                TextFormatFlags.NoPrefix);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _titleFont.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
