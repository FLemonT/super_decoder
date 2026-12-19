using System.Drawing;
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
    private readonly ActionButton _quickCropButton;
    private readonly ActionButton _quickAlignButton;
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
    private bool _quickCropEnabled = true;
    private bool _hadImage;
    private long _lastImageRevision;
    private long _cropLineRevision;
    private Mode _currentMode = Mode.Auto;
    private int _currentFaxLpm;
    private bool _isTvMode;
    private bool _promptingCropTime;
    private string _lastQuickCropTooltip = string.Empty;

    private bool AllowQuickCrop => _quickCropEnabled && !_isTvMode;
    private bool AllowQuickAlign => !_isTvMode && IsFaxMode(_currentMode);
    private bool CanSelectExactCropTime => AllowQuickCrop && _canvas.HasImage && _currentFaxLpm > 0;

    public event Func<int, int>? QuickCropRequested;
    public event Func<int>? QuickAlignRequested;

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
        _canvas = new PanZoomCanvas(theme, fonts) { QuickCropEnabled = true };
        _canvas.ZoomChanged += (_, _) => UpdateToolbarState();
        _canvas.CropRowChanged += (_, _) => _cropLineRevision = _lastImageRevision;
        _canvas.CropTimeInputRequested += (_, _) => PromptExactCropTime();

        _imageTab = CreateButton(ButtonKind.Subtle);
        _textTab = CreateButton(ButtonKind.Subtle);
        _fitButton = CreateButton(ButtonKind.Default);
        _oneButton = CreateButton(ButtonKind.Default);
        _zoomOutButton = CreateButton(ButtonKind.Default);
        _zoomInButton = CreateButton(ButtonKind.Default);
        _quickCropButton = CreateButton(ButtonKind.Default);
        _quickAlignButton = CreateButton(ButtonKind.Default);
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
        _quickCropButton.Click += (_, _) => RequestQuickCrop();
        _quickCropButton.MouseUp += (_, e) =>
        {
            if (e.Button == MouseButtons.Right &&
                _quickCropButton.ClientRectangle.Contains(e.Location))
            {
                PromptExactCropTime();
            }
        };
        _quickAlignButton.Click += (_, _) => RequestQuickAlign();
        _copyImageButton.Click += (_, _) => CopyImage();
        _wrapButton.Click += (_, _) => ToggleWordWrap();
        _fontDownButton.Click += (_, _) => AdjustTextFont(-1f);
        _fontUpButton.Click += (_, _) => AdjustTextFont(1f);
        _copyTextButton.Click += (_, _) => CopyText();

        _toolbar.Controls.AddRange(new Control[]
        {
            _imageTab, _textTab,
            _fitButton, _oneButton, _zoomOutButton, _zoomInButton,
            _quickCropButton, _quickAlignButton, _copyImageButton,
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

    public void SetQuickCropEnabled(bool enabled)
    {
        _quickCropEnabled = enabled;
        _canvas.QuickCropEnabled = AllowQuickCrop;
        _canvas.CropTimeInputEnabled = AllowQuickCrop && _currentFaxLpm > 0;
        if (!AllowQuickCrop)
        {
            _canvas.ResetCropLine();
            _cropLineRevision = _lastImageRevision;
        }

        UpdateViewControls();
        UpdateToolbarState();
    }

    public void UpdateSnapshot(Snapshot snapshot)
    {
        bool isTv = ModeRules.IsTv(snapshot.Mode);
        bool tvChanged = isTv != _isTvMode;
        bool wasAlignAllowed = AllowQuickAlign;
        int faxLpm = TryGetFaxLpm(snapshot.Mode, out int detectedLpm) ? detectedLpm : 0;
        bool faxLpmChanged = faxLpm != _currentFaxLpm;
        _currentMode = snapshot.Mode;
        _currentFaxLpm = faxLpm;
        _isTvMode = isTv;
        bool alignVisibilityChanged = AllowQuickAlign != wasAlignAllowed;

        if (tvChanged || alignVisibilityChanged)
        {
            if (tvChanged)
            {
                _canvas.QuickCropEnabled = AllowQuickCrop;
                if (!AllowQuickCrop)
                {
                    _canvas.ResetCropLine();
                    _cropLineRevision = _lastImageRevision;
                }
            }

            UpdateViewControls();
        }

        if (tvChanged || faxLpmChanged)
        {
            _canvas.CropTimeInputEnabled = AllowQuickCrop && _currentFaxLpm > 0;
            UpdateQuickCropTooltip();
            if (faxLpmChanged)
            {
                _canvas.Invalidate();
            }
        }

        bool valid = snapshot.Argb is not null && snapshot.Width > 0 && snapshot.Height > 0;
        long revision = valid ? snapshot.ImageRevision : 0;
        if (!valid || !_hadImage || (!isTv && revision != _lastImageRevision))
        {
            _canvas.ResetCropLine();
            _cropLineRevision = revision;
        }

        _hadImage = valid;
        _lastImageRevision = revision;

        bool liveTv = isTv && (snapshot.Running || snapshot.Importing);
        _canvas.SetLiveTvFastScale(liveTv);
        _canvas.SetImage(snapshot.Argb, snapshot.Width, snapshot.Height, revision, forceRefresh: liveTv);
        _canvas.SetProvisional(valid && snapshot.Provisional, ProvisionalHintText());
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
            bool preferText = UiStrings.IsTextMode(snapshot.Mode) ||
                              snapshot.Mode is Mode.RttyAuto or Mode.BpskAuto or Mode.Ft8 or Mode.Ft4;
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

    private string ProvisionalHintText() =>
        T("Free-run preview · not locked", "自由预览 · 未锁定同步");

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
        _quickCropButton.Text = UiStrings.BtnQuickCrop(_lang);
        _quickAlignButton.Text = UiStrings.BtnQuickAlign(_lang);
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
        UpdateQuickCropTooltip();
        _toolTip.SetToolTip(_quickAlignButton, UiStrings.TooltipQuickAlign(_lang));
        _canvas.SetCropTitleFormatter(FormatCropLineTitle);
        _canvas.SetProvisional(_canvas.IsProvisional, ProvisionalHintText());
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
        _quickCropButton.Visible = !text && AllowQuickCrop;
        _quickAlignButton.Visible = !text && AllowQuickAlign;
        _copyImageButton.Visible = !text;
        _canvas.QuickCropEnabled = AllowQuickCrop;
        _canvas.CropTimeInputEnabled = AllowQuickCrop && _currentFaxLpm > 0;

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
        _quickCropButton.Enabled = hasImage && AllowQuickCrop;
        _quickAlignButton.Enabled = hasImage && AllowQuickAlign;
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

    private void RequestQuickCrop()
    {
        if (!AllowQuickCrop || !_canvas.HasImage)
        {
            return;
        }

        int row = Math.Clamp(_canvas.CropRow, 0, _canvas.ImageHeight);
        if (row <= 0 || !_canvas.HasSelectedCropRow)
        {
            return;
        }

        if (_cropLineRevision != _lastImageRevision)
        {
            _canvas.ResetCropLine();
            _cropLineRevision = _lastImageRevision;
            return;
        }

        int removed = QuickCropRequested?.Invoke(row) ?? 0;
        if (removed > 0)
        {
            _canvas.ResetCropLine();
            _cropLineRevision = _lastImageRevision;
        }
    }

    private void PromptExactCropTime()
    {
        if (_promptingCropTime || !CanSelectExactCropTime)
        {
            return;
        }

        int lpm = _currentFaxLpm;
        int maxRows = _canvas.ImageHeight;
        if (lpm <= 0 || maxRows <= 0)
        {
            return;
        }

        long openedRevision = _lastImageRevision;
        int initialRow = Math.Clamp(_canvas.CropRow, 0, maxRows);

        _promptingCropTime = true;
        try
        {
            using var dialog = new CropTimeDialog(_theme, _fonts, _lang, initialRow, maxRows, lpm);
            IWin32Window owner = FindForm() ?? (IWin32Window)this;
            if (dialog.ShowDialog(owner) != DialogResult.OK)
            {
                return;
            }

            if (IsDisposed || Disposing || !AllowQuickCrop || !_canvas.HasImage)
            {
                return;
            }

            // Avoid applying a stale line to a newer page or changed LPM.
            if (_lastImageRevision != openedRevision || _currentFaxLpm != lpm)
            {
                return;
            }

            int targetRow = Math.Clamp(dialog.SelectedRow, 0, _canvas.ImageHeight);
            _canvas.SetCropRow(targetRow);
            _cropLineRevision = _lastImageRevision;
        }
        finally
        {
            _promptingCropTime = false;
        }
    }

    private void UpdateQuickCropTooltip()
    {
        string tooltip = _currentFaxLpm > 0
            ? T(
                "Remove decoded image rows above the crop line (right-click to enter relative seconds)",
                "删除裁剪线上方已解码的图像行（右键点击可输入相对秒数）")
            : UiStrings.TooltipQuickCrop(_lang);

        if (!string.Equals(_lastQuickCropTooltip, tooltip, StringComparison.Ordinal))
        {
            _lastQuickCropTooltip = tooltip;
            _toolTip.SetToolTip(_quickCropButton, tooltip);
        }
    }

    private string FormatCropLineTitle(int row)
    {
        if (_currentFaxLpm <= 0)
        {
            return UiStrings.CropLineTitle(_lang, row);
        }

        string duration = FormatRelativeDuration(row * 60.0 / _currentFaxLpm);
        string unit = row == 1 ? "row" : "rows";
        return T(
            $"Remove above · {row} {unit} · +{duration}",
            $"删除此线以上 · {row} 行 · +{duration}");
    }

    private static string FormatRelativeDuration(double seconds)
    {
        double clamped = double.IsFinite(seconds) ? Math.Max(0.0, seconds) : 0.0;
        long totalTenths = (long)Math.Round(clamped * 10.0, MidpointRounding.AwayFromZero);
        long tenths = totalTenths % 10;
        long totalSec = totalTenths / 10;
        long sec = totalSec % 60;
        long totalMin = totalSec / 60;
        long min = totalMin % 60;
        long hours = totalMin / 60;
        return hours > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{hours:D2}:{min:D2}:{sec:D2}.{tenths}")
            : string.Create(CultureInfo.InvariantCulture, $"{min:D2}:{sec:D2}.{tenths}");
    }

    private static bool TryGetFaxLpm(Mode mode, out int lpm)
    {
        lpm = mode switch
        {
            Mode.Fax60 => 60,
            Mode.Fax90 => 90,
            Mode.Fax120 => 120,
            Mode.Fax240 => 240,
            _ => 0
        };
        return lpm > 0;
    }

    private void RequestQuickAlign()
    {
        if (!_canvas.HasImage || !AllowQuickAlign)
        {
            return;
        }

        QuickAlignRequested?.Invoke();
    }

    private static bool IsFaxMode(Mode mode) =>
        mode is Mode.Fax60 or Mode.Fax90 or Mode.Fax120 or Mode.Fax240 or Mode.FaxAuto;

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
        bool showCrop = !_showingText && AllowQuickCrop;
        bool showAlign = !_showingText && AllowQuickAlign;

        string fullFitText = UiStrings.BtnFit(_lang);
        string compactFitText = T("Fit", "适应");
        string fullCropText = UiStrings.BtnQuickCrop(_lang);
        string compactCropText = T("Crop", "裁剪");
        string fullAlignText = UiStrings.BtnQuickAlign(_lang);
        string compactAlignText = T("Align", "对齐");
        string fullCopyText = _showingText ? UiStrings.BtnCopyText(_lang) : UiStrings.BtnCopyImage(_lang);
        string compactCopyText = UiStrings.BtnCopy(_lang);

        int gap = StudioUi.S(5, s);
        int groupGap = StudioUi.S(10, s);
        int imgTabW = StudioUi.MeasureButtonWidth(_imageTab.Text, btnFont, s, minLogical: 56, padLogical: 16);
        int txtTabW = StudioUi.MeasureButtonWidth(_textTab.Text, btnFont, s, minLogical: 52, padLogical: 16);
        int fitW = StudioUi.MeasureButtonWidth(fullFitText, btnFont, s, minLogical: 46, padLogical: 14);
        int oneW = StudioUi.S(40, s);
        int stepW = StudioUi.S(28, s);
        int cropW = showCrop ? StudioUi.MeasureButtonWidth(fullCropText, btnFont, s, minLogical: 62, padLogical: 16) : 0;
        int alignW = showAlign ? StudioUi.MeasureButtonWidth(fullAlignText, btnFont, s, minLogical: 62, padLogical: 16) : 0;
        int wrapW = StudioUi.MeasureButtonWidth(_wrapButton.Text, btnFont, s, minLogical: 50, padLogical: 14);
        int fontW = StudioUi.S(34, s);
        int copyW = StudioUi.MeasureButtonWidth(fullCopyText, btnFont, s, minLogical: 76, padLogical: 16);

        int fullLeftW = !_showingText
            ? imgTabW + gap + txtTabW + groupGap + fitW + gap + oneW + gap + stepW + gap + stepW
                + (showCrop ? gap + cropW : 0) + (showAlign ? gap + alignW : 0)
            : imgTabW + gap + txtTabW + groupGap + wrapW + gap + fontW + gap + fontW;
        bool compact = fullLeftW + groupGap + copyW > tw;

        ActionButton activeCopy = _showingText ? _copyTextButton : _copyImageButton;
        SetButtonTextIfChanged(activeCopy, compact ? compactCopyText : fullCopyText);
        if (!_showingText)
        {
            SetButtonTextIfChanged(_fitButton, compact ? compactFitText : fullFitText);
            SetButtonTextIfChanged(_quickCropButton, compact ? compactCropText : fullCropText);
            SetButtonTextIfChanged(_quickAlignButton, compact ? compactAlignText : fullAlignText);
        }

        if (compact)
        {
            gap = Math.Max(2, StudioUi.S(3, s));
            groupGap = Math.Max(4, StudioUi.S(6, s));
            imgTabW = StudioUi.MeasureButtonWidth(_imageTab.Text, btnFont, s, minLogical: 42, padLogical: 10);
            txtTabW = StudioUi.MeasureButtonWidth(_textTab.Text, btnFont, s, minLogical: 38, padLogical: 10);
            fitW = StudioUi.MeasureButtonWidth(compactFitText, btnFont, s, minLogical: 36, padLogical: 12);
            oneW = StudioUi.S(32, s);
            stepW = StudioUi.S(24, s);
            cropW = showCrop ? StudioUi.MeasureButtonWidth(compactCropText, btnFont, s, minLogical: 42, padLogical: 12) : 0;
            alignW = showAlign ? StudioUi.MeasureButtonWidth(compactAlignText, btnFont, s, minLogical: 42, padLogical: 12) : 0;
            wrapW = StudioUi.MeasureButtonWidth(_wrapButton.Text, btnFont, s, minLogical: 38, padLogical: 10);
            fontW = StudioUi.S(28, s);
            copyW = StudioUi.MeasureButtonWidth(compactCopyText, btnFont, s, minLogical: 44, padLogical: 12);

            int toolCount = !_showingText ? (4 + (showCrop ? 1 : 0) + (showAlign ? 1 : 0)) : 3;
            int fixedGaps = gap + groupGap + toolCount * gap;
            int totalBtnW = !_showingText
                ? imgTabW + txtTabW + fitW + oneW + stepW * 2 + cropW + alignW + copyW
                : imgTabW + txtTabW + wrapW + fontW * 2 + copyW;
            int availBtnW = Math.Max(1, tw - fixedGaps);
            if (totalBtnW > availBtnW)
            {
                float ratio = (float)availBtnW / totalBtnW;
                int minBtnW = Math.Max(18, StudioUi.S(18, s));
                imgTabW = Math.Max(minBtnW, (int)MathF.Floor(imgTabW * ratio));
                txtTabW = Math.Max(minBtnW, (int)MathF.Floor(txtTabW * ratio));
                fitW = Math.Max(minBtnW, (int)MathF.Floor(fitW * ratio));
                oneW = Math.Max(minBtnW, (int)MathF.Floor(oneW * ratio));
                stepW = Math.Max(minBtnW, (int)MathF.Floor(stepW * ratio));
                if (cropW > 0)
                {
                    cropW = Math.Max(minBtnW, (int)MathF.Floor(cropW * ratio));
                }

                if (alignW > 0)
                {
                    alignW = Math.Max(minBtnW, (int)MathF.Floor(alignW * ratio));
                }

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
            if (showCrop)
            {
                x += gap;
                _quickCropButton.SetBounds(x, y, cropW, btnH);
                x += cropW;
            }

            if (showAlign)
            {
                x += gap;
                _quickAlignButton.SetBounds(x, y, alignW, btnH);
                x += alignW;
            }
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

    private static void SetButtonTextIfChanged(ActionButton button, string text)
    {
        if (!string.Equals(button.Text, text, StringComparison.Ordinal))
        {
            button.Text = text;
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
        private long _cachedRevision;
        private bool _provisional;
        private string _provisionalText = string.Empty;
        private bool _liveTvFastScale;

        private bool _fitMode = true;
        private float _zoom = 1f;
        private PointF _pan;
        private bool _dragging;
        private Point _dragStartMouse;
        private PointF _dragStartPan;
        private float _dragStartZoom;
        private string _emptyText = string.Empty;
        private string _emptyHint = string.Empty;
        private bool _quickCropEnabled;
        private bool _cropTimeInputEnabled;
        private int? _cropRow;
        private bool _cropHovering;
        private bool _cropDragging;
        private bool _cropLabelPressed;
        private int _cropDragStartRow;
        private Point _cropDragStartMouse;
        private Point _cropLabelPressMouse;
        private RectangleF _cropLabelBounds;
        private Func<int, string>? _cropTitleFormatter;

        public event EventHandler? ZoomChanged;
        public event EventHandler? CropRowChanged;
        public event EventHandler? CropTimeInputRequested;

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
        public bool IsProvisional => _provisional;
        public bool IsFitMode => _fitMode;
        public int ImageWidth => _bitmap?.Width ?? 0;
        public int ImageHeight => _bitmap?.Height ?? 0;
        public float EffectiveZoom => _bitmap is null ? 1f : (_fitMode ? ComputeFitZoom() : _zoom);

        public bool QuickCropEnabled
        {
            get => _quickCropEnabled;
            set
            {
                if (_quickCropEnabled != value)
                {
                    _quickCropEnabled = value;
                    if (!value)
                    {
                        _cropHovering = false;
                        _cropDragging = false;
                        _cropLabelPressed = false;
                        _cropLabelBounds = RectangleF.Empty;
                    }

                    Invalidate();
                }
            }
        }

        public bool CropTimeInputEnabled
        {
            get => _cropTimeInputEnabled;
            set
            {
                if (_cropTimeInputEnabled != value)
                {
                    _cropTimeInputEnabled = value;
                    if (!value)
                    {
                        _cropLabelPressed = false;
                    }

                    Invalidate();
                }
            }
        }

        public int CropRow => EffectiveCropRow();
        public bool HasSelectedCropRow => _bitmap is not null && _cropRow.HasValue && _cropRow.Value > 0;

        public void SetCropTitleFormatter(Func<int, string>? formatter)
        {
            _cropTitleFormatter = formatter;
            Invalidate();
        }

        public void ResetCropLine()
        {
            _cropRow = null;
            _cropHovering = false;
            if (_cropDragging || _cropLabelPressed)
            {
                _cropDragging = false;
                _cropLabelPressed = false;
                Capture = false;
            }

            Invalidate();
        }

        public void SetCropRow(int row)
        {
            if (_bitmap is null)
            {
                _cropRow = null;
            }
            else
            {
                int clamped = Math.Clamp(row, 0, _bitmap.Height);
                _cropRow = clamped > 0 ? clamped : null;
            }

            Invalidate();
            CropRowChanged?.Invoke(this, EventArgs.Empty);
        }

        private int EffectiveCropRow()
        {
            if (_bitmap is null || _bitmap.Height <= 0)
            {
                return 0;
            }

            return _cropRow.HasValue
                ? Math.Clamp(_cropRow.Value, 0, _bitmap.Height)
                : 0;
        }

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

        public void SetProvisional(bool provisional, string text)
        {
            string safe = text ?? string.Empty;
            if (_provisional != provisional || !string.Equals(_provisionalText, safe, StringComparison.Ordinal))
            {
                _provisional = provisional;
                _provisionalText = safe;
                Invalidate();
            }
        }

        public void SetLiveTvFastScale(bool enabled)
        {
            _liveTvFastScale = enabled;
        }

        public bool SetImage(int[]? argb, int width, int height, long revision = 0, bool forceRefresh = false)
        {
            bool valid = argb is not null &&
                         width > 0 &&
                         height > 0 &&
                         width <= 16384 &&
                         height <= 16384 &&
                         (long)width * height <= argb.Length;

            if (!valid)
            {
                _cropRow = null;
                _cropHovering = false;
                _cropDragging = false;
                _cropLabelPressed = false;
                _cropLabelBounds = RectangleF.Empty;
                if (_bitmap is not null || _cachedRef is not null)
                {
                    _bitmap?.Dispose();
                    _bitmap = null;
                    _cachedRef = null;
                    _cachedW = 0;
                    _cachedH = 0;
                    _cachedRevision = 0;
                    _fitMode = true;
                    _zoom = 1f;
                    _pan = PointF.Empty;
                    Invalidate();
                    ZoomChanged?.Invoke(this, EventArgs.Empty);
                }

                return false;
            }

            if (!forceRefresh &&
                ReferenceEquals(argb, _cachedRef) &&
                width == _cachedW &&
                height == _cachedH &&
                revision == _cachedRevision)
            {
                return true;
            }

            _cachedRef = argb;
            _cachedW = width;
            _cachedH = height;
            _cachedRevision = revision;
            if (_cropRow.HasValue && _cropRow.Value > height)
            {
                _cropRow = height;
            }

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
            if (!_dragging && !_cropDragging && !_cropLabelPressed)
            {
                Cursor = Cursors.Default;
                if (_cropHovering)
                {
                    _cropHovering = false;
                    Invalidate();
                }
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
                if (_quickCropEnabled && _cropTimeInputEnabled && IsOnCropLabel(e.Location))
                {
                    _cropLabelPressed = true;
                    _cropLabelPressMouse = e.Location;
                    Capture = true;
                    Cursor = Cursors.Hand;
                    return;
                }

                if (_quickCropEnabled && IsNearCropLine(e.Location))
                {
                    int row = EffectiveCropRow();
                    _cropDragStartRow = row;
                    _cropDragStartMouse = e.Location;
                    _cropDragging = true;
                    Capture = true;
                    Cursor = Cursors.SizeNS;
                    Invalidate();
                    return;
                }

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
            if (_bitmap is null)
            {
                return;
            }

            if (_cropLabelPressed)
            {
                float dragSlop = Math.Max(4f, 4f * (DeviceDpi / 96f));
                if (Math.Abs(e.Y - _cropLabelPressMouse.Y) > dragSlop)
                {
                    int row = EffectiveCropRow();
                    _cropDragStartRow = row;
                    _cropDragStartMouse = _cropLabelPressMouse;
                    _cropLabelPressed = false;
                    _cropDragging = true;
                    Cursor = Cursors.SizeNS;
                    Invalidate();
                }
                else
                {
                    return;
                }
            }

            if (_cropDragging)
            {
                float z = Math.Max(0.05f, EffectiveZoom);
                int deltaRows = (int)Math.Round((e.Y - _cropDragStartMouse.Y) / z);
                int next = Math.Clamp(_cropDragStartRow + deltaRows, 0, _bitmap.Height);
                int? nextValue = next > 0 ? next : null;
                if (_cropRow != nextValue)
                {
                    _cropRow = nextValue;
                    Invalidate();
                    CropRowChanged?.Invoke(this, EventArgs.Empty);
                }

                return;
            }

            if (!_dragging)
            {
                bool onLabel = _quickCropEnabled && IsOnCropLabel(e.Location);
                bool nearLine = _quickCropEnabled && IsNearCropLine(e.Location);
                bool hovering = onLabel || nearLine;
                if (hovering != _cropHovering)
                {
                    _cropHovering = hovering;
                    Invalidate();
                }

                if (onLabel && _cropTimeInputEnabled)
                {
                    Cursor = Cursors.Hand;
                }
                else if (nearLine)
                {
                    Cursor = Cursors.SizeNS;
                }
                else
                {
                    Cursor = Cursors.Hand;
                }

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
            if (_cropLabelPressed)
            {
                _cropLabelPressed = false;
                Capture = false;
                bool onLabel = _bitmap is not null && _quickCropEnabled && IsOnCropLabel(e.Location);
                bool nearLine = _bitmap is not null && _quickCropEnabled && IsNearCropLine(e.Location);
                _cropHovering = onLabel || nearLine;
                Cursor = onLabel && _cropTimeInputEnabled
                    ? Cursors.Hand
                    : (nearLine ? Cursors.SizeNS : (_bitmap is not null ? Cursors.Hand : Cursors.Default));
                Invalidate();
                if (_bitmap is not null && _quickCropEnabled && _cropTimeInputEnabled && IsOnCropLabel(e.Location, extraPad: 4f))
                {
                    CropTimeInputRequested?.Invoke(this, EventArgs.Empty);
                }

                return;
            }

            if (_cropDragging)
            {
                _cropDragging = false;
                Capture = false;
                bool nearLine = _bitmap is not null && _quickCropEnabled && IsNearCropLine(e.Location);
                _cropHovering = nearLine || (_bitmap is not null && _quickCropEnabled && IsOnCropLabel(e.Location));
                Cursor = nearLine
                    ? Cursors.SizeNS
                    : (_bitmap is not null ? Cursors.Hand : Cursors.Default);
                Invalidate();
                return;
            }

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
                if (_quickCropEnabled &&
                    (IsNearCropLine(e.Location) || (_cropTimeInputEnabled && IsOnCropLabel(e.Location))))
                {
                    if (_cropTimeInputEnabled)
                    {
                        CropTimeInputRequested?.Invoke(this, EventArgs.Empty);
                    }

                    return;
                }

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
                else if (_liveTvFastScale)
                {
                    g.InterpolationMode = InterpolationMode.Bilinear;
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

            if (_quickCropEnabled)
            {
                DrawCropLine(g, dest, s);
            }

            if (_provisional && !string.IsNullOrEmpty(_provisionalText) && Width >= 80 * s)
            {
                DrawProvisionalBadge(g, s);
            }
        }

        private void DrawProvisionalBadge(Graphics g, float s)
        {
            float margin = 8f * s;
            float maxW = Math.Max(40f, Width - margin * 2f);
            float dotSize = 6f * s;
            Size measured = TextRenderer.MeasureText(
                g,
                _provisionalText,
                _fonts.SmallBold,
                new Size((int)maxW, 24),
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            float pillH = Math.Max(18f * s, measured.Height + 6f * s);
            float pillW = Math.Min(maxW, measured.Width + dotSize + 18f * s);
            float pillX = Math.Max(margin, Width - pillW - margin);
            var pill = new RectangleF(pillX, margin, pillW, pillH);

            StudioUi.FillPill(g, pill, Color.FromArgb(228, _theme.CardBack), _theme.WarningAmber);

            float dotX = pill.X + 7f * s;
            float dotY = pill.Y + (pill.Height - dotSize) * 0.5f;
            using (var dotBrush = new SolidBrush(_theme.WarningAmber))
            {
                g.FillEllipse(dotBrush, dotX, dotY, dotSize, dotSize);
            }

            int textX = (int)Math.Ceiling(dotX + dotSize + 5f * s);
            int textW = Math.Max(8, (int)Math.Floor(pill.Right - textX - 6f * s));
            TextRenderer.DrawText(
                g,
                _provisionalText,
                _fonts.SmallBold,
                new Rectangle(textX, (int)Math.Round(pill.Y), textW, (int)Math.Round(pill.Height)),
                _theme.WarningAmber,
                TextFormatFlags.Left |
                TextFormatFlags.VerticalCenter |
                TextFormatFlags.SingleLine |
                TextFormatFlags.EndEllipsis |
                TextFormatFlags.NoPrefix);
        }

        private void DrawCropLine(Graphics g, RectangleF dest, float s)
        {
            if (_bitmap is null || _bitmap.Height <= 0 || dest.Width <= 1f || dest.Height <= 1f)
            {
                return;
            }

            int cropRow = EffectiveCropRow();
            bool active = cropRow > 0 || _cropHovering || _cropDragging || _cropLabelPressed;
            float lineY = dest.Y + Math.Clamp(cropRow / (float)_bitmap.Height, 0f, 1f) * dest.Height;
            lineY = Math.Clamp(lineY, dest.Y, dest.Bottom);

            if (!active)
            {
                _cropLabelBounds = RectangleF.Empty;

                float thinW = Math.Max(1f, 1.25f * s);
                using (var subtlePen = new Pen(Color.FromArgb(110, _theme.WarningAmber), thinW))
                {
                    g.DrawLine(subtlePen, dest.X, lineY, dest.Right, lineY);
                }

                float handleW = Math.Min(Math.Max(18f * s, dest.Width * 0.14f), 42f * s);
                float handleH = Math.Max(3f, 3.5f * s);
                float handleX = dest.X + (dest.Width - handleW) * 0.5f;
                var handleRect = new RectangleF(handleX, lineY - handleH * 0.5f, handleW, handleH);
                using (var handleShadow = new SolidBrush(Color.FromArgb(120, 0, 0, 0)))
                {
                    g.FillRectangle(handleShadow, RectangleF.Inflate(handleRect, 1f, 1f));
                }

                using (var handleBrush = new SolidBrush(Color.FromArgb(190, _theme.WarningAmber)))
                {
                    g.FillRectangle(handleBrush, handleRect);
                }

                return;
            }

            float shadeH = lineY - dest.Y;
            if (cropRow > 0 && shadeH > 0.5f)
            {
                using var shade = new SolidBrush(Color.FromArgb(62, _theme.WarningAmber));
                g.FillRectangle(shade, dest.X, dest.Y, dest.Width, shadeH);
            }

            float lineW = Math.Max(1.5f, 2f * s);
            using (var shadow = new Pen(Color.FromArgb(150, 0, 0, 0), lineW + 1.5f))
            {
                g.DrawLine(shadow, dest.X, lineY, dest.Right, lineY);
            }

            using (var linePen = new Pen(_theme.WarningAmber, lineW))
            {
                g.DrawLine(linePen, dest.X, lineY, dest.Right, lineY);
            }

            float gripW = Math.Max(3f, 4f * s);
            float gripH = Math.Max(10f, 12f * s);
            using (var gripBrush = new SolidBrush(_theme.WarningAmber))
            {
                g.FillRectangle(gripBrush, dest.X, lineY - gripH * 0.5f, gripW, gripH);
                g.FillRectangle(gripBrush, dest.Right - gripW, lineY - gripH * 0.5f, gripW, gripH);
            }

            if (_cropTitleFormatter is not null && dest.Width >= 72f * s)
            {
                string label = _cropTitleFormatter(cropRow);
                Size measured = TextRenderer.MeasureText(
                    g,
                    label,
                    _fonts.MonoSmall,
                    new Size(1000, 24),
                    TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
                float pillH = Math.Max(20f * s, measured.Height + 6f * s);
                float pillW = Math.Min(dest.Width - 8f * s, measured.Width + 12f * s);
                float pillX = dest.X + 6f * s;
                float pillY = lineY - pillH - 4f * s;
                if (pillY < dest.Y + 2f * s)
                {
                    pillY = lineY + 4f * s;
                }

                pillY = Math.Clamp(pillY, dest.Y + 2f * s, Math.Max(dest.Y + 2f * s, dest.Bottom - pillH - 2f * s));
                var pill = new RectangleF(pillX, pillY, Math.Max(24f, pillW), pillH);
                _cropLabelBounds = pill;
                StudioUi.FillPill(g, pill, Color.FromArgb(225, _theme.CardBack), _theme.WarningAmber);
                TextRenderer.DrawText(
                    g,
                    label,
                    _fonts.MonoSmall,
                    Rectangle.Round(pill),
                    _theme.TextPrimary,
                    TextFormatFlags.HorizontalCenter |
                    TextFormatFlags.VerticalCenter |
                    TextFormatFlags.SingleLine |
                    TextFormatFlags.EndEllipsis |
                    TextFormatFlags.NoPrefix);
            }
            else
            {
                _cropLabelBounds = RectangleF.Empty;
            }
        }

        private bool IsOnCropLabel(Point location, float extraPad = 0f)
        {
            if (_cropLabelBounds.Width <= 0f || _cropLabelBounds.Height <= 0f)
            {
                return false;
            }

            float pad = extraPad * (DeviceDpi / 96f);
            RectangleF hit = pad > 0f ? RectangleF.Inflate(_cropLabelBounds, pad, pad) : _cropLabelBounds;
            return hit.Contains(location);
        }

        private bool IsNearCropLine(Point location)
        {
            if (_bitmap is null || _bitmap.Height <= 0)
            {
                return false;
            }

            float s = DeviceDpi / 96f;
            float z = EffectiveZoom;
            float drawW = Math.Max(1f, _bitmap.Width * z);
            float drawH = Math.Max(1f, _bitmap.Height * z);
            float drawX = (Width - drawW) * 0.5f + (_fitMode ? 0f : _pan.X);
            float drawY = (Height - drawH) * 0.5f + (_fitMode ? 0f : _pan.Y);
            if (location.X < drawX - 10f * s || location.X > drawX + drawW + 10f * s)
            {
                return false;
            }

            int cropRow = EffectiveCropRow();
            float lineY = drawY + Math.Clamp(cropRow / (float)_bitmap.Height, 0f, 1f) * drawH;
            return Math.Abs(location.Y - lineY) <= Math.Max(10f, 11f * s);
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

    /// <summary>
    /// Compact bilingual dialog to position the RadioFax quick-crop line by relative seconds from the current top row.
    /// </summary>
    private sealed class CropTimeDialog : Form
    {
        private readonly UiLanguage _lang;
        private readonly int _maxRows;
        private readonly int _lpm;
        private readonly double _maxSeconds;
        private readonly NumericUpDown _secondsInput;
        private readonly Label _previewLabel;
        private readonly ActionButton _cancelButton;
        private readonly ActionButton _okButton;
        private double? _committedSeconds;

        public int SelectedRow => ComputeRow(_committedSeconds ?? (double)_secondsInput.Value);

        public CropTimeDialog(UiTheme theme, UiFontSet fonts, UiLanguage lang, int currentRow, int maxRows, int lpm)
        {
            _lang = lang;
            _maxRows = Math.Max(0, maxRows);
            _lpm = Math.Max(1, lpm);
            _maxSeconds = _maxRows * 60.0 / _lpm;

            AutoScaleMode = AutoScaleMode.Dpi;
            BackColor = theme.BaseBack;
            ForeColor = theme.TextPrimary;
            Font = fonts.Body;
            Text = L("Set Crop Line Position", "设置裁剪线位置");
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterParent;
            ShowInTaskbar = false;
            MinimizeBox = false;
            MaximizeBox = false;
            KeyPreview = true;

            float s = DeviceDpi / 96f;
            int pad = StudioUi.S(14, s);
            int innerW = StudioUi.S(340, s);

            string maxSecText = _maxSeconds.ToString("0.0", CultureInfo.InvariantCulture);
            var promptLabel = new Label
            {
                AutoSize = false,
                BackColor = theme.BaseBack,
                ForeColor = theme.TextPrimary,
                Font = fonts.BodyBold,
                Text = L(
                    $"Seconds from current top image row (0 – {maxSecText} s):",
                    $"距当前顶部图像行的秒数（0 – {maxSecText} 秒）："),
                UseMnemonic = false
            };

            decimal maxDec = (decimal)Math.Ceiling(_maxSeconds * 10.0) / 10m;
            decimal initDec = Math.Clamp(
                (decimal)Math.Round(Math.Clamp(currentRow, 0, _maxRows) * 60.0 / _lpm, 1, MidpointRounding.AwayFromZero),
                0m,
                maxDec);

            _secondsInput = new NumericUpDown
            {
                DecimalPlaces = 1,
                Increment = 0.5m,
                Minimum = 0m,
                Maximum = maxDec,
                Value = initDec,
                Font = fonts.Body,
                BackColor = theme.InputBack,
                ForeColor = theme.TextPrimary,
                BorderStyle = BorderStyle.FixedSingle
            };

            _previewLabel = new Label
            {
                AutoSize = false,
                BackColor = theme.BaseBack,
                ForeColor = theme.Accent,
                Font = fonts.MonoSmall,
                UseMnemonic = false
            };

            var noteLabel = new Label
            {
                AutoSize = false,
                BackColor = theme.BaseBack,
                ForeColor = theme.TextMuted,
                Font = fonts.Small,
                Text = L(
                    "Crops image rows only (relative to visible first row). Click Quick Crop to apply.",
                    "仅裁剪图像行（相对于当前可见首行）。确认后点击“快速裁剪”执行。"),
                UseMnemonic = false
            };

            _cancelButton = new ActionButton
            {
                Kind = ButtonKind.Default,
                Font = fonts.SmallBold,
                Text = L("Cancel", "取消")
            };
            _cancelButton.ApplyTheme(theme);
            _cancelButton.Click += (_, _) =>
            {
                DialogResult = DialogResult.Cancel;
                Close();
            };

            _okButton = new ActionButton
            {
                Kind = ButtonKind.Primary,
                Font = fonts.SmallBold,
                Text = L("Set Line", "设置裁剪线")
            };
            _okButton.ApplyTheme(theme);
            _okButton.Click += (_, _) => CommitAndClose();

            int y = pad;
            promptLabel.SetBounds(pad, y, innerW, StudioUi.S(22, s));
            y += promptLabel.Height + StudioUi.S(8, s);

            _secondsInput.SetBounds(pad, y, innerW, StudioUi.S(26, s));
            y += _secondsInput.Height + StudioUi.S(8, s);

            _previewLabel.SetBounds(pad, y, innerW, StudioUi.S(20, s));
            y += _previewLabel.Height + StudioUi.S(6, s);

            noteLabel.SetBounds(pad, y, innerW, StudioUi.S(34, s));
            y += noteLabel.Height + StudioUi.S(12, s);

            int btnH = StudioUi.S(30, s);
            int btnGap = StudioUi.S(8, s);
            int okW = StudioUi.MeasureButtonWidth(_okButton.Text, fonts.SmallBold, s, minLogical: 88, padLogical: 20);
            int cancelW = StudioUi.MeasureButtonWidth(_cancelButton.Text, fonts.SmallBold, s, minLogical: 74, padLogical: 20);
            _okButton.SetBounds(pad + innerW - okW, y, okW, btnH);
            _cancelButton.SetBounds(_okButton.Left - btnGap - cancelW, y, cancelW, btnH);

            ClientSize = new Size(pad * 2 + innerW, y + btnH + pad);
            Controls.AddRange(new Control[]
            {
                promptLabel, _secondsInput, _previewLabel, noteLabel, _cancelButton, _okButton
            });

            _secondsInput.ValueChanged += (_, _) => UpdatePreview((double)_secondsInput.Value);
            _secondsInput.TextChanged += (_, _) =>
            {
                if (TryParseInput(_secondsInput.Text, out double parsed))
                {
                    UpdatePreview(Math.Clamp(parsed, 0.0, _maxSeconds));
                }
            };

            Shown += (_, _) =>
            {
                _secondsInput.Focus();
                _secondsInput.Select(0, _secondsInput.Text.Length);
            };

            UpdatePreview((double)_secondsInput.Value);
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Escape)
            {
                DialogResult = DialogResult.Cancel;
                Close();
                return true;
            }

            if (keyData == Keys.Enter)
            {
                CommitAndClose();
                return true;
            }

            return base.ProcessCmdKey(ref msg, keyData);
        }

        private void CommitAndClose()
        {
            if (TryParseInput(_secondsInput.Text, out double parsed))
            {
                double bounded = double.IsFinite(parsed) ? Math.Clamp(parsed, 0.0, _maxSeconds) : 0.0;
                _committedSeconds = bounded;
                decimal clamped = Math.Clamp(
                    (decimal)Math.Round(bounded, 1, MidpointRounding.AwayFromZero),
                    _secondsInput.Minimum,
                    _secondsInput.Maximum);
                _secondsInput.Value = clamped;
            }
            else
            {
                _committedSeconds = (double)_secondsInput.Value;
            }

            DialogResult = DialogResult.OK;
            Close();
        }

        private int ComputeRow(double seconds)
        {
            double clampedSec = double.IsFinite(seconds) ? Math.Clamp(seconds, 0.0, _maxSeconds) : 0.0;
            int rounded = (int)Math.Round(clampedSec * _lpm / 60.0, MidpointRounding.AwayFromZero);
            return Math.Clamp(rounded, 0, _maxRows);
        }

        private void UpdatePreview(double seconds)
        {
            int row = ComputeRow(seconds);
            string duration = FormatRelativeDuration(row * 60.0 / _lpm);
            _previewLabel.Text = L(
                $"Crop line: row {row} / {_maxRows} · +{duration} ({_lpm} LPM)",
                $"裁剪线：第 {row} / {_maxRows} 行 · +{duration}（{_lpm} LPM）");
        }

        private static bool TryParseInput(string? text, out double value)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                value = 0.0;
                return false;
            }

            return double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value) ||
                   double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        }

        private string L(string en, string zh) => UiStrings.Pick(_lang, en, zh);
    }
}
