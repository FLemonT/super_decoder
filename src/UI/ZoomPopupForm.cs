using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Windows.Forms;

namespace SuperDecoder;

/// <summary>
/// Modeless resizable inspector popup for examining decoded SSTV/WEFAX images (zoom & pan)
/// and digital text streams (CW, RTTY, PSK, AX.25) in detail while live reception continues.
/// </summary>
internal sealed class ZoomPopupForm : Form
{
    private UiTheme _theme;
    private UiLanguage _lang;
    private Mode _activeMode;
    private bool _showingText;
    private float _textFontSizePt = 10.5f;
    private Font _textFont;
    private string _currentText = string.Empty;

    private readonly Panel _toolbar;
    private readonly ActionButton _tabImageBtn;
    private readonly ActionButton _tabTextBtn;

    // Image toolbar controls
    private readonly ActionButton _fitBtn;
    private readonly ActionButton _oneToOneBtn;
    private readonly ActionButton _twoXBtn;
    private readonly ActionButton _zoomOutBtn;
    private readonly ActionButton _zoomInBtn;
    private readonly Label _imageInfoLabel;
    private readonly ActionButton _copyImageBtn;

    // Text toolbar controls
    private readonly ActionButton _wrapBtn;
    private readonly ActionButton _fontSmallerBtn;
    private readonly ActionButton _fontLargerBtn;
    private readonly Label _textInfoLabel;
    private readonly ActionButton _copyTextBtn;

    private readonly ZoomImageCanvas _canvas;
    private readonly TextBox _textBox;

    public ZoomPopupForm(UiTheme theme, UiFontSet fonts, UiLanguage lang, bool openTextTab)
    {
        _theme = theme;
        _lang = lang;
        _showingText = openTextTab;
        _textFont = CreateMonoFont(_textFontSizePt);

        AutoScaleMode = AutoScaleMode.Dpi;
        KeyPreview = true;
        StartPosition = FormStartPosition.CenterScreen;
        ShowIcon = false;
        MinimizeBox = true;
        MaximizeBox = true;

        float scale = DeviceDpi / 96f;
        MinimumSize = new Size((int)(420 * scale), (int)(320 * scale));
        Size = new Size((int)(760 * scale), (int)(560 * scale));

        _toolbar = new Panel { Dock = DockStyle.Top, Height = (int)(38 * scale) };

        _tabImageBtn = new ActionButton { Kind = ButtonKind.Subtle };
        _tabImageBtn.Click += (_, _) => SetActiveTab(showText: false);

        _tabTextBtn = new ActionButton { Kind = ButtonKind.Subtle };
        _tabTextBtn.Click += (_, _) => SetActiveTab(showText: true);

        _canvas = new ZoomImageCanvas { Dock = DockStyle.Fill };
        _fitBtn = new ActionButton { Kind = ButtonKind.Default };
        _fitBtn.Click += (_, _) => { _canvas.SetFitMode(); UpdateToolbarInfo(); };

        _oneToOneBtn = new ActionButton { Kind = ButtonKind.Default, Text = "1:1" };
        _oneToOneBtn.Click += (_, _) => { _canvas.SetExplicitZoom(1.0f); UpdateToolbarInfo(); };

        _twoXBtn = new ActionButton { Kind = ButtonKind.Default, Text = "2×" };
        _twoXBtn.Click += (_, _) => { _canvas.SetExplicitZoom(2.0f); UpdateToolbarInfo(); };

        _zoomOutBtn = new ActionButton { Kind = ButtonKind.Default, Text = "−" };
        _zoomOutBtn.Click += (_, _) => { _canvas.StepZoom(1f / 1.25f); UpdateToolbarInfo(); };

        _zoomInBtn = new ActionButton { Kind = ButtonKind.Default, Text = "+" };
        _zoomInBtn.Click += (_, _) => { _canvas.StepZoom(1.25f); UpdateToolbarInfo(); };

        _imageInfoLabel = new Label { AutoSize = false, TextAlign = ContentAlignment.MiddleLeft };

        _copyImageBtn = new ActionButton { Kind = ButtonKind.Primary };
        _copyImageBtn.Click += (_, _) => CopyCurrentImage();

        _wrapBtn = new ActionButton { Kind = ButtonKind.Subtle, ActiveHighlight = true };
        _wrapBtn.Click += (_, _) => ToggleWordWrap();

        _fontSmallerBtn = new ActionButton { Kind = ButtonKind.Default, Text = "A−" };
        _fontSmallerBtn.Click += (_, _) => AdjustTextFont(-1.0f);

        _fontLargerBtn = new ActionButton { Kind = ButtonKind.Default, Text = "A+" };
        _fontLargerBtn.Click += (_, _) => AdjustTextFont(1.0f);

        _textInfoLabel = new Label { AutoSize = false, TextAlign = ContentAlignment.MiddleLeft };

        _copyTextBtn = new ActionButton { Kind = ButtonKind.Primary };
        _copyTextBtn.Click += (_, _) => CopyCurrentText();

        _toolbar.Controls.AddRange(new Control[]
        {
            _tabImageBtn, _tabTextBtn,
            _fitBtn, _oneToOneBtn, _twoXBtn, _zoomOutBtn, _zoomInBtn, _imageInfoLabel, _copyImageBtn,
            _wrapBtn, _fontSmallerBtn, _fontLargerBtn, _textInfoLabel, _copyTextBtn
        });
        _toolbar.Resize += (_, _) => LayoutToolbar();

        _canvas.ZoomChanged += (_, _) => UpdateToolbarInfo();

        _textBox = new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ReadOnly = true,
            WordWrap = true,
            ScrollBars = ScrollBars.Vertical,
            BorderStyle = BorderStyle.FixedSingle,
            Font = _textFont
        };

        Controls.Add(_canvas);
        Controls.Add(_textBox);
        Controls.Add(_toolbar);

        ApplyThemeAndLanguage(theme, fonts, lang);
        SetActiveTab(_showingText);
    }

    public void SelectTab(bool showText) => SetActiveTab(showText);

    public void ApplyThemeAndLanguage(UiTheme theme, UiFontSet fonts, UiLanguage lang)
    {
        _theme = theme;
        _lang = lang;

        BackColor = theme.BaseBack;
        ForeColor = theme.TextPrimary;
        Font = fonts.Body;

        _toolbar.BackColor = theme.CardBack;
        _canvas.ApplyTheme(theme, fonts.Body);

        _textBox.BackColor = theme.ScopeBack;
        _textBox.ForeColor = theme.TextPrimary;

        foreach (Control c in _toolbar.Controls)
        {
            if (c is ActionButton btn)
            {
                btn.Font = fonts.SmallBold;
                btn.ApplyTheme(theme);
            }
            else if (c is Label lbl)
            {
                lbl.Font = fonts.MonoSmall;
                lbl.ForeColor = theme.TextMuted;
                lbl.BackColor = theme.CardBack;
            }
        }

        _tabImageBtn.Text = UiStrings.TabImage(lang);
        _tabTextBtn.Text = UiStrings.TabText(lang);
        _fitBtn.Text = UiStrings.BtnFit(lang);
        _copyImageBtn.Text = UiStrings.BtnCopyImage(lang);
        _wrapBtn.Text = UiStrings.BtnWrap(lang);
        _copyTextBtn.Text = UiStrings.BtnCopyText(lang);

        Text = UiStrings.ZoomWindowTitle(lang, UiStrings.ModeShortName(_activeMode, lang));
        LayoutToolbar();
        UpdateToolbarInfo();
    }

    public void UpdateContent(Bitmap? bitmap, string text, Mode mode)
    {
        if (_activeMode != mode)
        {
            _activeMode = mode;
            Text = UiStrings.ZoomWindowTitle(_lang, UiStrings.ModeShortName(mode, _lang));
        }

        _canvas.SetBitmap(bitmap);

        string safeText = text ?? string.Empty;
        if (!string.Equals(_currentText, safeText, StringComparison.Ordinal))
        {
            bool wasEmpty = _currentText.Length == 0;
            bool isAppend = !wasEmpty && safeText.StartsWith(_currentText, StringComparison.Ordinal);
            bool atEnd = _textBox.SelectionLength == 0 &&
                         _textBox.SelectionStart >= Math.Max(0, _currentText.Length - 4);

            if (isAppend && atEnd)
            {
                _textBox.AppendText(safeText.Substring(_currentText.Length));
            }
            else
            {
                int selStart = _textBox.SelectionStart;
                int selLen = _textBox.SelectionLength;
                _textBox.Text = safeText;
                if (selStart <= safeText.Length)
                {
                    _textBox.SelectionStart = selStart;
                    _textBox.SelectionLength = Math.Min(selLen, safeText.Length - selStart);
                }
            }

            _currentText = safeText;
        }

        _copyImageBtn.Enabled = bitmap is not null;
        _copyTextBtn.Enabled = _currentText.Length > 0;
        UpdateToolbarInfo();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Escape)
        {
            Close();
            e.Handled = true;
        }
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        float scale = DeviceDpi / 96f;
        _toolbar.Height = (int)(38 * scale);
        LayoutToolbar();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _textFont.Dispose();
        }

        base.Dispose(disposing);
    }

    private void SetActiveTab(bool showText)
    {
        _showingText = showText;
        _tabImageBtn.ActiveHighlight = !showText;
        _tabTextBtn.ActiveHighlight = showText;

        _canvas.Visible = !showText;
        _textBox.Visible = showText;

        _fitBtn.Visible = !showText;
        _oneToOneBtn.Visible = !showText;
        _twoXBtn.Visible = !showText;
        _zoomOutBtn.Visible = !showText;
        _zoomInBtn.Visible = !showText;
        _imageInfoLabel.Visible = !showText;
        _copyImageBtn.Visible = !showText;

        _wrapBtn.Visible = showText;
        _fontSmallerBtn.Visible = showText;
        _fontLargerBtn.Visible = showText;
        _textInfoLabel.Visible = showText;
        _copyTextBtn.Visible = showText;

        LayoutToolbar();
        UpdateToolbarInfo();
    }

    private void LayoutToolbar()
    {
        float scale = DeviceDpi / 96f;
        int pad = (int)Math.Round(6 * scale);
        int gap = (int)Math.Round(4 * scale);
        int btnH = Math.Max(22, _toolbar.Height - pad * 2);
        int y = (_toolbar.Height - btnH) / 2;

        int x = pad;
        int tabW = (int)Math.Round(56 * scale);
        _tabImageBtn.SetBounds(x, y, tabW, btnH);
        x += tabW + gap;
        _tabTextBtn.SetBounds(x, y, tabW, btnH);
        x += tabW + pad * 2;

        int copyW = (int)Math.Round(90 * scale);
        int rightBtnX = Math.Max(x + 40, _toolbar.ClientSize.Width - pad - copyW);

        if (!_showingText)
        {
            int smallW = (int)Math.Round(42 * scale);
            int stepW = (int)Math.Round(28 * scale);

            _fitBtn.SetBounds(x, y, smallW, btnH);
            x += smallW + gap;
            _oneToOneBtn.SetBounds(x, y, (int)(36 * scale), btnH);
            x += (int)(36 * scale) + gap;
            _twoXBtn.SetBounds(x, y, (int)(34 * scale), btnH);
            x += (int)(34 * scale) + gap;
            _zoomOutBtn.SetBounds(x, y, stepW, btnH);
            x += stepW + gap;
            _zoomInBtn.SetBounds(x, y, stepW, btnH);
            x += stepW + pad;

            _copyImageBtn.SetBounds(rightBtnX, y, copyW, btnH);
            _imageInfoLabel.SetBounds(x, y, Math.Max(10, rightBtnX - x - gap), btnH);
        }
        else
        {
            int wrapW = (int)Math.Round(54 * scale);
            int stepW = (int)Math.Round(34 * scale);

            _wrapBtn.SetBounds(x, y, wrapW, btnH);
            x += wrapW + gap;
            _fontSmallerBtn.SetBounds(x, y, stepW, btnH);
            x += stepW + gap;
            _fontLargerBtn.SetBounds(x, y, stepW, btnH);
            x += stepW + pad;

            _copyTextBtn.SetBounds(rightBtnX, y, copyW, btnH);
            _textInfoLabel.SetBounds(x, y, Math.Max(10, rightBtnX - x - gap), btnH);
        }
    }

    private void UpdateToolbarInfo()
    {
        if (!_showingText)
        {
            _fitBtn.ActiveHighlight = _canvas.IsFitMode;
            Bitmap? bmp = _canvas.CurrentBitmap;
            if (bmp is not null)
            {
                _imageInfoLabel.Text = string.Create(
                    CultureInfo.InvariantCulture,
                    $"{_canvas.EffectiveZoom * 100f:F0}% · {bmp.Width}×{bmp.Height}");
            }
            else
            {
                _imageInfoLabel.Text = UiStrings.WaitingImage(_lang);
            }
        }
        else
        {
            _textInfoLabel.Text = UiStrings.CharsCount(_lang, _currentText.Length);
        }
    }

    private void ToggleWordWrap()
    {
        _textBox.WordWrap = !_textBox.WordWrap;
        _textBox.ScrollBars = _textBox.WordWrap ? ScrollBars.Vertical : ScrollBars.Both;
        _wrapBtn.ActiveHighlight = _textBox.WordWrap;
    }

    private void AdjustTextFont(float deltaPt)
    {
        float next = Math.Clamp(_textFontSizePt + deltaPt, 8.0f, 22.0f);
        if (MathF.Abs(next - _textFontSizePt) < 0.05f)
        {
            return;
        }

        _textFontSizePt = next;
        Font old = _textFont;
        _textFont = CreateMonoFont(_textFontSizePt);
        _textBox.Font = _textFont;
        old.Dispose();
    }

    private static Font CreateMonoFont(float pt)
    {
        try
        {
            return new Font("Consolas", pt, FontStyle.Regular, GraphicsUnit.Point);
        }
        catch
        {
            return new Font(FontFamily.GenericMonospace, pt, FontStyle.Regular, GraphicsUnit.Point);
        }
    }

    private void CopyCurrentImage()
    {
        try
        {
            Bitmap? bmp = _canvas.CurrentBitmap;
            if (bmp is not null)
            {
                using var copy = new Bitmap(bmp);
                Clipboard.SetImage(copy);
            }
        }
        catch
        {
            // Guard against clipboard lock contention.
        }
    }

    private void CopyCurrentText()
    {
        try
        {
            if (_currentText.Length > 0)
            {
                Clipboard.SetText(_currentText);
            }
        }
        catch
        {
            // Guard against clipboard lock contention.
        }
    }

    /// <summary>
    /// Interactive pan-and-zoom canvas supporting cursor-anchored mouse wheel zoom and double-click toggle.
    /// </summary>
    private sealed class ZoomImageCanvas : Control
    {
        private UiTheme _theme = UiTheme.FromHost(SystemColors.Control, SystemColors.ControlText);
        private Bitmap? _bitmap;
        private bool _fitMode = true;
        private float _zoom = 1.0f;
        private PointF _panOffset;
        private bool _dragging;
        private Point _dragStartMouse;
        private PointF _dragStartPan;

        public event EventHandler? ZoomChanged;

        public ZoomImageCanvas()
        {
            SetStyle(
                ControlStyles.UserPaint |
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw |
                ControlStyles.Selectable,
                true);
        }

        public Bitmap? CurrentBitmap => _bitmap;
        public bool IsFitMode => _fitMode;
        public float EffectiveZoom => _fitMode ? ComputeFitZoom() : _zoom;

        public void ApplyTheme(UiTheme theme, Font font)
        {
            _theme = theme;
            Font = font;
            BackColor = theme.ScopeBack;
            Invalidate();
        }

        public void SetBitmap(Bitmap? bitmap)
        {
            bool sizeChanged = (_bitmap?.Width != bitmap?.Width) || (_bitmap?.Height != bitmap?.Height);
            _bitmap = bitmap;
            if (sizeChanged && _fitMode)
            {
                _panOffset = PointF.Empty;
            }

            Invalidate();
        }

        public void SetFitMode()
        {
            _fitMode = true;
            _panOffset = PointF.Empty;
            Invalidate();
            ZoomChanged?.Invoke(this, EventArgs.Empty);
        }

        public void SetExplicitZoom(float zoom)
        {
            _fitMode = false;
            _zoom = Math.Clamp(zoom, 0.1f, 16.0f);
            _panOffset = PointF.Empty;
            Invalidate();
            ZoomChanged?.Invoke(this, EventArgs.Empty);
        }

        public void StepZoom(float factor)
        {
            float current = EffectiveZoom;
            _fitMode = false;
            _zoom = Math.Clamp(current * factor, 0.1f, 16.0f);
            Invalidate();
            ZoomChanged?.Invoke(this, EventArgs.Empty);
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (_bitmap is null || e.Delta == 0)
            {
                return;
            }

            float oldZoom = EffectiveZoom;
            float factor = e.Delta > 0 ? 1.2f : (1f / 1.2f);
            float newZoom = Math.Clamp(oldZoom * factor, 0.1f, 16.0f);

            // Anchor zoom around mouse cursor position relative to viewport center
            float cx = Width * 0.5f + _panOffset.X;
            float cy = Height * 0.5f + _panOffset.Y;
            float ratio = newZoom / Math.Max(0.001f, oldZoom);

            _panOffset = new PointF(
                (e.X - Width * 0.5f) - (e.X - cx) * ratio,
                (e.Y - Height * 0.5f) - (e.Y - cy) * ratio);
            _fitMode = false;
            _zoom = newZoom;

            Invalidate();
            ZoomChanged?.Invoke(this, EventArgs.Empty);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            Focus();
            if (e.Button == MouseButtons.Left && _bitmap is not null)
            {
                _dragging = true;
                _dragStartMouse = e.Location;
                _dragStartPan = _panOffset;
                Cursor = Cursors.SizeAll;
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (_dragging)
            {
                _fitMode = false;
                _zoom = EffectiveZoom;
                _panOffset = new PointF(
                    _dragStartPan.X + (e.X - _dragStartMouse.X),
                    _dragStartPan.Y + (e.Y - _dragStartMouse.Y));
                Invalidate();
                ZoomChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (_dragging)
            {
                _dragging = false;
                Cursor = Cursors.Default;
            }
        }

        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            base.OnMouseDoubleClick(e);
            if (e.Button == MouseButtons.Left && _bitmap is not null)
            {
                if (_fitMode)
                {
                    SetExplicitZoom(1.0f);
                }
                else
                {
                    SetFitMode();
                }
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(_theme.ScopeBack);

            if (_bitmap is null || _bitmap.Width <= 0 || _bitmap.Height <= 0)
            {
                return;
            }

            float z = EffectiveZoom;
            float drawW = Math.Max(1f, _bitmap.Width * z);
            float drawH = Math.Max(1f, _bitmap.Height * z);
            float drawX = (Width - drawW) * 0.5f + (_fitMode ? 0f : _panOffset.X);
            float drawY = (Height - drawH) * 0.5f + (_fitMode ? 0f : _panOffset.Y);
            var dest = new RectangleF(drawX, drawY, drawW, drawH);

            InterpolationMode oldInterp = g.InterpolationMode;
            PixelOffsetMode oldOffset = g.PixelOffsetMode;
            try
            {
                if (z >= 1.5f)
                {
                    g.InterpolationMode = InterpolationMode.NearestNeighbor;
                    g.PixelOffsetMode = PixelOffsetMode.Half;
                }
                else if (z < 0.85f)
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                }
                else
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                }

                g.DrawImage(_bitmap, dest);
            }
            finally
            {
                g.InterpolationMode = oldInterp;
                g.PixelOffsetMode = oldOffset;
            }

            using var framePen = new Pen(_theme.CardBorder, 1f);
            g.DrawRectangle(framePen, dest.X, dest.Y, dest.Width, dest.Height);
        }

        private float ComputeFitZoom()
        {
            if (_bitmap is null || _bitmap.Width <= 0 || _bitmap.Height <= 0)
            {
                return 1.0f;
            }

            float pad = 16f * (DeviceDpi / 96f);
            float availW = Math.Max(16f, Width - pad * 2f);
            float availH = Math.Max(16f, Height - pad * 2f);
            return Math.Clamp(Math.Min(availW / _bitmap.Width, availH / _bitmap.Height), 0.05f, 16.0f);
        }
    }
}
