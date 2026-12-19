using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace SuperDecoder;

/// <summary>
/// Standalone high-contrast SDR operator dashboard. Hosts the existing DecoderPanel as a
/// sidebar and adds a large image/text viewer, diagnostics, live spectrum/waterfall,
/// telemetry, SDR# connection controls, archive and update entries around one StudioSession.
/// </summary>
internal sealed class StudioForm : Form
{
    private readonly IReceiver _receiver;
    private readonly StudioSession? _session;
    private readonly bool _ownsSession;
    private readonly DecoderPanel _panel;
    private readonly UiTheme _theme;
    private readonly UiFontSet _fonts;
    private readonly Font _brandFont;
    private readonly Font _brandSubFont;
    private readonly ToolTip _toolTip = new() { InitialDelay = 350, ReshowDelay = 150, AutoPopDelay = 12000 };
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 100 };
    private readonly TuningChangeMonitor _tuningMonitor = new();

    private readonly Panel _panelHost;
    private readonly StudioHeader _header;
    private readonly StudioBanner _banner;
    private readonly ThemedComboBox _processCombo = new();
    private readonly ActionButton _refreshButton;
    private readonly ActionButton _connectButton;
    private readonly ActionButton _disconnectButton;
    private readonly ActionButton _archiveButton;
    private readonly ActionButton _updateButton;
    private readonly ActionButton _advancedButton;
    private readonly LiveViewerControl _viewer;
    private readonly DiagnosticsPanel _diagnosticsPanel;
    private readonly TelemetryBoardControl _telemetry;
    private readonly SpectrumWaterfallControl _spectrum;

    private UiLanguage _lang = UiLanguage.En;
    private Tuning _tuning = new();
    private bool _constructed;
    private bool _inLayout;
    private bool _updatingSource;
    private bool _timerTick;
    private bool _checkingUpdates;
    private bool _promptingTuningChange;

    private bool _lastConnected;
    private int _lastPid;
    private string? _lastConnErr;
    private string? _localError;
    private string? _inspectError;

    public StudioForm(int sourcePid = 0)
        : this(null, null, sourcePid)
    {
    }

    internal StudioForm(int? sourcePid)
        : this(null, null, sourcePid ?? 0)
    {
    }

    internal StudioForm(IReceiver? receiver, UiLanguage? language = null, int sourcePid = 0)
    {
        _theme = StudioUi.CreateDarkTheme();
        _fonts = new UiFontSet(Font);
        _brandFont = StudioUi.CreateFont("Segoe UI", 14f, FontStyle.Bold);
        _brandSubFont = StudioUi.CreateFont("Segoe UI", 8.25f, FontStyle.Regular);

        AutoScaleMode = AutoScaleMode.Dpi;
        BackColor = _theme.BaseBack;
        ForeColor = _theme.TextPrimary;
        Text = "Super Decoder Studio";
        StartPosition = FormStartPosition.Manual;
        ShowIcon = false;
        KeyPreview = true;
        DoubleBuffered = true;
        MinimumSize = new Size(960, 600);
        Size = new Size(1400, 880);

        _tuning = StudioSettingsStore.LoadOrDefault();

        StudioSession? ownedSession = null;
        if (receiver is null)
        {
            ownedSession = new StudioSession();
            _receiver = ownedSession;
        }
        else
        {
            _receiver = receiver;
        }

        _session = _receiver as StudioSession;
        _ownsSession = ownedSession is not null;

        if (ownedSession is not null)
        {
            try
            {
                ownedSession.Apply(_tuning);
            }
            catch (Exception ex)
            {
                _localError = ex.Message;
            }

            if (sourcePid > 0)
            {
                try
                {
                    ownedSession.Connect(sourcePid);
                }
                catch (Exception ex)
                {
                    _localError = ex.Message;
                }
            }
        }

        SuspendLayout();

        _panelHost = new Panel { BackColor = _theme.BaseBack };
        _panel = new DecoderPanel(_receiver, language)
        {
            Dock = DockStyle.Fill,
            BackColor = _theme.BaseBack,
            ForeColor = _theme.TextPrimary
        };
        _lang = _panel.Language;
        _panel.LanguageChanged += OnSidebarLanguageChanged;
        _panelHost.Controls.Add(_panel);

        _header = new StudioHeader(_theme, _fonts, _brandFont, _brandSubFont);
        _banner = new StudioBanner(_theme, _fonts) { Visible = false };

        _viewer = new LiveViewerControl(_theme, _fonts, _lang);
        _viewer.SetQuickCropEnabled(_tuning.QuickCrop);
        _viewer.QuickCropRequested += OnQuickCropRequested;
        _viewer.QuickAlignRequested += OnQuickAlignRequested;

        _diagnosticsPanel = new DiagnosticsPanel();
        _diagnosticsPanel.ApplyThemeAndLanguage(_theme, _fonts, _lang);

        _telemetry = new TelemetryBoardControl(_theme, _fonts);
        _telemetry.SetLanguage(_lang);

        _spectrum = new SpectrumWaterfallControl(_theme, _fonts);
        _spectrum.SetLanguage(_lang);

        _processCombo.MaxDropDownItems = 12;
        _processCombo.ApplyTheme(_theme, _fonts.Body);
        _processCombo.SelectedIndexChanged += (_, _) =>
        {
            if (!_updatingSource)
            {
                UpdateConnectionVisuals();
            }
        };

        _refreshButton = CreateHeaderButton(ButtonKind.Default);
        _connectButton = CreateHeaderButton(ButtonKind.Primary);
        _disconnectButton = CreateHeaderButton(ButtonKind.Default);
        _archiveButton = CreateHeaderButton(ButtonKind.Default);
        _updateButton = CreateHeaderButton(ButtonKind.Default);
        _advancedButton = CreateHeaderButton(ButtonKind.Default);

        _refreshButton.Click += (_, _) => RefreshProcessList(0);
        _connectButton.Click += OnConnectClicked;
        _disconnectButton.Click += OnDisconnectClicked;
        _archiveButton.Click += OnArchiveClicked;
        _updateButton.Click += OnUpdateClicked;
        _advancedButton.Click += OnAdvancedClicked;

        _header.Controls.AddRange(new Control[]
        {
            _processCombo,
            _refreshButton, _connectButton, _disconnectButton,
            _archiveButton, _updateButton, _advancedButton
        });

        Controls.AddRange(new Control[]
        {
            _spectrum, _telemetry, _diagnosticsPanel, _viewer, _panelHost, _banner, _header
        });

        AttachDropHandlers(this);

        ResumeLayout(false);

        _constructed = true;
        ApplyLanguage();
        PollSessionState(force: true);
        RefreshProcessList(sourcePid > 0 ? sourcePid : (_lastConnected ? _lastPid : 0));
        LayoutDashboard();

        _timer.Tick += OnTimerTick;
        _timer.Start();
    }

    /// <summary>
    /// Starts a one-shot WAV import on the shared session (command-line argument or drag-and-drop).
    /// </summary>
    internal void OpenWave(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        _localError = null;
        try
        {
            _receiver.Import(path, InputKind.Wav, 0);
        }
        catch (Exception ex)
        {
            _localError = ex.Message;
        }

        if (IsDisposed || Disposing)
        {
            return;
        }

        PollSessionState(force: true);
        if (IsHandleCreated && !_timerTick)
        {
            OnTimerTick(this, EventArgs.Empty);
        }
    }

    internal void OpenWav(string path) => OpenWave(path);

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);

        float s = DeviceDpi / 96f;
        Rectangle wa = Screen.FromControl(this).WorkingArea;
        int minW = Math.Min(S(1000, s), Math.Max(640, wa.Width));
        int minH = Math.Min(S(640, s), Math.Max(480, wa.Height));
        MinimumSize = new Size(minW, minH);

        int wantW = Math.Min(S(1440, s), Math.Max(640, wa.Width - S(24, s)));
        int wantH = Math.Min(S(900, s), Math.Max(480, wa.Height - S(24, s)));
        int finalW = Math.Max(minW, Math.Min(wantW, wa.Width));
        int finalH = Math.Max(minH, Math.Min(wantH, wa.Height));

        Bounds = new Rectangle(
            wa.X + Math.Max(0, (wa.Width - finalW) / 2),
            wa.Y + Math.Max(0, (wa.Height - finalH) / 2),
            finalW,
            finalH);

        LayoutDashboard();
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        LayoutDashboard();
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        if (_constructed)
        {
            LayoutDashboard();
        }
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (_constructed)
        {
            LayoutDashboard();
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.F5)
        {
            RefreshProcessList(0);
            e.Handled = true;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Stop();
            _timer.Tick -= OnTimerTick;
            _timer.Dispose();
            _panel.LanguageChanged -= OnSidebarLanguageChanged;
            _viewer.QuickCropRequested -= OnQuickCropRequested;
            _viewer.QuickAlignRequested -= OnQuickAlignRequested;
            _toolTip.Dispose();
        }

        base.Dispose(disposing);

        if (disposing)
        {
            if (_ownsSession)
            {
                _session?.Dispose();
            }

            _fonts.Dispose();
            _brandFont.Dispose();
            _brandSubFont.Dispose();
        }
    }

    private string T(string en, string zh) => UiStrings.Pick(_lang, en, zh);

    private static int S(int logicalPixels, float scale) => StudioUi.S(logicalPixels, scale);

    private ActionButton CreateHeaderButton(ButtonKind kind)
    {
        var button = new ActionButton
        {
            Kind = kind,
            Font = _fonts.SmallBold
        };
        button.ApplyTheme(_theme);
        return button;
    }

    private int CurrentSelectedPid() =>
        _processCombo.SelectedItem is ProcessItem item ? item.Pid : 0;

    private void ApplyLanguage()
    {
        Text = T("Super Decoder Studio", "超级解码器工作室");
        _header.Title = T("SUPER DECODER · STUDIO", "超级解码器 · 工作室");
        _header.Subtitle = T(
            "SDR Reception Workbench — Live image, text & signal diagnostics",
            "SDR 接收工作台 — 实时图像、文本与信号诊断");

        _refreshButton.Text = T("⟳ Refresh", "⟳ 刷新");
        _connectButton.Text = T("Connect", "连接");
        _disconnectButton.Text = T("Disconnect", "断开");
        _archiveButton.Text = UiStrings.BtnArchive(_lang);
        _updateButton.Text = T("⟳ Updates", "⟳ 检查更新");
        _advancedButton.Text = T("⚙ Advanced", "⚙ 高级设置");

        _toolTip.SetToolTip(_refreshButton, T("Rescan running SDR# processes", "重新扫描正在运行的 SDR# 进程"));
        _toolTip.SetToolTip(_processCombo, T("Select a running SDR# process", "选择正在运行的 SDR# 进程"));
        _toolTip.SetToolTip(_connectButton, T("Attach reception to the selected SDR# process", "将接收连接到所选 SDR# 进程"));
        _toolTip.SetToolTip(_disconnectButton, T("Disconnect from SDR# and continue offline", "断开与 SDR# 的连接并转入离线模式"));
        _toolTip.SetToolTip(_archiveButton, UiStrings.TooltipArchive(_lang));
        _toolTip.SetToolTip(_updateButton, T("Check GitHub for the latest stable release", "检查 GitHub 上的最新正式版本"));
        _toolTip.SetToolTip(_advancedButton, T("Timing, gate, CW and acceptance settings", "时序、门限、CW 与判定设置"));

        _viewer.SetLanguage(_lang);
        _diagnosticsPanel.ApplyThemeAndLanguage(_theme, _fonts, _lang);
        _telemetry.SetLanguage(_lang);
        _spectrum.SetLanguage(_lang);

        if (!_updatingSource &&
            _processCombo.Items.Count == 1 &&
            _processCombo.Items[0] is ProcessItem { Pid: 0 })
        {
            _updatingSource = true;
            try
            {
                _processCombo.Items[0] = new ProcessItem(0, T("No SDR# process found", "未发现 SDR# 进程"));
                _processCombo.SelectedIndex = 0;
            }
            finally
            {
                _updatingSource = false;
            }
        }

        UpdateConnectionVisuals();
        if (_constructed)
        {
            LayoutDashboard();
        }
    }

    private void OnSidebarLanguageChanged(UiLanguage lang)
    {
        if (IsDisposed || Disposing)
        {
            return;
        }

        if (InvokeRequired)
        {
            try
            {
                BeginInvoke(new Action<UiLanguage>(OnSidebarLanguageChanged), lang);
            }
            catch
            {
                // Form is closing.
            }

            return;
        }

        _lang = lang;
        ApplyLanguage();
    }

    private void OnTimerTick(object? sender, EventArgs e)
    {
        if (IsDisposed || Disposing || _timerTick)
        {
            return;
        }

        _timerTick = true;
        try
        {
            Snapshot snapshot = _panel.Read();

            string? previousInspectError = _inspectError;
            Diagnostics diagnostics;
            if (_session is not null)
            {
                try
                {
                    diagnostics = _session.Inspect();
                    _inspectError = null;
                }
                catch (Exception ex)
                {
                    diagnostics = Diagnostics.Empty;
                    _inspectError = ex.Message;
                }
            }
            else
            {
                diagnostics = Diagnostics.Empty;
                _inspectError = null;
            }

            TuningChangeNotice? notice = null;
            try
            {
                notice = _tuningMonitor.Observe(snapshot);
            }
            catch
            {
                // Never let tuning-change observation disrupt the live UI loop.
            }

            _viewer.UpdateSnapshot(snapshot);
            _diagnosticsPanel.UpdateDiagnostics(diagnostics, snapshot.Mode);
            _telemetry.UpdateData(diagnostics, snapshot);
            _spectrum.UpdateDiagnostics(diagnostics);

            PollSessionState(force: false);
            if (!string.Equals(previousInspectError, _inspectError, StringComparison.Ordinal))
            {
                UpdateConnectionVisuals();
            }

            if (notice is not null)
            {
                PromptSavePreviousResult(notice);
            }
        }
        catch (Exception ex)
        {
            _localError = ex.Message;
            UpdateConnectionVisuals();
        }
        finally
        {
            _timerTick = false;
        }
    }

    private void PollSessionState(bool force)
    {
        bool connected = false;
        int pid = 0;
        string? error = null;
        if (_session is not null)
        {
            try
            {
                connected = _session.Connected;
                pid = _session.SourcePid;
                error = _session.ConnectionError;
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }
        }

        bool changed = force ||
                       connected != _lastConnected ||
                       pid != _lastPid ||
                       !string.Equals(error, _lastConnErr, StringComparison.Ordinal);
        _lastConnected = connected;
        _lastPid = pid;
        _lastConnErr = error;

        if (changed)
        {
            UpdateConnectionVisuals();
        }
    }

    private void UpdateConnectionVisuals()
    {
        string? bannerMessage = FirstError(_lastConnErr, _localError, _inspectError);

        string previousStatus = _header.StatusText;
        Color previousColor = _header.StatusColor;
        bool previousBanner = _banner.Visible;

        string statusText;
        Color statusColor;
        if (_lastConnected)
        {
            statusText = T("CONNECTED", "已连接");
            statusColor = _theme.LiveGreen;
        }
        else if (!string.IsNullOrWhiteSpace(bannerMessage))
        {
            statusText = T("LINK ERROR", "连接异常");
            statusColor = _theme.DangerRed;
        }
        else
        {
            statusText = T("OFFLINE", "离线");
            statusColor = _theme.WarningAmber;
        }

        _header.StatusText = statusText;
        _header.StatusColor = statusColor;

        string bannerText = bannerMessage ?? string.Empty;
        if (_banner.Visible != (bannerMessage is not null) ||
            !string.Equals(_banner.Message, bannerText, StringComparison.Ordinal))
        {
            _banner.Message = bannerText;
            _banner.Visible = bannerMessage is not null;
        }

        _toolTip.SetToolTip(_banner, bannerText);
        _toolTip.SetToolTip(
            _header,
            _lastConnected
                ? T($"Connected to SDR# PID {_lastPid}", $"已连接 SDR# PID {_lastPid}")
                : (_session is null
                    ? T("Offline — external preview receiver", "离线 — 外部预览接收器")
                    : T("Offline — choose a running SDR# process to connect", "离线 — 请选择正在运行的 SDR# 进程进行连接")));

        bool hasSession = _session is not null;
        int selectedPid = CurrentSelectedPid();
        _connectButton.Enabled = hasSession && !_lastConnected && selectedPid > 0;
        _disconnectButton.Enabled = hasSession && _lastConnected;
        _processCombo.Enabled = hasSession && !_lastConnected;
        _refreshButton.Enabled = hasSession && !_lastConnected;
        _archiveButton.Enabled = true;
        _updateButton.Enabled = !_checkingUpdates;
        _advancedButton.Enabled = hasSession;

        bool layoutNeeded = _constructed &&
                            (previousStatus != statusText ||
                             previousColor != statusColor ||
                             previousBanner != _banner.Visible);
        if (layoutNeeded)
        {
            LayoutDashboard();
        }
        else
        {
            _header.Invalidate();
        }
    }

    private static string? FirstError(string? a, string? b, string? c)
    {
        if (!string.IsNullOrWhiteSpace(a))
        {
            return a;
        }

        if (!string.IsNullOrWhiteSpace(b))
        {
            return b;
        }

        if (!string.IsNullOrWhiteSpace(c))
        {
            return c;
        }

        return null;
    }

    private void RefreshProcessList(int selectPid)
    {
        if (_updatingSource || IsDisposed)
        {
            return;
        }

        _updatingSource = true;
        try
        {
            int current = selectPid > 0 ? selectPid : CurrentSelectedPid();
            if (current <= 0 && _lastConnected)
            {
                current = _lastPid;
            }

            List<ProcessItem> items = FindSdrProcesses();
            if (current > 0 &&
                _lastConnected &&
                current == _lastPid &&
                !ContainsPid(items, current))
            {
                items.Add(new ProcessItem(current, $"PID {current} · SDR#"));
            }

            _processCombo.BeginUpdate();
            try
            {
                _processCombo.Items.Clear();
                if (items.Count == 0)
                {
                    _processCombo.Items.Add(new ProcessItem(0, T("No SDR# process found", "未发现 SDR# 进程")));
                    _processCombo.SelectedIndex = 0;
                }
                else
                {
                    foreach (ProcessItem item in items)
                    {
                        _processCombo.Items.Add(item);
                    }

                    int index = 0;
                    for (int i = 0; i < items.Count; i++)
                    {
                        if (items[i].Pid == current)
                        {
                            index = i;
                            break;
                        }
                    }

                    _processCombo.SelectedIndex = index;
                }
            }
            finally
            {
                _processCombo.EndUpdate();
            }
        }
        finally
        {
            _updatingSource = false;
        }

        UpdateConnectionVisuals();
    }

    private static bool ContainsPid(List<ProcessItem> items, int pid)
    {
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i].Pid == pid)
            {
                return true;
            }
        }

        return false;
    }

    private static List<ProcessItem> FindSdrProcesses()
    {
        var result = new List<ProcessItem>();
        Process[] processes;
        try
        {
            processes = Process.GetProcesses();
        }
        catch
        {
            return result;
        }

        foreach (Process process in processes)
        {
            try
            {
                string name = process.ProcessName;
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                bool match = name.Contains("SDRSharp", StringComparison.OrdinalIgnoreCase) ||
                             name.Contains("SDR#", StringComparison.OrdinalIgnoreCase);
                if (!match)
                {
                    continue;
                }

                int pid = process.Id;
                string title = string.Empty;
                try
                {
                    title = process.MainWindowTitle?.Trim() ?? string.Empty;
                }
                catch
                {
                    // Process may be exiting or owned by another session.
                }

                string display = string.IsNullOrEmpty(title)
                    ? $"PID {pid} · {name}"
                    : $"PID {pid} · {name} — {title}";
                result.Add(new ProcessItem(pid, display));
            }
            catch
            {
                // Skip inaccessible or exiting processes.
            }
            finally
            {
                process.Dispose();
            }
        }

        result.Sort(static (a, b) => a.Pid.CompareTo(b.Pid));
        return result;
    }

    private void OnConnectClicked(object? sender, EventArgs e)
    {
        if (_session is null)
        {
            return;
        }

        int pid = CurrentSelectedPid();
        if (pid <= 0)
        {
            return;
        }

        _localError = null;
        try
        {
            _session.Connect(pid);
        }
        catch (Exception ex)
        {
            _localError = ex.Message;
        }

        PollSessionState(force: true);
    }

    private void OnDisconnectClicked(object? sender, EventArgs e)
    {
        if (_session is null)
        {
            return;
        }

        _localError = null;
        try
        {
            _session.Disconnect();
        }
        catch (Exception ex)
        {
            _localError = ex.Message;
        }

        PollSessionState(force: true);
    }

    private void OnArchiveClicked(object? sender, EventArgs e)
    {
        try
        {
            ReceptionLibrary.Show(this, _receiver, _lang);
        }
        catch (Exception ex)
        {
            _localError = ex.Message;
            UpdateConnectionVisuals();
        }
    }

    private async void OnUpdateClicked(object? sender, EventArgs e)
    {
        if (_checkingUpdates)
        {
            return;
        }

        _checkingUpdates = true;
        UpdateConnectionVisuals();
        try
        {
            await ReleaseCheck.ShowAsync(this, _lang);
        }
        catch (Exception ex)
        {
            _localError = ex.Message;
            UpdateConnectionVisuals();
        }
        finally
        {
            _checkingUpdates = false;
            if (!IsDisposed && !Disposing)
            {
                UpdateConnectionVisuals();
            }
        }
    }

    private void OnAdvancedClicked(object? sender, EventArgs e)
    {
        if (_session is null)
        {
            return;
        }

        try
        {
            using var dialog = new AdvancedSettingsDialog(_theme, _fonts, _lang, _tuning);
            if (dialog.ShowDialog(this) != DialogResult.OK)
            {
                return;
            }

            _localError = null;
            Tuning next = dialog.Result;
            bool applied = true;
            try
            {
                _session.Apply(next);
            }
            catch (Exception ex)
            {
                applied = false;
                _localError = ex.Message;
            }

            if (applied)
            {
                _tuning = next;
                _viewer.SetQuickCropEnabled(_tuning.QuickCrop);
                if (!StudioSettingsStore.Save(_tuning))
                {
                    _localError = T(
                        "Settings applied, but could not be saved to disk.",
                        "设置已应用，但无法保存到磁盘。");
                }
            }

            UpdateConnectionVisuals();
        }
        catch (Exception ex)
        {
            _localError = ex.Message;
            UpdateConnectionVisuals();
        }
    }

    private int OnQuickCropRequested(int topRow)
    {
        try
        {
            return _receiver.QuickCrop(topRow);
        }
        catch (Exception ex)
        {
            _localError = ex.Message;
            UpdateConnectionVisuals();
            return 0;
        }
    }

    private int OnQuickAlignRequested()
    {
        try
        {
            return _receiver.QuickAlign();
        }
        catch (Exception ex)
        {
            _localError = ex.Message;
            UpdateConnectionVisuals();
            return -1;
        }
    }

    private void PromptSavePreviousResult(TuningChangeNotice notice)
    {
        if (_promptingTuningChange || IsDisposed || Disposing)
        {
            return;
        }

        _promptingTuningChange = true;
        try
        {
            string oldFreq = FormatTuneFrequency(notice.OldFrequency);
            string newFreq = FormatTuneFrequency(notice.NewFrequency);
            string oldDet = string.IsNullOrWhiteSpace(notice.OldDetector) ? "—" : notice.OldDetector;
            string newDet = string.IsNullOrWhiteSpace(notice.NewDetector) ? "—" : notice.NewDetector;
            string modeName = UiStrings.ModeShortName(notice.PreviousMode, _lang);

            string message = T(
                $"SDR# tuning changed: {oldDet} {oldFreq} → {newDet} {newFreq}.\n\n" +
                $"The previous decoded {modeName} result is about to be cleared.\n" +
                "Save it to the archive before switching?",
                $"SDR# 调谐已变更：{oldDet} {oldFreq} → {newDet} {newFreq}。\n\n" +
                $"上一段 {modeName} 解码结果即将被清空。\n" +
                "切换前是否将其保存到档案库？");

            DialogResult answer = MessageBox.Show(
                this,
                message,
                T("Tuning changed", "调谐已变更"),
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button1);
            if (answer != DialogResult.Yes)
            {
                return;
            }

            UiSettings prefs = UiSettings.LoadOrDefault();
            CardFormat format = prefs.Format;
            if (format == CardFormat.HtmlWithAudio && notice.Previous.Audio is null)
            {
                format = CardFormat.Html;
            }

            _localError = null;
            string savedPath = _receiver.Save(notice.Previous, string.Empty, format, prefs.Template);
            if (!string.IsNullOrWhiteSpace(savedPath))
            {
                _toolTip.SetToolTip(_archiveButton, T("Last saved: ", "最近保存：") + savedPath);
            }

            UpdateConnectionVisuals();
        }
        catch (Exception ex)
        {
            _localError = ex.Message;
            UpdateConnectionVisuals();
        }
        finally
        {
            _promptingTuningChange = false;
        }
    }

    private static string FormatTuneFrequency(long hz) =>
        hz > 0 ? UiStrings.FormatFrequency(hz) : "—";

    private void AttachDropHandlers(Control root)
    {
        if (root is not TextBoxBase)
        {
            root.AllowDrop = true;
            root.DragEnter += OnDragEnter;
            root.DragOver += OnDragOver;
            root.DragLeave += OnDragLeave;
            root.DragDrop += OnDragDrop;
        }

        foreach (Control child in root.Controls)
        {
            AttachDropHandlers(child);
        }
    }

    private static string? GetDropWavPath(DragEventArgs e)
    {
        try
        {
            IDataObject? data = e.Data;
            if (data is null || !data.GetDataPresent(DataFormats.FileDrop))
            {
                return null;
            }

            if (data.GetData(DataFormats.FileDrop) is not string[] files)
            {
                return null;
            }

            foreach (string file in files)
            {
                if (!string.IsNullOrWhiteSpace(file) &&
                    file.EndsWith(".wav", StringComparison.OrdinalIgnoreCase) &&
                    File.Exists(file))
                {
                    return file;
                }
            }
        }
        catch
        {
            // Ignore malformed shell data objects.
        }

        return null;
    }

    private void OnDragEnter(object? sender, DragEventArgs e)
    {
        string? path = GetDropWavPath(e);
        e.Effect = path is not null ? DragDropEffects.Copy : DragDropEffects.None;
        _viewer.SetDragHover(path is not null);
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        string? path = GetDropWavPath(e);
        e.Effect = path is not null ? DragDropEffects.Copy : DragDropEffects.None;
        _viewer.SetDragHover(path is not null);
    }

    private void OnDragLeave(object? sender, EventArgs e)
    {
        _viewer.SetDragHover(false);
    }

    private void OnDragDrop(object? sender, DragEventArgs e)
    {
        _viewer.SetDragHover(false);
        string? path = GetDropWavPath(e);
        if (path is not null)
        {
            OpenWave(path);
        }
    }

    private void LayoutDashboard()
    {
        if (!_constructed || _inLayout || IsDisposed)
        {
            return;
        }

        _inLayout = true;
        try
        {
            float s = DeviceDpi / 96f;
            int width = ClientSize.Width;
            int height = ClientSize.Height;
            if (width <= 0 || height <= 0)
            {
                return;
            }

            bool twoRow = width / s < 1180f;
            int headerH = S(twoRow ? 104 : 62, s);
            _header.TwoRow = twoRow;
            _header.SetBounds(0, 0, width, headerH);
            LayoutHeader(twoRow, s);

            int y = headerH;
            if (_banner.Visible)
            {
                int bannerPad = S(14, s);
                int bannerH = S(30, s);
                _banner.SetBounds(bannerPad, y + S(6, s), Math.Max(10, width - bannerPad * 2), bannerH);
                y += bannerH + S(12, s);
            }
            else
            {
                y += S(8, s);
            }

            int pad = S(12, s);
            int gap = S(10, s);
            int bottomPad = pad;
            int availH = Math.Max(0, height - y - bottomPad);
            int contentBottom = height - bottomPad;

            int sidebarPreferred = (int)Math.Round(Math.Clamp(width * 0.25, 330.0 * s, 380.0 * s));
            int maxSidebar = width - pad * 2 - gap - S(560, s);
            int sidebarW = sidebarPreferred;
            if (maxSidebar > 0)
            {
                sidebarW = Math.Min(sidebarW, maxSidebar);
            }

            sidebarW = Math.Clamp(sidebarW, Math.Min(S(220, s), Math.Max(1, width / 2)), Math.Max(1, width / 2));
            _panelHost.SetBounds(pad, y, sidebarW, Math.Max(0, contentBottom - y));

            int mainX = pad + sidebarW + gap;
            int mainW = width - mainX - pad;
            if (mainW < S(120, s) || availH < S(120, s))
            {
                _viewer.SetBounds(0, 0, 0, 0);
                _diagnosticsPanel.SetBounds(0, 0, 0, 0);
                _telemetry.SetBounds(0, 0, 0, 0);
                _spectrum.SetBounds(0, 0, 0, 0);
                return;
            }

            int spectrumH = (int)Math.Round(Math.Clamp(availH * 0.30, 168.0 * s, 264.0 * s));
            spectrumH = Math.Min(spectrumH, Math.Max(S(110, s), availH / 2));
            int topH = Math.Max(0, availH - spectrumH - gap);
            if (topH < S(90, s))
            {
                topH = Math.Max(0, availH - gap - S(120, s));
                spectrumH = Math.Max(0, availH - topH - gap);
            }

            int telemetryW = (int)Math.Round(Math.Clamp(mainW * 0.31, 258.0 * s, 326.0 * s));
            int minViewerW = S(320, s);
            if (mainW - telemetryW - gap < minViewerW)
            {
                telemetryW = Math.Max(S(200, s), mainW - gap - minViewerW);
            }

            if (mainW - telemetryW - gap < S(120, s))
            {
                telemetryW = Math.Max(0, (mainW - gap) / 3);
            }

            int viewerW = Math.Max(0, mainW - telemetryW - gap);
            int rightX = mainX + viewerW + gap;

            _viewer.SetBounds(mainX, y, viewerW, topH);
            _spectrum.SetBounds(mainX, y + topH + gap, mainW, Math.Max(0, availH - topH - gap));

            int diagH = (int)Math.Round(Math.Clamp(topH * 0.38, 118.0 * s, 236.0 * s));
            if (topH - diagH - gap < S(128, s))
            {
                diagH = Math.Max(0, topH - gap - S(128, s));
            }

            if (diagH < S(72, s))
            {
                diagH = 0;
            }

            _diagnosticsPanel.Visible = diagH > 0;
            _diagnosticsPanel.SetBounds(rightX, y, telemetryW, diagH);
            _telemetry.SetBounds(
                rightX,
                y + (diagH > 0 ? diagH + gap : 0),
                telemetryW,
                Math.Max(0, topH - (diagH > 0 ? diagH + gap : 0)));
        }
        finally
        {
            _inLayout = false;
        }
    }

    private void LayoutHeader(bool twoRow, float s)
    {
        int width = _header.ClientSize.Width;
        int height = _header.ClientSize.Height;
        if (width <= 0 || height <= 0)
        {
            return;
        }

        int pad = S(14, s);
        int gap = S(6, s);
        int groupGap = S(12, s);
        int btnH = S(28, s);
        int advH = S(30, s);
        int comboH = _processCombo.PreferredHeight;
        Font buttonFont = _fonts.SmallBold;

        int advW = StudioUi.MeasureButtonWidth(_advancedButton.Text, buttonFont, s, minLogical: 104, padLogical: 22);
        int updW = StudioUi.MeasureButtonWidth(_updateButton.Text, buttonFont, s, minLogical: 94, padLogical: 22);
        int arcW = StudioUi.MeasureButtonWidth(_archiveButton.Text, buttonFont, s, minLogical: 94, padLogical: 22);
        int discW = StudioUi.MeasureButtonWidth(_disconnectButton.Text, buttonFont, s, minLogical: 86, padLogical: 18);
        int connW = StudioUi.MeasureButtonWidth(_connectButton.Text, buttonFont, s, minLogical: 72, padLogical: 18);
        int refW = StudioUi.MeasureButtonWidth(_refreshButton.Text, buttonFont, s, minLogical: 78, padLogical: 18);

        if (twoRow)
        {
            int topH = S(56, s);
            int tx = width - pad;
            _advancedButton.SetBounds(tx - advW, (topH - advH) / 2, advW, advH);
            tx -= advW + gap;
            _updateButton.SetBounds(tx - updW, (topH - advH) / 2, updW, advH);
            tx -= updW + gap;
            _archiveButton.SetBounds(tx - arcW, (topH - advH) / 2, arcW, advH);
            tx -= arcW;
            _header.BrandLimit = tx - S(10, s);

            int rowTop = S(58, s);
            int rowH = Math.Max(btnH, height - rowTop - S(2, s));
            int y = rowTop + (rowH - btnH) / 2;
            int x = width - pad;

            _disconnectButton.SetBounds(x - discW, y, discW, btnH);
            x -= discW + gap;
            _connectButton.SetBounds(x - connW, y, connW, btnH);
            x -= connW + gap;
            _refreshButton.SetBounds(x - refW, y, refW, btnH);
            x -= refW + gap;

            int comboTargetRight = x;
            string status = _header.StatusText;
            int statusW = Math.Max(S(78, s), MeasurePillWidth(status, s) + S(28, s));
            statusW = Math.Min(statusW, Math.Max(S(70, s), width / 3));
            _header.StatusBounds = new Rectangle(pad, y, statusW, btnH);

            int comboX = pad + statusW + S(8, s);
            int comboW = Math.Max(S(100, s), comboTargetRight - comboX);
            _processCombo.SetBounds(comboX, y + (btnH - comboH) / 2, comboW, comboH);
        }
        else
        {
            int brandRight = Math.Min(S(340, s), Math.Max(S(180, s), width / 4));
            _header.BrandLimit = brandRight;
            int y = (height - btnH) / 2;
            int toolY = (height - advH) / 2;
            int x = width - pad;

            _advancedButton.SetBounds(x - advW, toolY, advW, advH);
            x -= advW + gap;
            _updateButton.SetBounds(x - updW, toolY, updW, advH);
            x -= updW + gap;
            _archiveButton.SetBounds(x - arcW, toolY, arcW, advH);
            x -= arcW + groupGap;

            _disconnectButton.SetBounds(x - discW, y, discW, btnH);
            x -= discW + gap;
            _connectButton.SetBounds(x - connW, y, connW, btnH);
            x -= connW + gap;
            _refreshButton.SetBounds(x - refW, y, refW, btnH);
            x -= refW + gap;

            int comboTargetRight = x;
            string status = _header.StatusText;
            int statusW = Math.Max(S(82, s), MeasurePillWidth(status, s) + S(28, s));
            statusW = Math.Min(statusW, S(150, s));
            _header.StatusBounds = new Rectangle(brandRight, y, statusW, btnH);

            int comboX = brandRight + statusW + gap;
            int comboW = Math.Max(S(120, s), comboTargetRight - comboX);
            _processCombo.SetBounds(comboX, y + (btnH - comboH) / 2, comboW, comboH);
        }
    }

    private int MeasurePillWidth(string text, float s)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        return TextRenderer.MeasureText(text, _fonts.SmallBold).Width;
    }

    private sealed record ProcessItem(int Pid, string Display)
    {
        public override string ToString() => Display;
    }

    /// <summary>
    /// Branded dashboard header with gradient backdrop and custom-painted connection status pill.
    /// </summary>
    private sealed class StudioHeader : Control
    {
        private readonly UiTheme _theme;
        private readonly UiFontSet _fonts;
        private readonly Font _brandFont;
        private readonly Font _subFont;

        private string _title = string.Empty;
        private string _subtitle = string.Empty;
        private string _statusText = string.Empty;
        private Color _statusColor;
        private Rectangle _statusBounds;
        private int _brandLimit;
        private bool _twoRow;

        public StudioHeader(UiTheme theme, UiFontSet fonts, Font brandFont, Font subFont)
        {
            _theme = theme;
            _fonts = fonts;
            _brandFont = brandFont;
            _subFont = subFont;
            _statusColor = theme.TextMuted;

            SetStyle(
                ControlStyles.UserPaint |
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw,
                true);
            BackColor = theme.CardBack;
            TabStop = false;
        }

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

        public string Subtitle
        {
            get => _subtitle;
            set
            {
                if (!string.Equals(_subtitle, value, StringComparison.Ordinal))
                {
                    _subtitle = value;
                    Invalidate();
                }
            }
        }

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

        public Color StatusColor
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

        public Rectangle StatusBounds
        {
            get => _statusBounds;
            set
            {
                if (_statusBounds != value)
                {
                    _statusBounds = value;
                    Invalidate();
                }
            }
        }

        public int BrandLimit
        {
            get => _brandLimit;
            set
            {
                if (_brandLimit != value)
                {
                    _brandLimit = value;
                    Invalidate();
                }
            }
        }

        public bool TwoRow
        {
            get => _twoRow;
            set
            {
                if (_twoRow != value)
                {
                    _twoRow = value;
                    Invalidate();
                }
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(_theme.CardBack);

            float s = DeviceDpi / 96f;
            using (var gradient = new LinearGradientBrush(
                new Rectangle(0, 0, Math.Max(2, Width), Math.Max(2, Height)),
                UiTheme.Blend(_theme.CardBack, _theme.Accent, 0.09),
                _theme.CardBack,
                LinearGradientMode.Vertical))
            {
                g.FillRectangle(gradient, ClientRectangle);
            }

            using (var accentStrip = new SolidBrush(_theme.Accent))
            {
                g.FillRectangle(accentStrip, 0, 0, Math.Max(3, S(3, s)), Height);
            }

            using (var bottomLine = new Pen(_theme.CardBorder, 1f))
            {
                g.DrawLine(bottomLine, 0, Height - 1, Width, Height - 1);
            }

            int topRowH = _twoRow ? S(56, s) : Height;
            int logoSize = S(32, s);
            int logoX = S(14, s);
            int logoY = Math.Max(0, (topRowH - logoSize) / 2);
            var logoRect = new RectangleF(logoX + 0.5f, logoY + 0.5f, logoSize - 1f, logoSize - 1f);
            StudioUi.FillRoundedCard(g, logoRect, _theme.AccentSoft, _theme.Accent, 6f * s);

            float barW = Math.Max(2f, 2.6f * s);
            float barGap = Math.Max(1.5f, 2.2f * s);
            float barsTotal = barW * 5f + barGap * 4f;
            float barsX = logoX + (logoSize - barsTotal) * 0.5f;
            float barsBase = logoY + logoSize * 0.72f;
            float[] barHeights = { 0.18f, 0.34f, 0.46f, 0.28f, 0.15f };
            using (var barsBrush = new SolidBrush(_theme.Accent))
            {
                for (int i = 0; i < barHeights.Length; i++)
                {
                    float barH = Math.Max(1.5f, logoSize * barHeights[i]);
                    g.FillRectangle(barsBrush, barsX + i * (barW + barGap), barsBase - barH, barW, barH);
                }
            }

            int titleX = logoX + logoSize + S(12, s);
            int brandRight = _brandLimit > titleX ? _brandLimit : Width - S(14, s);
            int brandW = Math.Max(S(40, s), brandRight - titleX);
            int titleY = logoY + S(1, s);
            int titleH = S(20, s);
            TextRenderer.DrawText(
                g,
                _title,
                _brandFont,
                new Rectangle(titleX, titleY, brandW, titleH),
                _theme.TextPrimary,
                TextFormatFlags.Left |
                TextFormatFlags.VerticalCenter |
                TextFormatFlags.SingleLine |
                TextFormatFlags.EndEllipsis |
                TextFormatFlags.NoPrefix);

            int subY = titleY + titleH;
            int subH = Math.Max(S(12, s), topRowH - subY - S(3, s));
            TextRenderer.DrawText(
                g,
                _subtitle,
                _subFont,
                new Rectangle(titleX, subY, brandW, subH),
                _theme.TextMuted,
                TextFormatFlags.Left |
                TextFormatFlags.VerticalCenter |
                TextFormatFlags.SingleLine |
                TextFormatFlags.EndEllipsis |
                TextFormatFlags.NoPrefix);

            if (_statusBounds.Width > 0 && _statusBounds.Height > 0 && !string.IsNullOrEmpty(_statusText))
            {
                var pill = new RectangleF(
                    _statusBounds.X + 0.5f,
                    _statusBounds.Y + 0.5f,
                    Math.Max(2f, _statusBounds.Width - 1f),
                    Math.Max(2f, _statusBounds.Height - 1f));
                StudioUi.FillPill(
                    g,
                    pill,
                    UiTheme.Blend(_theme.CardBack, _statusColor, 0.18),
                    Color.FromArgb(150, _statusColor));

                float dot = Math.Max(4f, 6f * s);
                float dotX = pill.X + S(8, s);
                float dotY = pill.Y + (pill.Height - dot) * 0.5f;
                using (var dotBrush = new SolidBrush(_statusColor))
                {
                    g.FillEllipse(dotBrush, dotX, dotY, dot, dot);
                }

                var textRect = new Rectangle(
                    (int)Math.Round(dotX + dot + S(4, s)),
                    (int)Math.Round(pill.Y),
                    Math.Max(6, (int)Math.Round(pill.Right - (dotX + dot + S(7, s)))),
                    (int)Math.Round(pill.Height));
                TextRenderer.DrawText(
                    g,
                    _statusText,
                    _fonts.SmallBold,
                    textRect,
                    _statusColor,
                    TextFormatFlags.Left |
                    TextFormatFlags.VerticalCenter |
                    TextFormatFlags.SingleLine |
                    TextFormatFlags.EndEllipsis |
                    TextFormatFlags.NoPrefix);
            }
        }
    }

    /// <summary>
    /// Compact inline banner for connection or local errors.
    /// </summary>
    private sealed class StudioBanner : Control
    {
        private readonly UiTheme _theme;
        private readonly UiFontSet _fonts;
        private string _message = string.Empty;

        public StudioBanner(UiTheme theme, UiFontSet fonts)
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
            TabStop = false;
        }

        public string Message
        {
            get => _message;
            set
            {
                string next = value ?? string.Empty;
                if (!string.Equals(_message, next, StringComparison.Ordinal))
                {
                    _message = next;
                    Invalidate();
                }
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(_theme.BaseBack);

            float s = DeviceDpi / 96f;
            var rect = new RectangleF(0.5f, 0.5f, Math.Max(2f, Width - 1.5f), Math.Max(2f, Height - 1.5f));
            StudioUi.FillRoundedCard(g, rect, _theme.DangerSoft, _theme.DangerRed, 4f * s);

            int iconW = Math.Max(10, StudioUi.S(16, s));
            TextRenderer.DrawText(
                g,
                "!",
                _fonts.SmallBold,
                new Rectangle(StudioUi.S(6, s), 0, iconW, Height),
                _theme.DangerRed,
                TextFormatFlags.HorizontalCenter |
                TextFormatFlags.VerticalCenter |
                TextFormatFlags.SingleLine |
                TextFormatFlags.NoPrefix);

            var textRect = new Rectangle(
                StudioUi.S(6, s) + iconW + StudioUi.S(2, s),
                0,
                Math.Max(10, Width - iconW - StudioUi.S(20, s)),
                Height);
            TextRenderer.DrawText(
                g,
                _message,
                _fonts.Small,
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
