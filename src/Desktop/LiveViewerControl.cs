using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace SuperDecoder;

/// <summary>
/// Large live decoded output viewer with image zoom/fit/pan and a streaming monospace text view.
/// </summary>
internal sealed class LiveViewerControl : Panel
{
    private readonly UiTheme _theme;
    private readonly UiFontSet _fonts;
    private readonly ToolTip _toolTip = new() { InitialDelay = 350, ReshowDelay = 150, AutoPopDelay = 12000 };

    private readonly Panel _toolbar;
    private readonly ActionButton _imageTab;
    private readonly ActionButton _textTab;
    private readonly ActionButton _fitButton;
    private readonly ActionButton _oneButton;
    private readonly ActionButton _zoomOutButton;
    private readonly ActionButton _zoomInButton;
    private readonly ActionButton _copyImageButton;
    private readonly ActionButton _wrapButton;
    private readonly ActionButton _fontDownButton;
    private readonly ActionButton _fontUpButton;
    private readonly ActionButton _copyTextButton;
    private readonly Label _infoLabel;
    private readonly PanZoomCanvas _canvas;
    private readonly TextBox _textBox;

    private Font _textFont;
    private float _textFontSizePt = 12f;
    private UiLanguage _lang;
    private string _currentText = string.Empty;
    private bool _showingText;
    private bool _hasImage;
    private bool _userPinnedView;
    private bool _inLayout;
    private bool _dragHover;

    public LiveViewerControl(UiTheme theme, UiFontSet fonts, UiLanguage lang)
    {
        _theme = theme;
        _fonts = fonts;
        _lang = lang;

        SetStyle(
            ControlStyles.UserPaint |
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw,
            true);
        BackColor = theme.BaseBack;
        ForeColor = theme.TextPrimary;
        Font = fonts.Body;

        _toolbar = new Panel { BackColor = theme.CardBack };
        _toolbar.Resize += (_, _) => { if (!_inLayout) LayoutToolbar(DeviceDpi / 96f); };
        _toolbar.Paint += (_, e) =>
        {
            using var pen = new Pen(_theme.CardBorder, 1f);
            e.Graphics.DrawLine(pen, 0, _toolbar.Height - 1, _toolbar.Width, _toolbar.Height - 1);
        };
        _canvas = new PanZoomCanvas(theme, fonts);
        _canvas.ZoomChanged += (_, _) => UpdateToolbarState();

        _imageTab = CreateButton(ButtonKind.Subtle);
        _textTab = CreateButton(ButtonKind.Subtle);
        _fitButton = CreateButton(ButtonKind.Default);
        _oneButton = CreateButton(ButtonKind.Default);
        _zoomOutButton = CreateButton(ButtonKind.Default);
        _zoomInButton = CreateButton(ButtonKind.Default);
        _copyImageButton = CreateButton(ButtonKind.Default);
        _wrapButton = CreateButton(ButtonKind.Subtle);
        _fontDownButton = CreateButton(ButtonKind.Default);
        _fontUpButton = CreateButton(ButtonKind.Default);
        _copyTextButton = CreateButton(ButtonKind.Default);

        _infoLabel = new Label
        {
            AutoSize = false,
            AutoEllipsis = true,
            TextAlign = ContentAlignment.MiddleRight,
            Font = fonts.MonoSmall,
            ForeColor = theme.TextMuted,
            BackColor = theme.CardBack,
            UseMnemonic = false,
            Visible = false
        };

        _imageTab.Click += (_, _) => SetView(showText: false, userPinned: true);
        _textTab.Click += (_, _) => SetView(showText: true, userPinned: true);
        _fitButton.Click += (_, _) => { _canvas.SetFitMode(); UpdateToolbarState(); };
        _oneButton.Click += (_, _) => { _canvas.SetOneToOne(); UpdateToolbarState(); };
        _zoomOutButton.Click += (_, _) => { _canvas.StepZoom(1f / 1.25f); UpdateToolbarState(); };
        _zoomInButton.Click += (_, _) => { _canvas.StepZoom(1.25f); UpdateToolbarState(); };
        _copyImageButton.Click += (_, _) => CopyImage();
        _wrapButton.Click += (_, _) => ToggleWordWrap();
        _fontDownButton.Click += (_, _) => AdjustTextFont(-1f);
        _fontUpButton.Click += (_, _) => AdjustTextFont(1f);
        _copyTextButton.Click += (_, _) => CopyText();

        _toolbar.Controls.AddRange(new Control[]
        {
            _imageTab, _textTab,
            _fitButton, _oneButton, _zoomOutButton, _zoomInButton, _copyImageButton,
            _wrapButton, _fontDownButton, _fontUpButton, _copyTextButton,
            _infoLabel
        });
        _infoLabel.SendToBack();

        _textFont = StudioUi.CreateFont("Consolas", _textFontSizePt, FontStyle.Regular);
        _textBox = new TextBox
        {
            Multiline = true,
            ReadOnly = true,
            WordWrap = true,
            ScrollBars = ScrollBars.Vertical,
            BorderStyle = BorderStyle.None,
            BackColor = theme.ScopeBack,
            ForeColor = theme.TextPrimary,
            Font = _textFont,
            HideSelection = false,
            MaxLength = 0
        };

        Controls.Add(_toolbar);
        Controls.Add(_canvas);
        Controls.Add(_textBox);

        UpdateLocalizedTexts();
        _showingText = false;
        UpdateViewControls();
        UpdateToolbarState();
    }

    public void UpdateSnapshot(Snapshot snapshot)
    {
        _canvas.SetImage(snapshot.Argb, snapshot.Width, snapshot.Height);
        _hasImage = _canvas.HasImage;

        UpdateText(snapshot.Text ?? string.Empty);

        bool hasImage = _hasImage;
        bool hasText = _currentText.Length > 0;
        if (!hasImage && !hasText)
        {
            _userPinnedView = false;
        }

        if (!_userPinnedView)
        {
            bool preferText = UiStrings.IsTextMode(snapshot.Mode);
            bool showText;
            if (hasText && !hasImage)
            {
                showText = true;
            }
            else if (hasImage && !hasText)
            {
                showText = false;
            }
            else if (hasImage && hasText)
            {
                showText = preferText;
            }
            else
            {
                showText = preferText;
            }

            SetView(showText, userPinned: false);
        }

        UpdateToolbarState();
    }

    public void SetLanguage(UiLanguage lang)
    {
        _lang = lang;
        UpdateLocalizedTexts();
        UpdateToolbarState();
        LayoutChildren();
    }

    public void SetDragHover(bool active)
    {
        if (_dragHover != active)
        {
            _dragHover = active;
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
        Color border = _dragHover ? _theme.Accent : StudioUi.ElevatedBorder(_theme);
        StudioUi.FillRoundedCard(g, card, _theme.CardBack, border, 7f * s);
        if (_dragHover)
        {
            var inner = RectangleF.Inflate(card, -1.5f, -1.5f);
            using GraphicsPath path = UiTheme.CreateRoundedRect(inner, 6f * s);
            using var glow = new Pen(Color.FromArgb(140, _theme.AccentHover), 1.5f);
            g.DrawPath(glow, path);
        }
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        LayoutChildren();
    }

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        LayoutChildren();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        LayoutChildren();
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        LayoutChildren();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _toolTip.Dispose();
            _textFont.Dispose();
        }

        base.Dispose(disposing);
    }

    private string T(string en, string zh) => UiStrings.Pick(_lang, en, zh);

    private ActionButton CreateButton(ButtonKind kind)
    {
        var button = new ActionButton
        {
            Kind = kind,
            Font = _fonts.SmallBold
        };
        button.ApplyTheme(_theme);
        return button;
    }

    private void UpdateLocalizedTexts()
    {
        _imageTab.Text = T("Image", "图像");
        _textTab.Text = T("Text", "文本");
        _fitButton.Text = UiStrings.BtnFit(_lang);
        _oneButton.Text = "1:1";
        _zoomOutButton.Text = "−";
        _zoomInButton.Text = "+";
        _copyImageButton.Text = UiStrings.BtnCopyImage(_lang);
        _wrapButton.Text = UiStrings.BtnWrap(_lang);
        _fontDownButton.Text = "A−";
        _fontUpButton.Text = "A+";
        _copyTextButton.Text = UiStrings.BtnCopyText(_lang);
        _textBox.PlaceholderText = T("Waiting for decoded text...", "等待解码文本...");
        _canvas.SetEmptyText(
            T("Waiting for decoded image...", "等待解码图像..."),
            T("Drop a .wav file here or click Open WAV", "拖放 .wav 文件到此处，或点击“打开 WAV”"));

        _toolTip.SetToolTip(_imageTab, T("Show decoded image", "显示解码图像"));
        _toolTip.SetToolTip(_textTab, T("Show decoded text", "显示解码文本"));
        _toolTip.SetToolTip(_fitButton, T("Fit image to window", "图像适应窗口"));
        _toolTip.SetToolTip(_oneButton, T("Zoom to 100%", "缩放到 100%"));
        _toolTip.SetToolTip(_zoomOutButton, T("Zoom out", "缩小"));
        _toolTip.SetToolTip(_zoomInButton, T("Zoom in", "放大"));
        _toolTip.SetToolTip(_copyImageButton, T("Copy image to clipboard", "复制图像到剪贴板"));
        _toolTip.SetToolTip(_wrapButton, T("Toggle word wrap", "切换自动换行"));
        _toolTip.SetToolTip(_fontDownButton, T("Smaller text", "减小字号"));
        _toolTip.SetToolTip(_fontUpButton, T("Larger text", "增大字号"));
        _toolTip.SetToolTip(_copyTextButton, T("Copy text to clipboard", "复制文本到剪贴板"));
    }

    private void SetView(bool showText, bool userPinned)
    {
        if (userPinned)
        {
            _userPinnedView = true;
        }

        bool unchanged = _showingText == showText &&
                         _canvas.Visible == !showText &&
                         _textBox.Visible == showText;
        if (unchanged)
        {
            return;
        }

        _showingText = showText;
        UpdateViewControls();
        UpdateToolbarState();
    }

    private void UpdateViewControls()
    {
        bool text = _showingText;
        _imageTab.ActiveHighlight = !text;
        _textTab.ActiveHighlight = text;
        _canvas.Visible = !text;
        _textBox.Visible = text;

        _fitButton.Visible = !text;
        _oneButton.Visible = !text;
        _zoomOutButton.Visible = !text;
        _zoomInButton.Visible = !text;
        _copyImageButton.Visible = !text;

        _wrapButton.Visible = text;
        _fontDownButton.Visible = text;
        _fontUpButton.Visible = text;
        _copyTextButton.Visible = text;

        LayoutChildren();
        if (_canvas.Visible)
        {
            _canvas.Invalidate();
        }
        else
        {
            _textBox.Invalidate();
        }
    }

    private void UpdateToolbarState()
    {
        bool hasImage = _canvas.HasImage;
        bool hasText = _currentText.Length > 0;

        _fitButton.Enabled = hasImage;
        _oneButton.Enabled = hasImage;
        _zoomOutButton.Enabled = hasImage;
        _zoomInButton.Enabled = hasImage;
        _copyImageButton.Enabled = hasImage;
        _copyTextButton.Enabled = hasText;

        _fitButton.ActiveHighlight = _canvas.IsFitMode && hasImage;
        _wrapButton.ActiveHighlight = _textBox.WordWrap;

        string info;
        if (!_showingText)
        {
            info = hasImage
                ? string.Create(
                    CultureInfo.InvariantCulture,
                    $"{_canvas.EffectiveZoom * 100f:0}% · {_canvas.ImageWidth}×{_canvas.ImageHeight}")
                : T("No image", "无图像");
        }
        else
        {
            string size = _textFontSizePt.ToString("0.#", CultureInfo.InvariantCulture);
            info = UiStrings.CharsCount(_lang, _currentText.Length) + " · " + size + "pt";
        }

        if (!string.Equals(_infoLabel.Text, info, StringComparison.Ordinal))
        {
            _infoLabel.Text = info;
        }
    }

    private void UpdateText(string text)
    {
        string normalized = NormalizeLineEndings(text);
        if (string.Equals(normalized, _currentText, StringComparison.Ordinal))
        {
            return;
        }

        bool wasEmpty = _currentText.Length == 0;
        bool isAppend = !wasEmpty &&
                        normalized.Length > _currentText.Length &&
                        normalized.StartsWith(_currentText, StringComparison.Ordinal);
        bool tail = !_textBox.Focused ||
                    (_textBox.SelectionLength == 0 &&
                     _textBox.SelectionStart >= Math.Max(0, _textBox.TextLength - 2));

        if (normalized.Length == 0)
        {
            _textBox.Clear();
        }
        else if (isAppend && tail)
        {
            _textBox.AppendText(normalized.Substring(_currentText.Length));
            _textBox.SelectionStart = _textBox.TextLength;
            if (_textBox.IsHandleCreated)
            {
                _textBox.ScrollToCaret();
            }
        }
        else
        {
            int selStart = _textBox.SelectionStart;
            int selLen = _textBox.SelectionLength;
            _textBox.Text = normalized;
            if (!tail && _textBox.Focused)
            {
                int s0 = Math.Min(selStart, normalized.Length);
                _textBox.SelectionStart = s0;
                _textBox.SelectionLength = Math.Min(selLen, normalized.Length - s0);
            }
            else
            {
                _textBox.SelectionStart = _textBox.TextLength;
                if (_textBox.IsHandleCreated)
                {
                    _textBox.ScrollToCaret();
                }
            }
        }

        _currentText = normalized;
        UpdateToolbarState();
    }

    private static string NormalizeLineEndings(string text)
    {
        if (!text.Contains('\n'))
        {
            return text;
        }

        return text.Replace("\r\n", "\n", StringComparison.Ordinal)
                   .Replace("\r", "\n", StringComparison.Ordinal)
                   .Replace("\n", "\r\n", StringComparison.Ordinal);
    }

    private void ToggleWordWrap()
    {
        _textBox.WordWrap = !_textBox.WordWrap;
        _textBox.ScrollBars = _textBox.WordWrap ? ScrollBars.Vertical : ScrollBars.Both;
        UpdateToolbarState();
    }

    private void AdjustTextFont(float deltaPt)
    {
        float next = Math.Clamp(_textFontSizePt + deltaPt, 9f, 28f);
        if (MathF.Abs(next - _textFontSizePt) < 0.01f)
        {
            return;
        }

        _textFontSizePt = next;
        Font old = _textFont;
        _textFont = StudioUi.CreateFont("Consolas", _textFontSizePt, FontStyle.Regular);
        _textBox.Font = _textFont;
        old.Dispose();
        UpdateToolbarState();
    }

    private void CopyImage()
    {
        try
        {
            Bitmap? bitmap = _canvas.CurrentBitmap;
            if (bitmap is null)
            {
                return;
            }

            using var copy = new Bitmap(bitmap);
            Clipboard.SetImage(copy);
        }
        catch
        {
            // Ignore transient clipboard contention.
        }
    }

    private void CopyText()
    {
        try
        {
            string text = _textBox.SelectionLength > 0 ? _textBox.SelectedText : _currentText;
            if (text.Length > 0)
            {
                Clipboard.SetText(text);
            }
        }
        catch
        {
            // Ignore transient clipboard contention.
        }
    }

    private void LayoutChildren()
    {
        // OnLayout also fires while Font is assigned in the constructor.
        if (_textBox is null || _inLayout || IsDisposed || Disposing)
        {
            return;
        }

        _inLayout = true;
        try
        {
            float s = DeviceDpi / 96f;
            int pad = StudioUi.S(10, s);
            int headerH = StudioUi.S(40, s);
            int contentW = Math.Max(0, Width - pad * 2);
            int contentY = pad + headerH + StudioUi.S(6, s);
            int contentH = Math.Max(0, Height - contentY - pad);

            _toolbar.SetBounds(pad, pad - StudioUi.S(2, s), contentW, headerH);
            _canvas.SetBounds(pad, contentY, contentW, contentH);
            _textBox.SetBounds(pad, contentY, contentW, contentH);

            LayoutToolbar(s);
        }
        finally
        {
            _inLayout = false;
        }
    }

    private void LayoutToolbar(float s)
    {
        int tw = _toolbar.ClientSize.Width;
        int th = _toolbar.ClientSize.Height;
        if (tw <= 0 || th <= 0)
        {
            _infoLabel.Visible = false;
            return;
        }

        int btnH = StudioUi.S(28, s);
        int y = Math.Max(0, (th - btnH - StudioUi.S(2, s)) / 2);
        Font btnFont = _fonts.SmallBold;

        string fullCopyText = _showingText ? UiStrings.BtnCopyText(_lang) : UiStrings.BtnCopyImage(_lang);
        string compactCopyText = UiStrings.BtnCopy(_lang);

        int gap = StudioUi.S(5, s);
        int groupGap = StudioUi.S(10, s);
        int imgTabW = StudioUi.MeasureButtonWidth(_imageTab.Text, btnFont, s, minLogical: 56, padLogical: 16);
        int txtTabW = StudioUi.MeasureButtonWidth(_textTab.Text, btnFont, s, minLogical: 52, padLogical: 16);
        int fitW = StudioUi.MeasureButtonWidth(_fitButton.Text, btnFont, s, minLogical: 46, padLogical: 14);
        int oneW = StudioUi.S(40, s);
        int stepW = StudioUi.S(28, s);
        int wrapW = StudioUi.MeasureButtonWidth(_wrapButton.Text, btnFont, s, minLogical: 50, padLogical: 14);
        int fontW = StudioUi.S(34, s);
        int copyW = StudioUi.MeasureButtonWidth(fullCopyText, btnFont, s, minLogical: 76, padLogical: 16);

        int fullLeftW = !_showingText
            ? imgTabW + gap + txtTabW + groupGap + fitW + gap + oneW + gap + stepW + gap + stepW
            : imgTabW + gap + txtTabW + groupGap + wrapW + gap + fontW + gap + fontW;
        bool compact = fullLeftW + groupGap + copyW > tw;

        ActionButton activeCopy = _showingText ? _copyTextButton : _copyImageButton;
        string desiredCopyText = compact ? compactCopyText : fullCopyText;
        if (!string.Equals(activeCopy.Text, desiredCopyText, StringComparison.Ordinal))
        {
            activeCopy.Text = desiredCopyText;
        }

        if (compact)
        {
            gap = Math.Max(2, StudioUi.S(3, s));
            groupGap = Math.Max(4, StudioUi.S(6, s));
            imgTabW = StudioUi.MeasureButtonWidth(_imageTab.Text, btnFont, s, minLogical: 42, padLogical: 10);
            txtTabW = StudioUi.MeasureButtonWidth(_textTab.Text, btnFont, s, minLogical: 38, padLogical: 10);
            fitW = StudioUi.MeasureButtonWidth(_fitButton.Text, btnFont, s, minLogical: 32, padLogical: 10);
            oneW = StudioUi.S(32, s);
            stepW = StudioUi.S(24, s);
            wrapW = StudioUi.MeasureButtonWidth(_wrapButton.Text, btnFont, s, minLogical: 38, padLogical: 10);
            fontW = StudioUi.S(28, s);
            copyW = StudioUi.MeasureButtonWidth(compactCopyText, btnFont, s, minLogical: 44, padLogical: 10);

            int fixedGaps = !_showingText ? (gap * 4 + groupGap * 2) : (gap * 3 + groupGap * 2);
            int totalBtnW = !_showingText
                ? imgTabW + txtTabW + fitW + oneW + stepW * 2 + copyW
                : imgTabW + txtTabW + wrapW + fontW * 2 + copyW;
            int availBtnW = Math.Max(1, tw - fixedGaps);
            if (totalBtnW > availBtnW)
            {
                float ratio = (float)availBtnW / totalBtnW;
                int minBtnW = Math.Max(20, StudioUi.S(20, s));
                imgTabW = Math.Max(minBtnW, (int)MathF.Floor(imgTabW * ratio));
                txtTabW = Math.Max(minBtnW, (int)MathF.Floor(txtTabW * ratio));
                fitW = Math.Max(minBtnW, (int)MathF.Floor(fitW * ratio));
                oneW = Math.Max(minBtnW, (int)MathF.Floor(oneW * ratio));
                stepW = Math.Max(minBtnW, (int)MathF.Floor(stepW * ratio));
                wrapW = Math.Max(minBtnW, (int)MathF.Floor(wrapW * ratio));
                fontW = Math.Max(minBtnW, (int)MathF.Floor(fontW * ratio));
                copyW = Math.Max(minBtnW, (int)MathF.Floor(copyW * ratio));
            }
        }

        int x = 0;
        _imageTab.SetBounds(x, y, imgTabW, btnH);
        x += imgTabW + gap;
        _textTab.SetBounds(x, y, txtTabW, btnH);
        x += txtTabW + groupGap;

        if (!_showingText)
        {
            _fitButton.SetBounds(x, y, fitW, btnH);
            x += fitW + gap;
            _oneButton.SetBounds(x, y, oneW, btnH);
            x += oneW + gap;
            _zoomOutButton.SetBounds(x, y, stepW, btnH);
            x += stepW + gap;
            _zoomInButton.SetBounds(x, y, stepW, btnH);
            x += stepW;
        }
        else
        {
            _wrapButton.SetBounds(x, y, wrapW, btnH);
            x += wrapW + gap;
            _fontDownButton.SetBounds(x, y, fontW, btnH);
            x += fontW + gap;
            _fontUpButton.SetBounds(x, y, fontW, btnH);
            x += fontW;
        }

        int minCopyX = x + gap;
        int copyX = Math.Max(minCopyX, tw - copyW);
        int actualCopyW = Math.Max(0, Math.Min(copyW, tw - copyX));
        activeCopy.SetBounds(copyX, y, actualCopyW, btnH);

        int infoX = x + groupGap;
        int infoRight = copyX - groupGap;
        int infoW = infoRight - infoX;
        int minInfoW = StudioUi.S(84, s);
        if (!compact && infoW >= minInfoW)
        {
            _infoLabel.SetBounds(infoX, y, infoW, btnH);
            _infoLabel.Visible = true;
        }
        else
        {
            _infoLabel.Visible = false;
            _infoLabel.SetBounds(0, 0, 0, 0);
        }
    }

    /// <summary>
    /// Double-buffered decoded image surface with wheel zoom anchored at the cursor, drag pan and fit/100% toggle.
    /// </summary>
    private sealed class PanZoomCanvas : Control
    {
        private readonly UiTheme _theme;
        private readonly UiFontSet _fonts;
        private Bitmap? _bitmap;
        private int[]? _cachedRef;
        private int _cachedW;
        private int _cachedH;

        private bool _fitMode = true;
        private float _zoom = 1f;
        private PointF _pan;
        private bool _dragging;
        private Point _dragStartMouse;
        private PointF _dragStartPan;
        private float _dragStartZoom;
        private string _emptyText = string.Empty;
        private string _emptyHint = string.Empty;

        public event EventHandler? ZoomChanged;

        public PanZoomCanvas(UiTheme theme, UiFontSet fonts)
        {
            _theme = theme;
            _fonts = fonts;
            SetStyle(
                ControlStyles.UserPaint |
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw |
                ControlStyles.Selectable,
                true);
            BackColor = theme.ScopeBack;
            TabStop = true;
        }

        public Bitmap? CurrentBitmap => _bitmap;
        public bool HasImage => _bitmap is not null;
        public bool IsFitMode => _fitMode;
        public int ImageWidth => _bitmap?.Width ?? 0;
        public int ImageHeight => _bitmap?.Height ?? 0;
        public float EffectiveZoom => _bitmap is null ? 1f : (_fitMode ? ComputeFitZoom() : _zoom);

        public void SetEmptyText(string text, string hint = "")
        {
            if (!string.Equals(_emptyText, text, StringComparison.Ordinal) ||
                !string.Equals(_emptyHint, hint, StringComparison.Ordinal))
            {
                _emptyText = text;
                _emptyHint = hint;
                Invalidate();
            }
        }

        public bool SetImage(int[]? argb, int width, int height)
        {
            bool valid = argb is not null &&
                         width > 0 &&
                         height > 0 &&
                         width <= 16384 &&
                         height <= 16384 &&
                         (long)width * height <= argb.Length;

            if (!valid)
            {
                if (_bitmap is not null || _cachedRef is not null)
                {
                    _bitmap?.Dispose();
                    _bitmap = null;
                    _cachedRef = null;
                    _cachedW = 0;
                    _cachedH = 0;
                    _fitMode = true;
                    _zoom = 1f;
                    _pan = PointF.Empty;
                    Invalidate();
                    ZoomChanged?.Invoke(this, EventArgs.Empty);
                }

                return false;
            }

            if (ReferenceEquals(argb, _cachedRef) && width == _cachedW && height == _cachedH)
            {
                return true;
            }

            _cachedRef = argb;
            _cachedW = width;
            _cachedH = height;

            bool sizeChanged = _bitmap is null || _bitmap.Width != width || _bitmap.Height != height;
            Bitmap target;
            if (sizeChanged)
            {
                target = new Bitmap(width, height, PixelFormat.Format32bppArgb);
                _bitmap?.Dispose();
                _bitmap = target;
                if (_fitMode)
                {
                    _pan = PointF.Empty;
                }
                else
                {
                    ClampPan();
                }
            }
            else
            {
                target = _bitmap!;
            }

            BitmapData data = target.LockBits(
                new Rectangle(0, 0, width, height),
                ImageLockMode.WriteOnly,
                PixelFormat.Format32bppArgb);
            try
            {
                int expectedStride = width * 4;
                if (data.Stride == expectedStride)
                {
                    Marshal.Copy(argb!, 0, data.Scan0, width * height);
                }
                else
                {
                    for (int row = 0; row < height; row++)
                    {
                        Marshal.Copy(
                            argb!,
                            row * width,
                            IntPtr.Add(data.Scan0, row * data.Stride),
                            width);
                    }
                }
            }
            finally
            {
                target.UnlockBits(data);
            }

            Invalidate();
            return true;
        }

        public void SetFitMode()
        {
            _fitMode = true;
            _zoom = EffectiveZoom;
            _pan = PointF.Empty;
            Invalidate();
            ZoomChanged?.Invoke(this, EventArgs.Empty);
        }

        public void SetOneToOne() => SetExplicitZoom(1f);

        public void SetExplicitZoom(float zoom)
        {
            _fitMode = false;
            _zoom = Math.Clamp(zoom, 0.1f, 16f);
            _pan = PointF.Empty;
            ClampPan();
            Invalidate();
            ZoomChanged?.Invoke(this, EventArgs.Empty);
        }

        public void StepZoom(float factor)
        {
            float current = EffectiveZoom;
            _fitMode = false;
            _zoom = Math.Clamp(current * factor, 0.1f, 16f);
            ClampPan();
            Invalidate();
            ZoomChanged?.Invoke(this, EventArgs.Empty);
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            if (_bitmap is not null)
            {
                Cursor = Cursors.Hand;
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (!_dragging)
            {
                Cursor = Cursors.Default;
            }
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (_bitmap is null || e.Delta == 0)
            {
                return;
            }

            float oldZoom = EffectiveZoom;
            float factor = e.Delta > 0 ? 1.2f : 1f / 1.2f;
            float newZoom = Math.Clamp(oldZoom * factor, 0.1f, 16f);
            if (MathF.Abs(newZoom - oldZoom) < 0.0001f)
            {
                return;
            }

            float cx = Width * 0.5f + (_fitMode ? 0f : _pan.X);
            float cy = Height * 0.5f + (_fitMode ? 0f : _pan.Y);
            float ratio = newZoom / Math.Max(0.001f, oldZoom);
            float panX = (e.X - Width * 0.5f) - (e.X - cx) * ratio;
            float panY = (e.Y - Height * 0.5f) - (e.Y - cy) * ratio;

            _fitMode = false;
            _zoom = newZoom;
            _pan = new PointF(panX, panY);
            ClampPan();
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
                _dragStartPan = _fitMode ? PointF.Empty : _pan;
                _dragStartZoom = EffectiveZoom;
                Capture = true;
                Cursor = Cursors.SizeAll;
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!_dragging || _bitmap is null)
            {
                return;
            }

            int dx = e.X - _dragStartMouse.X;
            int dy = e.Y - _dragStartMouse.Y;
            if (dx == 0 && dy == 0)
            {
                return;
            }

            _fitMode = false;
            _zoom = _dragStartZoom;
            _pan = new PointF(_dragStartPan.X + dx, _dragStartPan.Y + dy);
            ClampPan();
            Invalidate();
            ZoomChanged?.Invoke(this, EventArgs.Empty);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (_dragging)
            {
                _dragging = false;
                Capture = false;
                Cursor = _bitmap is not null ? Cursors.Hand : Cursors.Default;
            }
        }

        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            base.OnMouseDoubleClick(e);
            if (e.Button == MouseButtons.Left && _bitmap is not null)
            {
                if (_fitMode)
                {
                    SetOneToOne();
                }
                else
                {
                    SetFitMode();
                }
            }
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            ClampPan();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(_theme.ScopeBack);

            float s = DeviceDpi / 96f;
            if (_bitmap is null || _bitmap.Width <= 0 || _bitmap.Height <= 0)
            {
                DrawEmptyState(g, s);
                return;
            }

            float z = EffectiveZoom;
            float drawW = Math.Max(1f, _bitmap.Width * z);
            float drawH = Math.Max(1f, _bitmap.Height * z);
            float drawX = (Width - drawW) * 0.5f + (_fitMode ? 0f : _pan.X);
            float drawY = (Height - drawH) * 0.5f + (_fitMode ? 0f : _pan.Y);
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

            using var framePen = new Pen(Color.FromArgb(90, 255, 255, 255), 1f);
            g.DrawRectangle(framePen, dest.X, dest.Y, dest.Width, dest.Height);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _bitmap?.Dispose();
                _bitmap = null;
            }

            base.Dispose(disposing);
        }

        private void DrawEmptyState(Graphics g, float s)
        {
            float cx = Width * 0.5f;
            float cy = Height * 0.42f;
            float r = 17f * s;

            using (var ringPen = new Pen(_theme.ScopeCenterLine, 1.5f * s))
            {
                g.DrawEllipse(ringPen, cx - r, cy - r, r * 2f, r * 2f);
                g.DrawLine(ringPen, cx - r * 1.5f, cy, cx - r * 0.45f, cy);
                g.DrawLine(ringPen, cx + r * 0.45f, cy, cx + r * 1.5f, cy);
                g.DrawLine(ringPen, cx, cy - r * 1.5f, cx, cy - r * 0.45f);
                g.DrawLine(ringPen, cx, cy + r * 0.45f, cx, cy + r * 1.5f);
            }

            using (var dot = new SolidBrush(_theme.Accent))
            {
                float d = 5f * s;
                g.FillEllipse(dot, cx - d * 0.5f, cy - d * 0.5f, d, d);
            }

            int textTop = (int)(cy + r + 12f * s);
            int textW = Math.Max(10, Width - (int)(28f * s));
            int titleH = StudioUi.S(22, s);
            var textRect = new Rectangle(
                (int)(14f * s),
                textTop,
                textW,
                titleH);
            TextRenderer.DrawText(
                g,
                _emptyText,
                _fonts.BodyBold,
                textRect,
                _theme.TextPrimary,
                TextFormatFlags.HorizontalCenter |
                TextFormatFlags.Top |
                TextFormatFlags.SingleLine |
                TextFormatFlags.EndEllipsis |
                TextFormatFlags.NoPrefix);

            if (!string.IsNullOrEmpty(_emptyHint))
            {
                var hintRect = new Rectangle(
                    (int)(14f * s),
                    textTop + titleH + StudioUi.S(2, s),
                    textW,
                    Math.Max(16, Height - textTop - titleH - (int)(12f * s)));
                TextRenderer.DrawText(
                    g,
                    _emptyHint,
                    _fonts.Small,
                    hintRect,
                    _theme.TextMuted,
                    TextFormatFlags.HorizontalCenter |
                    TextFormatFlags.Top |
                    TextFormatFlags.WordBreak |
                    TextFormatFlags.NoPrefix);
            }
        }

        private float ComputeFitZoom()
        {
            if (_bitmap is null || _bitmap.Width <= 0 || _bitmap.Height <= 0)
            {
                return 1f;
            }

            float s = DeviceDpi / 96f;
            float pad = 10f * s;
            float availW = Math.Max(8f, Width - pad * 2f);
            float availH = Math.Max(8f, Height - pad * 2f);
            return Math.Clamp(Math.Min(availW / _bitmap.Width, availH / _bitmap.Height), 0.05f, 16f);
        }

        private void ClampPan()
        {
            if (_bitmap is null || _fitMode)
            {
                _pan = PointF.Empty;
                return;
            }

            float drawW = _bitmap.Width * _zoom;
            float drawH = _bitmap.Height * _zoom;
            float limitX = Math.Max(0f, (drawW - Width) * 0.5f);
            float limitY = Math.Max(0f, (drawH - Height) * 0.5f);
            _pan = new PointF(
                limitX <= 0f ? 0f : Math.Clamp(_pan.X, -limitX, limitX),
                limitY <= 0f ? 0f : Math.Clamp(_pan.Y, -limitY, limitY));
        }
    }
}
