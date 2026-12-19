using System.Drawing;
using System.Globalization;
using System.Windows.Forms;

namespace SuperDecoder;

// Minimal bilingual control panel: connection/drop status, stream start/stop and app launch.
internal sealed class BridgePanel : UserControl
{
    private const int PollIntervalMs = 150;

    private enum Language { En, Zh }
    private enum Notice { None, AppMissing, LaunchFailed, TvRateUnsupported }

    private readonly BridgeServer server;
    private readonly Func<(long Frequency, string Detector)> readTuning;
    private readonly BridgeServer? tvServer;
    private readonly Func<long>? readCenterFrequency;
    private readonly Func<bool>? tvRateUnsupported;
    private readonly System.Windows.Forms.Timer timer = new() { Interval = PollIntervalMs };
    private readonly Label titleLabel = new();
    private readonly Label statusLabel = new();
    private readonly Label dropsLabel = new();
    private readonly Label noticeLabel = new();
    private readonly Button startButton = new();
    private readonly Button stopButton = new();
    private readonly Button launchButton = new();
    private readonly Button languageButton = new();
    private readonly Font boldFont;

    private Language language;
    private Notice notice;
    private bool lastConnected;
    private bool lastTvConnected;
    private long lastDrops = -1;
    private bool lastAllRunning;
    private bool lastAnyRunning;
    private bool inTick;

    public BridgePanel(
        BridgeServer server,
        Func<(long Frequency, string Detector)> readTuning,
        BridgeServer? tvServer = null,
        Func<long>? readCenterFrequency = null,
        Func<bool>? tvRateUnsupported = null)
    {
        this.server = server ?? throw new ArgumentNullException(nameof(server));
        this.readTuning = readTuning ?? throw new ArgumentNullException(nameof(readTuning));
        this.tvServer = tvServer;
        this.readCenterFrequency = readCenterFrequency;
        this.tvRateUnsupported = tvRateUnsupported;
        language = DetectLanguage();

        AutoScaleMode = AutoScaleMode.Dpi;
        Size = new Size(300, 190);
        MinimumSize = new Size(230, 170);
        boldFont = new Font(Font, FontStyle.Bold);

        BuildLayout();
        titleLabel.Font = boldFont;
        statusLabel.Font = boldFont;
        ApplyLanguage();

        timer.Tick += OnTimerTick;
        timer.Start();
    }

    internal void LaunchApp()
    {
        notice = BridgeAppLauncher.Launch() switch
        {
            LaunchResult.Started or LaunchResult.Debounced => Notice.None,
            LaunchResult.Missing => Notice.AppMissing,
            _ => Notice.LaunchFailed,
        };
        UpdateNotice();
        RefreshState(force: true);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            timer.Stop();
            timer.Tick -= OnTimerTick;
            timer.Dispose();
            boldFont.Dispose();
        }
        base.Dispose(disposing);
    }

    private void BuildLayout()
    {
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 5,
            Padding = new Padding(10, 8, 10, 8),
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var header = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            ColumnCount = 2,
            RowCount = 1,
            Margin = new Padding(0, 0, 0, 6),
        };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        titleLabel.AutoSize = true;
        titleLabel.Anchor = AnchorStyles.Left;
        titleLabel.BackColor = Color.Transparent;
        titleLabel.TextAlign = ContentAlignment.MiddleLeft;

        languageButton.AutoSize = true;
        languageButton.MinimumSize = new Size(44, 24);
        languageButton.Margin = new Padding(4, 0, 0, 0);
        languageButton.Click += (_, _) => ToggleLanguage();

        header.Controls.Add(titleLabel, 0, 0);
        header.Controls.Add(languageButton, 1, 0);

        statusLabel.AutoSize = true;
        statusLabel.BackColor = Color.Transparent;
        statusLabel.Margin = new Padding(0, 0, 0, 2);
        dropsLabel.AutoSize = true;
        dropsLabel.BackColor = Color.Transparent;
        dropsLabel.Margin = new Padding(0, 0, 0, 4);

        noticeLabel.AutoSize = false;
        noticeLabel.Dock = DockStyle.Fill;
        noticeLabel.AutoEllipsis = true;
        noticeLabel.BackColor = Color.Transparent;
        noticeLabel.TextAlign = ContentAlignment.MiddleLeft;
        noticeLabel.Margin = new Padding(0, 0, 0, 4);

        var buttons = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            ColumnCount = 3,
            RowCount = 1,
            Margin = new Padding(0, 6, 0, 0),
        };
        buttons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33f));
        buttons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33f));
        buttons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.34f));
        buttons.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        ConfigureButton(startButton, 0);
        ConfigureButton(stopButton, 1);
        ConfigureButton(launchButton, 2);
        startButton.Click += (_, _) => { server.Start(); tvServer?.Start(); RefreshState(force: true); };
        stopButton.Click += (_, _) => { server.Stop(); tvServer?.Stop(); RefreshState(force: true); };
        launchButton.Click += (_, _) => LaunchApp();

        buttons.Controls.Add(startButton, 0, 0);
        buttons.Controls.Add(stopButton, 1, 0);
        buttons.Controls.Add(launchButton, 2, 0);

        root.Controls.Add(header, 0, 0);
        root.Controls.Add(statusLabel, 0, 1);
        root.Controls.Add(dropsLabel, 0, 2);
        root.Controls.Add(noticeLabel, 0, 3);
        root.Controls.Add(buttons, 0, 4);
        Controls.Add(root);
    }

    private static void ConfigureButton(Button button, int column)
    {
        button.Dock = DockStyle.Fill;
        button.AutoSize = true;
        button.Margin = new Padding(column == 0 ? 0 : 4, 0, 0, 0);
    }

    private static Language DetectLanguage()
    {
        try
        {
            return CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase)
                ? Language.Zh
                : Language.En;
        }
        catch
        {
            return Language.En;
        }
    }

    private string Pick(string en, string zh) => language == Language.Zh ? zh : en;

    private void ToggleLanguage()
    {
        language = language == Language.En ? Language.Zh : Language.En;
        ApplyLanguage();
    }

    private void ApplyLanguage()
    {
        // Keep the installed plug-in name exact in both languages; the app stays Super Decoder.
        titleLabel.Text = "Super Decoder Connector";
        languageButton.Text = language == Language.En ? "中文" : "EN";
        startButton.Text = Pick("Start", "开始");
        stopButton.Text = Pick("Stop", "停止");
        launchButton.Text = Pick("Launch App", "启动应用");
        UpdateNotice();
        RefreshState(force: true);
    }

    private void UpdateNotice()
    {
        noticeLabel.Text = notice switch
        {
            Notice.AppMissing => Pick("SuperDecoder.exe was not found in the App folder.", "App 文件夹中未找到 SuperDecoder.exe。"),
            Notice.LaunchFailed => Pick("Unable to launch SuperDecoder.exe.", "无法启动 SuperDecoder.exe。"),
            Notice.TvRateUnsupported => Pick("TV wideband requires 1–12 MS/s IQ rate.", "电视宽带需要 1–12 MS/s 的 IQ 采样率。"),
            _ => string.Empty,
        };
    }

    private void RefreshState(bool force)
    {
        if (IsDisposed || Disposing) return;

        bool audioConnected = server.Connected;
        bool tvConnected = tvServer?.Connected == true;
        if (force || audioConnected != lastConnected || tvConnected != lastTvConnected)
        {
            lastConnected = audioConnected;
            lastTvConnected = tvConnected;
            string detail = (audioConnected, tvConnected) switch
            {
                (true, true) => Pick("Connected (Audio + TV)", "已连接 (音频 + 电视)"),
                (true, false) => tvServer != null ? Pick("Connected (Audio)", "已连接 (音频)") : Pick("Connected", "已连接"),
                (false, true) => Pick("Connected (TV Wideband)", "已连接 (电视宽带)"),
                _ => Pick("Not connected", "未连接"),
            };
            statusLabel.Text = Pick("Status: ", "状态: ") + detail;
        }

        if (tvConnected && tvRateUnsupported?.Invoke() == true)
        {
            if (notice == Notice.None)
            {
                notice = Notice.TvRateUnsupported;
                UpdateNotice();
            }
        }
        else if (notice == Notice.TvRateUnsupported)
        {
            notice = Notice.None;
            UpdateNotice();
        }

        long dropCount = server.Drops + (tvServer?.Drops ?? 0);
        if (force || dropCount != lastDrops)
        {
            lastDrops = dropCount;
            dropsLabel.Text = Pick("Dropped: ", "丢帧: ") + dropCount.ToString("N0", CultureInfo.InvariantCulture);
        }

        bool allRunning = server.IsRunning && (tvServer == null || tvServer.IsRunning);
        bool anyRunning = server.IsRunning || (tvServer?.IsRunning == true);
        if (force || allRunning != lastAllRunning || anyRunning != lastAnyRunning)
        {
            lastAllRunning = allRunning;
            lastAnyRunning = anyRunning;
            startButton.Enabled = !allRunning;
            stopButton.Enabled = anyRunning;
        }
    }

    private void OnTimerTick(object? sender, EventArgs e)
    {
        if (IsDisposed || Disposing || inTick) return;
        inTick = true;
        try
        {
            try
            {
                var (frequency, detector) = readTuning();
                server.SetTuning(frequency, detector ?? string.Empty);
            }
            catch
            {
                // The host may be tearing down; keep the status UI alive.
            }

            if (tvServer != null && readCenterFrequency != null)
            {
                try
                {
                    tvServer.SetTuning(readCenterFrequency(), BridgeProtocol.TvDetector);
                }
                catch
                {
                    // The host may be tearing down; keep the status UI alive.
                }
            }
            RefreshState(force: false);
        }
        finally
        {
            inTick = false;
        }
    }
}
