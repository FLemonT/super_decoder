using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace SuperDecoder;

/// <summary>
/// Real-time 0–6 kHz spectrum plot and scrolling waterfall driven by Diagnostics.Spectrum.
/// Uses a pre-mapped palette, a row bitmap ring and double buffering for low per-frame cost.
/// </summary>
internal sealed class SpectrumWaterfallControl : Control
{
    private const int WaterfallColumns = 480;
    private const int WaterfallRows = 180;

    private static readonly int[] WaterfallPalette = BuildWaterfallPalette();
    private static readonly Color[] LegendColors =
    {
        Color.FromArgb(3, 6, 14),
        Color.FromArgb(8, 24, 74),
        Color.FromArgb(0, 178, 198),
        Color.FromArgb(226, 222, 70),
        Color.FromArgb(255, 252, 236)
    };
    private static readonly float[] LegendPositions = { 0f, 0.25f, 0.5f, 0.75f, 1f };

    private readonly UiTheme _theme;
    private readonly UiFontSet _fonts;
    private readonly int[] _rowScratch = new int[WaterfallColumns];

    private UiLanguage _lang = UiLanguage.En;
    private float[] _spectrumBuffer = Array.Empty<float>();
    private int _spectrumLength;
    private bool _hasData;
    private double _pitchHz;

    private Bitmap? _waterfallBitmap;
    private int _waterfallHead;

    private PointF[] _curvePoints = Array.Empty<PointF>();
    private PointF[] _fillPoints = Array.Empty<PointF>();
    private int _curveCols;

    public SpectrumWaterfallControl(UiTheme theme, UiFontSet fonts)
    {
        _theme = theme;
        _fonts = fonts;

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

    public void UpdateDiagnostics(Diagnostics diagnostics)
    {
        double pitch = diagnostics.PitchHz;
        _pitchHz = double.IsFinite(pitch) ? pitch : 0.0;

        float[] spectrum = diagnostics.Spectrum;
        if (spectrum is null || spectrum.Length == 0)
        {
            if (_hasData)
            {
                _hasData = false;
                _spectrumLength = 0;
                ResetWaterfall();
                Invalidate();
            }

            return;
        }

        if (_spectrumBuffer.Length < spectrum.Length)
        {
            _spectrumBuffer = new float[spectrum.Length];
        }

        Array.Copy(spectrum, _spectrumBuffer, spectrum.Length);
        _spectrumLength = spectrum.Length;
        _hasData = true;

        PushWaterfallRow();
        Invalidate();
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
        int padY = StudioUi.S(7, s);
        int x0 = padX;
        int x1 = Width - padX;
        int y0 = padY;
        int y1 = Height - padY;
        if (x1 - x0 < StudioUi.S(80, s) || y1 - y0 < StudioUi.S(70, s))
        {
            return;
        }

        int headerH = StudioUi.S(22, s);
        DrawHeader(g, x0, y0, x1 - x0, headerH, s);

        int leftMargin = StudioUi.S(36, s);
        int axisH = StudioUi.S(16, s);
        int plotX0 = x0 + leftMargin;
        int plotX1 = x1;
        int plotTop = y0 + headerH + StudioUi.S(2, s);
        int plotBottom = y1 - axisH;
        int plotW = plotX1 - plotX0;
        int chartH = plotBottom - plotTop;
        if (plotW < StudioUi.S(40, s) || chartH < StudioUi.S(40, s))
        {
            return;
        }

        int gap = StudioUi.S(6, s);
        int spectrumH = Math.Max(StudioUi.S(24, s), (int)Math.Round(chartH * 0.44f));
        int waterfallH = chartH - spectrumH - gap;
        if (waterfallH < StudioUi.S(20, s))
        {
            waterfallH = StudioUi.S(20, s);
            spectrumH = Math.Max(StudioUi.S(16, s), chartH - waterfallH - gap);
        }

        if (spectrumH <= 0 || waterfallH <= 0)
        {
            return;
        }

        var spectrumRect = new RectangleF(plotX0, plotTop, plotW, spectrumH);
        var waterfallRect = new RectangleF(plotX0, plotTop + spectrumH + gap, plotW, waterfallH);

        using (var back = new SolidBrush(_theme.ScopeBack))
        {
            g.FillRectangle(back, spectrumRect);
            g.FillRectangle(back, waterfallRect);
        }

        DrawGridAndAxes(g, spectrumRect, waterfallRect, x0, plotBottom, axisH, leftMargin, s);
        DrawSpectrum(g, spectrumRect, s);
        DrawWaterfall(g, waterfallRect, s);
        DrawPitchMarker(g, spectrumRect, waterfallRect, s);

        using var border = new Pen(_theme.InputBorder, 1f);
        g.DrawRectangle(border, spectrumRect.X, spectrumRect.Y, spectrumRect.Width, spectrumRect.Height);
        g.DrawRectangle(border, waterfallRect.X, waterfallRect.Y, waterfallRect.Width, waterfallRect.Height);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _waterfallBitmap?.Dispose();
            _waterfallBitmap = null;
        }

        base.Dispose(disposing);
    }

    private string L(string en, string zh) => UiStrings.Pick(_lang, en, zh);

    private void DrawHeader(Graphics g, int x, int y, int width, int height, float s)
    {
        int legendTextW = StudioUi.S(92, s);
        int legendBarW = StudioUi.S(62, s);
        int legendGap = StudioUi.S(6, s);
        int legendTotal = legendTextW + legendBarW + legendGap;

        int titleW = width;
        if (width >= legendTotal + StudioUi.S(120, s))
        {
            int barX = x + width - legendTextW - legendGap - legendBarW;
            int barH = Math.Max(3, StudioUi.S(7, s));
            var barRect = new Rectangle(barX, y + (height - barH) / 2, legendBarW, barH);
            using (var gradient = new LinearGradientBrush(
                new Rectangle(barRect.X, barRect.Y, Math.Max(2, barRect.Width), Math.Max(2, barRect.Height)),
                Color.Black,
                Color.White,
                LinearGradientMode.Horizontal))
            {
                gradient.InterpolationColors = new ColorBlend
                {
                    Colors = LegendColors,
                    Positions = LegendPositions
                };
                g.FillRectangle(gradient, barRect);
            }

            using (var barBorder = new Pen(_theme.CardBorder, 1f))
            {
                g.DrawRectangle(barBorder, barRect.X, barRect.Y, Math.Max(1, barRect.Width - 1), Math.Max(1, barRect.Height - 1));
            }

            TextRenderer.DrawText(
                g,
                "−120…0 dBFS",
                _fonts.MonoSmall,
                new Rectangle(x + width - legendTextW, y, legendTextW, height),
                _theme.TextMuted,
                TextFormatFlags.Right |
                TextFormatFlags.VerticalCenter |
                TextFormatFlags.SingleLine |
                TextFormatFlags.NoPrefix);

            titleW = Math.Max(10, width - legendTotal - StudioUi.S(12, s));
        }

        TextRenderer.DrawText(
            g,
            L("SPECTRUM · WATERFALL", "频谱 · 瀑布图"),
            _fonts.SectionHeader,
            new Rectangle(x, y, titleW, height),
            _theme.TextMuted,
            TextFormatFlags.Left |
            TextFormatFlags.VerticalCenter |
            TextFormatFlags.SingleLine |
            TextFormatFlags.EndEllipsis |
            TextFormatFlags.NoPrefix);
    }

    private void DrawGridAndAxes(
        Graphics g,
        RectangleF spectrumRect,
        RectangleF waterfallRect,
        int labelX,
        int plotBottom,
        int axisH,
        int leftMargin,
        float s)
    {
        using (var gridPen = new Pen(_theme.ScopeGrid, 1f))
        {
            foreach (int db in new[] { 0, -30, -60, -90, -120 })
            {
                float gy = DbToY(db, spectrumRect);
                g.DrawLine(gridPen, spectrumRect.Left, gy, spectrumRect.Right, gy);
            }
        }

        int plotW = (int)spectrumRect.Width;
        int stepKhz = plotW >= StudioUi.S(380, s) ? 1 : 2;
        using (var gridPen = new Pen(_theme.ScopeGrid, 1f))
        using (var faintPen = new Pen(Color.FromArgb(55, _theme.ScopeGrid), 1f))
        {
            for (int k = 0; k <= 6; k += stepKhz)
            {
                float gx = spectrumRect.Left + spectrumRect.Width * k / 6f;
                g.DrawLine(gridPen, gx, spectrumRect.Top, gx, spectrumRect.Bottom);
                g.DrawLine(faintPen, gx, waterfallRect.Top, gx, waterfallRect.Bottom);
            }
        }

        var dbLabels = new (float Db, string Text)[]
        {
            (0f, "0"),
            (-60f, "-60"),
            (-120f, "-120")
        };
        foreach (var item in dbLabels)
        {
            float ly = DbToY(item.Db, spectrumRect);
            var labelRect = new Rectangle(
                labelX,
                (int)Math.Round(ly) - StudioUi.S(7, s),
                Math.Max(8, leftMargin - StudioUi.S(4, s)),
                StudioUi.S(14, s));
            TextRenderer.DrawText(
                g,
                item.Text,
                _fonts.MonoSmall,
                labelRect,
                _theme.TextMuted,
                TextFormatFlags.Right |
                TextFormatFlags.VerticalCenter |
                TextFormatFlags.SingleLine |
                TextFormatFlags.NoPrefix);
        }

        int axisY = plotBottom + 1;
        int axisHeight = Math.Max(10, axisH - 1);
        for (int k = 0; k <= 6; k += stepKhz)
        {
            string label = k == 6
                ? "6 kHz"
                : (k == 0 ? "0" : k.ToString(CultureInfo.InvariantCulture) + "k");
            int labelW = TextRenderer.MeasureText(
                g,
                label,
                _fonts.MonoSmall,
                new Size(60, axisHeight),
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width + StudioUi.S(4, s);
            float gx = spectrumRect.Left + spectrumRect.Width * k / 6f;
            int lx;
            if (k == 0)
            {
                lx = (int)Math.Round(gx);
            }
            else if (k == 6)
            {
                lx = (int)Math.Round(gx) - labelW;
            }
            else
            {
                lx = (int)Math.Round(gx) - labelW / 2;
            }

            TextRenderer.DrawText(
                g,
                label,
                _fonts.MonoSmall,
                new Rectangle(lx, axisY, labelW, axisHeight),
                _theme.TextMuted,
                TextFormatFlags.Left |
                TextFormatFlags.VerticalCenter |
                TextFormatFlags.SingleLine |
                TextFormatFlags.NoPrefix);
        }
    }

    private void DrawSpectrum(Graphics g, RectangleF rect, float s)
    {
        if (!_hasData || _spectrumLength <= 0)
        {
            TextRenderer.DrawText(
                g,
                L("No spectrum data", "暂无频谱数据"),
                _fonts.Small,
                Rectangle.Round(rect),
                _theme.TextMuted,
                TextFormatFlags.HorizontalCenter |
                TextFormatFlags.VerticalCenter |
                TextFormatFlags.SingleLine |
                TextFormatFlags.NoPrefix);
            return;
        }

        int cols = Math.Clamp((int)(rect.Width / Math.Max(1f, 1.4f * s)), 64, 720);
        if (_curveCols != cols)
        {
            _curveCols = cols;
            _curvePoints = new PointF[cols];
            _fillPoints = new PointF[cols + 2];
        }

        int n = _spectrumLength;
        for (int i = 0; i < cols; i++)
        {
            int start = (int)((long)i * n / cols);
            int end = (int)((long)(i + 1) * n / cols);
            if (start >= n)
            {
                start = n - 1;
            }

            if (end <= start)
            {
                end = Math.Min(n, start + 1);
            }

            float peak = -120f;
            for (int b = start; b < end; b++)
            {
                float v = _spectrumBuffer[b];
                if (float.IsFinite(v) && v > peak)
                {
                    peak = v;
                }
            }

            float vx = rect.Left + rect.Width * (cols <= 1 ? 0f : (float)i / (cols - 1));
            float vy = DbToY(peak, rect);
            var point = new PointF(vx, vy);
            _curvePoints[i] = point;
            _fillPoints[i] = point;
        }

        _fillPoints[cols] = new PointF(rect.Right, rect.Bottom);
        _fillPoints[cols + 1] = new PointF(rect.Left, rect.Bottom);

        using (var fill = new LinearGradientBrush(
            new RectangleF(rect.X, rect.Y, Math.Max(2f, rect.Width), Math.Max(2f, rect.Height)),
            Color.FromArgb(120, _theme.Accent),
            Color.FromArgb(8, _theme.Accent),
            LinearGradientMode.Vertical))
        {
            g.FillPolygon(fill, _fillPoints);
        }

        using var trace = new Pen(_theme.Accent, Math.Max(1.2f, 1.6f * s))
        {
            LineJoin = LineJoin.Round
        };
        g.DrawLines(trace, _curvePoints);
    }

    private void DrawWaterfall(Graphics g, RectangleF rect, float s)
    {
        if (!_hasData || _waterfallBitmap is null)
        {
            return;
        }

        InterpolationMode oldInterp = g.InterpolationMode;
        PixelOffsetMode oldOffset = g.PixelOffsetMode;
        GraphicsState state = g.Save();
        try
        {
            g.InterpolationMode = InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.SetClip(rect);

            int head = _waterfallHead;
            if (head == 0)
            {
                g.DrawImage(
                    _waterfallBitmap,
                    rect,
                    new RectangleF(0, 0, WaterfallColumns, WaterfallRows),
                    GraphicsUnit.Pixel);
            }
            else
            {
                int topRows = WaterfallRows - head;
                float topH = rect.Height * topRows / WaterfallRows;
                g.DrawImage(
                    _waterfallBitmap,
                    new RectangleF(rect.X, rect.Y, rect.Width, topH),
                    new RectangleF(0, head, WaterfallColumns, topRows),
                    GraphicsUnit.Pixel);

                float bottomH = rect.Height - topH;
                if (bottomH > 0.01f)
                {
                    g.DrawImage(
                        _waterfallBitmap,
                        new RectangleF(rect.X, rect.Y + topH, rect.Width, bottomH),
                        new RectangleF(0, 0, WaterfallColumns, head),
                        GraphicsUnit.Pixel);
                }
            }
        }
        finally
        {
            g.Restore(state);
            g.InterpolationMode = oldInterp;
            g.PixelOffsetMode = oldOffset;
        }
    }

    private void DrawPitchMarker(Graphics g, RectangleF spectrumRect, RectangleF waterfallRect, float s)
    {
        if (!_hasData || _pitchHz <= 0.5 || _pitchHz > 6000.0)
        {
            return;
        }

        float plotW = spectrumRect.Width;
        float px = spectrumRect.Left + (float)(_pitchHz / 6000.0) * plotW;

        using (var pen = new Pen(_theme.WarningAmber, Math.Max(1f, 1.2f * s)) { DashStyle = DashStyle.Dash })
        {
            g.DrawLine(pen, px, spectrumRect.Top + 1f, px, spectrumRect.Bottom - 1f);
        }

        using (var faintPen = new Pen(Color.FromArgb(120, _theme.WarningAmber), Math.Max(1f, 1.2f * s)) { DashStyle = DashStyle.Dash })
        {
            g.DrawLine(faintPen, px, waterfallRect.Top + 1f, px, waterfallRect.Bottom - 1f);
        }

        string pitchText = _pitchHz.ToString("0", CultureInfo.InvariantCulture);
        string label = L("Pitch " + pitchText + " Hz", "音调 " + pitchText + " Hz");
        Font pillFont = _fonts.SmallBold;
        Size textSize = TextRenderer.MeasureText(
            g,
            label,
            pillFont,
            new Size(180, 22),
            TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
        int pillW = textSize.Width + StudioUi.S(12, s);
        int pillH = StudioUi.S(16, s);
        float minX = spectrumRect.Left + StudioUi.S(3, s);
        float maxX = Math.Max(minX, spectrumRect.Right - pillW - StudioUi.S(3, s));
        float pillX = Math.Clamp(px - pillW * 0.5f, minX, maxX);
        float pillY = spectrumRect.Top + StudioUi.S(4, s);
        var pillRect = new RectangleF(pillX, pillY, pillW, pillH);

        using (GraphicsPath path = UiTheme.CreateRoundedRect(pillRect, 3f * s))
        {
            using (var fill = new SolidBrush(Color.FromArgb(220, 12, 16, 22)))
            {
                g.FillPath(fill, path);
            }

            using var border = new Pen(_theme.WarningAmber, 1f);
            g.DrawPath(border, path);
        }

        TextRenderer.DrawText(
            g,
            label,
            pillFont,
            Rectangle.Round(pillRect),
            _theme.WarningAmber,
            TextFormatFlags.HorizontalCenter |
            TextFormatFlags.VerticalCenter |
            TextFormatFlags.SingleLine |
            TextFormatFlags.NoPrefix);
    }

    private void EnsureWaterfallBitmap()
    {
        if (_waterfallBitmap is not null)
        {
            return;
        }

        _waterfallBitmap = new Bitmap(WaterfallColumns, WaterfallRows, PixelFormat.Format32bppArgb);
        FillWaterfall(WaterfallPalette[0]);
    }

    private void ResetWaterfall()
    {
        _waterfallHead = 0;
        if (_waterfallBitmap is not null)
        {
            FillWaterfall(WaterfallPalette[0]);
        }
    }

    private void FillWaterfall(int argb)
    {
        if (_waterfallBitmap is null)
        {
            return;
        }

        BitmapData data = _waterfallBitmap.LockBits(
            new Rectangle(0, 0, WaterfallColumns, WaterfallRows),
            ImageLockMode.WriteOnly,
            PixelFormat.Format32bppArgb);
        try
        {
            int[] blank = new int[WaterfallColumns];
            Array.Fill(blank, argb);
            for (int row = 0; row < WaterfallRows; row++)
            {
                Marshal.Copy(blank, 0, IntPtr.Add(data.Scan0, row * data.Stride), WaterfallColumns);
            }
        }
        finally
        {
            _waterfallBitmap.UnlockBits(data);
        }
    }

    private void PushWaterfallRow()
    {
        int n = _spectrumLength;
        if (n <= 0)
        {
            return;
        }

        EnsureWaterfallBitmap();
        if (_waterfallBitmap is null)
        {
            return;
        }

        int[] palette = WaterfallPalette;
        for (int col = 0; col < WaterfallColumns; col++)
        {
            int start = (int)((long)col * n / WaterfallColumns);
            int end = (int)((long)(col + 1) * n / WaterfallColumns);
            if (start >= n)
            {
                start = n - 1;
            }

            if (end <= start)
            {
                end = Math.Min(n, start + 1);
            }

            float peak = -120f;
            for (int b = start; b < end; b++)
            {
                float v = _spectrumBuffer[b];
                if (float.IsFinite(v) && v > peak)
                {
                    peak = v;
                }
            }

            float normalized = Math.Clamp((peak + 120f) / 120f, 0f, 1f);
            int index = (int)MathF.Round(MathF.Pow(normalized, 0.8f) * 255f);
            _rowScratch[col] = palette[Math.Clamp(index, 0, 255)];
        }

        int rowY = _waterfallHead;
        BitmapData data = _waterfallBitmap.LockBits(
            new Rectangle(0, rowY, WaterfallColumns, 1),
            ImageLockMode.WriteOnly,
            PixelFormat.Format32bppArgb);
        try
        {
            Marshal.Copy(_rowScratch, 0, data.Scan0, WaterfallColumns);
        }
        finally
        {
            _waterfallBitmap.UnlockBits(data);
        }

        _waterfallHead = (_waterfallHead + 1) % WaterfallRows;
    }

    private static float DbToY(float db, RectangleF rect)
    {
        float normalized = (Math.Clamp(db, -120f, 0f) + 120f) / 120f;
        return rect.Bottom - normalized * rect.Height;
    }

    private static int[] BuildWaterfallPalette()
    {
        (double T, Color C)[] stops =
        {
            (0.00, Color.FromArgb(3, 6, 14)),
            (0.16, Color.FromArgb(8, 24, 74)),
            (0.34, Color.FromArgb(6, 88, 168)),
            (0.50, Color.FromArgb(0, 178, 198)),
            (0.64, Color.FromArgb(46, 214, 138)),
            (0.76, Color.FromArgb(226, 222, 70)),
            (0.88, Color.FromArgb(252, 140, 36)),
            (1.00, Color.FromArgb(255, 252, 236))
        };

        var palette = new int[256];
        for (int i = 0; i < 256; i++)
        {
            double t = i / 255.0;
            int segment = 0;
            while (segment < stops.Length - 2 && t > stops[segment + 1].T)
            {
                segment++;
            }

            double t0 = stops[segment].T;
            double t1 = stops[segment + 1].T;
            double u = t1 > t0 ? Math.Clamp((t - t0) / (t1 - t0), 0.0, 1.0) : 0.0;
            Color a = stops[segment].C;
            Color b = stops[segment + 1].C;
            int r = (int)Math.Round(a.R + (b.R - a.R) * u);
            int g = (int)Math.Round(a.G + (b.G - a.G) * u);
            int bl = (int)Math.Round(a.B + (b.B - a.B) * u);
            palette[i] = unchecked((int)0xFF000000) | (Math.Clamp(r, 0, 255) << 16) | (Math.Clamp(g, 0, 255) << 8) | Math.Clamp(bl, 0, 255);
        }

        return palette;
    }
}
