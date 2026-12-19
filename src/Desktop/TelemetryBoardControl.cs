using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;

namespace SuperDecoder;

/// <summary>
/// Live receiver diagnostics board: drift, lock residual, keying speed, pitch, SNR,
/// confidence, tracked mode and a ranked candidate list.
/// </summary>
internal sealed class TelemetryBoardControl : Control
{
    private readonly UiTheme _theme;
    private readonly UiFontSet _fonts;
    private readonly Font _valueFont;
    private readonly Font _valueUiFont;
    private readonly Font _labelFont;
    private readonly Font _tileLabelFont;

    private UiLanguage _lang = UiLanguage.En;
    private Diagnostics _diagnostics = Diagnostics.Empty;
    private Candidate[] _candidates = Array.Empty<Candidate>();
    private double _confidence;
    private Mode _mode = Mode.Auto;
    private int _candidateScroll;
    private int _maxCandidateScroll;

    public TelemetryBoardControl(UiTheme theme, UiFontSet fonts)
    {
        _theme = theme;
        _fonts = fonts;
        _valueFont = StudioUi.CreateFont("Consolas", 10.5f, FontStyle.Bold);
        _valueUiFont = StudioUi.CreateFont("Segoe UI", 9.25f, FontStyle.Bold);
        _labelFont = fonts.BodyBold;
        _tileLabelFont = StudioUi.CreateFont("Segoe UI", 7.5f, FontStyle.Regular);

        SetStyle(
            ControlStyles.UserPaint |
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw,
            true);
        BackColor = theme.BaseBack;
        ForeColor = theme.TextPrimary;
        Font = fonts.Body;
        TabStop = false;
    }

    public void SetLanguage(UiLanguage lang)
    {
        if (_lang == lang)
        {
            return;
        }

        _lang = lang;
        Invalidate();
    }

    public void UpdateData(Diagnostics diagnostics, Snapshot snapshot)
    {
        _diagnostics = diagnostics;
        _confidence = double.IsFinite(snapshot.Confidence)
            ? Math.Clamp(snapshot.Confidence, 0.0, 1.0)
            : 0.0;
        _mode = snapshot.Mode;

        Candidate[] incoming = diagnostics.Candidates;
        if (incoming is null || incoming.Length <= 1)
        {
            _candidates = incoming ?? Array.Empty<Candidate>();
        }
        else
        {
            _candidates = incoming
                .OrderByDescending(static c => double.IsFinite(c.Score) ? c.Score : 0.0)
                .ToArray();
        }

        Invalidate();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (_maxCandidateScroll <= 0 || e.Delta == 0)
        {
            return;
        }

        int step = e.Delta > 0 ? -1 : 1;
        int next = Math.Clamp(_candidateScroll + step, 0, _maxCandidateScroll);
        if (next != _candidateScroll)
        {
            _candidateScroll = next;
            Invalidate();
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(_theme.BaseBack);

        float s = DeviceDpi / 96f;
        var card = new RectangleF(0.5f, 0.5f, Math.Max(2f, Width - 1.5f), Math.Max(2f, Height - 1.5f));
        StudioUi.FillRoundedCard(g, card, _theme.CardBack, _theme.CardBorder, 6f * s);

        int padX = StudioUi.S(10, s);
        int padY = StudioUi.S(8, s);
        int x0 = padX;
        int x1 = Width - padX;
        int y0 = padY;
        int y1 = Height - padY;
        int innerW = x1 - x0;
        if (innerW < StudioUi.S(40, s) || y1 - y0 < StudioUi.S(50, s))
        {
            return;
        }

        int headerH = StudioUi.S(22, s);
        DrawHeader(g, x0, y0, innerW, headerH, s);

        int metricsTop = y0 + headerH + StudioUi.S(4, s);
        int candidateHeaderH = StudioUi.S(22, s);
        int minCandidateH = StudioUi.S(62, s);
        int gap = StudioUi.S(6, s);
        int candidateGap = StudioUi.S(8, s);

        int cols = innerW >= StudioUi.S(210, s) ? 2 : 1;
        const int metricCount = 8;
        int rows = (metricCount + cols - 1) / cols;

        int available = y1 - metricsTop;
        int metricsBudget = available - candidateHeaderH - minCandidateH - candidateGap - StudioUi.S(4, s);
        int tileH = rows > 0
            ? (metricsBudget - (rows - 1) * gap) / rows
            : StudioUi.S(44, s);
        tileH = Math.Clamp(tileH, StudioUi.S(38, s), StudioUi.S(56, s));
        int gridH = rows * tileH + (rows - 1) * gap;
        int tileW = Math.Max(1, (innerW - (cols - 1) * gap) / cols);

        DrawMetrics(g, x0, metricsTop, tileW, tileH, cols, gap, s);

        int candidateTop = metricsTop + gridH + candidateGap;
        DrawCandidates(g, x0, candidateTop, innerW, y1 - candidateTop, candidateHeaderH, s);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _valueFont.Dispose();
            _valueUiFont.Dispose();
            _tileLabelFont.Dispose();
        }

        base.Dispose(disposing);
    }

    private string L(string en, string zh) => UiStrings.Pick(_lang, en, zh);

    private void DrawHeader(Graphics g, int x, int y, int width, int height, float s)
    {
        TextRenderer.DrawText(
            g,
            L("TELEMETRY", "遥测"),
            _fonts.SectionHeader,
            new Rectangle(x, y, Math.Max(10, width - StudioUi.S(110, s)), height),
            _theme.TextMuted,
            TextFormatFlags.Left |
            TextFormatFlags.VerticalCenter |
            TextFormatFlags.SingleLine |
            TextFormatFlags.EndEllipsis |
            TextFormatFlags.NoPrefix);

        bool locked = _diagnostics.Locked;
        string pillText = locked ? L("LOCKED", "已锁定") : L("UNLOCKED", "未锁定");
        Color pillColor = locked ? _theme.LiveGreen : _theme.WarningAmber;

        Font pillFont = _fonts.SmallBold;
        Size textSize = TextRenderer.MeasureText(
            g,
            pillText,
            pillFont,
            new Size(120, height),
            TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
        int pillW = Math.Min(width, textSize.Width + StudioUi.S(24, s));
        int pillH = StudioUi.S(18, s);
        int pillX = x + width - pillW;
        int pillY = y + (height - pillH) / 2;
        var pillRect = new RectangleF(pillX, pillY, pillW, pillH);

        using (GraphicsPath path = UiTheme.CreateRoundedRect(pillRect, pillH * 0.5f))
        {
            using var fill = new SolidBrush(UiTheme.Blend(_theme.CardBack, pillColor, 0.18));
            g.FillPath(fill, path);
            using var border = new Pen(Color.FromArgb(130, pillColor), 1f);
            g.DrawPath(border, path);
        }

        float dot = StudioUi.S(6, s);
        float dotX = pillRect.X + StudioUi.S(6, s);
        float dotY = pillRect.Y + (pillRect.Height - dot) * 0.5f;
        using (var dotBrush = new SolidBrush(pillColor))
        {
            g.FillEllipse(dotBrush, dotX, dotY, dot, dot);
        }

        var textRect = new Rectangle(
            (int)Math.Round(dotX + dot + StudioUi.S(4, s)),
            (int)Math.Round(pillRect.Y),
            Math.Max(8, (int)Math.Round(pillRect.Right - (dotX + dot + StudioUi.S(6, s)))),
            (int)Math.Round(pillRect.Height));
        TextRenderer.DrawText(
            g,
            pillText,
            pillFont,
            textRect,
            pillColor,
            TextFormatFlags.Left |
            TextFormatFlags.VerticalCenter |
            TextFormatFlags.SingleLine |
            TextFormatFlags.EndEllipsis |
            TextFormatFlags.NoPrefix);
    }

    private void DrawMetrics(
        Graphics g,
        int x0,
        int y0,
        int tileW,
        int tileH,
        int cols,
        int gap,
        float s)
    {
        Diagnostics d = _diagnostics;
        Mode trackedMode = d.TrackedMode != Mode.Auto
            ? d.TrackedMode
            : (_mode != Mode.Auto ? _mode : Mode.Auto);

        string[] labels =
        {
            L("Drift", "时钟漂移"),
            L("Lock residual", "锁定残差"),
            L("Missed lines", "漏行"),
            L("Keying speed", "键速"),
            L("Pitch", "音调"),
            L("SNR", "信噪比"),
            L("Confidence", "置信度"),
            L("Tracked mode", "跟踪模式")
        };

        string[] values =
        {
            StudioUi.FormatSignedWithUnit(d.DriftPpm, "0.0", "ppm"),
            StudioUi.FormatSignedWithUnit(d.ErrorMs, "0.0", "ms"),
            d.Missed.ToString("N0", CultureInfo.InvariantCulture),
            d.Wpm > 0.05 ? StudioUi.FormatWithUnit(d.Wpm, "0.0", "WPM") : "—",
            d.PitchHz > 0.5 ? StudioUi.FormatWithUnit(d.PitchHz, "0", "Hz") : "—",
            StudioUi.FormatWithUnit(d.SnrDb, "0.0", "dB"),
            StudioUi.FormatPercent(_confidence),
            trackedMode == Mode.Auto ? "—" : UiStrings.ModeShortName(trackedMode, _lang)
        };

        Color primary = _theme.TextPrimary;
        Color confColor = _confidence <= 0.0
            ? _theme.TextMuted
            : (_confidence >= 0.75 ? _theme.LiveGreen : (_confidence >= 0.5 ? _theme.Accent : _theme.WarningAmber));

        Color[] colors =
        {
            double.IsFinite(d.DriftPpm) && Math.Abs(d.DriftPpm) > 500.0 ? _theme.WarningAmber : primary,
            primary,
            d.Missed > 0 ? _theme.WarningAmber : primary,
            primary,
            primary,
            primary,
            confColor,
            primary
        };

        int tilePadX = StudioUi.S(7, s);
        int labelH = StudioUi.S(14, s);
        int valueH = StudioUi.S(22, s);
        int barH = Math.Max(2, StudioUi.S(3, s));

        for (int i = 0; i < labels.Length; i++)
        {
            int col = i % cols;
            int row = i / cols;
            int tx = x0 + col * (tileW + gap);
            int ty = y0 + row * (tileH + gap);
            var tileRect = new RectangleF(tx + 0.5f, ty + 0.5f, Math.Max(2f, tileW - 1f), Math.Max(2f, tileH - 1f));
            StudioUi.FillRoundedCard(g, tileRect, _theme.InputBack, _theme.CardBorder, 4f * s);

            var labelRect = new Rectangle(
                tx + tilePadX,
                ty + StudioUi.S(4, s),
                Math.Max(6, tileW - tilePadX * 2),
                labelH);
            TextRenderer.DrawText(
                g,
                labels[i],
                _tileLabelFont,
                labelRect,
                _theme.TextMuted,
                TextFormatFlags.Left |
                TextFormatFlags.VerticalCenter |
                TextFormatFlags.SingleLine |
                TextFormatFlags.EndEllipsis |
                TextFormatFlags.NoPrefix);

            bool hasBar = i == 6;
            int valueTop = ty + StudioUi.S(4, s) + labelH;
            int valueBottom = ty + tileH - StudioUi.S(4, s) - (hasBar ? barH + StudioUi.S(3, s) : 0);
            var valueRect = new Rectangle(
                tx + tilePadX,
                valueTop,
                Math.Max(6, tileW - tilePadX * 2),
                Math.Max(StudioUi.S(14, s), valueBottom - valueTop));

            Font valueFont = i == 7 ? _valueUiFont : _valueFont;
            TextRenderer.DrawText(
                g,
                values[i],
                valueFont,
                valueRect,
                colors[i],
                TextFormatFlags.Left |
                TextFormatFlags.VerticalCenter |
                TextFormatFlags.SingleLine |
                TextFormatFlags.EndEllipsis |
                TextFormatFlags.NoPrefix);

            if (hasBar)
            {
                int barW = Math.Max(4, tileW - tilePadX * 2);
                int barX = tx + tilePadX;
                int barY = ty + tileH - StudioUi.S(5, s) - barH;
                var track = new Rectangle(barX, barY, barW, barH);
                using (var trackBrush = new SolidBrush(_theme.ScopeBack))
                {
                    g.FillRectangle(trackBrush, track);
                }

                int fillW = (int)Math.Round(barW * Math.Clamp(_confidence, 0.0, 1.0));
                if (fillW > 0)
                {
                    using var fillBrush = new SolidBrush(confColor);
                    g.FillRectangle(fillBrush, barX, barY, fillW, barH);
                }
            }
        }
    }

    private void DrawCandidates(
        Graphics g,
        int x,
        int y,
        int width,
        int height,
        int headerH,
        float s)
    {
        using (var separator = new Pen(_theme.CardBorder, 1f))
        {
            g.DrawLine(separator, x, y - StudioUi.S(4, s), x + width, y - StudioUi.S(4, s));
        }

        int count = _candidates.Length;
        string headerText = L("CANDIDATES", "候选模式");
        int countW = StudioUi.S(72, s);
        TextRenderer.DrawText(
            g,
            headerText,
            _fonts.SmallBold,
            new Rectangle(x, y, Math.Max(10, width - countW), headerH),
            _theme.TextMuted,
            TextFormatFlags.Left |
            TextFormatFlags.VerticalCenter |
            TextFormatFlags.SingleLine |
            TextFormatFlags.EndEllipsis |
            TextFormatFlags.NoPrefix);

        int listTop = y + headerH;
        int listH = Math.Max(0, y + height - listTop);
        if (count == 0)
        {
            _maxCandidateScroll = 0;
            _candidateScroll = 0;
            TextRenderer.DrawText(
                g,
                L("No candidates", "暂无候选"),
                _fonts.Small,
                new Rectangle(x, listTop, width, headerH),
                _theme.TextMuted,
                TextFormatFlags.Left |
                TextFormatFlags.VerticalCenter |
                TextFormatFlags.SingleLine |
                TextFormatFlags.NoPrefix);
            return;
        }

        int rowH = StudioUi.S(24, s);
        int visible = Math.Max(0, listH / Math.Max(1, rowH));
        _maxCandidateScroll = Math.Max(0, count - visible);
        _candidateScroll = Math.Clamp(_candidateScroll, 0, _maxCandidateScroll);

        string countText;
        if (_maxCandidateScroll > 0)
        {
            int first = _candidateScroll + 1;
            int last = Math.Min(count, _candidateScroll + Math.Max(1, visible));
            countText = string.Create(CultureInfo.InvariantCulture, $"{first}–{last}/{count}");
        }
        else
        {
            countText = count.ToString(CultureInfo.InvariantCulture);
        }

        TextRenderer.DrawText(
            g,
            countText,
            _fonts.MonoSmall,
            new Rectangle(x + width - countW, y, countW, headerH),
            _theme.TextMuted,
            TextFormatFlags.Right |
            TextFormatFlags.VerticalCenter |
            TextFormatFlags.SingleLine |
            TextFormatFlags.NoPrefix);

        if (visible <= 0)
        {
            return;
        }

        int scoreW = StudioUi.S(42, s);
        int nameW = Math.Max(10, width - scoreW - StudioUi.S(4, s));

        for (int row = 0; row < visible; row++)
        {
            int index = _candidateScroll + row;
            if (index >= count)
            {
                break;
            }

            Candidate candidate = _candidates[index];
            int rowY = listTop + row * rowH;
            string name = string.IsNullOrWhiteSpace(candidate.Name) ? "—" : candidate.Name;
            double score = double.IsFinite(candidate.Score)
                ? Math.Clamp(candidate.Score, 0.0, 1.0)
                : 0.0;

            bool top = index == 0;
            Color accent = top ? _theme.Accent : UiTheme.Blend(_theme.Accent, _theme.TextMuted, 0.45);

            int nameH = StudioUi.S(15, s);
            TextRenderer.DrawText(
                g,
                name,
                top ? _labelFont : _fonts.Body,
                new Rectangle(x, rowY, nameW, nameH),
                top ? _theme.TextPrimary : _theme.TextMuted,
                TextFormatFlags.Left |
                TextFormatFlags.VerticalCenter |
                TextFormatFlags.SingleLine |
                TextFormatFlags.EndEllipsis |
                TextFormatFlags.NoPrefix);

            string scoreText = StudioUi.FormatPercent(score);
            TextRenderer.DrawText(
                g,
                scoreText,
                _fonts.MonoSmall,
                new Rectangle(x + width - scoreW, rowY, scoreW, nameH),
                top ? _theme.Accent : _theme.TextMuted,
                TextFormatFlags.Right |
                TextFormatFlags.VerticalCenter |
                TextFormatFlags.SingleLine |
                TextFormatFlags.NoPrefix);

            int barY = rowY + StudioUi.S(17, s);
            int barH = Math.Max(2, StudioUi.S(3, s));
            using (var track = new SolidBrush(_theme.ScopeBack))
            {
                g.FillRectangle(track, x, barY, width, barH);
            }

            int fillW = (int)Math.Round(width * score);
            if (fillW > 0)
            {
                using var fill = new SolidBrush(accent);
                g.FillRectangle(fill, x, barY, fillW, barH);
            }
        }
    }
}
