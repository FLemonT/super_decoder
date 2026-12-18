using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Windows.Forms;

namespace SuperDecoder;

/// <summary>
/// Standalone Super Decoder desktop console. Hosts the shared DecoderPanel on the
/// left and the large decoded-output viewer plus live signal diagnostics on the right.
/// </summary>
internal sealed class StudioForm : Form
{
    private readonly StudioSession _session = new();
    private readonly DecoderPanel _panel;
    private readonly LiveViewerControl _viewer;
    private readonly DiagnosticsPanel _diagnosticsPanel;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 125 };
    private readonly ToolTip _toolTip = new() { InitialDelay = 350, ReshowDelay = 150, AutoPopDelay = 12000 };
    private readonly UiTheme _theme;
    private readonly UiFontSet _fonts;
    private readonly TableLayoutPanel _root;
    private readonly TableLayoutPanel _rightStack;
    private readonly Panel _topBar;
    private readonly Label _titleLabel = new();
    private readonly StatusPill _statusPill = new();
    private readonly ActionButton _openWavButton = new() { Kind = ButtonKind.Primary };
    private readonly ActionButton _sourceButton = new() { Kind = ButtonKind.Default };
    private readonly ActionButton _updateButton = new() { Kind = ButtonKind.Subtle };
    private readonly ActionButton _settingsButton = new() { Kind = ButtonKind.Default };
    private readonly TuningChangeMonitor _tuningMonitor = new();

    private UiLanguage _lang;
    private Tuning _tuning;
    private Snapshot _lastSnapshot = SignalScopeControl.CreateEmptySnapshot();
    private string _lastStatus = string.Empty;
    private Color _lastStatusDot = Color.Empty;
    private string _statusOverride = string.Empty;
    private Color _statusOverrideDot = Color.Empty;
    private long _statusOverrideUntil;
    private int _diagnosticsTick;
    private long _lastCleanupTick;
    private bool _prompting;
    private bool _checkingUpdates;
    private bool _layoutReady;

    public StudioForm(int? sourcePid)
        : this(sourcePid, null)
    {
    }

    internal StudioForm(int? sourcePid, UiLanguage? previewLanguage)
    {
        _lastCleanupTick = Environment.TickCount64;
        if (previewLanguage == null) ScheduleTemporaryCleanup();

        _theme = StudioUi.CreateDarkTheme();
        _fonts = new UiFontSet(Font);
        _tuning = StudioSettingsStore.LoadOrDefault();
        _session.Apply(_tuning);

        if (sourcePid is int pid)
        {
            _session.Connect(pid);
        }

        _lang = previewLanguage
            ?? UiSettings.LoadOrDefault().PreferredLanguage
            ?? UiStrings.DetectDefaultLanguage();

        Text = "Super Decoder";
        BackColor = _theme.BaseBack;
        ForeColor = _theme.TextPrimary;
        Font = _fonts.Body;
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(760, 540);
        Size = new Size(1280, 860);
        KeyPreview = true;
        AllowDrop = true;

        _root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 2,
            BackColor = _theme.BaseBack,
            Margin = Padding.Empty,
            Padding = Padding.Empty
        };
        _root.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 360f));
        _root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        _root.RowStyles.Add(new RowStyle(SizeType.Absolute, 48f));
        _root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

        Color topBack = StudioUi.TopBarBack(_theme);
        _topBar = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = topBack,
            Margin = Padding.Empty
        };
        _topBar.Paint += (_, e) =>
        {
            float s = DeviceDpi / 96f;
            using var accentBar = new SolidBrush(_theme.Accent);
            e.Graphics.FillRectangle(accentBar, 0, 0, Math.Max(3, StudioUi.S(3, s)), _topBar.Height);
            using var pen = new Pen(StudioUi.ElevatedBorder(_theme), 1f);
            e.Graphics.DrawLine(pen, 0, _topBar.Height - 1, _topBar.Width, _topBar.Height - 1);
        };

        _titleLabel.AutoSize = false;
        _titleLabel.BackColor = Color.Transparent;
        _titleLabel.ForeColor = _theme.TextPrimary;
        _titleLabel.Font = _fonts.Title;
        _titleLabel.TextAlign = ContentAlignment.MiddleLeft;
        _titleLabel.AutoEllipsis = true;
        _titleLabel.UseMnemonic = false;

        _statusPill.ApplyTheme(_theme, _fonts.SmallBold, topBack);

        foreach (ActionButton btn in new[] { _openWavButton, _sourceButton, _updateButton, _settingsButton })
        {
            btn.ApplyTheme(_theme);
            btn.BackColor = topBack;
            btn.Font = _fonts.SmallBold;
        }

        _openWavButton.Click += (_, _) => PromptOpenWave();
        _sourceButton.Click += (_, _) => ShowSourceMenu();
        _updateButton.Click += (_, _) => OnCheckUpdatesClicked();
        _settingsButton.Click += (_, _) => OpenAdvancedSettings();

        _topBar.Controls.AddRange(new Control[]
        {
            _titleLabel,
            _statusPill,
            _openWavButton,
            _sourceButton,
            _updateButton,
            _settingsButton
        });
        _topBar.Resize += (_, _) => LayoutTopBar();

        _panel = new DecoderPanel(_session, _lang)
        {
            Dock = DockStyle.Fill,
            Margin = Padding.Empty
        };
        _panel.LanguageChanged += OnLanguageChanged;

        _rightStack = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            BackColor = _theme.BaseBack,
            Margin = Padding.Empty,
            Padding = new Padding(1, 0, 0, 0)
        };
        _rightStack.Paint += (_, e) =>
        {
            using var pen = new Pen(_theme.CardBorder, 1f);
            e.Graphics.DrawLine(pen, 0, 0, 0, _rightStack.Height);
        };
        _rightStack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        _rightStack.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        _rightStack.RowStyles.Add(new RowStyle(SizeType.Absolute, 224f));

        var viewerHost = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = _theme.BaseBack,
            Padding = new Padding(10, 10, 10, 8)
        };
        _viewer = new LiveViewerControl(_theme, _fonts, _lang)
        {
            Dock = DockStyle.Fill
        };
        viewerHost.Controls.Add(_viewer);

        var diagnosticsHost = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = _theme.BaseBack,
            Padding = new Padding(10, 0, 10, 10)
        };
        _diagnosticsPanel = new DiagnosticsPanel
        {
            Dock = DockStyle.Fill
        };
        _diagnosticsPanel.ApplyThemeAndLanguage(_theme, _fonts, _lang);
        diagnosticsHost.Controls.Add(_diagnosticsPanel);

        _rightStack.Controls.Add(viewerHost, 0, 0);
        _rightStack.Controls.Add(diagnosticsHost, 0, 1);

        _root.Controls.Add(_topBar, 0, 0);
        _root.SetColumnSpan(_topBar, 2);
        _root.Controls.Add(_panel, 0, 1);
        _root.Controls.Add(_rightStack, 1, 1);
        Controls.Add(_root);

        AttachWaveDropHandlers(this, recursive: false);
        AttachWaveDropHandlers(_topBar, recursive: true);
        AttachWaveDropHandlers(_rightStack, recursive: true);

        _layoutReady = true;
        UpdateTexts();
        ApplyResponsiveLayout();
        RefreshStatusIndicator();

        _timer.Tick += (_, _) => OnTimerTick();
        _timer.Start();
        FormClosing += (_, _) => _timer.Stop();
    }

    /// <summary>
    /// Opens a local WAV file into the receiver session (used by startup arguments, file dialog and drag-and-drop).
    /// </summary>
    public void OpenWave(string path)
    {
        if (IsDisposed || Disposing || string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        string trimmed = path.Trim().Trim('"');
        if (!File.Exists(trimmed))
        {
            ShowStatusOverride(
                UiStrings.Pick(_lang, "WAV file not found: ", "未找到 WAV 文件：") + Path.GetFileName(trimmed),
                _theme.WarningAmber,
                5000);
            return;
        }

        try
        {
            _tuningMonitor.Reset();
            _session.Import(trimmed, InputKind.Wav, 48000);
            ShowStatusOverride(
                UiStrings.Pick(_lang, "Opening WAV: ", "正在打开 WAV：") + Path.GetFileName(trimmed),
                _theme.Accent,
                3500);
        }
        catch (Exception ex)
        {
            ShowStatusOverride(
                UiStrings.Pick(_lang, "Open WAV failed: ", "打开 WAV 失败：") + ex.Message,
                _theme.DangerRed,
                5000);
        }
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        float s = DeviceDpi / 96f;
        Rectangle wa = Screen.FromControl(this).WorkingArea;
        MinimumSize = new Size(
            Math.Min(StudioUi.S(760, s), Math.Max(640, wa.Width)),
            Math.Min(StudioUi.S(540, s), Math.Max(480, wa.Height)));

        if (Width > wa.Width || Height > wa.Height)
        {
            Size = new Size(
                Math.Max(MinimumSize.Width, Math.Min(Width, wa.Width)),
                Math.Max(MinimumSize.Height, Math.Min(Height, wa.Height)));
        }

        ApplyResponsiveLayout();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (_layoutReady && WindowState != FormWindowState.Minimized)
        {
            ApplyResponsiveLayout();
        }
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        if (_layoutReady)
        {
            ApplyResponsiveLayout();
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Control && !e.Alt && !e.Shift && e.KeyCode == Keys.O)
        {
            PromptOpenWave();
            e.Handled = true;
            e.SuppressKeyPress = true;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Stop();
            _timer.Dispose();
            _toolTip.Dispose();
            _panel.LanguageChanged -= OnLanguageChanged;
            _panel.Dispose();
            _viewer.Dispose();
            _diagnosticsPanel.Dispose();
            _session.Dispose();
            _fonts.Dispose();
        }

        base.Dispose(disposing);
    }

    private static void ScheduleTemporaryCleanup()
    {
        Task.Run(() =>
        {
            try
            {
                StorageMaintenance.CleanupTemporaryFiles();
            }
            catch
            {
                // Cleanup is best effort; startup and background ticks must never fail because of it.
            }
        });
    }

    private void ApplyResponsiveLayout()
    {
        float s = DeviceDpi / 96f;
        int clientW = Math.Max(1, ClientSize.Width);
        int clientH = Math.Max(1, ClientSize.Height);

        int topH = StudioUi.S(48, s);
        int leftW = Math.Clamp(
            (int)Math.Round(clientW * 0.36f),
            StudioUi.S(292, s),
            StudioUi.S(376, s));

        int availRightH = Math.Max(200, clientH - topH);
        int diagH = Math.Clamp(
            (int)Math.Round(availRightH * 0.34f),
            StudioUi.S(172, s),
            StudioUi.S(236, s));

        _root.SuspendLayout();
        _rightStack.SuspendLayout();
        try
        {
            _root.RowStyles[0].Height = topH;
            _root.ColumnStyles[0].Width = leftW;
            _rightStack.RowStyles[1].Height = diagH;
        }
        finally
        {
            _rightStack.ResumeLayout(false);
            _root.ResumeLayout(true);
        }

        LayoutTopBar();
    }

    private void LayoutTopBar()
    {
        if (_topBar.ClientSize.Width <= 0 || _topBar.ClientSize.Height <= 0)
        {
            return;
        }

        float s = DeviceDpi / 96f;
        int padL = StudioUi.S(14, s);
        int padR = StudioUi.S(12, s);
        int gap = StudioUi.S(6, s);
        int btnH = StudioUi.S(30, s);
        int btnY = Math.Max(0, (_topBar.ClientSize.Height - btnH) / 2);

        Font btnFont = _fonts.SmallBold;
        int settingsW = StudioUi.MeasureButtonWidth(_settingsButton.Text, btnFont, s, minLogical: 78, padLogical: 18);
        int updateW = StudioUi.MeasureButtonWidth(_updateButton.Text, btnFont, s, minLogical: 70, padLogical: 18);
        int sourceW = StudioUi.MeasureButtonWidth(_sourceButton.Text, btnFont, s, minLogical: 88, padLogical: 20);
        int openW = StudioUi.MeasureButtonWidth(_openWavButton.Text, btnFont, s, minLogical: 82, padLogical: 20);

        int rightX = _topBar.ClientSize.Width - padR;
        int settingsX = Math.Max(padL, rightX - settingsW);
        int updateX = Math.Max(padL, settingsX - gap - updateW);
        int sourceX = Math.Max(padL, updateX - gap - sourceW);
        int openX = Math.Max(padL, sourceX - gap - openW);

        _openWavButton.SetBounds(openX, btnY, openW, btnH);
        _sourceButton.SetBounds(sourceX, btnY, sourceW, btnH);
        _updateButton.SetBounds(updateX, btnY, updateW, btnH);
        _settingsButton.SetBounds(settingsX, btnY, settingsW, btnH);

        Size titleMeasured = TextRenderer.MeasureText(
            _titleLabel.Text,
            _titleLabel.Font,
            new Size(400, _topBar.ClientSize.Height),
            TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
        int maxTitleW = Math.Max(StudioUi.S(60, s), openX - padL - StudioUi.S(10, s));
        int titleW = Math.Min(titleMeasured.Width + StudioUi.S(8, s), maxTitleW);
        _titleLabel.SetBounds(padL, 0, titleW, _topBar.ClientSize.Height);

        int pillX = padL + titleW + StudioUi.S(10, s);
        int pillW = openX - StudioUi.S(10, s) - pillX;
        int pillH = StudioUi.S(26, s);
        int pillY = Math.Max(0, (_topBar.ClientSize.Height - pillH) / 2);

        _statusPill.Visible = pillW >= StudioUi.S(76, s);
        if (_statusPill.Visible)
        {
            _statusPill.SetBounds(pillX, pillY, pillW, pillH);
        }
    }

    private void OnLanguageChanged(UiLanguage lang)
    {
        _lang = lang;
        _viewer.SetLanguage(lang);
        _diagnosticsPanel.ApplyThemeAndLanguage(_theme, _fonts, lang);
        UpdateTexts();
        LayoutTopBar();
        _lastStatus = string.Empty;
        RefreshStatusIndicator();
    }

    private void UpdateTexts()
    {
        string title = UiStrings.Pick(_lang, "Super Decoder", "超级解码器");
        Text = title;
        _titleLabel.Text = title;

        _openWavButton.Text = UiStrings.Pick(_lang, "Open WAV", "打开 WAV");
        _openWavButton.AccessibleName = _openWavButton.Text;
        _toolTip.SetToolTip(
            _openWavButton,
            UiStrings.Pick(_lang, "Open a WAV file to decode (Ctrl+O, or drag & drop)", "打开 WAV 文件进行解码（Ctrl+O，或直接拖放）"));

        _sourceButton.Text = UiStrings.Pick(_lang, "SDR# Source", "SDR# 信号源");
        _sourceButton.AccessibleName = _sourceButton.Text;
        _toolTip.SetToolTip(
            _sourceButton,
            UiStrings.Pick(_lang, "Connect to a running SDR# instance", "连接到运行中的 SDR# 进程"));

        _updateButton.Text = UiStrings.Pick(_lang, "Updates", "检查更新");
        _updateButton.AccessibleName = _updateButton.Text;
        _toolTip.SetToolTip(
            _updateButton,
            UiStrings.Pick(_lang, "Check for new Super Decoder releases", "检查超级解码器新版本"));

        _settingsButton.Text = UiStrings.Pick(_lang, "Settings", "高级设置");
        _settingsButton.AccessibleName = _settingsButton.Text;
        _toolTip.SetToolTip(
            _settingsButton,
            UiStrings.Pick(_lang, "Configure timing recovery, gating and CW parameters", "配置时序恢复、门限与 CW 解码参数"));
    }

    private void PromptOpenWave()
    {
        using var dialog = new OpenFileDialog
        {
            Title = UiStrings.Pick(_lang, "Open WAV File", "打开 WAV 文件"),
            Filter = UiStrings.BuildFileFilter(InputKind.Wav, _lang),
            CheckFileExists = true,
            RestoreDirectory = true
        };

        try
        {
            string? lastDir = UiSettings.LoadOrDefault().LastImportDirectory;
            if (!string.IsNullOrWhiteSpace(lastDir) && Directory.Exists(lastDir))
            {
                dialog.InitialDirectory = lastDir;
            }
        }
        catch
        {
            // Ignore inaccessible preference paths.
        }

        if (dialog.ShowDialog(this) != DialogResult.OK || string.IsNullOrWhiteSpace(dialog.FileName))
        {
            return;
        }

        OpenWave(dialog.FileName);
    }

    private async void OnCheckUpdatesClicked()
    {
        if (_checkingUpdates || IsDisposed || Disposing)
        {
            return;
        }

        _checkingUpdates = true;
        _updateButton.Enabled = false;
        try
        {
            await ReleaseCheck.ShowAsync(this, _lang);
        }
        catch (Exception ex)
        {
            if (!IsDisposed && !Disposing)
            {
                ShowStatusOverride(
                    UiStrings.Pick(_lang, "Update check failed: ", "检查更新失败：") + ex.Message,
                    _theme.DangerRed,
                    5000);
            }
        }
        finally
        {
            _checkingUpdates = false;
            if (!IsDisposed && !Disposing)
            {
                _updateButton.Enabled = true;
            }
        }
    }

    private void AttachWaveDropHandlers(Control control, bool recursive)
    {
        control.AllowDrop = true;
        control.DragEnter += OnWaveDragEnter;
        control.DragOver += OnWaveDragEnter;
        control.DragLeave += OnWaveDragLeave;
        control.DragDrop += OnWaveDragDrop;

        if (!recursive)
        {
            return;
        }

        foreach (Control child in control.Controls)
        {
            AttachWaveDropHandlers(child, recursive: true);
        }
    }

    private void OnWaveDragEnter(object? sender, DragEventArgs e)
    {
        if (TryExtractWavePath(e.Data, out _))
        {
            e.Effect = DragDropEffects.Copy;
            _viewer.SetDragHover(true);
        }
        else
        {
            e.Effect = DragDropEffects.None;
            _viewer.SetDragHover(false);
        }
    }

    private void OnWaveDragLeave(object? sender, EventArgs e)
    {
        _viewer.SetDragHover(false);
    }

    private void OnWaveDragDrop(object? sender, DragEventArgs e)
    {
        _viewer.SetDragHover(false);
        if (TryExtractWavePath(e.Data, out string wavPath))
        {
            OpenWave(wavPath);
        }
    }

    private static bool TryExtractWavePath(IDataObject? data, out string path)
    {
        path = string.Empty;
        if (data is null || !data.GetDataPresent(DataFormats.FileDrop))
        {
            return false;
        }

        if (data.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0)
        {
            return false;
        }

        foreach (string file in files)
        {
            if (!string.IsNullOrWhiteSpace(file) &&
                string.Equals(Path.GetExtension(file), ".wav", StringComparison.OrdinalIgnoreCase) &&
                File.Exists(file))
            {
                path = file;
                return true;
            }
        }

        return false;
    }

    private void ShowSourceMenu()
    {
        var menu = new ContextMenuStrip();
        menu.Closed += (_, _) =>
        {
            if (!IsDisposed && IsHandleCreated)
            {
                try { BeginInvoke(new Action(menu.Dispose)); } catch { menu.Dispose(); }
            }
            else
            {
                menu.Dispose();
            }
        };

        var header = new ToolStripMenuItem(UiStrings.Pick(_lang, "Running SDR# processes", "运行中的 SDR# 进程"))
        {
            Enabled = false
        };
        menu.Items.Add(header);

        var processes = new List<(int Pid, string Name)>();
        try
        {
            foreach (Process process in Process.GetProcesses())
            {
                try
                {
                    if (process.ProcessName.StartsWith("SDRSharp", StringComparison.OrdinalIgnoreCase))
                    {
                        processes.Add((process.Id, process.ProcessName));
                    }
                }
                catch
                {
                    // Process may exit while enumerating.
                }
                finally
                {
                    process.Dispose();
                }
            }
        }
        catch
        {
            // Process enumeration can be restricted; show the empty state.
        }

        processes.Sort((a, b) => a.Pid.CompareTo(b.Pid));
        if (processes.Count == 0)
        {
            menu.Items.Add(new ToolStripMenuItem(UiStrings.Pick(_lang, "No SDR# process found", "未找到运行中的 SDR# 进程"))
            {
                Enabled = false
            });
        }
        else
        {
            foreach (var (pid, name) in processes)
            {
                string label = string.Create(CultureInfo.InvariantCulture, $"{name}  ·  PID {pid}");
                var item = new ToolStripMenuItem(label)
                {
                    Checked = _session.SourcePid == pid && _session.Connected
                };
                item.Click += (_, _) => ConnectToPid(pid);
                menu.Items.Add(item);
            }
        }

        menu.Items.Add(new ToolStripSeparator());
        var disconnect = new ToolStripMenuItem(UiStrings.Pick(_lang, "Disconnect", "断开连接"))
        {
            Enabled = _session.SourcePid > 0
        };
        disconnect.Click += (_, _) =>
        {
            _session.Disconnect();
            _tuningMonitor.Reset();
            _lastStatus = string.Empty;
            RefreshStatusIndicator();
        };
        menu.Items.Add(disconnect);

        menu.Show(_sourceButton, new Point(0, _sourceButton.Height));
    }

    private void ConnectToPid(int pid)
    {
        try
        {
            _tuningMonitor.Reset();
            _session.Connect(pid);
            _lastStatus = string.Empty;
            RefreshStatusIndicator();
        }
        catch (Exception ex)
        {
            ShowStatusOverride(
                UiStrings.Pick(_lang, "Connect failed: ", "连接失败：") + ex.Message,
                _theme.DangerRed,
                5000);
        }
    }

    private (string Text, Color Dot) BuildStatus()
    {
        long now = Environment.TickCount64;
        if (_statusOverride.Length > 0 && now < _statusOverrideUntil)
        {
            return (_statusOverride, _statusOverrideDot.IsEmpty ? _theme.Accent : _statusOverrideDot);
        }

        if (_statusOverride.Length > 0)
        {
            _statusOverride = string.Empty;
            _statusOverrideDot = Color.Empty;
        }

        if (_lastSnapshot.Importing)
        {
            string file = string.IsNullOrWhiteSpace(_lastSnapshot.Source) ? "WAV" : _lastSnapshot.Source;
            return (
                UiStrings.Pick(_lang, $"IMPORTING · {file}", $"正在导入 · {file}"),
                _theme.Accent);
        }

        if (_session.SourcePid > 0)
        {
            if (_session.Connected)
            {
                if (_lastSnapshot.Running)
                {
                    return (
                        _lang == UiLanguage.ZhHans
                            ? $"实时 · SDR# PID {_session.SourcePid}"
                            : $"LIVE · SDR# PID {_session.SourcePid}",
                        _theme.LiveGreen);
                }

                return (
                    _lang == UiLanguage.ZhHans
                        ? $"已暂停 · SDR# PID {_session.SourcePid}"
                        : $"PAUSED · SDR# PID {_session.SourcePid}",
                    _theme.WarningAmber);
            }

            if (!string.IsNullOrWhiteSpace(_session.ConnectionError))
            {
                return (
                    UiStrings.Pick(_lang, "OFFLINE · Bridge error: ", "离线 · 桥接错误：") + _session.ConnectionError,
                    _theme.DangerRed);
            }

            return (
                _lang == UiLanguage.ZhHans
                    ? $"正在连接 · SDR# PID {_session.SourcePid}"
                    : $"CONNECTING · SDR# PID {_session.SourcePid}",
                _theme.WarningAmber);
        }

        if (!string.IsNullOrWhiteSpace(_lastSnapshot.Source) &&
            !string.Equals(_lastSnapshot.Source, "SDR#", StringComparison.Ordinal))
        {
            return (
                UiStrings.Pick(_lang, $"OFFLINE · {_lastSnapshot.Source}", $"离线 · {_lastSnapshot.Source}"),
                _theme.Accent);
        }

        return (
            UiStrings.Pick(_lang, "OFFLINE · Local / File", "离线 · 本地/文件模式"),
            _theme.TextMuted);
    }

    private void RefreshStatusIndicator()
    {
        (string status, Color dot) = BuildStatus();
        _sourceButton.ActiveHighlight = _session.Connected;

        if (!string.Equals(status, _lastStatus, StringComparison.Ordinal) || dot != _lastStatusDot)
        {
            _lastStatus = status;
            _lastStatusDot = dot;
            _statusPill.UpdateStatus(status, dot);
            _toolTip.SetToolTip(_statusPill, status);
        }
    }

    private void ShowStatusOverride(string text, Color dotColor, int durationMs)
    {
        _statusOverride = text;
        _statusOverrideDot = dotColor;
        _statusOverrideUntil = Environment.TickCount64 + Math.Max(500, durationMs);
        _lastStatus = string.Empty;
        RefreshStatusIndicator();
    }

    private void OnTimerTick()
    {
        if (IsDisposed || Disposing || _prompting)
        {
            return;
        }

        Snapshot snapshot;
        try
        {
            snapshot = _panel.Read();
            _lastSnapshot = snapshot;
            _viewer.UpdateSnapshot(snapshot);
            _diagnosticsTick++;
            if ((_diagnosticsTick & 1) == 0)
            {
                _diagnosticsPanel.UpdateDiagnostics(_session.Inspect(), snapshot.Mode);
            }
        }
        catch
        {
            // Ignore transient UI refresh errors while shutting down.
            return;
        }

        TuningChangeNotice? notice = null;
        try
        {
            notice = _tuningMonitor.Observe(snapshot);
        }
        catch
        {
            // Never let prompt bookkeeping disrupt reception.
        }

        if (notice is not null && !_prompting)
        {
            HandleTuningChangeNotice(notice);
        }

        long tick = Environment.TickCount64;
        if (tick - _lastCleanupTick >= 300_000)
        {
            _lastCleanupTick = tick;
            ScheduleTemporaryCleanup();
        }

        RefreshStatusIndicator();
    }

    private void HandleTuningChangeNotice(TuningChangeNotice notice)
    {
        _prompting = true;
        try
        {
            string oldDetector = string.IsNullOrWhiteSpace(notice.OldDetector)
                ? "—"
                : notice.OldDetector;
            string newDetector = string.IsNullOrWhiteSpace(notice.NewDetector)
                ? "—"
                : notice.NewDetector;
            string oldSummary = UiStrings.FormatFrequency(notice.OldFrequency) + " · " + oldDetector + " · " +
                UiStrings.ModeDisplayName(notice.PreviousMode, _lang);
            string newSummary = UiStrings.FormatFrequency(notice.NewFrequency) + " · " + newDetector;

            string title = UiStrings.Pick(_lang, "SDR# tuning changed", "检测到 SDR# 调谐变化");
            string message = _lang == UiLanguage.ZhHans
                ? $"检测到 SDR# 频率或检波方式发生变动：\n\n变更前：{oldSummary}\n变更后：{newSummary}\n\n是否将刚刚收到的这一部分保存为卡片？"
                : $"SDR# frequency or detector changed:\n\nBefore: {oldSummary}\nAfter:  {newSummary}\n\nSave the just-received portion as a card?";

            DialogResult answer = MessageBox.Show(
                this,
                message,
                title,
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button1);

            if (answer == DialogResult.Yes)
            {
                SavePreviousReceptionAsync(notice.Previous);
            }
        }
        finally
        {
            _prompting = false;
        }
    }

    private async void SavePreviousReceptionAsync(Snapshot previous)
    {
        UiLanguage lang = _lang;
        ShowStatusOverride(
            UiStrings.Pick(lang, "Saving previous reception...", "正在保存上一段接收..."),
            _theme.Accent,
            10_000);

        try
        {
            UiSettings settings = UiSettings.LoadOrDefault();
            CardFormat format = settings.Format;
            CardTemplate template = settings.Template;
            if (format == CardFormat.HtmlWithAudio && previous.Audio is not { Samples: > 0 })
            {
                format = CardFormat.Html;
            }

            string notes = UiStrings.Pick(lang, "Auto-saved before tuning change", "调谐变更前自动保存");
            string path = await Task.Run(() => _session.Save(previous, notes, format, template));
            if (IsDisposed || Disposing)
            {
                return;
            }

            string fileName = Path.GetFileName(path);
            ShowStatusOverride(
                UiStrings.Pick(_lang, "Saved previous reception: ", "已保存上一段接收：") + fileName,
                _theme.LiveGreen,
                5000);
        }
        catch (Exception ex)
        {
            if (IsDisposed || Disposing)
            {
                return;
            }

            ShowStatusOverride(
                UiStrings.Pick(_lang, "Save failed: ", "保存失败：") + ex.Message,
                _theme.DangerRed,
                5000);
            MessageBox.Show(
                this,
                UiStrings.Pick(_lang, "Unable to save the previous reception: ", "无法保存上一段接收：") + ex.Message,
                UiStrings.Pick(_lang, "Save failed", "保存失败"),
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }
    }

    private void OpenAdvancedSettings()
    {
        using var dialog = new AdvancedSettingsDialog(_theme, _fonts, _lang, _session.Settings);
        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        _tuning = StudioSettingsStore.Sanitize(dialog.Result);
        StudioSettingsStore.Save(_tuning);
        _session.Apply(_tuning);
        ShowStatusOverride(
            UiStrings.Pick(_lang, "Advanced settings applied", "高级设置已应用"),
            _theme.LiveGreen,
            2500);
    }

    /// <summary>
    /// Compact rounded status pill with a semantic LED dot for the console header.
    /// </summary>
    private sealed class StatusPill : Control
    {
        private UiTheme _theme = StudioUi.CreateDarkTheme();
        private Color _parentBack = StudioUi.DarkBaseBack;
        private Color _dotColor = Color.Gray;
        private string _status = string.Empty;

        public StatusPill()
        {
            SetStyle(
                ControlStyles.UserPaint |
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw,
                true);
            TabStop = false;
        }

        public void ApplyTheme(UiTheme theme, Font font, Color parentBack)
        {
            _theme = theme;
            _parentBack = parentBack;
            Font = font;
            BackColor = parentBack;
            ForeColor = theme.TextPrimary;
            Invalidate();
        }

        public void UpdateStatus(string text, Color dotColor)
        {
            _status = text ?? string.Empty;
            _dotColor = dotColor;
            AccessibleName = _status;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(_parentBack);

            if (Width <= 8 || Height <= 8)
            {
                return;
            }

            float s = DeviceDpi / 96f;
            var pill = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
            Color fill = UiTheme.Blend(_theme.InputBack, _dotColor, 0.10);
            Color border = UiTheme.Blend(_theme.CardBorder, _dotColor, 0.32);
            StudioUi.FillPill(g, pill, fill, border);

            float dotSize = 7f * s;
            float dotX = 9f * s;
            float dotY = (Height - dotSize) * 0.5f;
            using (var dotBrush = new SolidBrush(_dotColor))
            {
                g.FillEllipse(dotBrush, dotX, dotY, dotSize, dotSize);
            }

            int textX = (int)Math.Ceiling(dotX + dotSize + 7f * s);
            var textRect = new Rectangle(textX, 0, Math.Max(8, Width - textX - StudioUi.S(8, s)), Height);
            TextRenderer.DrawText(
                g,
                _status,
                Font,
                textRect,
                _theme.TextPrimary,
                TextFormatFlags.Left |
                TextFormatFlags.VerticalCenter |
                TextFormatFlags.SingleLine |
                TextFormatFlags.EndEllipsis |
                TextFormatFlags.NoPrefix);
        }
    }
}
