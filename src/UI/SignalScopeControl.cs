using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Windows.Forms;

namespace SuperDecoder;

/// <summary>
/// Custom-drawn double-buffered RF waveform scope, peak-hold level meter, progress bar, and telemetry header.
/// Engineered for zero per-frame allocations on the 5-10 fps UI poll timer.
/// </summary>
internal sealed class SignalScopeControl : Control
{
    private UiTheme _theme = UiTheme.FromHost(SystemColors.Control, SystemColors.ControlText);
    private UiFontSet? _fonts;
    private UiLanguage _lang = UiLanguage.En;
    private Snapshot _snapshot = CreateEmptySnapshot();

    private double _peakNormalized;
    private int _peakHoldFrames;
    private PointF[] _tracePoints = Array.Empty<PointF>();
    private PointF[] _envelopePoints = Array.Empty<PointF>();

    public SignalScopeControl()
    {
        SetStyle(
            ControlStyles.UserPaint |
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw,
            true);
        TabStop = false;
    }

    public static Snapshot CreateEmptySnapshot() =>
        new(
            Frequency: 0,
            Detector: string.Empty,
            Source: string.Empty,
            Mode: Mode.Auto,
            Confidence: 0.0,
            Text: string.Empty,
            Argb: null,
            Width: 0,
            Height: 0,
            Drops: 0,
            Level: 0.0,
            Progress: 0.0,
            Error: null,
            Importing: false,
            Running: false,
            Wave: Array.Empty<float>());

    public int PreferredLogicalHeight => 160;

    public void ApplyThemeAndLanguage(UiTheme theme, UiFontSet fonts, UiLanguage lang)
    {
        _theme = theme;
        _fonts = fonts;
        _lang = lang;
        BackColor = theme.CardBack;
        ForeColor = theme.TextPrimary;
        Invalidate();
    }

    public void UpdateSnapshot(Snapshot snapshot)
    {
        _snapshot = snapshot;

        double norm = UiStrings.LinearToMeterNormalized(snapshot.Level);
        if (norm >= _peakNormalized)
        {
            _peakNormalized = norm;
            _peakHoldFrames = 6; // Hold peak ~0.75s at 8 fps before smooth decay
        }
        else if (_peakHoldFrames > 0)
        {
            _peakHoldFrames--;
        }
        else
        {
            _peakNormalized = Math.Max(norm, _peakNormalized - 0.045);
        }

        Invalidate();
    }

    public string BuildTelemetryTooltip()
    {
        Snapshot s = _snapshot;
        string freq = UiStrings.FormatExactHz(s.Frequency);
        string src = string.IsNullOrWhiteSpace(s.Source) ? "—" : s.Source;
        string det = string.IsNullOrWhiteSpace(s.Detector) ? "—" : s.Detector;
        string mode = UiStrings.ModeDisplayName(s.Mode, _lang);
        double conf = double.IsFinite(s.Confidence) ? Math.Clamp(s.Confidence, 0.0, 1.0) : 0.0;
        double lin = double.IsFinite(s.Level) ? Math.Max(0.0, s.Level) : 0.0;
        double prog = double.IsFinite(s.Progress) ? Math.Clamp(s.Progress, 0.0, 1.0) : 0.0;

        if (UiStrings.IsZh(_lang))
        {
            return string.Create(
                CultureInfo.InvariantCulture,
                $"频率: {freq}\n信号源: {src} | 检波: {det}\n模式: {mode} ({conf:P0})\n线性电平: {lin:F4} ({UiStrings.FormatLevelReadout(lin)})\n进度: {prog:P0} | 丢帧: {s.Drops:N0}");
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"Frequency: {freq}\nSource: {src} | Detector: {det}\nMode: {mode} ({conf:P0})\nLinear Level: {lin:F4} ({UiStrings.FormatLevelReadout(lin)})\nProgress: {prog:P0} | Drops: {s.Drops:N0}");
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Parent?.BackColor ?? _theme.BaseBack);

        float scale = DeviceDpi / 96f;
        float pad = 8f * scale;
        float radius = 6f * scale;
        var cardRect = new RectangleF(0.5f, 0.5f, Math.Max(4f, Width - 1.5f), Math.Max(4f, Height - 1.5f));

        using (GraphicsPath cardPath = UiTheme.CreateRoundedRect(cardRect, radius))
        {
            using (var cardFill = new SolidBrush(_theme.CardBack))
            {
                g.FillPath(cardFill, cardPath);
            }

            using (var cardBorder = new Pen(_theme.CardBorder, 1f))
            {
                g.DrawPath(cardBorder, cardPath);
            }
        }

        Font fontSmall = _fonts?.Small ?? Font;
        Font fontSmallBold = _fonts?.SmallBold ?? Font;
        Font fontMonoSmall = _fonts?.MonoSmall ?? Font;
        Font fontFreq = _fonts?.Frequency ?? Font;

        float innerX = pad;
        float innerW = Math.Max(20f, Width - pad * 2f);
        float y = 6f * scale;

        // 1. Status badge + Frequency Hz header
        float row1H = 20f * scale;
        DrawStatusAndFrequency(g, innerX, y, innerW, row1H, scale, fontSmallBold, fontFreq);
        y += row1H + 5f * scale;

        // Reserve bottom space for Meter + Progress + Metadata rows
        float meterH = 13f * scale;
        float progressH = 13f * scale;
        float metaH = 19f * scale;
        float gaps = 14f * scale;
        float scopeH = Math.Max(36f * scale, Height - y - meterH - progressH - metaH - gaps - 6f * scale);

        // 2. Waveform oscilloscope viewport
        var scopeRect = new RectangleF(innerX, y, innerW, scopeH);
        DrawWaveformScope(g, scopeRect, scale, fontSmallBold, fontMonoSmall);
        y += scopeH + 5f * scale;

        // 3. Linear-to-dBFS peak-hold level meter
        DrawLevelMeter(g, innerX, y, innerW, meterH, scale, fontSmallBold);
        y += meterH + 4f * scale;

        // 4. Progress 0..1 bar
        DrawProgressBar(g, innerX, y, innerW, progressH, scale, fontSmallBold, fontMonoSmall);
        y += progressH + 5f * scale;

        // 5. Source | Detector | Drops strip
        DrawTelemetryStrip(g, innerX, y, innerW, metaH, scale, fontSmall, fontMonoSmall);
    }

    private void DrawStatusAndFrequency(
        Graphics g,
        float x,
        float y,
        float w,
        float h,
        float scale,
        Font badgeFont,
        Font freqFont)
    {
        Snapshot s = _snapshot;
        string statusText;
        Color dotColor;
        Color pillFill;

        if (!string.IsNullOrWhiteSpace(s.Error))
        {
            statusText = UiStrings.StatusError(_lang);
            dotColor = _theme.DangerRed;
            pillFill = _theme.DangerSoft;
        }
        else if (s.Mode == Mode.LiveDigitalTv)
        {
            statusText = UiStrings.StatusUnsupported(_lang);
            dotColor = _theme.WarningAmber;
            pillFill = _theme.WarningSoft;
        }
        else if (s.Importing)
        {
            statusText = UiStrings.StatusImporting(_lang);
            dotColor = _theme.Accent;
            pillFill = _theme.AccentSoft;
        }
        else if (s.Running)
        {
            statusText = UiStrings.StatusLive(_lang);
            dotColor = _theme.LiveGreen;
            pillFill = _theme.LiveGreenSoft;
        }
        else
        {
            statusText = UiStrings.StatusPaused(_lang);
            dotColor = _theme.WarningAmber;
            pillFill = _theme.WarningSoft;
        }

        Size textSz = TextRenderer.MeasureText(g, statusText, badgeFont, new Size(200, 30), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
        float dotSize = 6.5f * scale;
        float pillW = Math.Min(w * 0.48f, dotSize + textSz.Width + 28f * scale);
        var pillRect = new RectangleF(x, y + 1f * scale, pillW, h - 2f * scale);

        using (GraphicsPath pillPath = UiTheme.CreateRoundedRect(pillRect, (h - 2f * scale) * 0.5f))
        {
            using (var fill = new SolidBrush(pillFill))
            {
                g.FillPath(fill, pillPath);
            }

            using (var border = new Pen(Color.FromArgb(110, dotColor), 1f))
            {
                g.DrawPath(border, pillPath);
            }
        }

        float dotX = pillRect.X + 6f * scale;
        float dotY = pillRect.Y + (pillRect.Height - dotSize) * 0.5f;
        using (var glowBrush = new SolidBrush(Color.FromArgb(65, dotColor)))
        {
            g.FillEllipse(glowBrush, dotX - 1.5f * scale, dotY - 1.5f * scale, dotSize + 3f * scale, dotSize + 3f * scale);
        }

        using (var dotBrush = new SolidBrush(dotColor))
        {
            g.FillEllipse(dotBrush, dotX, dotY, dotSize, dotSize);
        }

        var badgeTextRect = new Rectangle(
            (int)Math.Round(dotX + dotSize + 4f * scale),
            (int)Math.Round(pillRect.Y),
            Math.Max(8, (int)Math.Round(pillRect.Right - (dotX + dotSize + 7f * scale))),
            (int)Math.Round(pillRect.Height));

        TextRenderer.DrawText(
            g,
            statusText,
            badgeFont,
            badgeTextRect,
            dotColor,
            TextFormatFlags.Left |
            TextFormatFlags.VerticalCenter |
            TextFormatFlags.SingleLine |
            TextFormatFlags.EndEllipsis |
            TextFormatFlags.NoPrefix);

        // Frequency readout on the right
        string freqText = UiStrings.FormatFrequency(s.Frequency);
        var freqRect = new Rectangle(
            (int)Math.Round(pillRect.Right + 4f * scale),
            (int)Math.Round(y),
            Math.Max(10, (int)Math.Round(x + w - (pillRect.Right + 4f * scale))),
            (int)Math.Round(h));

        TextRenderer.DrawText(
            g,
            freqText,
            freqFont,
            freqRect,
            s.Frequency > 0 ? _theme.TextPrimary : _theme.TextMuted,
            TextFormatFlags.Right |
            TextFormatFlags.VerticalCenter |
            TextFormatFlags.SingleLine |
            TextFormatFlags.EndEllipsis |
            TextFormatFlags.NoPrefix);
    }

    private void DrawWaveformScope(
        Graphics g,
        RectangleF rect,
        float scale,
        Font overlayFont,
        Font monoFont)
    {
        float radius = 4.5f * scale;
        using (GraphicsPath scopePath = UiTheme.CreateRoundedRect(rect, radius))
        {
            using (var bg = new SolidBrush(_theme.ScopeBack))
            {
                g.FillPath(bg, scopePath);
            }

            using Region oldClip = g.Clip;
            g.SetClip(scopePath, CombineMode.Intersect);
            try
            {
                // Reticle grid lines
                using (var gridPen = new Pen(_theme.ScopeGrid, 1f))
                {
                    float q1 = rect.Y + rect.Height * 0.25f;
                    float q3 = rect.Y + rect.Height * 0.75f;
                    g.DrawLine(gridPen, rect.X, q1, rect.Right, q1);
                    g.DrawLine(gridPen, rect.X, q3, rect.Right, q3);

                    for (int div = 1; div < 4; div++)
                    {
                        float gx = rect.X + rect.Width * (div / 4f);
                        g.DrawLine(gridPen, gx, rect.Y, gx, rect.Bottom);
                    }
                }

                float midY = rect.Y + rect.Height * 0.5f;
                using (var centerPen = new Pen(_theme.ScopeCenterLine, 1f))
                {
                    g.DrawLine(centerPen, rect.X, midY, rect.Right, midY);
                }

                // Waveform trace & envelope
                float[]? wave = _snapshot.Wave;
                if (wave is { Length: > 1 } && rect.Width >= 8f)
                {
                    DrawWaveSamples(g, rect, midY, scale, wave);
                }
            }
            finally
            {
                g.Clip = oldClip;
            }

            using (var border = new Pen(_theme.InputBorder, 1f))
            {
                g.DrawPath(border, scopePath);
            }
        }

        // Top-left active/detected mode & confidence micro-overlay
        Snapshot s = _snapshot;
        string modeOverlay;
        Color modeColor;

        if (s.Mode == Mode.Auto)
        {
            modeOverlay = UiStrings.AutoSearching(_lang);
            modeColor = _theme.TextMuted;
        }
        else if (s.Mode == Mode.LiveDigitalTv)
        {
            modeOverlay = UiStrings.ModeShortName(s.Mode, _lang);
            modeColor = _theme.WarningAmber;
        }
        else
        {
            double conf = double.IsFinite(s.Confidence) ? Math.Clamp(s.Confidence, 0.0, 1.0) : 0.0;
            string shortMode = UiStrings.ModeShortName(s.Mode, _lang);
            modeOverlay = conf >= 0.01
                ? string.Create(CultureInfo.InvariantCulture, $"{shortMode} · {conf * 100.0:F0}%")
                : shortMode;
            modeColor = _theme.LiveGreen;
        }

        DrawScopeCornerPill(
            g,
            modeOverlay,
            overlayFont,
            modeColor,
            rect.X + 4f * scale,
            rect.Y + 3.5f * scale,
            rect.Width * 0.65f,
            alignRight: false,
            scale);

        // Bottom-right dBFS readout
        string dbReadout = UiStrings.FormatLevelReadout(s.Level);
        DrawScopeCornerPill(
            g,
            dbReadout,
            monoFont,
            _theme.TextMuted,
            rect.Right - 4f * scale,
            rect.Bottom - 17f * scale,
            rect.Width * 0.48f,
            alignRight: true,
            scale);
    }

    private void DrawWaveSamples(Graphics g, RectangleF rect, float midY, float scale, float[] wave)
    {
        float stepPx = Math.Max(1.5f, 1.8f * scale);
        int cols = Math.Clamp((int)(rect.Width / stepPx) + 1, 2, 512);

        if (_tracePoints.Length < cols)
        {
            _tracePoints = new PointF[cols];
        }

        int polyLen = cols * 2;
        if (_envelopePoints.Length < polyLen)
        {
            _envelopePoints = new PointF[polyLen];
        }

        float ampScale = (rect.Height * 0.44f);
        int n = wave.Length;
        bool clipping = false;
        bool hasEnvelope = n >= cols * 2;

        for (int i = 0; i < cols; i++)
        {
            float t0 = (float)i / (cols - 1);
            float px = rect.X + t0 * rect.Width;

            int s0 = Math.Clamp((int)((long)i * n / cols), 0, n - 1);
            int s1 = Math.Clamp((int)((long)(i + 1) * n / cols), s0 + 1, n);

            float minV = 0f;
            float maxV = 0f;
            float sumV = 0f;
            int valid = 0;

            for (int k = s0; k < s1; k++)
            {
                float raw = wave[k];
                if (!float.IsFinite(raw))
                {
                    continue;
                }

                if (MathF.Abs(raw) >= 0.98f)
                {
                    clipping = true;
                }

                float clamped = Math.Clamp(raw, -1.06f, 1.06f);
                if (valid == 0)
                {
                    minV = clamped;
                    maxV = clamped;
                }
                else
                {
                    if (clamped < minV) minV = clamped;
                    if (clamped > maxV) maxV = clamped;
                }

                sumV += clamped;
                valid++;
            }

            float avg = valid > 0 ? (sumV / valid) : 0f;
            // Use peak excursion sign when columns span single cycles so wave stays vivid.
            float traceVal = MathF.Abs(maxV) >= MathF.Abs(minV) && !hasEnvelope ? maxV : avg;

            float yTop = midY - maxV * ampScale;
            float yBot = midY - minV * ampScale;
            float yMid = midY - traceVal * ampScale;

            _tracePoints[i] = new PointF(px, yMid);
            _envelopePoints[i] = new PointF(px, yTop);
            _envelopePoints[polyLen - 1 - i] = new PointF(px, Math.Max(yTop + 0.6f, yBot));
        }

        Color traceColor = clipping ? _theme.WarningAmber : _theme.Accent;

        if (hasEnvelope)
        {
            // Build exact-length slice polygon only if buffer is oversized, otherwise draw directly.
            PointF[] poly = _envelopePoints.Length == polyLen
                ? _envelopePoints
                : _envelopePoints.AsSpan(0, polyLen).ToArray();
            using var envBrush = new SolidBrush(Color.FromArgb(_theme.IsDark ? 68 : 52, traceColor));
            g.FillPolygon(envBrush, poly);
        }

        using var tracePen = new Pen(traceColor, 1.45f * scale)
        {
            LineJoin = LineJoin.Round,
            StartCap = LineCap.Round,
            EndCap = LineCap.Round
        };

        if (_tracePoints.Length == cols)
        {
            g.DrawLines(tracePen, _tracePoints);
        }
        else
        {
            for (int i = 1; i < cols; i++)
            {
                g.DrawLine(tracePen, _tracePoints[i - 1], _tracePoints[i]);
            }
        }
    }

    private void DrawScopeCornerPill(
        Graphics g,
        string text,
        Font font,
        Color fg,
        float anchorX,
        float y,
        float maxW,
        bool alignRight,
        float scale)
    {
        Size sz = TextRenderer.MeasureText(g, text, font, new Size((int)maxW, 22), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
        float pw = Math.Min(maxW, sz.Width + 8f * scale);
        float ph = Math.Max(13f * scale, sz.Height + 2f * scale);
        float px = alignRight ? (anchorX - pw) : anchorX;
        var pillRect = new RectangleF(px, y, pw, ph);

        Color bgColor = _theme.IsDark
            ? Color.FromArgb(172, 10, 14, 20)
            : Color.FromArgb(196, 246, 249, 253);

        using (GraphicsPath p = UiTheme.CreateRoundedRect(pillRect, 3f * scale))
        using (var bg = new SolidBrush(bgColor))
        {
            g.FillPath(bg, p);
        }

        TextRenderer.DrawText(
            g,
            text,
            font,
            Rectangle.Round(pillRect),
            fg,
            TextFormatFlags.HorizontalCenter |
            TextFormatFlags.VerticalCenter |
            TextFormatFlags.SingleLine |
            TextFormatFlags.EndEllipsis |
            TextFormatFlags.NoPrefix);
    }

    private void DrawLevelMeter(Graphics g, float x, float y, float w, float h, float scale, Font labelFont)
    {
        float labelW = 28f * scale;
        TextRenderer.DrawText(
            g,
            UiStrings.LevelShort(_lang),
            labelFont,
            new Rectangle((int)x, (int)y, (int)labelW, (int)h),
            _theme.TextMuted,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);

        float clipLedW = 6f * scale;
        float barX = x + labelW + 3f * scale;
        float barW = Math.Max(12f, w - labelW - clipLedW - 7f * scale);
        float barH = Math.Max(6f * scale, h - 4f * scale);
        float barY = y + (h - barH) * 0.5f;
        var trackRect = new RectangleF(barX, barY, barW, barH);

        using (GraphicsPath trackPath = UiTheme.CreateRoundedRect(trackRect, barH * 0.45f))
        {
            using (var trackBg = new SolidBrush(_theme.ScopeBack))
            {
                g.FillPath(trackBg, trackPath);
            }

            double norm = UiStrings.LinearToMeterNormalized(_snapshot.Level);
            if (norm > 0.002)
            {
                using Region oldClip = g.Clip;
                g.SetClip(trackPath, CombineMode.Intersect);
                try
                {
                    float fillW = (float)(barW * norm);
                    float greenEnd = barW * 0.76f;
                    float amberEnd = barW * 0.91f;

                    float gW = Math.Min(fillW, greenEnd);
                    if (gW > 0.5f)
                    {
                        using var b = new SolidBrush(_theme.LiveGreen);
                        g.FillRectangle(b, barX, barY, gW, barH);
                    }

                    if (fillW > greenEnd)
                    {
                        float aW = Math.Min(fillW, amberEnd) - greenEnd;
                        using var b = new SolidBrush(_theme.WarningAmber);
                        g.FillRectangle(b, barX + greenEnd, barY, aW, barH);
                    }

                    if (fillW > amberEnd)
                    {
                        float rW = fillW - amberEnd;
                        using var b = new SolidBrush(_theme.DangerRed);
                        g.FillRectangle(b, barX + amberEnd, barY, rW, barH);
                    }
                }
                finally
                {
                    g.Clip = oldClip;
                }
            }

            if (_peakNormalized > 0.01)
            {
                float peakX = Math.Clamp(barX + (float)(barW * _peakNormalized), barX + 1f, barX + barW - 2f);
                Color peakColor = _peakNormalized > 0.91
                    ? _theme.DangerRed
                    : (_peakNormalized > 0.76 ? _theme.WarningAmber : _theme.TextPrimary);
                using var peakPen = new Pen(peakColor, Math.Max(1.4f, 1.5f * scale));
                g.DrawLine(peakPen, peakX, barY + 0.5f, peakX, barY + barH - 0.5f);
            }

            using (var border = new Pen(_theme.InputBorder, 1f))
            {
                g.DrawPath(border, trackPath);
            }
        }

        // Clipping LED on far right
        bool isClip = double.IsFinite(_snapshot.Level) && _snapshot.Level >= 0.99;
        float ledX = barX + barW + 4f * scale;
        float ledY = y + (h - clipLedW) * 0.5f;
        using var ledBrush = new SolidBrush(isClip ? _theme.DangerRed : _theme.ScopeGrid);
        g.FillEllipse(ledBrush, ledX, ledY, clipLedW, clipLedW);
    }

    private void DrawProgressBar(
        Graphics g,
        float x,
        float y,
        float w,
        float h,
        float scale,
        Font labelFont,
        Font pctFont)
    {
        float labelW = 28f * scale;
        float pctW = 33f * scale;

        TextRenderer.DrawText(
            g,
            UiStrings.ProgressShort(_lang),
            labelFont,
            new Rectangle((int)x, (int)y, (int)labelW, (int)h),
            _theme.TextMuted,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);

        double prog = double.IsFinite(_snapshot.Progress) ? Math.Clamp(_snapshot.Progress, 0.0, 1.0) : 0.0;

        float barX = x + labelW + 3f * scale;
        float barW = Math.Max(12f, w - labelW - pctW - 6f * scale);
        float barH = Math.Max(6f * scale, h - 4f * scale);
        float barY = y + (h - barH) * 0.5f;
        var trackRect = new RectangleF(barX, barY, barW, barH);

        using (GraphicsPath trackPath = UiTheme.CreateRoundedRect(trackRect, barH * 0.45f))
        {
            using (var trackBg = new SolidBrush(_theme.ScopeBack))
            {
                g.FillPath(trackBg, trackPath);
            }

            if (prog > 0.002)
            {
                using Region oldClip = g.Clip;
                g.SetClip(trackPath, CombineMode.Intersect);
                try
                {
                    Color fillCol = prog >= 0.995 ? _theme.LiveGreen : _theme.Accent;
                    using var fillBrush = new SolidBrush(fillCol);
                    g.FillRectangle(fillBrush, barX, barY, (float)(barW * prog), barH);
                }
                finally
                {
                    g.Clip = oldClip;
                }
            }

            using (var border = new Pen(_theme.InputBorder, 1f))
            {
                g.DrawPath(border, trackPath);
            }
        }

        string pctText = string.Create(CultureInfo.InvariantCulture, $"{prog * 100.0:F0}%");
        TextRenderer.DrawText(
            g,
            pctText,
            pctFont,
            new Rectangle((int)(barX + barW + 2f * scale), (int)y, (int)(pctW + 2f * scale), (int)h),
            prog > 0.0 ? _theme.TextPrimary : _theme.TextMuted,
            TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
    }

    private void DrawTelemetryStrip(
        Graphics g,
        float x,
        float y,
        float w,
        float h,
        float scale,
        Font labelFont,
        Font valueFont)
    {
        using (var sepPen = new Pen(_theme.CardBorder, 1f))
        {
            g.DrawLine(sepPen, x, y, x + w, y);
        }

        float rowY = y + 2f * scale;
        float rowH = Math.Max(10f, h - 2f * scale);

        float col1W = w * 0.37f;
        float col2W = w * 0.36f;
        float col3W = w - col1W - col2W;

        string src = string.IsNullOrWhiteSpace(_snapshot.Source) ? "—" : _snapshot.Source;
        string det = string.IsNullOrWhiteSpace(_snapshot.Detector) ? "—" : _snapshot.Detector;
        string drp = _snapshot.Drops.ToString("N0", CultureInfo.InvariantCulture);

        DrawMetaCell(g, x, rowY, col1W - 3f * scale, rowH, UiStrings.SourceShort(_lang), src, _theme.TextPrimary, labelFont, valueFont, scale);
        DrawMetaCell(g, x + col1W, rowY, col2W - 3f * scale, rowH, UiStrings.DetectorShort(_lang), det, _theme.TextPrimary, labelFont, valueFont, scale);

        Color dropColor = _snapshot.Drops > 0 ? _theme.WarningAmber : _theme.TextMuted;
        DrawMetaCell(g, x + col1W + col2W, rowY, col3W, rowH, UiStrings.DropsShort(_lang), drp, dropColor, labelFont, valueFont, scale);
    }

    private void DrawMetaCell(
        Graphics g,
        float x,
        float y,
        float w,
        float h,
        string key,
        string val,
        Color valColor,
        Font keyFont,
        Font valFont,
        float scale)
    {
        string prefix = key + ":";
        Size kSz = TextRenderer.MeasureText(g, prefix, keyFont, new Size(100, (int)h), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
        int kw = Math.Min((int)(w * 0.55f), kSz.Width + (int)(3f * scale));

        TextRenderer.DrawText(
            g,
            prefix,
            keyFont,
            new Rectangle((int)x, (int)y, kw, (int)h),
            _theme.TextMuted,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);

        TextRenderer.DrawText(
            g,
            val,
            valFont,
            new Rectangle((int)x + kw, (int)y, Math.Max(6, (int)w - kw), (int)h),
            valColor,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }
}
