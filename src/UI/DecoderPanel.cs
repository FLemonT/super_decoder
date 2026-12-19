using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace SuperDecoder;

/// <summary>
/// Compact bilingual (Simplified Chinese + English) WinForms plugin panel for SuperDecoder.
/// Designed for narrow resizable SDR# sidebars (usable down to 280px width), DPI scaling,
/// host color adaptation, and 5-10 fps immutable snapshot rendering.
/// </summary>
internal sealed class DecoderPanel : UserControl
{
    private const int PollIntervalMs = 125; // 8 fps (within 5-10 fps target)

    private static readonly int[] SampleRatePresets =
    {
        8000, 11025, 12000, 16000, 22050, 44100, 48000,
        96000, 192000, 250000, 1024000, 2048000, 2400000
    };

    private static readonly int[] TvSampleRatePresets =
    {
        1000000, 2000000, 2048000, 2400000, 3200000,
        4000000, 6000000, 8000000, 10000000, 12000000
    };

    private const int TvMinSampleRate = 1_000_000;
    private const int TvMaxSampleRate = 12_000_000;

    private readonly IReceiver _receiver;
    private readonly bool _isStandalone;
    private readonly UiSettings _settings;
    private readonly System.Windows.Forms.Timer _pollTimer;
    private readonly ToolTip _toolTip;

    private readonly UiFontSet _fonts;
    private UiTheme _theme;
    private UiLanguage _lang;
    private Snapshot _latestSnapshot;

    private ModeFamily _selectedFamily = ModeFamily.Auto;
    private Mode _selectedMode = Mode.Auto;
    private Quality _selectedQuality = Quality.Balanced;
    private bool _importConfiguredForTv;
    private InputKind _tvInputKind = InputKind.IQ8Fm;
    private int _tvSampleRate = 8_000_000;

    private bool _constructed;
    private bool _suppressEvents;
    private bool _inTimerTick;
    private bool _inLayoutPass;

    // Decoded bitmap cache (exploits immutable Snapshot.Argb reference identity)
    private int[]? _cachedArgbRef;
    private int _cachedArgbWidth;
    private int _cachedArgbHeight;
    private Bitmap? _decodedBitmap;

    // Transient UI state
    private string _lastRenderedText = string.Empty;
    private string? _dismissedReceiverError;
    private string? _localError;
    private string? _saveFeedbackText;
    private long _saveFeedbackUntilTick;
    private string? _copyFeedbackText;
    private long _copyFeedbackUntilTick;
    private string _lastScopeTooltip = string.Empty;
    private string _lastSaveButtonTooltip = string.Empty;
    private bool _lastShowImage = true;
    private bool _lastShowText;
    private bool _offlineActive;

    private ZoomPopupForm? _zoomPopup;

    // Scroll & Stack containers
    private readonly Panel _scrollViewport;
    private readonly Panel _contentStack;

    // Top Header & Error Banner
    private readonly Panel _headerBar;
    private readonly Label _titleLabel;
    private readonly ActionButton _langButton;
    private readonly ErrorBanner _errorBanner;

    // Custom Waveform / Meter / Status Telemetry Card
    private readonly SignalScopeControl _scopeControl;

    // Receiver Controls Card
    private readonly SectionCard _receiverCard;
    private readonly Label _offlineLabel;
    private readonly ActionButton _startButton;
    private readonly ActionButton _pauseButton;
    private readonly ActionButton _resetButton;
    private readonly Label _categoryLabel;
    private readonly ThemedComboBox _categoryCombo;
    private readonly Label _variantLabel;
    private readonly ThemedComboBox _variantCombo;
    private readonly Label _qualityLabel;
    private readonly ThemedComboBox _qualityCombo;
    private readonly ActionButton _lockModeButton;

    // Decoded Output Card
    private readonly SectionCard _outputCard;
    private readonly ActionButton _copyOutputButton;
    private readonly ActionButton _zoomOutputButton;
    private readonly DecodedImageView _imageView;
    private readonly TextBox _outputTextBox;

    // Save Card
    private readonly SectionCard _saveCard;
    private readonly ThemedComboBox _formatCombo = new(), _templateCombo = new();
    private readonly Label _formatLabel = CreateFieldLabel(), _templateLabel = CreateFieldLabel();
    private readonly TextBox _notesTextBox;
    private readonly Label _notesLabel;
    private readonly ActionButton _saveButton;
    private readonly ActionButton _openFolderButton;
    private readonly ActionButton _archiveButton;

    // Import Card
    private readonly SectionCard _importCard;
    private readonly Label _inputKindLabel;
    private readonly ThemedComboBox _inputKindCombo;
    private readonly Label _sampleRateLabel;
    private readonly ComboBox _sampleRateCombo;
    private readonly ActionButton _importButton;
    private readonly ActionButton _cancelImportButton;

    public DecoderPanel(IReceiver receiver, UiLanguage? language = null)
    {
        ArgumentNullException.ThrowIfNull(receiver);
        _receiver = receiver;
        _isStandalone = receiver is StudioSession;

        // Read existing preferences if present (never writes on startup).
        _settings = UiSettings.LoadOrDefault();
        _lang = language ?? _settings.PreferredLanguage ?? UiStrings.DetectDefaultLanguage();

        AutoScaleMode = AutoScaleMode.Dpi;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);
        Size = new Size(300, 720);

        _fonts = new UiFontSet(base.Font);
        _theme = UiTheme.FromHost(BackColor, ForeColor);
        _latestSnapshot = SignalScopeControl.CreateEmptySnapshot();
        _toolTip = new ToolTip { InitialDelay = 350, ReshowDelay = 150, AutoPopDelay = 12000 };
        _pollTimer = new System.Windows.Forms.Timer { Interval = PollIntervalMs };
        _pollTimer.Tick += OnPollTimerTick;

        SuspendLayout();

        _scrollViewport = new Panel
        {
            Dock = DockStyle.Fill,
            AutoScroll = true
        };

        _contentStack = new Panel
        {
            Location = Point.Empty, Margin = Padding.Empty,
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
            Size = new Size(280, 700)
        };

        // 1. Header Bar
        _headerBar = new Panel();
        _titleLabel = new Label
        {
            AutoSize = false,
            TextAlign = ContentAlignment.MiddleLeft,
            AutoEllipsis = true
        };
        _langButton = new ActionButton { Kind = ButtonKind.Subtle };
        _langButton.Click += OnLanguageToggleClicked;
        _headerBar.Controls.Add(_titleLabel);
        _headerBar.Controls.Add(_langButton);

        // 2. Inline Error Banner (hidden unless error occurs)
        _errorBanner = new ErrorBanner { Visible = false };
        _errorBanner.DismissRequested += OnDismissErrorClicked;

        // 3. Custom Waveform, Level Meter & Telemetry Scope
        _scopeControl = new SignalScopeControl();

        // 4. Receiver & Mode Card
        _receiverCard = new SectionCard();
        _offlineLabel = new Label
        {
            AutoSize = false,
            AutoEllipsis = false,
            UseMnemonic = false,
            TextAlign = ContentAlignment.MiddleLeft,
            Visible = false
        };
        _startButton = new ActionButton { Kind = ButtonKind.Default };
        _startButton.Click += (_, _) => ExecuteReceiverAction(_receiver.Start);

        _pauseButton = new ActionButton { Kind = ButtonKind.Default };
        _pauseButton.Click += (_, _) => ExecuteReceiverAction(_receiver.Pause);

        _resetButton = new ActionButton { Kind = ButtonKind.Default };
        _resetButton.Click += OnResetClicked;

        _categoryLabel = CreateFieldLabel();
        _categoryCombo = new ThemedComboBox();
        _categoryCombo.SelectedIndexChanged += OnCategoryChanged;

        _variantLabel = CreateFieldLabel();
        _variantCombo = new ThemedComboBox();
        _variantCombo.SelectedIndexChanged += OnVariantOrQualityChanged;

        _qualityLabel = CreateFieldLabel();
        _qualityCombo = new ThemedComboBox();
        _qualityCombo.SelectedIndexChanged += OnVariantOrQualityChanged;

        _lockModeButton = new ActionButton
        {
            Kind = ButtonKind.Default,
            Visible = false
        };
        _lockModeButton.Click += OnLockDetectedModeClicked;

        _receiverCard.Controls.AddRange(new Control[]
        {
            _offlineLabel,
            _startButton, _pauseButton, _resetButton,
            _categoryLabel, _categoryCombo,
            _variantLabel, _variantCombo,
            _qualityLabel, _qualityCombo,
            _lockModeButton
        });

        // 5. Decoded Output Card (omitted in standalone StudioSession where LiveViewerControl renders output)
        _outputCard = new SectionCard { Visible = !_isStandalone };
        _copyOutputButton = new ActionButton { Kind = ButtonKind.Subtle };
        _copyOutputButton.Click += OnCopyOutputClicked;

        _zoomOutputButton = new ActionButton { Kind = ButtonKind.Subtle };
        _zoomOutputButton.Click += (_, _) => OpenOrActivateZoomPopup(preferText: !_lastShowImage && _lastShowText);

        _imageView = new DecodedImageView();
        _imageView.ZoomRequested += (_, _) => OpenOrActivateZoomPopup(preferText: false);

        _outputTextBox = new TextBox
        {
            Multiline = true,
            ReadOnly = true,
            WordWrap = true,
            ScrollBars = ScrollBars.Vertical,
            BorderStyle = BorderStyle.FixedSingle
        };
        _outputTextBox.DoubleClick += (_, _) => OpenOrActivateZoomPopup(preferText: true);

        _outputCard.Controls.AddRange(new Control[]
        {
            _copyOutputButton, _zoomOutputButton,
            _imageView, _outputTextBox
        });

        // 6. One-Click Save Card
        _saveCard = new SectionCard();
        _formatCombo.SelectedIndexChanged += OnCardOptionsChanged;
        _templateCombo.SelectedIndexChanged += OnCardOptionsChanged;
        _notesLabel = CreateFieldLabel();
        _notesTextBox = new TextBox
        {
            BorderStyle = BorderStyle.FixedSingle,
            MaxLength = 240
        };
        _saveButton = new ActionButton { Kind = ButtonKind.Primary, Enabled = false };
        _saveButton.Click += OnSaveClicked;

        _openFolderButton = new ActionButton { Kind = ButtonKind.Default };
        _openFolderButton.Click += OnOpenFolderClicked;

        _archiveButton = new ActionButton
        {
            Kind = ButtonKind.Default,
            AccessibleRole = AccessibleRole.PushButton
        };
        _archiveButton.Click += OnArchiveClicked;

        _saveCard.Controls.AddRange(new Control[]
        {
            _formatLabel, _formatCombo, _templateLabel, _templateCombo,
            _notesLabel, _notesTextBox, _saveButton, _openFolderButton, _archiveButton
        });

        // 7. File Import Card
        _importCard = new SectionCard();
        _inputKindLabel = CreateFieldLabel();
        _inputKindCombo = new ThemedComboBox();
        _inputKindCombo.SelectedIndexChanged += OnInputKindEdited;

        _sampleRateLabel = CreateFieldLabel();
        _sampleRateCombo = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDown,
            FlatStyle = FlatStyle.Flat,
            IntegralHeight = false
        };
        foreach (int preset in SampleRatePresets)
        {
            _sampleRateCombo.Items.Add(preset.ToString(CultureInfo.InvariantCulture));
        }

        _sampleRateCombo.SelectedIndexChanged += OnSampleRateEdited;
        _sampleRateCombo.Validated += OnSampleRateEdited;
        _sampleRateCombo.KeyDown += OnSampleRateKeyDown;

        _importButton = new ActionButton { Kind = ButtonKind.Default };
        _importButton.Click += OnImportClicked;

        _cancelImportButton = new ActionButton { Kind = ButtonKind.Danger, Enabled = false };
        _cancelImportButton.Click += (_, _) => ExecuteReceiverAction(_receiver.CancelImport);

        _importCard.Controls.AddRange(new Control[]
        {
            _inputKindLabel, _inputKindCombo,
            _sampleRateLabel, _sampleRateCombo,
            _importButton, _cancelImportButton
        });

        _contentStack.Controls.AddRange(new Control[]
        {
            _headerBar,
            _errorBanner,
            _scopeControl,
            _receiverCard
        });
        if (!_isStandalone)
        {
            _contentStack.Controls.Add(_outputCard);
        }
        _contentStack.Controls.AddRange(new Control[]
        {
            _saveCard,
            _importCard
        });

        _scrollViewport.Controls.Add(_contentStack);
        _scrollViewport.ClientSizeChanged += (_, _) => PerformStackLayout();
        Controls.Add(_scrollViewport);

        ResumeLayout(false);
        _constructed = true;

        // Populate localized strings, initial selections (Auto + Balanced), and theme.
        PopulateSelectorsAndStrings();
        ApplyTheme();

        // App starts running live in Auto + Balanced when panel is requested.
        InitializeLiveAutoBalanced();

        PerformStackLayout();

        _pollTimer.Start();
    }

    /// <summary>
    /// Returns the latest immutable snapshot read by this panel.
    /// </summary>
    public Snapshot Read() => _latestSnapshot;

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _constructed = false;
            _pollTimer.Stop();
            _pollTimer.Tick -= OnPollTimerTick;
            _pollTimer.Dispose();

            if (_zoomPopup is { IsDisposed: false })
            {
                _zoomPopup.Close();
                _zoomPopup.Dispose();
            }

            _zoomPopup = null;

            _imageView.DecodedBitmap = null;
            _decodedBitmap?.Dispose();
            _decodedBitmap = null;

            if (_isStandalone)
            {
                _outputCard.Dispose();
            }

            _toolTip.Dispose();
        }

        try
        {
            base.Dispose(disposing);
        }
        finally
        {
            if (disposing)
            {
                _fonts.Dispose();
            }
        }
    }

    protected override void OnBackColorChanged(EventArgs e)
    {
        base.OnBackColorChanged(e);
        RefreshHostAppearance();
    }

    protected override void OnForeColorChanged(EventArgs e)
    {
        base.OnForeColorChanged(e);
        RefreshHostAppearance();
    }

    protected override void OnParentBackColorChanged(EventArgs e)
    {
        base.OnParentBackColorChanged(e);
        RefreshHostAppearance();
    }

    protected override void OnParentForeColorChanged(EventArgs e)
    {
        base.OnParentForeColorChanged(e);
        RefreshHostAppearance();
    }

    protected override void OnSystemColorsChanged(EventArgs e)
    {
        base.OnSystemColorsChanged(e);
        RefreshHostAppearance();
    }

    protected override void OnParentChanged(EventArgs e)
    {
        base.OnParentChanged(e);
        RefreshHostAppearance();
    }

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        RefreshHostAppearance();
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        RefreshHostAppearance();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (_constructed)
        {
            PerformStackLayout();
        }
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (!_constructed || IsDisposed || Disposing)
        {
            return;
        }

        if (Visible)
        {
            if (!_pollTimer.Enabled)
            {
                _pollTimer.Start();
            }

            PollSafely(forceUpdate: false);
        }
        else
        {
            _pollTimer.Stop();
        }
    }

    private void InitializeLiveAutoBalanced()
    {
        _selectedFamily = ModeFamily.Auto;
        _selectedMode = Mode.Auto;
        _selectedQuality = Quality.Balanced;

        Snapshot? initial = TryReadReceiver();
        if (initial is null || (!initial.Importing && !initial.CanSave))
        {
            try
            {
                _receiver.SetOptions(Mode.Auto, Quality.Balanced);
                _receiver.Start();
            }
            catch (Exception ex)
            {
                _localError = ex.Message;
            }

            initial = TryReadReceiver() ?? initial;
        }
        else if (!initial.Running && !initial.Importing)
        {
            try
            {
                _receiver.Start();
            }
            catch (Exception ex)
            {
                _localError = ex.Message;
            }

            initial = TryReadReceiver() ?? initial;
        }

        if (initial is not null)
        {
            RenderSnapshot(initial, forceUpdate: true);
        }
        else
        {
            RenderSnapshot(_latestSnapshot, forceUpdate: true);
        }
    }

    private void OnPollTimerTick(object? sender, EventArgs e)
    {
        // Skip work when hidden or minimized to avoid unnecessary polling/painting.
        if (IsDisposed || Disposing || !Visible || _inTimerTick)
        {
            return;
        }

        if (FindForm() is { WindowState: FormWindowState.Minimized })
        {
            return;
        }

        PollSafely(forceUpdate: false);
    }

    private void PollSafely(bool forceUpdate)
    {
        if (IsDisposed || Disposing || _inTimerTick)
        {
            return;
        }

        _inTimerTick = true;
        try
        {
            PollAndRender(forceUpdate);
        }
        catch (Exception ex)
        {
            _localError = ex.Message;
            UpdateErrorBanner();
        }
        finally
        {
            _inTimerTick = false;
        }
    }

    private void PollAndRender(bool forceUpdate)
    {
        Snapshot? snap = TryReadReceiver();
        if (snap is not null)
        {
            RenderSnapshot(snap, forceUpdate);
        }
        else
        {
            UpdateErrorBanner();
        }
    }

    private Snapshot? TryReadReceiver()
    {
        try
        {
            return _receiver.Read();
        }
        catch (Exception ex)
        {
            _localError = ex.Message;
            return null;
        }
    }

    private void ExecuteReceiverAction(Action action)
    {
        try
        {
            _localError = null;
            action();
        }
        catch (Exception ex)
        {
            _localError = ex.Message;
        }

        PollAndRender(forceUpdate: true);
    }

    private void RenderSnapshot(Snapshot snap, bool forceUpdate)
    {
        bool sameRef = !forceUpdate && ReferenceEquals(snap, _latestSnapshot);
        bool offline = IsBridgeOffline(snap);
        bool offlineChanged = _offlineActive != offline;
        _offlineActive = offline;
        _latestSnapshot = snap;

        // Suppress LIVE in the scope while the StudioSession bridge is offline.
        Snapshot scopeSnap = offline && snap.Running ? snap with { Running = false } : snap;

        // Always tick scope so peak-hold level meter decays smoothly.
        _scopeControl.UpdateSnapshot(scopeSnap);
        if (offlineChanged)
        {
            _offlineLabel.Visible = offline;
        }

        string scopeTip = _scopeControl.BuildTelemetryTooltip();
        if (!string.Equals(scopeTip, _lastScopeTooltip, StringComparison.Ordinal))
        {
            _lastScopeTooltip = scopeTip;
            _toolTip.SetToolTip(_scopeControl, scopeTip);
        }

        long nowTick = Environment.TickCount64;
        if (_saveFeedbackText is not null && nowTick >= _saveFeedbackUntilTick)
        {
            _saveFeedbackText = null;
            sameRef = false;
        }

        if (!_isStandalone && _copyFeedbackText is not null && nowTick >= _copyFeedbackUntilTick)
        {
            _copyFeedbackText = null;
            SetControlText(_copyOutputButton, UiStrings.BtnCopy(_lang));
        }

        if (sameRef)
        {
            bool bannerChanged = UpdateErrorBanner();
            if (offlineChanged || bannerChanged)
            {
                PerformStackLayout();
            }

            return;
        }

        bool layoutNeeded = offlineChanged;

        // 1. Transport & Import button states
        SetControlEnabled(_startButton, !snap.Importing && !snap.Running);
        _startButton.ActiveHighlight = snap.Running && !snap.Importing;
        SetControlEnabled(_pauseButton, !snap.Importing && snap.Running);
        SetControlEnabled(_resetButton, !snap.Importing);

        SetControlEnabled(_importButton, !snap.Importing);
        SetControlEnabled(_categoryCombo, !snap.Importing);
        SetControlEnabled(_variantCombo, !snap.Importing && UiStrings.GetFamilyModes(_selectedFamily).Length > 1);
        SetControlEnabled(_qualityCombo, !snap.Importing);
        SetControlEnabled(_inputKindCombo, !snap.Importing);
        SetControlEnabled(_sampleRateCombo, !snap.Importing && GetSelectedInputKind() != InputKind.Wav);
        SetControlEnabled(_cancelImportButton, snap.Importing);
        Mode detectedMode = snap.Mode;
        bool canLockDetected = CanLockToDetectedMode(_selectedMode, snap);
        if (_lockModeButton.Visible != canLockDetected)
        {
            _lockModeButton.Visible = canLockDetected;
            layoutNeeded = true;
        }

        if (canLockDetected)
        {
            SetControlText(_lockModeButton, UiStrings.BtnLockDetected(_lang, detectedMode));
            _toolTip.SetToolTip(_lockModeButton, UiStrings.TooltipLockDetected(_lang, detectedMode));
            SetControlEnabled(_lockModeButton, !snap.Importing);
        }

        bool isTvMode = ModeRules.IsTv(_selectedMode);
        _importCard.StatusText = snap.Importing
            ? UiStrings.StatusImporting(_lang)
            : (isTvMode ? UiStrings.ImportStatusTv(_lang) : "WAV / RAW");
        _importCard.StatusColor = snap.Importing ? _theme.Accent : _theme.TextMuted;

        if (!_isStandalone)
        {
            // 2. Decoded Bitmap (fast reference check on immutable Snapshot.Argb)
            SyncDecodedBitmap(snap);

            // 3. Decoded Text (flicker-free incremental append when streaming)
            string safeText = snap.Text ?? string.Empty;
            if (!string.Equals(safeText, _lastRenderedText, StringComparison.Ordinal))
            {
                UpdateOutputTextBox(safeText);
                _lastRenderedText = safeText;
            }

            if (_zoomPopup is { IsDisposed: false })
            {
                _zoomPopup.UpdateContent(_decodedBitmap, safeText, snap.Mode);
            }

            // 4. Adaptive Output View visibility (Image, Text, or Both)
            bool hasImage = _decodedBitmap is not null;
            bool hasText = safeText.Length > 0;
            Mode hintMode = snap.Mode != Mode.Auto ? snap.Mode : _selectedMode;
            bool preferTextWhenEmpty = UiStrings.IsTextMode(hintMode);

            bool showImage = hasImage || (!hasText && !preferTextWhenEmpty);
            bool showText = hasText || (!hasImage && preferTextWhenEmpty);

            if (showImage != _lastShowImage || showText != _lastShowText ||
                _imageView.Visible != showImage || _outputTextBox.Visible != showText)
            {
                _lastShowImage = showImage;
                _lastShowText = showText;
                _imageView.Visible = showImage;
                _outputTextBox.Visible = showText;
                layoutNeeded = true;
            }

            SetControlEnabled(_copyOutputButton, hasImage || hasText);
            SetControlEnabled(_zoomOutputButton, hasImage || hasText);
        }

        // 5. Save availability strictly respects snapshot.CanSave and excludes FT8/FT4/TV.
        Mode activeHintMode = snap.Mode != Mode.Auto ? snap.Mode : _selectedMode;
        bool saveBlockedByMode = ModeRules.IsTv(activeHintMode) ||
            activeHintMode is Mode.Ft8 or Mode.Ft4 or Mode.LiveDigitalTv;
        bool canSave = !saveBlockedByMode && CanSaveSnapshot(snap);
        bool missingAudio = canSave &&
            _settings.Format == CardFormat.HtmlWithAudio &&
            snap.Audio is not { Samples: > 0 };
        SetControlEnabled(_saveButton, canSave && !missingAudio && !_saving);

        string saveTip = saveBlockedByMode
            ? UiStrings.TooltipSaveDisabledForMode(_lang)
            : (missingAudio ? UiStrings.TooltipSaveNoAudio(_lang) : string.Empty);
        SetToolTipIfChanged(_saveButton, ref _lastSaveButtonTooltip, saveTip);

        if (_saveFeedbackText is not null)
        {
            _saveCard.StatusText = _saveFeedbackText;
            _saveCard.StatusColor = _theme.LiveGreen;
        }
        else if (saveBlockedByMode)
        {
            _saveCard.StatusText = UiStrings.SaveDisabledForMode(_lang);
            _saveCard.StatusColor = _theme.TextMuted;
        }
        else if (missingAudio)
        {
            _saveCard.StatusText = UiStrings.SaveNoAudio(_lang);
            _saveCard.StatusColor = _theme.WarningAmber;
        }
        else if (canSave)
        {
            _saveCard.StatusText = UiStrings.SaveReady(_lang);
            _saveCard.StatusColor = _theme.LiveGreen;
        }
        else
        {
            _saveCard.StatusText = UiStrings.SaveUnavailable(_lang);
            _saveCard.StatusColor = _theme.TextMuted;
        }

        // 6. Error banner
        if (UpdateErrorBanner())
        {
            layoutNeeded = true;
        }

        if (layoutNeeded)
        {
            PerformStackLayout();
        }
    }

    private void SyncDecodedBitmap(Snapshot snap)
    {
        int[]? argb = snap.Argb;
        int w = snap.Width;
        int h = snap.Height;

        if (ReferenceEquals(argb, _cachedArgbRef) && w == _cachedArgbWidth && h == _cachedArgbHeight)
        {
            return;
        }

        _cachedArgbRef = argb;
        _cachedArgbWidth = w;
        _cachedArgbHeight = h;

        if (argb is null || w <= 0 || h <= 0 || w > 16384 || h > 16384 || (long)w * h > argb.Length)
        {
            if (_decodedBitmap is not null)
            {
                Bitmap old = _decodedBitmap;
                _decodedBitmap = null;
                _imageView.DecodedBitmap = null;
                if (_zoomPopup is { IsDisposed: false })
                {
                    _zoomPopup.UpdateContent(null, snap.Text ?? string.Empty, snap.Mode);
                }

                old.Dispose();
            }

            return;
        }

        Bitmap target;
        Bitmap? previousToDispose = null;
        if (_decodedBitmap is not null && _decodedBitmap.Width == w && _decodedBitmap.Height == h)
        {
            target = _decodedBitmap;
        }
        else
        {
            target = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            previousToDispose = _decodedBitmap;
        }

        BitmapData bmpData = target.LockBits(
            new Rectangle(0, 0, w, h),
            ImageLockMode.WriteOnly,
            PixelFormat.Format32bppArgb);
        try
        {
            int expectedStride = w * 4;
            if (bmpData.Stride == expectedStride)
            {
                Marshal.Copy(argb, 0, bmpData.Scan0, w * h);
            }
            else
            {
                for (int row = 0; row < h; row++)
                {
                    IntPtr rowPtr = IntPtr.Add(bmpData.Scan0, row * bmpData.Stride);
                    Marshal.Copy(argb, row * w, rowPtr, w);
                }
            }
        }
        finally
        {
            target.UnlockBits(bmpData);
        }

        _decodedBitmap = target;
        _imageView.DecodedBitmap = target;
        if (_zoomPopup is { IsDisposed: false })
        {
            _zoomPopup.UpdateContent(target, snap.Text ?? string.Empty, snap.Mode);
        }

        previousToDispose?.Dispose();
    }

    private void UpdateOutputTextBox(string newText)
    {
        if (newText.Length == 0)
        {
            _outputTextBox.Clear();
            return;
        }

        // Normalize bare LF to CRLF for Win32 multiline TextBox rendering
        string normalized = NormalizeLineEndings(newText);
        string prevNormalized = _outputTextBox.Text;

        if (prevNormalized.Length > 0 &&
            normalized.Length > prevNormalized.Length &&
            normalized.StartsWith(prevNormalized, StringComparison.Ordinal))
        {
            bool caretNearEnd = _outputTextBox.SelectionLength == 0 &&
                                _outputTextBox.SelectionStart >= Math.Max(0, prevNormalized.Length - 4);
            if (caretNearEnd)
            {
                _outputTextBox.AppendText(normalized.Substring(prevNormalized.Length));
                return;
            }
        }

        int selStart = _outputTextBox.SelectionStart;
        int selLen = _outputTextBox.SelectionLength;
        _outputTextBox.Text = normalized;
        if (selStart <= normalized.Length)
        {
            _outputTextBox.SelectionStart = selStart;
            _outputTextBox.SelectionLength = Math.Min(selLen, normalized.Length - selStart);
        }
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

    private bool UpdateErrorBanner()
    {
        string? rxErr = string.IsNullOrWhiteSpace(_latestSnapshot.Error) ? null : _latestSnapshot.Error.Trim();
        if (rxErr is null)
        {
            _dismissedReceiverError = null;
        }
        else if (string.Equals(rxErr, _dismissedReceiverError, StringComparison.Ordinal))
        {
            rxErr = null;
        }

        string combined = (rxErr, _localError) switch
        {
            (not null, not null) when !string.Equals(rxErr, _localError, StringComparison.Ordinal) => $"{rxErr}\n{_localError}",
            (not null, _) => rxErr,
            (_, not null) => _localError,
            _ => string.Empty
        };

        bool shouldShow = combined.Length > 0;
        bool changed = _errorBanner.Visible != shouldShow ||
                       !string.Equals(_errorBanner.Message, combined, StringComparison.Ordinal);

        _errorBanner.Message = combined;
        if (_errorBanner.Visible != shouldShow)
        {
            _errorBanner.Visible = shouldShow;
        }

        return changed;
    }

    private void OnDismissErrorClicked(object? sender, EventArgs e)
    {
        _localError = null;
        if (!string.IsNullOrWhiteSpace(_latestSnapshot.Error))
        {
            _dismissedReceiverError = _latestSnapshot.Error.Trim();
        }

        if (UpdateErrorBanner())
        {
            PerformStackLayout();
        }
    }

    internal UiLanguage Language => _lang;
    internal event Action<UiLanguage>? LanguageChanged;
    private void OnLanguageToggleClicked(object? sender, EventArgs e)
    {
        _lang = _lang == UiLanguage.ZhHans ? UiLanguage.En : UiLanguage.ZhHans;
        _settings.PreferredLanguage = _lang;
        LanguageChanged?.Invoke(_lang);
        _settings.SaveOnUserEdit();

        PopulateSelectorsAndStrings();
        RenderSnapshot(_latestSnapshot, forceUpdate: true);
        PerformStackLayout();
    }

    private static bool CanLockToDetectedMode(Mode selectedMode, Snapshot snap)
    {
        Mode detectedMode = snap.Mode;
        if (snap.Provisional ||
            !Enum.IsDefined(detectedMode) ||
            detectedMode == Mode.Auto ||
            detectedMode == Mode.LiveDigitalTv ||
            ModeRules.IsFamily(detectedMode) ||
            ModeRules.IsTv(detectedMode))
        {
            return false;
        }

        if (selectedMode == Mode.Auto)
        {
            return true;
        }

        if (!ModeRules.IsFamily(selectedMode))
        {
            return false;
        }

        return UiStrings.GetModeFamily(selectedMode) == UiStrings.GetModeFamily(detectedMode);
    }

    private void OnLockDetectedModeClicked(object? sender, EventArgs e)
    {
        Snapshot snap = _latestSnapshot;
        Mode target = snap.Mode;
        if (!CanLockToDetectedMode(_selectedMode, snap))
        {
            return;
        }

        _localError = null;
        _saveFeedbackText = null;

        bool locked;
        try
        {
            locked = _receiver.LockMode(target);
            if (!locked && _receiver is Receiver or StudioSession)
            {
                PollAndRender(forceUpdate: true);
                return;
            }
        }
        catch (Exception ex)
        {
            _localError = ex.Message;
            PollAndRender(forceUpdate: true);
            return;
        }

        _selectedMode = target;
        _selectedFamily = UiStrings.GetModeFamily(target);

        bool isTv = ModeRules.IsTv(target);
        _suppressEvents = true;
        try
        {
            for (int i = 0; i < _categoryCombo.Items.Count; i++)
            {
                if (_categoryCombo.Items[i] is OptionItem<ModeFamily> familyItem &&
                    familyItem.Value == _selectedFamily)
                {
                    _categoryCombo.SelectedIndex = i;
                    break;
                }
            }

            PopulateVariantCombo(_selectedFamily, target);
            if (isTv != _importConfiguredForTv)
            {
                PopulateImportSelectors(isTv, modeChanged: true);
            }
        }
        finally
        {
            _suppressEvents = false;
        }

        SetControlEnabled(_variantCombo, !snap.Importing && UiStrings.GetFamilyModes(_selectedFamily).Length > 1);

        if (locked)
        {
            PollAndRender(forceUpdate: true);
        }
        else
        {
            ExecuteReceiverAction(() => _receiver.SetOptions(_selectedMode, _selectedQuality));
        }
    }

    private void OnCategoryChanged(object? sender, EventArgs e)
    {
        if (_suppressEvents)
        {
            return;
        }

        if (_categoryCombo.SelectedItem is not OptionItem<ModeFamily> familyItem)
        {
            return;
        }

        ModeFamily nextFamily = familyItem.Value;
        Mode nextMode = UiStrings.DefaultModeForFamily(nextFamily);
        if (nextMode == Mode.LiveDigitalTv)
        {
            return;
        }

        _selectedFamily = nextFamily;
        _suppressEvents = true;
        try
        {
            PopulateVariantCombo(nextFamily, nextMode);
            PopulateImportSelectors(ModeRules.IsTv(nextMode), modeChanged: true);
        }
        finally
        {
            _suppressEvents = false;
        }

        SetControlEnabled(_variantCombo, !_latestSnapshot.Importing && UiStrings.GetFamilyModes(nextFamily).Length > 1);

        if (nextMode == _selectedMode)
        {
            return;
        }

        _selectedMode = nextMode;
        _saveFeedbackText = null;
        _localError = null;

        ExecuteReceiverAction(() => _receiver.SetOptions(_selectedMode, _selectedQuality));
    }

    private void OnVariantOrQualityChanged(object? sender, EventArgs e)
    {
        if (_suppressEvents)
        {
            return;
        }

        if (_variantCombo.SelectedItem is not OptionItem<Mode> modeItem ||
            _qualityCombo.SelectedItem is not OptionItem<Quality> qualityItem)
        {
            return;
        }

        // LiveDigitalTv is unsupported and excluded; guard defensively.
        if (modeItem.Value == Mode.LiveDigitalTv)
        {
            return;
        }

        // SetOptions clears reception — only invoke when options actually change.
        if (modeItem.Value == _selectedMode && qualityItem.Value == _selectedQuality)
        {
            return;
        }

        _selectedMode = modeItem.Value;
        _selectedFamily = UiStrings.GetModeFamily(_selectedMode);
        _selectedQuality = qualityItem.Value;
        _saveFeedbackText = null;

        bool isTv = ModeRules.IsTv(_selectedMode);
        if (isTv != _importConfiguredForTv)
        {
            _suppressEvents = true;
            try
            {
                PopulateImportSelectors(isTv, modeChanged: true);
            }
            finally
            {
                _suppressEvents = false;
            }
        }

        ExecuteReceiverAction(() => _receiver.SetOptions(_selectedMode, _selectedQuality));
    }

    private void OnResetClicked(object? sender, EventArgs e)
    {
        _saveFeedbackText = null;
        ExecuteReceiverAction(_receiver.Reset);
    }

    private void OnCopyOutputClicked(object? sender, EventArgs e)
    {
        try
        {
            string text = _latestSnapshot.Text ?? string.Empty;
            bool copied = false;

            if (text.Length > 0 && (!_lastShowImage || _outputTextBox.Focused || _decodedBitmap is null))
            {
                string toCopy = _outputTextBox.SelectionLength > 0
                    ? _outputTextBox.SelectedText
                    : text;
                Clipboard.SetText(toCopy);
                copied = true;
            }
            else if (_decodedBitmap is not null)
            {
                using var copy = new Bitmap(_decodedBitmap);
                Clipboard.SetImage(copy);
                copied = true;
            }
            else if (text.Length > 0)
            {
                Clipboard.SetText(text);
                copied = true;
            }

            if (copied)
            {
                _copyFeedbackText = UiStrings.CopiedFeedback(_lang);
                _copyFeedbackUntilTick = Environment.TickCount64 + 2200;
                SetControlText(_copyOutputButton, _copyFeedbackText);
            }
        }
        catch (Exception ex)
        {
            _localError = ex.Message;
            if (UpdateErrorBanner())
            {
                PerformStackLayout();
            }
        }
    }

    private void OpenOrActivateZoomPopup(bool preferText)
    {
        try
        {
            bool openText = preferText && !string.IsNullOrEmpty(_latestSnapshot.Text)
                            || (_decodedBitmap is null && !string.IsNullOrEmpty(_latestSnapshot.Text));

            if (_zoomPopup is null || _zoomPopup.IsDisposed)
            {
                _zoomPopup = new ZoomPopupForm(_theme, _fonts, _lang, openText);
                _zoomPopup.FormClosed += (_, _) => _zoomPopup = null;
                _zoomPopup.UpdateContent(_decodedBitmap, _latestSnapshot.Text ?? string.Empty, _latestSnapshot.Mode);

                Form? owner = FindForm();
                if (owner is not null && !owner.IsDisposed)
                {
                    _zoomPopup.Show(owner);
                }
                else
                {
                    _zoomPopup.Show();
                }
            }
            else
            {
                _zoomPopup.SelectTab(openText);
                _zoomPopup.UpdateContent(_decodedBitmap, _latestSnapshot.Text ?? string.Empty, _latestSnapshot.Mode);
                if (_zoomPopup.WindowState == FormWindowState.Minimized)
                {
                    _zoomPopup.WindowState = FormWindowState.Normal;
                }

                _zoomPopup.BringToFront();
                _zoomPopup.Activate();
            }
        }
        catch (Exception ex)
        {
            _localError = ex.Message;
            if (UpdateErrorBanner())
            {
                PerformStackLayout();
            }
        }
    }

    private void OnCardOptionsChanged(object? sender, EventArgs e)
    {
        if (_suppressEvents || _formatCombo.SelectedIndex < 0 || _templateCombo.SelectedIndex < 0) return;
        CardFormat previousFormat = _settings.Format;
        CardFormat nextFormat = (CardFormat)_formatCombo.SelectedIndex;
        _settings.Format = nextFormat;
        _settings.Template = (CardTemplate)_templateCombo.SelectedIndex;
        if (previousFormat != nextFormat)
        {
            _saveFeedbackText = null;
        }

        _settings.SaveOnUserEdit();
        ConfigureNotes();
        RenderSnapshot(_latestSnapshot, forceUpdate: true);
    }

    private void ConfigureNotes()
    {
        bool png = _settings.Format == CardFormat.Png;
        _notesTextBox.Enabled = _notesLabel.Enabled = !png;
        _notesTextBox.PlaceholderText = png
            ? (_lang == UiLanguage.ZhHans ? "PNG 不包含备注" : "Notes excluded from PNG")
            : UiStrings.NotesPlaceholder(_lang);
        _toolTip.SetToolTip(_notesTextBox, _notesTextBox.PlaceholderText);
    }

    private bool _saving;
    private async void OnSaveClicked(object? sender, EventArgs e)
    {
        Snapshot snap = _latestSnapshot;
        if (!CanSaveSnapshot(snap) || _saving)
        {
            return;
        }

        CardFormat format = _settings.Format;
        if (format == CardFormat.HtmlWithAudio && snap.Audio is not { Samples: > 0 })
        {
            _localError = UiStrings.AudioUnavailableError(_lang);
            if (UpdateErrorBanner())
            {
                PerformStackLayout();
            }

            return;
        }

        try
        {
            _localError = null;
            string notes = (_notesTextBox.Text ?? string.Empty).Trim();
            _saving = true;
            _saveButton.Enabled = false;
            CardTemplate template = _settings.Template;
            string savedPath = await Task.Run(() => _receiver.Save(snap, notes, format, template));
            if (IsDisposed || Disposing) return;

            string shortName = string.IsNullOrWhiteSpace(savedPath)
                ? UiStrings.SaveReady(_lang)
                : Path.GetFileName(savedPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrWhiteSpace(shortName))
            {
                shortName = savedPath;
            }

            _saveFeedbackText = UiStrings.SavedPrefix(_lang, shortName);
            _saveFeedbackUntilTick = Environment.TickCount64 + 6000;
            if (!string.IsNullOrWhiteSpace(savedPath))
            {
                _toolTip.SetToolTip(_saveCard, savedPath);
            }
        }
        catch (Exception ex)
        {
            _localError = ex.Message;
        }

        _saving = false;
        if (!IsDisposed && !Disposing) RenderSnapshot(_latestSnapshot, forceUpdate: true);
    }

    private void OnOpenFolderClicked(object? sender, EventArgs e)
    {
        try
        {
            _localError = null;
            string dir = _receiver.CardDirectory;
            if (string.IsNullOrWhiteSpace(dir))
            {
                _localError = UiStrings.FolderUnavailableError(_lang);
                if (UpdateErrorBanner())
                {
                    PerformStackLayout();
                }

                return;
            }

            if (!Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = dir,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            _localError = ex.Message;
            if (UpdateErrorBanner())
            {
                PerformStackLayout();
            }
        }
    }

    private void OnArchiveClicked(object? sender, EventArgs e)
    {
        try
        {
            _localError = null;
            ReceptionLibrary.Show(this, _receiver, _lang);
        }
        catch (Exception ex)
        {
            _localError = ex.Message;
            if (UpdateErrorBanner())
            {
                PerformStackLayout();
            }
        }
    }

    private void OnInputKindEdited(object? sender, EventArgs e)
    {
        if (_suppressEvents)
        {
            return;
        }

        if (_inputKindCombo.SelectedItem is OptionItem<InputKind> item)
        {
            if (ModeRules.IsTv(_selectedMode))
            {
                _tvInputKind = item.Value;
            }
            else if (_settings.InputKind != item.Value)
            {
                _settings.InputKind = item.Value;
                _settings.SaveOnUserEdit();
            }

            SetControlEnabled(_sampleRateCombo, !_latestSnapshot.Importing && item.Value != InputKind.Wav);
        }
    }

    private void OnSampleRateKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Enter)
        {
            OnSampleRateEdited(sender, EventArgs.Empty);
            e.SuppressKeyPress = true;
            e.Handled = true;
        }
    }

    private void OnSampleRateEdited(object? sender, EventArgs e)
    {
        if (_suppressEvents)
        {
            return;
        }

        if (TryParseSampleRate(_sampleRateCombo.Text, out int rate))
        {
            if (ModeRules.IsTv(_selectedMode))
            {
                if (rate is >= TvMinSampleRate and <= TvMaxSampleRate)
                {
                    _tvSampleRate = rate;
                }
            }
            else if (_settings.SampleRate != rate)
            {
                _settings.SampleRate = rate;
                _settings.SaveOnUserEdit();
            }
        }
    }

    private void OnImportClicked(object? sender, EventArgs e)
    {
        if (_latestSnapshot.Importing)
        {
            return;
        }

        bool isTv = ModeRules.IsTv(_selectedMode);
        InputKind kind = GetSelectedInputKind();
        int sampleRate;

        if (isTv)
        {
            if (!UiStrings.IsTvInputKind(kind))
            {
                _localError = UiStrings.InvalidTvInputKindError(_lang);
                if (UpdateErrorBanner())
                {
                    PerformStackLayout();
                }

                _inputKindCombo.Focus();
                return;
            }

            if (!TryParseSampleRate(_sampleRateCombo.Text, out sampleRate) ||
                sampleRate is < TvMinSampleRate or > TvMaxSampleRate)
            {
                _localError = UiStrings.InvalidTvSampleRateError(_lang);
                if (UpdateErrorBanner())
                {
                    PerformStackLayout();
                }

                _sampleRateCombo.Focus();
                return;
            }
        }
        else
        {
            bool isIq = kind is InputKind.IQ8Fm or InputKind.IQ16Fm or InputKind.IQFloatFm or InputKind.IQ16Usb or InputKind.IQ16Lsb;
            if (!TryParseSampleRate(_sampleRateCombo.Text, out sampleRate) ||
                sampleRate < 8000 || sampleRate > (isIq ? 2_400_000 : 384_000))
            {
                if (kind == InputKind.Wav)
                {
                    sampleRate = _settings.SampleRate is >= 8000 and <= 2_400_000 ? _settings.SampleRate : 48000;
                }
                else
                {
                    _localError = UiStrings.InvalidSampleRateError(_lang);
                    if (UpdateErrorBanner())
                    {
                        PerformStackLayout();
                    }

                    _sampleRateCombo.Focus();
                    return;
                }
            }
        }

        using var dlg = new OpenFileDialog
        {
            Title = UiStrings.ImportDialogTitle(_lang),
            Filter = UiStrings.BuildFileFilter(kind, _lang, isTv),
            CheckFileExists = true,
            RestoreDirectory = true
        };

        if (!string.IsNullOrWhiteSpace(_settings.LastImportDirectory) &&
            Directory.Exists(_settings.LastImportDirectory))
        {
            dlg.InitialDirectory = _settings.LastImportDirectory;
        }

        if (dlg.ShowDialog(FindForm() ?? (IWin32Window)this) != DialogResult.OK ||
            string.IsNullOrWhiteSpace(dlg.FileName))
        {
            return;
        }

        bool settingsDirty = false;
        if (isTv)
        {
            _tvInputKind = kind;
            _tvSampleRate = sampleRate;
        }
        else
        {
            if (_settings.InputKind != kind)
            {
                _settings.InputKind = kind;
                settingsDirty = true;
            }

            if (_settings.SampleRate != sampleRate)
            {
                _settings.SampleRate = sampleRate;
                settingsDirty = true;
            }
        }

        string? selectedDir = Path.GetDirectoryName(dlg.FileName);
        if (!string.IsNullOrWhiteSpace(selectedDir) &&
            !string.Equals(_settings.LastImportDirectory, selectedDir, StringComparison.OrdinalIgnoreCase))
        {
            _settings.LastImportDirectory = selectedDir;
            settingsDirty = true;
        }

        if (settingsDirty)
        {
            _settings.SaveOnUserEdit();
        }

        _saveFeedbackText = null;
        string chosenPath = dlg.FileName;
        ExecuteReceiverAction(() => _receiver.Import(chosenPath, kind, sampleRate));
    }

    private static bool TryParseSampleRate(string? raw, out int sampleRate)
    {
        sampleRate = 0;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        string cleaned = raw.Trim();
        double multiplier = 1.0;

        if (cleaned.EndsWith("ms/s", StringComparison.OrdinalIgnoreCase))
        {
            cleaned = cleaned[..^4].Trim();
            multiplier = 1_000_000.0;
        }
        else if (cleaned.EndsWith("mhz", StringComparison.OrdinalIgnoreCase))
        {
            cleaned = cleaned[..^3].Trim();
            multiplier = 1_000_000.0;
        }
        else if (cleaned.EndsWith("ks/s", StringComparison.OrdinalIgnoreCase))
        {
            cleaned = cleaned[..^4].Trim();
            multiplier = 1_000.0;
        }
        else if (cleaned.EndsWith("khz", StringComparison.OrdinalIgnoreCase))
        {
            cleaned = cleaned[..^3].Trim();
            multiplier = 1_000.0;
        }
        else if (cleaned.EndsWith("hz", StringComparison.OrdinalIgnoreCase))
        {
            cleaned = cleaned[..^2].Trim();
        }
        else if (cleaned.EndsWith('m') || cleaned.EndsWith('M'))
        {
            cleaned = cleaned[..^1].Trim();
            multiplier = 1_000_000.0;
        }
        else if (cleaned.EndsWith('k') || cleaned.EndsWith('K'))
        {
            cleaned = cleaned[..^1].Trim();
            multiplier = 1_000.0;
        }

        cleaned = cleaned
            .Replace(",", string.Empty, StringComparison.Ordinal)
            .Replace("_", string.Empty, StringComparison.Ordinal)
            .Replace(" ", string.Empty, StringComparison.Ordinal);

        if (multiplier == 1.0)
        {
            if (int.TryParse(cleaned, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) &&
                parsed is >= 100 and <= 100_000_000)
            {
                sampleRate = parsed;
                return true;
            }
        }
        else if (double.TryParse(cleaned, NumberStyles.Float, CultureInfo.InvariantCulture, out double scaled) &&
                 double.IsFinite(scaled))
        {
            double hz = Math.Round(scaled * multiplier);
            if (hz is >= 100.0 and <= 100_000_000.0)
            {
                sampleRate = (int)hz;
                return true;
            }
        }

        return false;
    }

    private void PopulateSelectorsAndStrings()
    {
        _suppressEvents = true;
        try
        {
            _titleLabel.Text = _isStandalone
                ? UiStrings.Pick(_lang, "Receiver Controls", "接收控制")
                : UiStrings.AppTitle(_lang);
            _langButton.Text = UiStrings.LangSwitchLabel(_lang);
            _toolTip.SetToolTip(_langButton, UiStrings.LangSwitchTooltip(_lang));

            _receiverCard.Title = UiStrings.SectionReceiver(_lang);
            _startButton.Text = UiStrings.BtnStart(_lang);
            _pauseButton.Text = UiStrings.BtnPause(_lang);
            _resetButton.Text = UiStrings.BtnReset(_lang);
            _categoryLabel.Text = UiStrings.LabelCategory(_lang);
            _variantLabel.Text = UiStrings.LabelVariant(_lang);
            _qualityLabel.Text = UiStrings.LabelQuality(_lang);
            _toolTip.SetToolTip(_categoryCombo, UiStrings.TooltipCategoryClears(_lang));
            _toolTip.SetToolTip(_variantCombo, UiStrings.TooltipVariantClears(_lang));
            _toolTip.SetToolTip(_qualityCombo, UiStrings.TooltipQualityClears(_lang));
            _offlineLabel.Text = UiStrings.OfflineNotice(_lang);
            _offlineLabel.AccessibleName = UiStrings.OfflineNotice(_lang);
            _toolTip.SetToolTip(_offlineLabel, UiStrings.TooltipOffline(_lang));

            // Populate Mode Family / Category dropdown (excludes LiveDigitalTv)
            _selectedFamily = UiStrings.GetModeFamily(_selectedMode);
            _categoryCombo.BeginUpdate();
            _categoryCombo.Items.Clear();
            int familyIdx = 0;
            for (int i = 0; i < UiStrings.AllModeFamilies.Length; i++)
            {
                ModeFamily f = UiStrings.AllModeFamilies[i];
                _categoryCombo.Items.Add(new OptionItem<ModeFamily>(f, UiStrings.FamilyDisplayName(f, _lang)));
                if (f == _selectedFamily)
                {
                    familyIdx = i;
                }
            }

            _categoryCombo.SelectedIndex = familyIdx;
            _categoryCombo.EndUpdate();

            // Populate Variant / Parameter dropdown for current family
            PopulateVariantCombo(_selectedFamily, _selectedMode);
            SetControlEnabled(_variantCombo, !_latestSnapshot.Importing && UiStrings.GetFamilyModes(_selectedFamily).Length > 1);

            // Populate Quality
            _qualityCombo.BeginUpdate();
            _qualityCombo.Items.Clear();
            int qualIdx = 0;
            for (int i = 0; i < UiStrings.AllQualities.Length; i++)
            {
                Quality q = UiStrings.AllQualities[i];
                _qualityCombo.Items.Add(new OptionItem<Quality>(q, UiStrings.QualityDisplayName(q, _lang)));
                if (q == _selectedQuality)
                {
                    qualIdx = i;
                }
            }

            _qualityCombo.SelectedIndex = qualIdx;
            _qualityCombo.EndUpdate();

            // Output Card
            if (!_isStandalone)
            {
                _outputCard.Title = UiStrings.SectionOutput(_lang);
                _copyOutputButton.Text = _copyFeedbackText ?? UiStrings.BtnCopy(_lang);
                _zoomOutputButton.Text = UiStrings.BtnZoom(_lang);
                _imageView.EmptyText = UiStrings.WaitingImage(_lang);
                _imageView.ZoomHint = UiStrings.ClickToZoomHint(_lang);
                _outputTextBox.PlaceholderText = UiStrings.WaitingText(_lang);
            }

            // Save Card
            _saveCard.Title = UiStrings.SectionSave(_lang);
            bool zh = _lang == UiLanguage.ZhHans;
            _formatLabel.Text = zh ? "保存为" : "Save as";
            _templateLabel.Text = zh ? "模板" : "Style";
            _formatCombo.Items.Clear();
            _formatCombo.Items.AddRange(zh
                ? ["HTML 单文件", "HTML + WAV 文件夹", "PNG 图片"]
                : ["HTML file", "HTML + WAV folder", "PNG image"]);
            _formatCombo.SelectedIndex = (int)_settings.Format;
            _templateCombo.Items.Clear();
            _templateCombo.Items.AddRange(zh
                ? ["简白", "夜航", "野外日志", "蓝图", "和纸", "古铜"]
                : ["Studio", "Midnight", "Field log", "Blueprint", "Washi", "Copper"]);
            _templateCombo.SelectedIndex = (int)_settings.Template;
            _toolTip.SetToolTip(_formatCombo, zh
                ? "WAV 保留最近 5 分钟的解码音频。PNG 仅含基本信息和解码结果。"
                : "WAV keeps up to 5 minutes of decoder audio. PNG includes reception details and output only.");
            _notesLabel.Text = _lang == UiLanguage.ZhHans ? "备注" : "Notes";
            ConfigureNotes();
            _saveButton.Text = UiStrings.BtnSave(_lang);
            _openFolderButton.Text = UiStrings.BtnOpenFolder(_lang);
            _archiveButton.Text = UiStrings.BtnArchive(_lang);
            _archiveButton.AccessibleName = UiStrings.ArchiveAccessibleName(_lang);
            _archiveButton.AccessibleDescription = UiStrings.TooltipArchive(_lang);
            _toolTip.SetToolTip(_archiveButton, UiStrings.TooltipArchive(_lang));

            string cardDir = string.Empty;
            try
            {
                cardDir = _receiver.CardDirectory;
            }
            catch
            {
                // Ignore if unavailable during initialization.
            }

            _toolTip.SetToolTip(_openFolderButton, UiStrings.TooltipOpenFolder(_lang, cardDir));

            // Import Card — mode-aware InputKind & sample rate presets
            _importCard.Title = UiStrings.SectionImport(_lang);
            _inputKindLabel.Text = UiStrings.LabelInputKind(_lang);
            _sampleRateLabel.Text = UiStrings.LabelSampleRate(_lang);
            _importButton.Text = UiStrings.BtnImportFile(_lang);
            _cancelImportButton.Text = UiStrings.BtnCancelImport(_lang);

            PopulateImportSelectors(ModeRules.IsTv(_selectedMode), modeChanged: false);

            _scopeControl.ApplyThemeAndLanguage(_theme, _fonts, _lang);
            if (_zoomPopup is { IsDisposed: false })
            {
                _zoomPopup.ApplyThemeAndLanguage(_theme, _fonts, _lang);
            }
        }
        finally
        {
            _suppressEvents = false;
        }
    }

    private void RefreshHostAppearance()
    {
        if (!_constructed || IsDisposed)
        {
            return;
        }

        ApplyTheme();
        PerformStackLayout();
    }

    private void ApplyTheme()
    {
        _theme = UiTheme.FromHost(BackColor, ForeColor);

        _scrollViewport.BackColor = _theme.BaseBack;
        _contentStack.BackColor = _theme.BaseBack;
        _headerBar.BackColor = _theme.BaseBack;

        _titleLabel.Font = _fonts.Title;
        _titleLabel.ForeColor = _theme.TextPrimary;
        _titleLabel.BackColor = _theme.BaseBack;

        _langButton.Font = _fonts.SmallBold;
        _langButton.ApplyTheme(_theme);

        _errorBanner.ApplyTheme(_theme, _fonts.Small);
        _scopeControl.ApplyThemeAndLanguage(_theme, _fonts, _lang);

        SectionCard[] cards = _isStandalone
            ? [_receiverCard, _saveCard, _importCard]
            : [_receiverCard, _outputCard, _saveCard, _importCard];
        foreach (SectionCard card in cards)
        {
            card.ApplyTheme(_theme, _fonts);
        }

        ActionButton[] bodyButtons =
        {
            _startButton, _pauseButton, _resetButton,
            _lockModeButton,
            _saveButton, _openFolderButton, _archiveButton,
            _importButton, _cancelImportButton
        };
        foreach (ActionButton btn in bodyButtons)
        {
            btn.Font = _fonts.BodyBold;
            btn.ApplyTheme(_theme);
        }

        if (!_isStandalone)
        {
            _copyOutputButton.Font = _fonts.SmallBold;
            _copyOutputButton.ApplyTheme(_theme);
            _zoomOutputButton.Font = _fonts.SmallBold;
            _zoomOutputButton.ApplyTheme(_theme);
        }

        Label[] labels = { _categoryLabel, _variantLabel, _qualityLabel, _inputKindLabel, _sampleRateLabel, _notesLabel, _formatLabel, _templateLabel };
        foreach (Label lbl in labels)
        {
            lbl.Font = _fonts.Small;
            lbl.ForeColor = _theme.TextMuted;
            lbl.BackColor = _theme.CardBack;
        }

        int noticePadX = Math.Max(4, (int)Math.Round(6 * (DeviceDpi / 96f)));
        _offlineLabel.Padding = new Padding(noticePadX, 0, noticePadX, 0);
        _offlineLabel.Font = _fonts.SmallBold;
        _offlineLabel.ForeColor = _theme.TextPrimary;
        _offlineLabel.BackColor = _theme.WarningSoft;

        _categoryCombo.ApplyTheme(_theme, _fonts.Body);
        _variantCombo.ApplyTheme(_theme, _fonts.Body);
        _qualityCombo.ApplyTheme(_theme, _fonts.Body);
        _formatCombo.ApplyTheme(_theme, _fonts.Body);
        _templateCombo.ApplyTheme(_theme, _fonts.Body);
        _inputKindCombo.ApplyTheme(_theme, _fonts.Body);

        _sampleRateCombo.Font = _fonts.Mono;
        _sampleRateCombo.BackColor = _theme.InputBack;
        _sampleRateCombo.ForeColor = _theme.TextPrimary;

        if (!_isStandalone)
        {
            _imageView.ApplyTheme(_theme, _fonts);

            _outputTextBox.Font = _fonts.Mono;
            _outputTextBox.BackColor = _theme.ScopeBack;
            _outputTextBox.ForeColor = _theme.TextPrimary;
        }

        _notesTextBox.Font = _fonts.Body;
        _notesTextBox.BackColor = _theme.InputBack;
        _notesTextBox.ForeColor = _theme.TextPrimary;

        if (_zoomPopup is { IsDisposed: false })
        {
            _zoomPopup.ApplyThemeAndLanguage(_theme, _fonts, _lang);
        }

        Invalidate(true);
    }

    /// <summary>
    /// Deterministic DPI-aware vertical stack layout sized to the scroll viewport's client width.
    /// Guarantees full usability at 280px outer width without unwanted horizontal scrollbars.
    /// </summary>
    private void PerformStackLayout()
    {
        if (!_constructed || _inLayoutPass || IsDisposed)
        {
            return;
        }

        _inLayoutPass = true;
        try
        {
            int viewportW = _scrollViewport.ClientSize.Width;
            if (viewportW <= 0)
            {
                viewportW = Width;
            }

            LayoutForClientWidth(viewportW);

            // If vertical scrollbar visibility toggled ClientSize.Width, re-fit immediately.
            int afterW = _scrollViewport.ClientSize.Width;
            if (afterW > 0 && afterW != viewportW)
            {
                LayoutForClientWidth(afterW);
            }
        }
        finally
        {
            _inLayoutPass = false;
        }
    }

    private void LayoutForClientWidth(int clientWidth)
    {
        float scale = DeviceDpi / 96f;
        int minStackW = S(210, scale);
        int stackW = Math.Max(minStackW, clientWidth - 1);

        int outerPad = S(_isStandalone ? 10 : 7, scale);
        int cardGap = S(_isStandalone ? 10 : 6, scale);
        int cardPad = S(_isStandalone ? 10 : 8, scale);
        int cardTopGap = S(_isStandalone ? 4 : 2, scale);
        int rowGap = S(_isStandalone ? 7 : 5, scale);
        int colGap = S(_isStandalone ? 6 : 5, scale);
        int btnH = S(_isStandalone ? 28 : 26, scale);
        int miniBtnH = S(20, scale);
        int labelColW = S(_isStandalone ? 56 : 46, scale);

        int cardW = Math.Max(S(180, scale), stackW - outerPad * 2);
        int innerW = Math.Max(S(150, scale), cardW - cardPad * 2);

        _contentStack.SuspendLayout();
        try
        {
            int y = S(_isStandalone ? 8 : 5, scale);

            // 1. Header Bar
            int headerH = S(_isStandalone ? 26 : 24, scale);
            int langBtnW = S(46, scale);
            _headerBar.SetBounds(outerPad, y, cardW, headerH);
            _langButton.SetBounds(cardW - langBtnW, (headerH - S(22, scale)) / 2, langBtnW, S(22, scale));
            _titleLabel.SetBounds(0, 0, Math.Max(40, cardW - langBtnW - colGap), headerH);
            y += headerH + S(_isStandalone ? 8 : 4, scale);

            // 2. Optional Error Banner
            if (_errorBanner.Visible)
            {
                int errH = _errorBanner.MeasureHeight(cardW, scale);
                _errorBanner.SetBounds(outerPad, y, cardW, errH);
                y += errH + cardGap;
            }

            // 3. Signal Scope & Telemetry
            int scopeH = S(_scopeControl.PreferredLogicalHeight, scale);
            _scopeControl.SetBounds(outerPad, y, cardW, scopeH);
            y += scopeH + cardGap;

            // 4. Receiver Controls Card
            _receiverCard.SuspendLayout();
            int ry = _receiverCard.HeaderHeight + cardTopGap;
            if (_offlineActive)
            {
                int noticeH = S(_isStandalone ? 22 : 20, scale);
                _offlineLabel.SetBounds(cardPad, ry, innerW, noticeH);
                ry += noticeH + rowGap;
            }

            int btn3W = (innerW - colGap * 2) / 3;
            int btn3Rem = innerW - (btn3W * 2 + colGap * 2);
            _startButton.SetBounds(cardPad, ry, btn3W, btnH);
            _pauseButton.SetBounds(cardPad + btn3W + colGap, ry, btn3W, btnH);
            _resetButton.SetBounds(cardPad + (btn3W + colGap) * 2, ry, btn3Rem, btnH);
            ry += btnH + rowGap + S(1, scale);

            int fieldInputW = Math.Max(S(90, scale), innerW - labelColW - colGap);
            int catComboH = _categoryCombo.PreferredHeight;
            _categoryLabel.SetBounds(cardPad, ry, labelColW, catComboH);
            _categoryCombo.SetBounds(cardPad + labelColW + colGap, ry, fieldInputW, catComboH);
            ry += catComboH + rowGap;

            int varComboH = _variantCombo.PreferredHeight;
            _variantLabel.SetBounds(cardPad, ry, labelColW, varComboH);
            _variantCombo.SetBounds(cardPad + labelColW + colGap, ry, fieldInputW, varComboH);
            ry += varComboH + rowGap;

            int qComboH = _qualityCombo.PreferredHeight;
            _qualityLabel.SetBounds(cardPad, ry, labelColW, qComboH);
            _qualityCombo.SetBounds(cardPad + labelColW + colGap, ry, fieldInputW, qComboH);
            ry += qComboH;
            if (_lockModeButton.Visible)
            {
                ry += rowGap;
                _lockModeButton.SetBounds(cardPad, ry, innerW, btnH);
                ry += btnH + cardPad;
            }
            else
            {
                ry += cardPad;
            }

            _receiverCard.SetBounds(outerPad, y, cardW, ry);
            _receiverCard.ResumeLayout(false);
            y += ry + cardGap;

            // 5. Decoded Output Card (plugin sidebar only; standalone StudioSession uses LiveViewerControl)
            if (!_isStandalone)
            {
                _outputCard.SuspendLayout();
                int hdrH = _outputCard.HeaderHeight;
                int zoomW = S(58, scale);
                int copyW = S(46, scale);
                int hdrBtnY = Math.Max(S(2, scale), (hdrH - miniBtnH) / 2 + S(1, scale));
                _zoomOutputButton.SetBounds(cardW - cardPad - zoomW, hdrBtnY, zoomW, miniBtnH);
                _copyOutputButton.SetBounds(cardW - cardPad - zoomW - S(4, scale) - copyW, hdrBtnY, copyW, miniBtnH);

                int oy = hdrH + S(3, scale);
                if (_imageView.Visible)
                {
                    int imgH = Math.Clamp((int)Math.Round(innerW * 0.72), S(148, scale), S(290, scale));
                    _imageView.SetBounds(cardPad, oy, innerW, imgH);
                    oy += imgH + (_outputTextBox.Visible ? rowGap : 0);
                }

                if (_outputTextBox.Visible)
                {
                    int txtH = _imageView.Visible ? S(64, scale) : S(128, scale);
                    _outputTextBox.SetBounds(cardPad, oy, innerW, txtH);
                    oy += txtH;
                }

                oy += cardPad;
                _outputCard.SetBounds(outerPad, y, cardW, oy);
                _outputCard.ResumeLayout(false);
                y += oy + cardGap;
            }

            // 6. One-Click Save Card
            _saveCard.SuspendLayout();
            int sy = _saveCard.HeaderHeight + cardTopGap;
            int optionH = _formatCombo.PreferredHeight;
            _formatLabel.SetBounds(cardPad, sy, labelColW, optionH);
            _formatCombo.SetBounds(cardPad + labelColW + colGap, sy, fieldInputW, optionH);
            sy += optionH + rowGap;
            _templateLabel.SetBounds(cardPad, sy, labelColW, optionH);
            _templateCombo.SetBounds(cardPad + labelColW + colGap, sy, fieldInputW, optionH);
            sy += optionH + rowGap;
            int notesH = _notesTextBox.PreferredHeight;
            _notesLabel.SetBounds(cardPad, sy, labelColW, notesH);
            _notesTextBox.SetBounds(cardPad + labelColW + colGap, sy, fieldInputW, notesH);
            sy += notesH + rowGap;

            int folderW = Math.Max(S(74, scale), (int)Math.Round(innerW * 0.36));
            int saveW = Math.Max(S(80, scale), innerW - folderW - colGap);
            _saveButton.SetBounds(cardPad, sy, saveW, btnH);
            _openFolderButton.SetBounds(cardPad + saveW + colGap, sy, folderW, btnH);
            sy += btnH + rowGap;
            _archiveButton.SetBounds(cardPad, sy, innerW, btnH);
            sy += btnH + cardPad;
            _saveCard.SetBounds(outerPad, y, cardW, sy);
            _saveCard.ResumeLayout(false);
            y += sy + cardGap;

            // 7. File Import Card
            _importCard.SuspendLayout();
            int iy = _importCard.HeaderHeight + cardTopGap;
            int kindH = _inputKindCombo.PreferredHeight;
            _inputKindLabel.SetBounds(cardPad, iy, labelColW, kindH);
            _inputKindCombo.SetBounds(cardPad + labelColW + colGap, iy, fieldInputW, kindH);
            iy += kindH + rowGap;

            int rateH = _sampleRateCombo.PreferredHeight;
            _sampleRateLabel.SetBounds(cardPad, iy, labelColW, rateH);
            _sampleRateCombo.SetBounds(cardPad + labelColW + colGap, iy, fieldInputW, rateH);
            iy += rateH + rowGap + S(1, scale);

            int cancelW = Math.Max(S(72, scale), (int)Math.Round(innerW * 0.35));
            int importW = Math.Max(S(80, scale), innerW - cancelW - colGap);
            _importButton.SetBounds(cardPad, iy, importW, btnH);
            _cancelImportButton.SetBounds(cardPad + importW + colGap, iy, cancelW, btnH);
            iy += btnH + cardPad;
            _importCard.SetBounds(outerPad, y, cardW, iy);
            _importCard.ResumeLayout(false);
            y += iy + outerPad;

            _contentStack.Location = _scrollViewport.AutoScrollPosition;
            _contentStack.Size = new Size(stackW, y);
            _scrollViewport.AutoScrollMinSize = new Size(0, y);
        }
        finally
        {
            _contentStack.ResumeLayout(true);
        }
    }

    private static int S(int pxAt96Dpi, float scale) => (int)Math.Round(pxAt96Dpi * scale);

    private static Label CreateFieldLabel() =>
        new()
        {
            AutoSize = false,
            TextAlign = ContentAlignment.MiddleLeft,
            AutoEllipsis = true
        };

    private static void SetControlEnabled(Control control, bool enabled)
    {
        if (control.Enabled != enabled)
        {
            control.Enabled = enabled;
        }
    }

    private static void SetControlText(Control control, string text)
    {
        if (!string.Equals(control.Text, text, StringComparison.Ordinal))
        {
            control.Text = text;
        }
    }

    private void PopulateVariantCombo(ModeFamily family, Mode selectedMode)
    {
        Mode[] variants = UiStrings.GetFamilyModes(family);
        _variantCombo.BeginUpdate();
        _variantCombo.Items.Clear();
        int selectedIdx = 0;
        for (int i = 0; i < variants.Length; i++)
        {
            Mode m = variants[i];
            _variantCombo.Items.Add(new OptionItem<Mode>(m, UiStrings.VariantDisplayName(m, _lang)));
            if (m == selectedMode)
            {
                selectedIdx = i;
            }
        }

        _variantCombo.SelectedIndex = selectedIdx;
        _variantCombo.EndUpdate();
    }

    private void PopulateImportSelectors(bool isTv, bool modeChanged)
    {
        InputKind[] allowedKinds = isTv ? UiStrings.TvInputKinds : UiStrings.AllInputKinds;
        InputKind targetKind;
        if (modeChanged && isTv != _importConfiguredForTv)
        {
            targetKind = isTv
                ? (UiStrings.IsTvInputKind(_tvInputKind) ? _tvInputKind : InputKind.IQ8Fm)
                : _settings.InputKind;
        }
        else if (_inputKindCombo.SelectedItem is OptionItem<InputKind> existing &&
                 (!isTv || UiStrings.IsTvInputKind(existing.Value)))
        {
            targetKind = existing.Value;
        }
        else
        {
            targetKind = isTv
                ? (UiStrings.IsTvInputKind(_tvInputKind) ? _tvInputKind : InputKind.IQ8Fm)
                : _settings.InputKind;
        }

        _inputKindCombo.BeginUpdate();
        _inputKindCombo.Items.Clear();
        int kindIdx = 0;
        for (int i = 0; i < allowedKinds.Length; i++)
        {
            InputKind k = allowedKinds[i];
            _inputKindCombo.Items.Add(new OptionItem<InputKind>(k, UiStrings.InputKindDisplayName(k, _lang, isTv)));
            if (k == targetKind)
            {
                kindIdx = i;
            }
        }

        _inputKindCombo.SelectedIndex = kindIdx;
        _inputKindCombo.EndUpdate();

        bool presetsChanged = _importConfiguredForTv != isTv || _sampleRateCombo.Items.Count == 0;
        if (presetsChanged)
        {
            string prevText = _sampleRateCombo.Text;
            int[] presets = isTv ? TvSampleRatePresets : SampleRatePresets;
            _sampleRateCombo.BeginUpdate();
            _sampleRateCombo.Items.Clear();
            foreach (int preset in presets)
            {
                _sampleRateCombo.Items.Add(preset.ToString(CultureInfo.InvariantCulture));
            }

            _sampleRateCombo.EndUpdate();

            if (modeChanged && isTv != _importConfiguredForTv)
            {
                int targetRate = isTv
                    ? Math.Clamp(_tvSampleRate, TvMinSampleRate, TvMaxSampleRate)
                    : (_settings.SampleRate is >= 8000 and <= 2_400_000 ? _settings.SampleRate : 48000);
                _sampleRateCombo.Text = targetRate.ToString(CultureInfo.InvariantCulture);
            }
            else if (!string.IsNullOrWhiteSpace(prevText))
            {
                _sampleRateCombo.Text = prevText;
            }
        }

        if (string.IsNullOrWhiteSpace(_sampleRateCombo.Text))
        {
            int fallbackRate = isTv
                ? Math.Clamp(_tvSampleRate, TvMinSampleRate, TvMaxSampleRate)
                : _settings.SampleRate;
            _sampleRateCombo.Text = fallbackRate.ToString(CultureInfo.InvariantCulture);
        }

        _importConfiguredForTv = isTv;
        SetControlEnabled(_sampleRateCombo, !_latestSnapshot.Importing && GetSelectedInputKind() != InputKind.Wav);
        if (!_latestSnapshot.Importing)
        {
            _importCard.StatusText = isTv ? UiStrings.ImportStatusTv(_lang) : "WAV / RAW";
        }
    }

    private InputKind GetSelectedInputKind() =>
        _inputKindCombo.SelectedItem is OptionItem<InputKind> item
            ? item.Value
            : (ModeRules.IsTv(_selectedMode) ? _tvInputKind : _settings.InputKind);

    private static bool CanSaveSnapshot(Snapshot snap) =>
        snap.Mode is not (Mode.Ft8 or Mode.Ft4 or Mode.LiveDigitalTv) &&
        !ModeRules.IsTv(snap.Mode) &&
        (snap.Text is not null
            ? snap.CanSave
            : (snap.Mode is not (Mode.Auto or Mode.SstvAuto or Mode.FaxAuto or Mode.RttyAuto or Mode.BpskAuto) && snap.Argb is not null));

    private bool IsBridgeOffline(Snapshot snap) =>
        _receiver is StudioSession studio && !studio.Connected && !snap.Importing;

    private void SetToolTipIfChanged(Control control, ref string cache, string text)
    {
        if (!string.Equals(cache, text, StringComparison.Ordinal))
        {
            cache = text;
            _toolTip.SetToolTip(control, text);
        }
    }

    private sealed record OptionItem<T>(T Value, string Label)
    {
        public override string ToString() => Label;
    }

    /// <summary>
    /// Compact inline error alert banner with word-wrapped diagnostics and dismiss hit-box.
    /// </summary>
    private sealed class ErrorBanner : Control
    {
        private UiTheme _theme = UiTheme.FromHost(SystemColors.Control, SystemColors.ControlText);
        private string _message = string.Empty;
        private Rectangle _dismissBounds;
        private bool _hoverDismiss;

        public event EventHandler? DismissRequested;

        public ErrorBanner()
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
        public string Message
        {
            get => _message;
            set
            {
                if (!string.Equals(_message, value, StringComparison.Ordinal))
                {
                    _message = value;
                    Invalidate();
                }
            }
        }

        public void ApplyTheme(UiTheme theme, Font font)
        {
            _theme = theme;
            Font = font;
            Invalidate();
        }

        public int MeasureHeight(int totalWidth, float scale)
        {
            int padX = (int)Math.Round(8 * scale);
            int dismissW = (int)Math.Round(18 * scale);
            int textW = Math.Max(40, totalWidth - padX * 2 - dismissW - (int)(4 * scale));
            Size measured = TextRenderer.MeasureText(
                _message,
                Font,
                new Size(textW, (int)(160 * scale)),
                TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
            return Math.Max((int)Math.Round(26 * scale), measured.Height + (int)Math.Round(10 * scale));
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            bool hit = _dismissBounds.Contains(e.Location);
            if (hit != _hoverDismiss)
            {
                _hoverDismiss = hit;
                Cursor = hit ? Cursors.Hand : Cursors.Default;
                Invalidate();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_hoverDismiss)
            {
                _hoverDismiss = false;
                Cursor = Cursors.Default;
                Invalidate();
            }
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            if (e.Button == MouseButtons.Left && _dismissBounds.Contains(e.Location))
            {
                DismissRequested?.Invoke(this, EventArgs.Empty);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Parent?.BackColor ?? _theme.BaseBack);

            float scale = DeviceDpi / 96f;
            var rect = new RectangleF(0.5f, 0.5f, Math.Max(2f, Width - 1.5f), Math.Max(2f, Height - 1.5f));
            using (GraphicsPath path = UiTheme.CreateRoundedRect(rect, 5f * scale))
            {
                using (var fill = new SolidBrush(_theme.DangerSoft))
                {
                    g.FillPath(fill, path);
                }

                using (var border = new Pen(_theme.DangerRed, 1f))
                {
                    g.DrawPath(border, path);
                }
            }

            int padX = (int)Math.Round(8 * scale);
            int padY = (int)Math.Round(4 * scale);
            int dismissSize = (int)Math.Round(18 * scale);
            _dismissBounds = new Rectangle(Width - padX - dismissSize, padY, dismissSize, dismissSize);

            TextRenderer.DrawText(
                g,
                "✕",
                Font,
                _dismissBounds,
                _hoverDismiss ? _theme.TextPrimary : _theme.DangerRed,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);

            var textRect = new Rectangle(
                padX,
                padY,
                Math.Max(20, _dismissBounds.Left - padX - (int)(4 * scale)),
                Math.Max(14, Height - padY * 2));

            TextRenderer.DrawText(
                g,
                _message,
                Font,
                textRect,
                _theme.IsDark ? _theme.TextPrimary : _theme.DangerRed,
                TextFormatFlags.Left |
                TextFormatFlags.VerticalCenter |
                TextFormatFlags.WordBreak |
                TextFormatFlags.EndEllipsis |
                TextFormatFlags.NoPrefix);
        }
    }
}
