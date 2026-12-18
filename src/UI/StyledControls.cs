using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace SuperDecoder;

internal enum ButtonKind
{
    Default,
    Primary,
    Danger,
    Subtle
}

/// <summary>
/// Modern DPI-aware rounded button adapting seamlessly to dark and light host themes.
/// </summary>
internal sealed class ActionButton : Button
{
    private UiTheme _theme = UiTheme.FromHost(SystemColors.Control, SystemColors.ControlText);
    private ButtonKind _kind = ButtonKind.Default;
    private bool _hovered;
    private bool _pressed;
    private bool _activeHighlight;

    public ActionButton()
    {
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        SetStyle(
            ControlStyles.UserPaint |
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw,
            true);
        Cursor = Cursors.Hand;
    }

    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public ButtonKind Kind
    {
        get => _kind;
        set
        {
            if (_kind != value)
            {
                _kind = value;
                Invalidate();
            }
        }
    }

    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool ActiveHighlight
    {
        get => _activeHighlight;
        set
        {
            if (_activeHighlight != value)
            {
                _activeHighlight = value;
                Invalidate();
            }
        }
    }

    public void ApplyTheme(UiTheme theme)
    {
        _theme = theme;
        BackColor = theme.CardBack;
        ForeColor = theme.TextPrimary;
        Invalidate();
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        base.OnMouseEnter(e);
        _hovered = true;
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hovered = false;
        _pressed = false;
        Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs mevent)
    {
        base.OnMouseDown(mevent);
        if (mevent.Button == MouseButtons.Left)
        {
            _pressed = true;
            Invalidate();
        }
    }

    protected override void OnMouseUp(MouseEventArgs mevent)
    {
        base.OnMouseUp(mevent);
        _pressed = false;
        Invalidate();
    }

    protected override void OnEnabledChanged(EventArgs e)
    {
        base.OnEnabledChanged(e);
        Cursor = Enabled ? Cursors.Hand : Cursors.Default;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs pevent)
    {
        Graphics g = pevent.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Parent?.BackColor ?? _theme.CardBack);

        float scale = DeviceDpi / 96f;
        float radius = 4.5f * scale;
        var rect = new RectangleF(0.5f, 0.5f, Math.Max(2f, Width - 1.5f), Math.Max(2f, Height - 1.5f));

        Color fill;
        Color border;
        Color text;

        if (!Enabled)
        {
            fill = _theme.ButtonDisabledBack;
            border = UiTheme.Blend(_theme.CardBorder, _theme.CardBack, 0.35);
            text = _theme.ButtonDisabledText;
        }
        else if (_kind == ButtonKind.Primary)
        {
            fill = _pressed
                ? UiTheme.Blend(_theme.Accent, Color.Black, 0.18)
                : (_hovered ? _theme.AccentHover : _theme.Accent);
            border = fill;
            text = _theme.AccentText;
        }
        else if (_kind == ButtonKind.Danger)
        {
            fill = _pressed
                ? UiTheme.Blend(_theme.DangerRed, Color.Black, 0.18)
                : (_hovered ? _theme.DangerHover : _theme.DangerSoft);
            border = _theme.DangerRed;
            text = _hovered || _pressed ? Color.White : _theme.DangerRed;
        }
        else if (_kind == ButtonKind.Subtle)
        {
            fill = _pressed
                ? _theme.ButtonPressed
                : (_hovered ? _theme.ButtonHover : (_activeHighlight ? _theme.AccentSoft : Color.Transparent));
            border = _activeHighlight ? _theme.Accent : (_hovered ? _theme.ButtonBorder : _theme.CardBorder);
            text = _activeHighlight ? _theme.Accent : _theme.TextPrimary;
        }
        else
        {
            fill = _pressed
                ? _theme.ButtonPressed
                : (_hovered ? _theme.ButtonHover : (_activeHighlight ? _theme.LiveGreenSoft : _theme.ButtonBack));
            border = _activeHighlight ? _theme.LiveGreen : _theme.ButtonBorder;
            text = _theme.TextPrimary;
        }

        using (GraphicsPath path = UiTheme.CreateRoundedRect(rect, radius))
        {
            if (fill.A > 0)
            {
                using var fillBrush = new SolidBrush(fill);
                g.FillPath(fillBrush, path);
            }

            using var borderPen = new Pen(border, 1f);
            g.DrawPath(borderPen, path);
        }

        if (Focused && ShowFocusCues && Enabled)
        {
            var focusRect = RectangleF.Inflate(rect, -2f * scale, -2f * scale);
            using GraphicsPath focusPath = UiTheme.CreateRoundedRect(focusRect, Math.Max(2f, radius - 1.5f));
            using var focusPen = new Pen(Color.FromArgb(140, _theme.Accent), 1f) { DashStyle = DashStyle.Dot };
            g.DrawPath(focusPen, focusPath);
        }

        int padX = Math.Max(3, (int)Math.Round(4 * scale));
        var textBounds = new Rectangle(padX, 0, Math.Max(4, Width - padX * 2), Height);
        TextRenderer.DrawText(
            g,
            Text,
            Font,
            textBounds,
            text,
            TextFormatFlags.HorizontalCenter |
            TextFormatFlags.VerticalCenter |
            TextFormatFlags.SingleLine |
            TextFormatFlags.EndEllipsis |
            TextFormatFlags.NoPrefix);
    }
}

/// <summary>
/// Keep native dropdown navigation, with a high-contrast selection face in both SDR# themes.
/// </summary>
internal sealed class ThemedComboBox : ComboBox
{
    private UiTheme _palette = UiTheme.FromHost(SystemColors.Control, SystemColors.ControlText);
    public ThemedComboBox()
    {
        DropDownStyle = ComboBoxStyle.DropDownList;
        FlatStyle = FlatStyle.Flat;
        SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw, true);
        IntegralHeight = true;
        MaxDropDownItems = 14;
    }

    public void ApplyTheme(UiTheme theme, Font font)
    {
        _palette = theme;
        Font = font;
        BackColor = theme.InputBack;
        ForeColor = theme.TextPrimary;
        Invalidate();
    }

    protected override void OnSelectedIndexChanged(EventArgs e)
    {
        base.OnSelectedIndexChanged(e);
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        int pad = Math.Max(5, DeviceDpi / 16);
        var g = e.Graphics;
        g.Clear(BackColor);
        Color textColor = Enabled ? ForeColor : _palette.ButtonDisabledText;
        using var border = new Pen(Focused ? _palette.Accent : _palette.InputBorder);
        g.DrawRectangle(border, 0, 0, Width - 1, Height - 1);
        TextRenderer.DrawText(g, GetItemText(SelectedItem), Font,
            new Rectangle(pad, 0, Math.Max(1, Width - 5 * pad), Height), textColor,
            TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix |
            TextFormatFlags.EndEllipsis | TextFormatFlags.VerticalCenter);
        int x = Width - 2 * pad, y = Height / 2;
        using var arrow = new Pen(textColor, 1.5f);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.DrawLines(arrow, new Point[] { new(x - 4, y - 2), new(x, y + 2), new(x + 4, y - 2) });
    }
}
/// <summary>
/// Rounded section card with a compact header bar and optional right-aligned status indicator.
/// </summary>
internal sealed class SectionCard : Panel
{
    private UiTheme _theme = UiTheme.FromHost(SystemColors.Control, SystemColors.ControlText);
    private Font? _headerFont;
    private Font? _statusFont;
    private string _title = string.Empty;
    private string _statusText = string.Empty;
    private Color? _statusColor;

    public SectionCard()
    {
        SetStyle(
            ControlStyles.UserPaint |
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw,
            true);
    }

    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string Title
    {
        get => _title;
        set
        {
            if (!string.Equals(_title, value, StringComparison.Ordinal))
            {
                _title = value;
                Invalidate();
            }
        }
    }

    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string StatusText
    {
        get => _statusText;
        set
        {
            if (!string.Equals(_statusText, value, StringComparison.Ordinal))
            {
                _statusText = value;
                Invalidate();
            }
        }
    }

    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color? StatusColor
    {
        get => _statusColor;
        set
        {
            if (_statusColor != value)
            {
                _statusColor = value;
                Invalidate();
            }
        }
    }

    public int HeaderHeight => (int)Math.Round(24 * (DeviceDpi / 96f));

    public void ApplyTheme(UiTheme theme, UiFontSet fonts)
    {
        _theme = theme;
        _headerFont = fonts.SectionHeader;
        _statusFont = fonts.Small;
        BackColor = theme.CardBack;
        ForeColor = theme.TextPrimary;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Parent?.BackColor ?? _theme.BaseBack);

        float scale = DeviceDpi / 96f;
        float radius = 6f * scale;
        var rect = new RectangleF(0.5f, 0.5f, Math.Max(2f, Width - 1.5f), Math.Max(2f, Height - 1.5f));

        using (GraphicsPath path = UiTheme.CreateRoundedRect(rect, radius))
        {
            using (var fill = new SolidBrush(_theme.CardBack))
            {
                g.FillPath(fill, path);
            }

            using (var border = new Pen(_theme.CardBorder, 1f))
            {
                g.DrawPath(border, path);
            }
        }

        int padX = (int)Math.Round(8 * scale);
        int hdrH = HeaderHeight;
        Font hdrFont = _headerFont ?? Font;
        Font stFont = _statusFont ?? Font;

        int statusWidth = 0;
        if (!string.IsNullOrEmpty(_statusText))
        {
            Size stSize = TextRenderer.MeasureText(g, _statusText, stFont, new Size(Width / 2, hdrH), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
            statusWidth = Math.Min(Width / 2, stSize.Width + padX);
            var stRect = new Rectangle(Width - padX - statusWidth, 1, statusWidth, hdrH);
            TextRenderer.DrawText(
                g,
                _statusText,
                stFont,
                stRect,
                _statusColor ?? _theme.TextMuted,
                TextFormatFlags.Right |
                TextFormatFlags.VerticalCenter |
                TextFormatFlags.SingleLine |
                TextFormatFlags.EndEllipsis |
                TextFormatFlags.NoPrefix);
        }

        if (!string.IsNullOrEmpty(_title))
        {
            var titleRect = new Rectangle(padX, 1, Math.Max(10, Width - padX * 2 - statusWidth), hdrH);
            TextRenderer.DrawText(
                g,
                _title,
                hdrFont,
                titleRect,
                _theme.TextMuted,
                TextFormatFlags.Left |
                TextFormatFlags.VerticalCenter |
                TextFormatFlags.SingleLine |
                TextFormatFlags.EndEllipsis |
                TextFormatFlags.NoPrefix);
        }
    }
}

/// <summary>
/// Aspect-ratio preserving decoded SSTV / WEFAX image canvas with click-to-zoom trigger.
/// </summary>
internal sealed class DecodedImageView : Control
{
    private UiTheme _theme = UiTheme.FromHost(SystemColors.Control, SystemColors.ControlText);
    private Font? _badgeFont;
    private Bitmap? _bitmap;
    private string _emptyText = string.Empty;
    private string _zoomHint = string.Empty;
    private bool _hovered;

    public event EventHandler? ZoomRequested;

    public DecodedImageView()
    {
        SetStyle(
            ControlStyles.UserPaint |
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw |
            ControlStyles.Selectable,
            true);
        TabStop = true;
    }

    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Bitmap? DecodedBitmap
    {
        get => _bitmap;
        set
        {
            _bitmap = value;
            Cursor = _bitmap is not null ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }
    }

    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string EmptyText
    {
        get => _emptyText;
        set
        {
            if (!string.Equals(_emptyText, value, StringComparison.Ordinal))
            {
                _emptyText = value;
                Invalidate();
            }
        }
    }

    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string ZoomHint
    {
        get => _zoomHint;
        set
        {
            if (!string.Equals(_zoomHint, value, StringComparison.Ordinal))
            {
                _zoomHint = value;
                Invalidate();
            }
        }
    }

    public void ApplyTheme(UiTheme theme, UiFontSet fonts)
    {
        _theme = theme;
        _badgeFont = fonts.MonoSmall;
        Font = fonts.Small;
        BackColor = theme.ScopeBack;
        ForeColor = theme.TextMuted;
        Invalidate();
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        base.OnMouseEnter(e);
        _hovered = true;
        if (_bitmap is not null)
        {
            Invalidate();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hovered = false;
        if (_bitmap is not null)
        {
            Invalidate();
        }
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (e.Button == MouseButtons.Left && _bitmap is not null)
        {
            ZoomRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (_bitmap is not null && e.KeyCode is Keys.Enter or Keys.Space)
        {
            ZoomRequested?.Invoke(this, EventArgs.Empty);
            e.Handled = true;
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Parent?.BackColor ?? _theme.CardBack);

        float scale = DeviceDpi / 96f;
        float radius = 5f * scale;
        var outer = new RectangleF(0.5f, 0.5f, Math.Max(2f, Width - 1.5f), Math.Max(2f, Height - 1.5f));

        using (GraphicsPath path = UiTheme.CreateRoundedRect(outer, radius))
        {
            using (var bg = new SolidBrush(_theme.ScopeBack))
            {
                g.FillPath(bg, path);
            }

            Color borderColor = _hovered && _bitmap is not null ? _theme.Accent : _theme.InputBorder;
            using (var borderPen = new Pen(borderColor, 1f))
            {
                g.DrawPath(borderPen, path);
            }
        }

        if (_bitmap is null || _bitmap.Width <= 0 || _bitmap.Height <= 0)
        {
            // Subtle crosshair reticle in empty state
            float cx = Width * 0.5f;
            float cy = Height * 0.42f;
            float r = 11f * scale;
            using (var iconPen = new Pen(_theme.ScopeCenterLine, 1.2f * scale))
            {
                g.DrawEllipse(iconPen, cx - r, cy - r, r * 2f, r * 2f);
                g.DrawLine(iconPen, cx - r * 1.4f, cy, cx - r * 0.5f, cy);
                g.DrawLine(iconPen, cx + r * 0.5f, cy, cx + r * 1.4f, cy);
            }

            var textRect = new Rectangle(
                (int)(6 * scale),
                (int)(cy + r + 4 * scale),
                Math.Max(10, Width - (int)(12 * scale)),
                Math.Max(16, Height - (int)(cy + r + 8 * scale)));

            TextRenderer.DrawText(
                g,
                _emptyText,
                Font,
                textRect,
                _theme.TextMuted,
                TextFormatFlags.HorizontalCenter |
                TextFormatFlags.Top |
                TextFormatFlags.WordBreak |
                TextFormatFlags.NoPrefix);
            return;
        }

        float pad = 4f * scale;
        float availW = Math.Max(4f, Width - pad * 2f);
        float availH = Math.Max(4f, Height - pad * 2f);

        float ratio = Math.Min(availW / _bitmap.Width, availH / _bitmap.Height);
        float drawW = Math.Max(1f, _bitmap.Width * ratio);
        float drawH = Math.Max(1f, _bitmap.Height * ratio);
        float drawX = pad + (availW - drawW) * 0.5f;
        float drawY = pad + (availH - drawH) * 0.5f;
        var destRect = new RectangleF(drawX, drawY, drawW, drawH);

        InterpolationMode oldInterp = g.InterpolationMode;
        PixelOffsetMode oldOffset = g.PixelOffsetMode;
        try
        {
            if (ratio >= 1.8f)
            {
                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode = PixelOffsetMode.Half;
            }
            else if (ratio < 0.85f)
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            }
            else
            {
                g.InterpolationMode = InterpolationMode.HighQualityBilinear;
            }

            g.DrawImage(_bitmap, destRect);
        }
        finally
        {
            g.InterpolationMode = oldInterp;
            g.PixelOffsetMode = oldOffset;
        }

        using (var imgFrame = new Pen(Color.FromArgb(80, 255, 255, 255), 1f))
        {
            g.DrawRectangle(imgFrame, destRect.X, destRect.Y, destRect.Width, destRect.Height);
        }

        // Dimensions + zoom pill overlay in bottom-right corner
        Font bFont = _badgeFont ?? Font;
        string badge = _hovered && !string.IsNullOrEmpty(_zoomHint)
            ? $"{_bitmap.Width}×{_bitmap.Height} · {_zoomHint}"
            : $"{_bitmap.Width}×{_bitmap.Height} 🔍";

        Size bSize = TextRenderer.MeasureText(g, badge, bFont, new Size(Width, 24), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
        float pillW = Math.Min(Width - 8f * scale, bSize.Width + 10f * scale);
        float pillH = bSize.Height + 4f * scale;
        var pillRect = new RectangleF(Width - pillW - 5f * scale, Height - pillH - 5f * scale, pillW, pillH);

        using (GraphicsPath pillPath = UiTheme.CreateRoundedRect(pillRect, 3.5f * scale))
        {
            using (var pillBg = new SolidBrush(Color.FromArgb(188, 12, 16, 22)))
            {
                g.FillPath(pillBg, pillPath);
            }

            using (var pillBorder = new Pen(_hovered ? _theme.Accent : Color.FromArgb(110, 200, 220, 240), 1f))
            {
                g.DrawPath(pillBorder, pillPath);
            }
        }

        TextRenderer.DrawText(
            g,
            badge,
            bFont,
            Rectangle.Round(pillRect),
            Color.FromArgb(240, 245, 250),
            TextFormatFlags.HorizontalCenter |
            TextFormatFlags.VerticalCenter |
            TextFormatFlags.SingleLine |
            TextFormatFlags.EndEllipsis |
            TextFormatFlags.NoPrefix);
    }
}
