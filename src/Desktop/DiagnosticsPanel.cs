using System.Drawing.Drawing2D;
using System.Globalization;
using System.Windows.Forms;

namespace SuperDecoder;

/// <summary>
/// Live diagnostics strip for the desktop studio: 256-bin spectrum display,
/// SSTV/WEFAX timing recovery status, CW carrier telemetry and classifier ranking.
/// </summary>
internal sealed class DiagnosticsPanel : Control
{
    private UiTheme _theme = StudioUi.CreateDarkTheme();
    private UiFontSet? _fonts;
    private UiLanguage _lang = UiLanguage.En;
    private Diagnostics _diagnostics = Diagnostics.Empty;
    private Mode _mode = Mode.Auto;
    private PointF[] _spectrumPoints = Array.Empty<PointF>();

    public DiagnosticsPanel()
    {
        SetStyle(
            ControlStyles.UserPaint |
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw,
            true);
        TabStop = false;
        BackColor = _theme.BaseBack;
        AccessibleName = "Diagnostics";
    }

    public void ApplyThemeAndLanguage(UiTheme theme, UiFontSet fonts, UiLanguage lang)
    {
        _theme = theme;
        _fonts = fonts;
        _lang = lang;
        BackColor = theme.BaseBack;
        Invalidate();
    }

    public void UpdateDiagnostics(Diagnostics diagnostics, Mode mode)
    {
        _diagnostics = diagnostics ?? Diagnostics.Empty;
        _mode = mode;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(_theme.BaseBack);

        float s = DeviceDpi / 96f;
        var card = new RectangleF(0.5f, 0.5f, Math.Max(4f, Width - 1.5f), Math.Max(4f, Height - 1.5f));
        StudioUi.FillRoundedCard(g, card, _theme.CardBack, StudioUi.ElevatedBorder(_theme), 7f * s);

        Font small = _fonts?.Small ?? Font;
        Font smallBold = _fonts?.SmallBold ?? Font;
        Font mono = _fonts?.MonoSmall ?? Font;

        int pad = StudioUi.S(12, s);
        int x = pad;
        int y = StudioUi.S(8, s);
        int innerW = Math.Max(20, Width - pad * 2);
        int headerH = StudioUi.S(20, s);

        // Accent bar + section title.
        int barW = Math.Max(3, StudioUi.S(3, s));
        using (var accentBrush = new SolidBrush(_theme.Accent))
        {
            g.FillRectangle(accentBrush, x, y + StudioUi.S(3, s), barW, Math.Max(8, headerH - StudioUi.S(6, s)));
        }

        string title = UiStrings.Pick(_lang, "SIGNAL DIAGNOSTICS", "实时信号诊断");
        TextRenderer.DrawText(
            g,
            title,
            smallBold,
            new Rectangle(x + barW + StudioUi.S(7, s), y, Math.Max(40, innerW / 2), headerH),
            _theme.TextPrimary,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);

        // Active mode pill on the right.
        string modeName = UiStrings.ModeShortName(_mode, _lang);
        string modeBadge = UiStrings.Pick(_lang, "MODE · ", "模式 · ") + modeName;
        Size badgeSize = TextRenderer.MeasureText(
            g,
            modeBadge,
            smallBold,
            new Size(Math.Max(60, innerW / 2), headerH),
            TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
        int pillW = Math.Min(Math.Max(60, innerW / 2), badgeSize.Width + StudioUi.S(14, s));
        int pillH = StudioUi.S(18, s);
        var pillRect = new RectangleF(
            x + innerW - pillW,
            y + (headerH - pillH) * 0.5f,
            pillW,
            pillH);
        bool isActiveMode = _mode != Mode.Auto;
        StudioUi.FillPill(
            g,
            pillRect,
            isActiveMode ? _theme.AccentSoft : _theme.InputBack,
            isActiveMode ? _theme.Accent : _theme.CardBorder);
        TextRenderer.DrawText(
            g,
            modeBadge,
            smallBold,
            Rectangle.Round(pillRect),
            isActiveMode ? _theme.Accent : _theme.TextMuted,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);

        int contentY = y + headerH + StudioUi.S(6, s);
        int contentH = Math.Max(40, Height - contentY - pad);

        // Left: 0..6 kHz spectrum analyzer.
        int gap = StudioUi.S(12, s);
        int leftW = Math.Max(StudioUi.S(150, s), (int)((innerW - gap) * 0.50f));
        var plotRect = new Rectangle(x, contentY, leftW, contentH);
        DrawSpectrum(g, plotRect, s, small, mono);

        // Right: structured timing / CW / classifier telemetry.
        int rightX = x + leftW + gap;
        int rightW = Math.Max(StudioUi.S(100, s), innerW - leftW - gap);
        DrawTextDiagnostics(g, new Rectangle(rightX, contentY, rightW, contentH), s, small, smallBold, mono);
    }

    private void DrawSpectrum(Graphics g, Rectangle rect, float s, Font font, Font mono)
    {
        var outerF = new RectangleF(rect.X + 0.5f, rect.Y + 0.5f, Math.Max(4f, rect.Width - 1f), Math.Max(4f, rect.Height - 1f));
        StudioUi.FillRoundedCard(g, outerF, _theme.ScopeBack, _theme.CardBorder, 5f * s);

        float[] spectrum = _diagnostics.Spectrum;
        if (spectrum is null || spectrum.Length < 2)
        {
            string emptyMsg = ModeRules.IsTv(_mode)
                ? UiStrings.Pick(_lang, "Wideband TV baseband / IQ input", "宽带电视基带 / IQ 输入")
                : UiStrings.Pick(_lang, "Waiting for RF spectrum...", "等待信号频谱...");
            TextRenderer.DrawText(
                g,
                emptyMsg,
                font,
                rect,
                _theme.TextMuted,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
            return;
        }

        const float minDb = -120f;
        const float maxDb = -10f;
        int axisH = StudioUi.S(16, s);
        float padX = 6f * s;
        float padTop = 6f * s;
        var plot = new RectangleF(
            rect.X + padX,
            rect.Y + padTop,
            Math.Max(4f, rect.Width - padX * 2f),
            Math.Max(8f, rect.Height - padTop - axisH - 2f * s));

        using (var grid = new Pen(_theme.ScopeGrid, 1f))
        {
            for (int i = 1; i < 4; i++)
            {
                float gx = plot.X + plot.Width * i / 4f;
                g.DrawLine(grid, gx, plot.Y, gx, plot.Bottom);
            }

            for (int i = 1; i < 3; i++)
            {
                float gy = plot.Y + plot.Height * i / 3f;
                g.DrawLine(grid, plot.X, gy, plot.Right, gy);
            }
        }

        if (_spectrumPoints.Length != spectrum.Length)
        {
            _spectrumPoints = new PointF[spectrum.Length];
        }

        PointF[] points = _spectrumPoints;
        float peakDb = minDb;
        int peakIndex = 0;
        for (int i = 0; i < spectrum.Length; i++)
        {
            float db = spectrum[i];
            if (!float.IsFinite(db)) db = minDb;
            if (db > peakDb)
            {
                peakDb = db;
                peakIndex = i;
            }

            float norm = Math.Clamp((db - minDb) / (maxDb - minDb), 0f, 1f);
            float px = plot.X + plot.Width * i / Math.Max(1, spectrum.Length - 1);
            float py = plot.Bottom - norm * plot.Height;
            points[i] = new PointF(px, py);
        }

        using (var fillPath = new GraphicsPath())
        {
            fillPath.AddLines(points);
            fillPath.AddLine(points[^1].X, plot.Bottom, points[0].X, plot.Bottom);
            fillPath.CloseFigure();
            using var fillBrush = new LinearGradientBrush(
                new RectangleF(plot.X, plot.Y, Math.Max(1f, plot.Width), Math.Max(1f, plot.Height)),
                Color.FromArgb(95, _theme.Accent),
                Color.FromArgb(8, _theme.Accent),
                LinearGradientMode.Vertical);
            g.FillPath(fillBrush, fillPath);
        }

        using (var linePen = new Pen(_theme.AccentHover, Math.Max(1.2f, 1.5f * s)))
        {
            g.DrawLines(linePen, points);
        }

        // Subtle peak frequency readout badge when signal rises above noise floor.
        if (peakDb > -112f && plot.Width >= 120f * s)
        {
            float peakKhz = 6f * peakIndex / Math.Max(1, spectrum.Length - 1);
            string peakText = string.Create(
                CultureInfo.InvariantCulture,
                $"{UiStrings.Pick(_lang, "Peak", "峰值")} {peakKhz:0.00} kHz · {peakDb:0} dB");
            Size pkSize = TextRenderer.MeasureText(g, peakText, mono, new Size((int)plot.Width, 20), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
            int pkW = Math.Min((int)plot.Width - StudioUi.S(6, s), pkSize.Width + StudioUi.S(10, s));
            int pkH = StudioUi.S(16, s);
            var pkRect = new RectangleF(plot.Right - pkW - 2f * s, plot.Y + 2f * s, pkW, pkH);
            StudioUi.FillPill(g, pkRect, Color.FromArgb(185, _theme.BaseBack), Color.FromArgb(90, _theme.Accent));
            TextRenderer.DrawText(
                g,
                peakText,
                mono,
                Rectangle.Round(pkRect),
                _theme.TextPrimary,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
        }

        // Frequency axis ticks: 0, 1.5k, 3k, 4.5k, 6k.
        int tickY = (int)plot.Bottom + StudioUi.S(2, s);
        for (int i = 0; i <= 4; i++)
        {
            float khz = i * 1.5f;
            string label = i == 0 ? "0" : string.Create(CultureInfo.InvariantCulture, $"{khz:0.#}k");
            float tx = plot.X + plot.Width * i / 4f;
            int tickW = StudioUi.S(34, s);
            int tickX = i == 0
                ? (int)plot.X
                : (i == 4 ? (int)(plot.Right - tickW) : (int)(tx - tickW * 0.5f));
            TextFormatFlags align = i == 0
                ? TextFormatFlags.Left
                : (i == 4 ? TextFormatFlags.Right : TextFormatFlags.HorizontalCenter);
            TextRenderer.DrawText(
                g,
                label,
                font,
                new Rectangle(tickX, tickY, tickW, axisH),
                _theme.TextMuted,
                align | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
        }
    }

    private void DrawTextDiagnostics(Graphics g, Rectangle rect, float s, Font small, Font smallBold, Font mono)
    {
        int lineH = StudioUi.S(17, s);
        int y = rect.Y;
        int x = rect.X;
        int w = rect.Width;

        Diagnostics d = _diagnostics;
        Mode activeMode = _mode != Mode.Auto ? _mode : d.TrackedMode;

        // 1. Mode-aware primary status / timing recovery section.
        bool hasTiming = d.TrackedMode != Mode.Auto || d.DriftPpm != 0.0 || d.Locked;
        bool drewCwInPrimary = false;

        if (ModeRules.IsTv(activeMode))
        {
            string tvTitle = UiStrings.Pick(_lang, "ANALOG TV", "模拟电视");
            bool tvActive = hasTiming && ModeRules.IsTv(d.TrackedMode);
            string stateText = d.Locked
                ? UiStrings.Pick(_lang, "LOCKED", "已锁定")
                : (tvActive ? UiStrings.Pick(_lang, "TRACKING", "跟踪中") : UiStrings.Pick(_lang, "WIDEBAND", "宽带"));
            Color stateFg = d.Locked ? _theme.LiveGreen : (tvActive ? _theme.WarningAmber : _theme.Accent);
            Color stateBg = d.Locked ? _theme.LiveGreenSoft : (tvActive ? _theme.WarningSoft : _theme.AccentSoft);

            DrawSectionHeaderWithBadge(g, x, y, w, lineH, s, tvTitle, stateText, stateFg, stateBg, smallBold);
            y += lineH + StudioUi.S(2, s);

            if (tvActive)
            {
                string syncText = d.Locked
                    ? UiStrings.Pick(_lang, "H/V sync locked", "行场同步已锁定")
                    : UiStrings.Pick(_lang, "Tracking H/V sync", "跟踪行场同步");
                string tvLine = d.DriftPpm != 0.0
                    ? string.Create(CultureInfo.InvariantCulture, $"{UiStrings.ModeShortName(d.TrackedMode, _lang)}  ·  {d.DriftPpm:+0;-0;0} ppm  ·  {syncText}")
                    : $"{UiStrings.ModeShortName(d.TrackedMode, _lang)}  ·  {syncText}";
                TextRenderer.DrawText(
                    g,
                    tvLine,
                    mono,
                    new Rectangle(x, y, w, lineH),
                    _theme.TextPrimary,
                    TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.VerticalCenter);
                y += lineH + StudioUi.S(3, s);
            }

            if (y + lineH <= rect.Bottom)
            {
                string tvHint = UiStrings.Pick(
                    _lang,
                    "Wideband center IQ (1–12 MS/s) or composite baseband",
                    "需宽带中心 IQ（1–12 MS/s）或复合视频基带");
                y += DrawWrappedHint(g, tvHint, small, x, y, w, lineH, rect.Bottom) + StudioUi.S(6, s);
            }
        }
        else if (activeMode is Mode.Ft8 or Mode.Ft4)
        {
            bool isFt8 = activeMode == Mode.Ft8;
            string ftTitle = isFt8
                ? UiStrings.Pick(_lang, "FT8 DECODER", "FT8 解码")
                : UiStrings.Pick(_lang, "FT4 DECODER", "FT4 解码");
            string ftBadge = isFt8 ? "USB · 15s" : "USB · 7.5s";

            DrawSectionHeaderWithBadge(g, x, y, w, lineH, s, ftTitle, ftBadge, _theme.Accent, _theme.AccentSoft, smallBold);
            y += lineH + StudioUi.S(2, s);

            string ftHint = isFt8
                ? UiStrings.Pick(_lang, "15 s UTC slots · tune USB (200–3000 Hz audio)", "15 秒 UTC 时隙 · 请用 USB 模式（200–3000 Hz 音频）")
                : UiStrings.Pick(_lang, "7.5 s UTC slots · tune USB (200–3000 Hz audio)", "7.5 秒 UTC 时隙 · 请用 USB 模式（200–3000 Hz 音频）");
            y += DrawWrappedHint(g, ftHint, small, x, y, w, lineH, rect.Bottom) + StudioUi.S(6, s);
        }
        else if (activeMode == Mode.CW)
        {
            drewCwInPrimary = true;
            bool hasCw = d.PitchHz > 0.0 || d.Wpm > 0.0;
            string cwHeader = UiStrings.Pick(_lang, "CW DECODER", "CW 解码");
            string stateText = hasCw
                ? (d.Locked ? UiStrings.Pick(_lang, "LOCKED", "已锁定") : UiStrings.Pick(_lang, "TRACKING", "跟踪中"))
                : UiStrings.Pick(_lang, "LISTENING", "监听中");
            Color stateFg = hasCw ? (d.Locked ? _theme.LiveGreen : _theme.Accent) : _theme.TextMuted;
            Color stateBg = hasCw ? (d.Locked ? _theme.LiveGreenSoft : _theme.AccentSoft) : _theme.InputBack;

            DrawSectionHeaderWithBadge(g, x, y, w, lineH, s, cwHeader, stateText, stateFg, stateBg, smallBold);
            y += lineH + StudioUi.S(2, s);

            if (hasCw)
            {
                string cwLine = string.Create(
                    CultureInfo.InvariantCulture,
                    $"CW  ·  {d.Wpm:0.0} WPM  ·  {d.PitchHz:0} Hz  ·  SNR {d.SnrDb:0.0} dB");
                TextRenderer.DrawText(
                    g,
                    cwLine,
                    mono,
                    new Rectangle(x, y, w, lineH),
                    _theme.TextPrimary,
                    TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.VerticalCenter);
                y += lineH + StudioUi.S(6, s);
            }
            else
            {
                string cwHint = UiStrings.Pick(
                    _lang,
                    "Listening for CW tone (250–1400 Hz, 5–50 WPM)",
                    "正在监听 CW 音调（250–1400 Hz，5–50 WPM）");
                y += DrawWrappedHint(g, cwHint, small, x, y, w, lineH, rect.Bottom) + StudioUi.S(6, s);
            }
        }
        else if (TryGetNonImageModeInfo(activeMode, out string modeTitle, out string modeBadge, out Color badgeFg, out Color badgeBg, out string modeHint))
        {
            DrawSectionHeaderWithBadge(g, x, y, w, lineH, s, modeTitle, modeBadge, badgeFg, badgeBg, smallBold);
            y += lineH + StudioUi.S(2, s);
            y += DrawWrappedHint(g, modeHint, small, x, y, w, lineH, rect.Bottom) + StudioUi.S(6, s);
        }
        else
        {
            string alignTitle = UiStrings.Pick(_lang, "TIMING RECOVERY", "时序恢复");
            string stateText = hasTiming
                ? (d.Locked ? UiStrings.Pick(_lang, "LOCKED", "已锁定") : UiStrings.Pick(_lang, "SEARCHING", "搜索中"))
                : (_mode == Mode.Auto ? UiStrings.Pick(_lang, "SCANNING", "监听中") : UiStrings.Pick(_lang, "IDLE", "待机"));
            Color stateFg = hasTiming ? (d.Locked ? _theme.LiveGreen : _theme.WarningAmber) : _theme.TextMuted;
            Color stateBg = hasTiming ? (d.Locked ? _theme.LiveGreenSoft : _theme.WarningSoft) : _theme.InputBack;

            DrawSectionHeaderWithBadge(g, x, y, w, lineH, s, alignTitle, stateText, stateFg, stateBg, smallBold);
            y += lineH + StudioUi.S(2, s);

            if (hasTiming)
            {
                string alignLine = d.TrackedMode == Mode.CW
                    ? string.Create(
                        CultureInfo.InvariantCulture,
                        $"CW  ·  {d.Wpm:0.0} WPM  ·  {d.PitchHz:0} Hz  ·  SNR {d.SnrDb:0.0} dB")
                    : string.Create(
                        CultureInfo.InvariantCulture,
                        $"{UiStrings.ModeShortName(d.TrackedMode, _lang)}  ·  {d.DriftPpm:+0;-0;0} ppm  ·  {d.ErrorMs:+0.0;-0.0;0.0} ms  ·  {UiStrings.Pick(_lang, "Miss", "丢行")} {d.Missed}");
                drewCwInPrimary = d.TrackedMode == Mode.CW;
                TextRenderer.DrawText(
                    g,
                    alignLine,
                    mono,
                    new Rectangle(x, y, w, lineH),
                    _theme.TextPrimary,
                    TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.VerticalCenter);
                y += lineH + StudioUi.S(6, s);
            }
            else
            {
                string waitHint = _mode == Mode.Auto
                    ? UiStrings.Pick(_lang, "Scanning audio for SSTV, Fax, CW, RTTY, PSK, AX.25...", "正在监听识别 SSTV、传真、CW、RTTY、PSK、AX.25...")
                    : UiStrings.Pick(_lang, "Awaiting image sync / VIS header...", "等待图像同步 / VIS 起始头...");
                y += DrawWrappedHint(g, waitHint, small, x, y, w, lineH, rect.Bottom) + StudioUi.S(6, s);
            }
        }

        // 2. CW carrier telemetry (only when not already shown in section 1).
        if (!drewCwInPrimary && ShouldShowCwTelemetry(d) && y + lineH * 2 <= rect.Bottom)
        {
            string cwTitle = UiStrings.Pick(_lang, "CW CARRIER", "CW 载波");
            TextRenderer.DrawText(
                g,
                cwTitle,
                smallBold,
                new Rectangle(x, y, w, lineH),
                _theme.TextMuted,
                TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter);
            y += lineH;

            string cwLine = string.Create(
                CultureInfo.InvariantCulture,
                $"{d.PitchHz:0} Hz  ·  {d.Wpm:0.0} WPM  ·  SNR {d.SnrDb:0.0} dB");
            TextRenderer.DrawText(
                g,
                cwLine,
                mono,
                new Rectangle(x, y, w, lineH),
                _theme.TextPrimary,
                TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.VerticalCenter);
            y += lineH + StudioUi.S(6, s);
        }

        // 3. Classifier signal family ranking.
        if (d.Candidates is { Length: > 0 } && y + lineH * 2 <= rect.Bottom)
        {
            string candTitle = UiStrings.Pick(_lang, "SIGNAL FAMILY RANKING", "信号族置信度");
            TextRenderer.DrawText(
                g,
                candTitle,
                smallBold,
                new Rectangle(x, y, w, lineH),
                _theme.TextMuted,
                TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter);
            y += lineH + StudioUi.S(2, s);

            int rowH = StudioUi.S(16, s);
            int rows = Math.Min(4, Math.Max(0, (rect.Bottom - y) / rowH));
            int labelW = StudioUi.S(52, s);
            int scoreW = StudioUi.S(38, s);
            int barX = x + labelW;
            int barW = Math.Max(16, w - labelW - scoreW - StudioUi.S(6, s));

            for (int i = 0; i < rows && i < d.Candidates.Length; i++)
            {
                Candidate candidate = d.Candidates[i];
                double score = double.IsFinite(candidate.Score) ? Math.Clamp(candidate.Score, 0.0, 1.0) : 0.0;

                TextRenderer.DrawText(
                    g,
                    candidate.Name,
                    i == 0 ? smallBold : small,
                    new Rectangle(x, y, labelW - StudioUi.S(4, s), rowH),
                    i == 0 ? _theme.TextPrimary : _theme.TextMuted,
                    TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.VerticalCenter);

                float barH = Math.Max(5f, rowH - 8f * s);
                var barRect = new RectangleF(barX, y + (rowH - barH) * 0.5f, barW, barH);
                using (GraphicsPath trackPath = UiTheme.CreateRoundedRect(barRect, barH * 0.5f))
                using (var trackBrush = new SolidBrush(_theme.InputBack))
                {
                    g.FillPath(trackBrush, trackPath);
                }

                float fillW = (float)(barRect.Width * score);
                if (fillW >= 2f)
                {
                    var fillRect = new RectangleF(barRect.X, barRect.Y, Math.Min(barRect.Width, fillW), barRect.Height);
                    using GraphicsPath fillPath = UiTheme.CreateRoundedRect(fillRect, barH * 0.5f);
                    Color fillColor = i == 0 ? _theme.Accent : UiTheme.Blend(_theme.Accent, _theme.TextMuted, 0.45);
                    using var fillBrush = new SolidBrush(fillColor);
                    g.FillPath(fillBrush, fillPath);
                }

                string scoreText = string.Create(CultureInfo.InvariantCulture, $"{score * 100.0:0}%");
                TextRenderer.DrawText(
                    g,
                    scoreText,
                    mono,
                    new Rectangle(barX + barW + StudioUi.S(4, s), y, scoreW, rowH),
                    i == 0 ? _theme.TextPrimary : _theme.TextMuted,
                    TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.Right | TextFormatFlags.VerticalCenter);

                y += rowH;
                if (y + rowH > rect.Bottom) break;
            }
        }
    }

    private int DrawWrappedHint(Graphics g, string text, Font font, int x, int y, int w, int lineH, int maxBottom)
    {
        int availH = Math.Max(lineH, maxBottom - y);
        int maxH = Math.Min(lineH * 2, availH);
        Size measured = TextRenderer.MeasureText(
            g,
            text,
            font,
            new Size(Math.Max(20, w), maxH),
            TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
        int drawH = Math.Clamp(measured.Height, lineH, maxH);
        TextRenderer.DrawText(
            g,
            text,
            font,
            new Rectangle(x, y, w, drawH),
            _theme.TextMuted,
            TextFormatFlags.NoPrefix | TextFormatFlags.WordBreak | TextFormatFlags.EndEllipsis);
        return drawH;
    }

    private bool TryGetNonImageModeInfo(
        Mode mode,
        out string title,
        out string badge,
        out Color badgeFg,
        out Color badgeBg,
        out string hint)
    {
        switch (mode)
        {
            case Mode.Rtty45:
            case Mode.Rtty50:
            case Mode.Rtty75:
            case Mode.RttyAuto:
                title = UiStrings.Pick(_lang, "RTTY DECODER", "RTTY 解码");
                badge = "FSK";
                badgeFg = _theme.Accent;
                badgeBg = _theme.AccentSoft;
                hint = UiStrings.Pick(
                    _lang,
                    "Listening for FSK mark/space (170/450/850 Hz shift)",
                    "正在监听 FSK 移频信号（170/450/850 Hz 移频）");
                return true;

            case Mode.Bpsk31:
            case Mode.Bpsk63:
            case Mode.Bpsk125:
            case Mode.Bpsk250:
            case Mode.BpskAuto:
                title = UiStrings.Pick(_lang, "PSK DECODER", "PSK 解码");
                badge = "BPSK";
                badgeFg = _theme.Accent;
                badgeBg = _theme.AccentSoft;
                hint = UiStrings.Pick(
                    _lang,
                    "Listening for BPSK carrier (center ~1000 Hz)",
                    "正在监听 BPSK 载波（中心约 1000 Hz）");
                return true;

            case Mode.Navtex:
                title = UiStrings.Pick(_lang, "NAVTEX · SITOR-B", "NAVTEX 海事电传");
                badge = "CCIR 476";
                badgeFg = _theme.Accent;
                badgeBg = _theme.AccentSoft;
                hint = UiStrings.Pick(
                    _lang,
                    "Listening for 100 Bd 170 Hz FSK at 1615 / 1785 Hz",
                    "正在监听 1615 / 1785 Hz、100 波特、170 Hz FSK");
                return true;

            case Mode.Ax25:
                title = UiStrings.Pick(_lang, "PACKET · AX.25", "分组 · AX.25");
                badge = "AFSK 1200";
                badgeFg = _theme.Accent;
                badgeBg = _theme.AccentSoft;
                hint = UiStrings.Pick(
                    _lang,
                    "Listening for Bell 202 AFSK 1200 frames (1200/2200 Hz)",
                    "正在监听 Bell 202 AFSK 1200 数据帧（1200/2200 Hz）");
                return true;

            case Mode.Dtmf:
                title = UiStrings.Pick(_lang, "DTMF DECODER", "DTMF 解码");
                badge = UiStrings.Pick(_lang, "DUAL-TONE", "双音");
                badgeFg = _theme.Accent;
                badgeBg = _theme.AccentSoft;
                hint = UiStrings.Pick(
                    _lang,
                    "Listening for dual-tone keypad digits (0–9, A–D, *, #)",
                    "正在监听双音多频按键音（0–9、A–D、*、#）");
                return true;

            case Mode.LiveDigitalTv:
                title = UiStrings.Pick(_lang, "DIGITAL TV", "数字电视");
                badge = UiStrings.Pick(_lang, "UNSUPPORTED", "不支持");
                badgeFg = _theme.WarningAmber;
                badgeBg = _theme.WarningSoft;
                hint = UiStrings.Pick(
                    _lang,
                    "Digital TV broadcasting is not supported",
                    "暂不支持数字电视广播解码");
                return true;

            default:
                title = string.Empty;
                badge = string.Empty;
                badgeFg = _theme.TextMuted;
                badgeBg = _theme.InputBack;
                hint = string.Empty;
                return false;
        }
    }

    private void DrawSectionHeaderWithBadge(
        Graphics g,
        int x,
        int y,
        int w,
        int h,
        float s,
        string title,
        string badge,
        Color badgeFg,
        Color badgeBg,
        Font font)
    {
        Size badgeSize = TextRenderer.MeasureText(
            g,
            badge,
            font,
            new Size(Math.Max(40, w / 2), h),
            TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
        int pillW = Math.Min(Math.Max(40, w / 2), badgeSize.Width + StudioUi.S(12, s));
        int pillH = Math.Max(StudioUi.S(15, s), h - StudioUi.S(2, s));
        var pillRect = new RectangleF(x + w - pillW, y + (h - pillH) * 0.5f, pillW, pillH);

        TextRenderer.DrawText(
            g,
            title,
            font,
            new Rectangle(x, y, Math.Max(20, w - pillW - StudioUi.S(6, s)), h),
            _theme.TextMuted,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);

        StudioUi.FillPill(g, pillRect, badgeBg, Color.FromArgb(140, badgeFg));
        TextRenderer.DrawText(
            g,
            badge,
            font,
            Rectangle.Round(pillRect),
            badgeFg,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
    }

    private bool ShouldShowCwTelemetry(Diagnostics d)
    {
        if (d.PitchHz <= 0.0 && d.Wpm <= 0.0)
        {
            return false;
        }

        if (_mode == Mode.CW)
        {
            return true;
        }

        if (_mode != Mode.Auto)
        {
            return false;
        }

        if (d.TrackedMode != Mode.Auto && d.TrackedMode != Mode.CW)
        {
            return false;
        }

        if (d.Candidates is not { Length: > 0 })
        {
            return false;
        }

        const double minStrongCwScore = 0.60;
        Candidate best = d.Candidates[0];
        double bestScore = double.IsFinite(best.Score) ? best.Score : 0.0;
        for (int i = 1; i < d.Candidates.Length; i++)
        {
            double score = double.IsFinite(d.Candidates[i].Score) ? d.Candidates[i].Score : 0.0;
            if (score > bestScore)
            {
                best = d.Candidates[i];
                bestScore = score;
            }
        }

        return bestScore >= minStrongCwScore && IsCwCandidate(best.Name);
    }

    private static bool IsCwCandidate(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        string trimmed = name.Trim();
        return string.Equals(trimmed, "CW", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("CW ", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("CW·", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("CW/", StringComparison.OrdinalIgnoreCase);
    }
}
