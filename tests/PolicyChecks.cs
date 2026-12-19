using System.Reflection;
using System.Windows.Forms;
using SuperDecoder;

internal static class PolicyChecks
{
    private static readonly Mode[] BlockedModes =
    [
        Mode.Ft8,
        Mode.Ft4,
        Mode.AnalogTv,
        Mode.Tv625,
        Mode.Tv525,
        Mode.LiveDigitalTv,
        Mode.Auto,
        Mode.SstvAuto,
        Mode.FaxAuto,
        Mode.RttyAuto,
        Mode.BpskAuto
    ];

    private static readonly Mode[] TvModes =
    [
        Mode.AnalogTv,
        Mode.Tv625,
        Mode.Tv525
    ];

    public static void Run(Action<bool, string> check)
    {
        ArgumentNullException.ThrowIfNull(check);

        AudioClip clip = CreateAudioClip();
        int[] imagePixels = CreatePatternPixels(160, 80);

        ModeAndSnapshotChecks(check, clip, imagePixels);
        TuningChangeMonitorChecks(check, clip, imagePixels);
        CardsAndTemplateChecks(check, clip, imagePixels);
        UiPolicyChecks(check, clip, imagePixels);
        StorageAndTuningSanitizeChecks(check);
    }

    private static AudioClip CreateAudioClip()
    {
        var history = new AudioHistory(10);
        float[] samples = new float[2400];
        for (int i = 0; i < samples.Length; i++)
        {
            samples[i] = MathF.Sin(2f * MathF.PI * 1000f * i / AudioHistory.Rate) * 0.4f;
        }

        history.Append(samples);
        return history.Capture()!;
    }

    private static int[] CreatePatternPixels(int width, int height)
    {
        int[] pixels = new int[width * height];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int gray = ((x / 8 + y / 8) & 1) == 0 ? 32 : 224;
                pixels[y * width + x] = unchecked((int)(0xFF000000u | ((uint)gray * 0x010101u)));
            }
        }

        return pixels;
    }

    private static Snapshot SpoofedFull(Mode mode, AudioClip clip, int[] pixels, long hz = 14074000, string detector = "USB") =>
        new(
            Frequency: hz,
            Detector: detector,
            Source: "SDR#",
            Mode: mode,
            Confidence: 0.99,
            Text: "CQ DX DE W1AW FN31\r\n测试信号 / TEST SIGNAL",
            Argb: pixels,
            Width: 160,
            Height: 80,
            Drops: 0,
            Level: 0.5,
            Progress: 1.0,
            Error: null,
            Importing: false,
            Running: true,
            Wave: [0f, 0.25f, -0.25f, 0f])
        {
            Audio = clip,
            ImageRevision = 1
        };

    private static Snapshot SpoofedTextOnly(Mode mode, AudioClip clip) =>
        new(
            Frequency: 14074000,
            Detector: "USB",
            Source: "SDR#",
            Mode: mode,
            Confidence: 0.99,
            Text: "CQ TEST DE K1ABC",
            Argb: null,
            Width: 0,
            Height: 0,
            Drops: 0,
            Level: 0.4,
            Progress: 1.0,
            Error: null,
            Importing: false,
            Running: true,
            Wave: [])
        {
            Audio = clip
        };

    private static Snapshot SpoofedImageOnly(Mode mode, AudioClip clip, int[] pixels) =>
        new(
            Frequency: 439250000,
            Detector: "RAW",
            Source: "SDR#",
            Mode: mode,
            Confidence: 0.99,
            Text: string.Empty,
            Argb: pixels,
            Width: 160,
            Height: 80,
            Drops: 0,
            Level: 0.6,
            Progress: 1.0,
            Error: null,
            Importing: false,
            Running: true,
            Wave: [])
        {
            Audio = clip,
            ImageRevision = 2
        };

    private static Snapshot ValidTextSnapshot(AudioClip clip, Mode mode = Mode.Rtty45, long hz = 14080000, string detector = "USB") =>
        new(
            Frequency: hz,
            Detector: detector,
            Source: "SDR#",
            Mode: mode,
            Confidence: 0.95,
            Text: "CQ CQ DE TEST 73\r\n接收测试 / NORMAL TEXT CARD",
            Argb: null,
            Width: 0,
            Height: 0,
            Drops: 0,
            Level: 0.45,
            Progress: 1.0,
            Error: null,
            Importing: false,
            Running: true,
            Wave: [])
        {
            Audio = clip
        };

    private static Snapshot ValidFaxSnapshot(AudioClip clip, int[] pixels, Mode mode = Mode.Fax120, long hz = 12786000, string detector = "USB") =>
        new(
            Frequency: hz,
            Detector: detector,
            Source: "SDR#",
            Mode: mode,
            Confidence: 0.94,
            Text: string.Empty,
            Argb: pixels,
            Width: 160,
            Height: 80,
            Drops: 0,
            Level: 0.55,
            Progress: 1.0,
            Error: null,
            Importing: false,
            Running: true,
            Wave: [])
        {
            Audio = clip,
            ImageRevision = 3
        };

    private static void ModeAndSnapshotChecks(Action<bool, string> check, AudioClip clip, int[] pixels)
    {
        Mode[] expectedNewModes =
        [
            Mode.SstvAuto, Mode.FaxAuto, Mode.RttyAuto, Mode.BpskAuto,
            Mode.Bpsk125, Mode.Bpsk250, Mode.Navtex,
            Mode.Ft8, Mode.Ft4, Mode.AnalogTv, Mode.Tv625, Mode.Tv525
        ];
        bool allDefined = expectedNewModes.All(Enum.IsDefined);
        bool newModesAreTextCards = ModeRules.IsCardMode(Mode.Bpsk125) &&
                                    ModeRules.IsCardMode(Mode.Bpsk250) &&
                                    ModeRules.IsCardMode(Mode.Navtex) &&
                                    UiStrings.IsTextMode(Mode.Navtex) &&
                                    UiStrings.GetModeFamily(Mode.Navtex) == ModeFamily.Navtex &&
                                    UiStrings.GetFamilyModes(ModeFamily.Bpsk).Contains(Mode.Bpsk125) &&
                                    UiStrings.GetFamilyModes(ModeFamily.Bpsk).Contains(Mode.Bpsk250);
        bool tvExact = Enum.GetValues<Mode>().Where(ModeRules.IsTv).SequenceEqual(TvModes);
        bool familyExact = Enum.GetValues<Mode>().Where(ModeRules.IsFamily)
            .SequenceEqual([Mode.SstvAuto, Mode.FaxAuto, Mode.RttyAuto, Mode.BpskAuto]);
        bool blockedNotCard = BlockedModes.All(m => !ModeRules.IsCardMode(m));
        bool resultsMapping =
            ModeRules.ForResults(Mode.SstvAuto) == Mode.Auto &&
            ModeRules.ForResults(Mode.FaxAuto) == Mode.Auto &&
            ModeRules.ForResults(Mode.RttyAuto) == Mode.Auto &&
            ModeRules.ForResults(Mode.BpskAuto) == Mode.Auto &&
            ModeRules.ForResults(Mode.Ft8) == Mode.Ft8 &&
            ModeRules.ForResults(Mode.AnalogTv) == Mode.AnalogTv;
        check(allDefined && newModesAreTextCards && tvExact && familyExact && blockedNotCard && resultsMapping,
            "模式规则与新枚举值准确分类 TV/族自动/禁存模式，NAVTEX 与 BPSK125/250 可存文本卡 / ModeRules classifies new modes and NAVTEX/BPSK125/250 text cards");

        bool allRejected = true;
        foreach (Mode mode in BlockedModes)
        {
            bool fullCanSave = SpoofedFull(mode, clip, pixels).CanSave;
            bool textCanSave = SpoofedTextOnly(mode, clip).CanSave;
            bool imageCanSave = SpoofedImageOnly(mode, clip, pixels).CanSave;
            if (fullCanSave || textCanSave || imageCanSave)
            {
                allRejected = false;
                check(false, $"Snapshot.CanSave 未拒绝伪造非空快照 / did not reject spoofed {mode}");
            }
        }

        check(allRejected,
            "Snapshot.CanSave 拒绝全部 FT8/FT4/TV 及自动模式（含伪造非空快照）/ Snapshot.CanSave rejects all FT8, FT4, TV and auto modes including spoofed nonempty snapshots");

        Snapshot validText = ValidTextSnapshot(clip, Mode.CW);
        Snapshot validFax = ValidFaxSnapshot(clip, pixels, Mode.Fax120);
        Snapshot validSstv = ValidFaxSnapshot(clip, pixels, Mode.Martin1);
        Snapshot emptyText = validText with { Text = "   " };
        Snapshot emptyFax = validFax with { Argb = null, Width = 0, Height = 0 };
        check(validText.CanSave && validFax.CanSave && validSstv.CanSave && !emptyText.CanSave && !emptyFax.CanSave,
            "Snapshot.CanSave 允许有效文本/传真/SSTV 且拒绝空内容 / Snapshot.CanSave allows valid text, fax and SSTV while rejecting empty payloads");
    }

    private static void TuningChangeMonitorChecks(Action<bool, string> check, AudioClip clip, int[] pixels)
    {
        bool allBlockedSilent = true;
        foreach (Mode mode in BlockedModes)
        {
            var monitor = new TuningChangeMonitor();
            Snapshot first = SpoofedFull(mode, clip, pixels, hz: 14074000, detector: "USB");
            TuningChangeNotice? firstNotice = monitor.Observe(first);
            int pendingAfterFirst = monitor.PendingCount;
            Snapshot retuned = SpoofedFull(mode, clip, pixels, hz: 14080000, detector: "LSB");
            TuningChangeNotice? retuneNotice = monitor.Observe(retuned);
            if (firstNotice is not null || pendingAfterFirst != 0 || retuneNotice is not null || monitor.PendingCount != 0)
            {
                allBlockedSilent = false;
                check(false, $"TuningChangeMonitor 未拒绝伪造快照 / did not ignore spoofed {mode}");
            }
        }

        check(allBlockedSilent,
            "TuningChangeMonitor 拒绝全部 FT8/FT4/TV 伪造非空快照 / TuningChangeMonitor rejects all FT8, FT4 and TV spoofed snapshots");

        var textMonitor = new TuningChangeMonitor();
        textMonitor.Observe(ValidTextSnapshot(clip, Mode.CW, hz: 7025000, detector: "CW"));
        bool textPending = textMonitor.PendingCount == 1;
        TuningChangeNotice? textNotice = textMonitor.Observe(ValidTextSnapshot(clip, Mode.CW, hz: 7030000, detector: "USB") with { Text = "" });

        var faxMonitor = new TuningChangeMonitor();
        faxMonitor.Observe(ValidFaxSnapshot(clip, pixels, Mode.Fax120, hz: 12786000, detector: "USB"));
        bool faxPending = faxMonitor.PendingCount == 1;
        TuningChangeNotice? faxNotice = faxMonitor.Observe(ValidFaxSnapshot(clip, pixels, Mode.Fax120, hz: 12790000, detector: "LSB") with { Argb = null, Width = 0, Height = 0 });

        check(textPending && textNotice is { OldFrequency: 7025000, NewFrequency: 7030000, PreviousMode: Mode.CW } &&
              faxPending && faxNotice is { OldFrequency: 12786000, NewFrequency: 12790000, PreviousMode: Mode.Fax120 },
            "TuningChangeMonitor 仍正常提示有效文本与传真调谐变更 / TuningChangeMonitor still prompts for valid text and fax retunes");
    }

    private static void CardsAndTemplateChecks(Action<bool, string> check, AudioClip clip, int[] pixels)
    {
        string root = Directory.CreateTempSubdirectory("superdecoder-policy-cards-").FullName;
        try
        {
            string blockedDir = Directory.CreateDirectory(Path.Combine(root, "blocked")).FullName;
            int expectedThrows = 0;
            int actualThrows = 0;
            CardFormat[] formats = Enum.GetValues<CardFormat>();

            foreach (Mode mode in BlockedModes)
            {
                Snapshot[] spoofed =
                [
                    SpoofedFull(mode, clip, pixels),
                    SpoofedTextOnly(mode, clip),
                    SpoofedImageOnly(mode, clip, pixels)
                ];

                foreach (Snapshot snap in spoofed)
                {
                    foreach (CardFormat format in formats)
                    {
                        expectedThrows++;
                        try
                        {
                            Cards.Save(blockedDir, snap, "spoofed", format, CardTemplate.Studio);
                        }
                        catch (InvalidOperationException)
                        {
                            actualThrows++;
                        }
                    }
                }
            }

            bool noLeakedFiles = Directory.GetFileSystemEntries(blockedDir).Length == 0;
            check(actualThrows == expectedThrows && noLeakedFiles,
                $"Cards.Save 拒绝全部 FT8/FT4/TV 伪造非空快照且无残留文件 / Cards.Save rejects all blocked spoofed snapshots with no files ({actualThrows}/{expectedThrows})");

            CardTemplate[] templates = Enum.GetValues<CardTemplate>();
            check(templates.Length == 6,
                $"卡片模板数量保持 6 套 / Six card templates remain available (count={templates.Length})");

            string textDir = Directory.CreateDirectory(Path.Combine(root, "text")).FullName;
            string faxDir = Directory.CreateDirectory(Path.Combine(root, "fax")).FullName;
            Snapshot normalText = ValidTextSnapshot(clip, Mode.Rtty45);
            Snapshot normalFax = ValidFaxSnapshot(clip, pixels, Mode.Fax120);
            var textBgColors = new HashSet<int>();
            var faxBgColors = new HashSet<int>();

            foreach (CardTemplate template in templates)
            {
                string textHtmlPath = Cards.Save(textDir, normalText, "<script>note</script>", CardFormat.Html, template);
                string textHtml = File.ReadAllText(textHtmlPath);
                string textBundle = Cards.Save(textDir, normalText, "<note>", CardFormat.HtmlWithAudio, template);
                string textBundleHtml = File.ReadAllText(Path.Combine(textBundle, "index.html"));
                string textWav = Path.Combine(textBundle, "audio.wav");
                string textPngPath = Cards.Save(textDir, normalText, "ignored", CardFormat.Png, template);
                using var textBitmap = new Bitmap(textPngPath);
                textBgColors.Add(textBitmap.GetPixel(28, 28).ToArgb());

                bool textOk =
                    textHtml.Contains("NORMAL TEXT CARD", StringComparison.Ordinal) &&
                    textHtml.Contains("&lt;script&gt;note&lt;/script&gt;", StringComparison.Ordinal) &&
                    !textHtml.Contains("<script>", StringComparison.Ordinal) &&
                    !textHtml.Contains("data:image/png", StringComparison.Ordinal) &&
                    textBundleHtml.Contains("src=\"audio.wav\"", StringComparison.Ordinal) &&
                    File.Exists(textWav) && new FileInfo(textWav).Length > 44 &&
                    textBitmap.Width >= 1024 && textBitmap.Height > 200;

                string faxHtmlPath = Cards.Save(faxDir, normalFax, "<fax-note>", CardFormat.Html, template);
                string faxHtml = File.ReadAllText(faxHtmlPath);
                string faxBundle = Cards.Save(faxDir, normalFax, "<fax-note>", CardFormat.HtmlWithAudio, template);
                string faxBundleHtml = File.ReadAllText(Path.Combine(faxBundle, "index.html"));
                string faxWav = Path.Combine(faxBundle, "audio.wav");
                string faxPngPath = Cards.Save(faxDir, normalFax, "ignored", CardFormat.Png, template);
                using var faxBitmap = new Bitmap(faxPngPath);
                faxBgColors.Add(faxBitmap.GetPixel(28, 28).ToArgb());

                bool faxOk =
                    faxHtml.Contains("data:image/png;base64,", StringComparison.Ordinal) &&
                    faxHtml.Contains("HF Fax 120 LPM", StringComparison.Ordinal) &&
                    faxHtml.Contains("&lt;fax-note&gt;", StringComparison.Ordinal) &&
                    faxBundleHtml.Contains("data:image/png;base64,", StringComparison.Ordinal) &&
                    faxBundleHtml.Contains("src=\"audio.wav\"", StringComparison.Ordinal) &&
                    File.Exists(faxWav) && new FileInfo(faxWav).Length > 44 &&
                    faxBitmap.Width >= 1024 && faxBitmap.Height > 200;

                check(textOk && faxOk,
                    $"模板 {template} 对常规文本与传真三种导出格式均有效 / Template {template} valid for normal text and fax across all formats");
            }

            check(textBgColors.Count == templates.Length && faxBgColors.Count == templates.Length,
                "全部 6 套模板渲染背景色互不相同 / All six templates render distinct backgrounds for text and fax");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static void UiPolicyChecks(Action<bool, string> check, AudioClip clip, int[] pixels)
    {
        check(!UiStrings.SelectableModes.Contains(Mode.LiveDigitalTv),
            "UI 可选模式列表排除 LiveDigitalTv / UiStrings.SelectableModes excludes LiveDigitalTv");

        var stub = new PolicyStubReceiver(SignalScopeControl.CreateEmptySnapshot());
        using (var panel = new DecoderPanel(stub, UiLanguage.En))
        {
            StopTimers(panel);
            panel.CreateControl();
            foreach (Control child in panel.Controls) child.CreateControl();

            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            Control? saveButton = typeof(DecoderPanel).GetField("_saveButton", flags)?.GetValue(panel) as Control;
            MethodInfo? renderMethod = typeof(DecoderPanel).GetMethod("RenderSnapshot", flags, binder: null, [typeof(Snapshot), typeof(bool)], modifiers: null);
            MethodInfo? saveClickMethod = typeof(DecoderPanel).GetMethod("OnSaveClicked", flags);

            bool uiBlockedAll = saveButton is not null && renderMethod is not null && saveClickMethod is not null;
            if (uiBlockedAll)
            {
                foreach (Mode mode in BlockedModes)
                {
                    Snapshot spoofed = SpoofedFull(mode, clip, pixels);
                    stub.Current = spoofed;
                    renderMethod!.Invoke(panel, [spoofed, true]);
                    if (saveButton!.Enabled)
                    {
                        uiBlockedAll = false;
                        check(false, $"UI 保存按钮未禁用 / DecoderPanel save button enabled for spoofed {mode}");
                    }

                    saveClickMethod!.Invoke(panel, [panel, EventArgs.Empty]);
                }

                Application.DoEvents();
                if (stub.SaveCalls != 0)
                {
                    uiBlockedAll = false;
                }
            }

            check(uiBlockedAll,
                "DecoderPanel 禁用保存按钮并拦截 FT8/FT4/TV 伪造非空快照保存 / DecoderPanel disables Save and blocks spoofed FT8, FT4 and TV snapshots");

            bool validEnabled = false;
            if (saveButton is not null && renderMethod is not null)
            {
                Snapshot validText = ValidTextSnapshot(clip, Mode.CW);
                stub.Current = validText;
                renderMethod.Invoke(panel, [validText, true]);
                bool textEnabled = saveButton.Enabled;

                Snapshot validFax = ValidFaxSnapshot(clip, pixels, Mode.Fax120);
                stub.Current = validFax;
                renderMethod.Invoke(panel, [validFax, true]);
                bool faxEnabled = saveButton.Enabled;

                validEnabled = textEnabled && faxEnabled;
            }

            check(validEnabled,
                "DecoderPanel 对有效文本与传真快照启用保存按钮 / DecoderPanel enables Save for valid text and fax snapshots");
        }

        var lockStub = new PolicyStubReceiver(SignalScopeControl.CreateEmptySnapshot());
        using (var panel = new DecoderPanel(lockStub, UiLanguage.En))
        {
            StopTimers(panel);
            panel.CreateControl();
            foreach (Control child in panel.Controls) child.CreateControl();

            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            Control? lockButton = typeof(DecoderPanel).GetField("_lockModeButton", flags)?.GetValue(panel) as Control;
            ComboBox? categoryCombo = typeof(DecoderPanel).GetField("_categoryCombo", flags)?.GetValue(panel) as ComboBox;
            ComboBox? variantCombo = typeof(DecoderPanel).GetField("_variantCombo", flags)?.GetValue(panel) as ComboBox;
            MethodInfo? renderMethod = typeof(DecoderPanel).GetMethod("RenderSnapshot", flags, binder: null, [typeof(Snapshot), typeof(bool)], modifiers: null);
            MethodInfo? lockClick = typeof(DecoderPanel).GetMethod("OnLockDetectedModeClicked", flags);

            bool globalLockOk = lockButton is not null && categoryCombo is not null && variantCombo is not null &&
                                renderMethod is not null && lockClick is not null;
            if (globalLockOk)
            {
                Snapshot searching = SpoofedFull(Mode.Auto, clip, pixels) with { Text = string.Empty };
                lockStub.Current = searching;
                renderMethod!.Invoke(panel, [searching, true]);
                bool hiddenBeforeDetection = !lockButton!.Visible;

                Snapshot detected = SpoofedTextOnly(Mode.Bpsk125, clip);
                lockStub.Current = detected;
                renderMethod.Invoke(panel, [detected, true]);
                bool shownWithDetectedName = lockButton.Visible && lockButton.Enabled &&
                                             lockButton.Text.Contains("BPSK125", StringComparison.Ordinal);
                int beforeCalls = lockStub.SetOptionsCalls;

                lockClick!.Invoke(panel, [panel, EventArgs.Empty]);
                Application.DoEvents();

                bool jumped = lockStub.LastMode == Mode.Bpsk125 &&
                              lockStub.LastQuality == Quality.Balanced &&
                              lockStub.SetOptionsCalls == beforeCalls + 1 &&
                              categoryCombo!.Text.Contains("BPSK", StringComparison.Ordinal) &&
                              variantCombo!.Text.Contains("BPSK125", StringComparison.Ordinal) &&
                              !lockButton.Visible;

                globalLockOk = hiddenBeforeDetection && shownWithDetectedName && jumped;
            }

            check(globalLockOk,
                "DecoderPanel 自动识别后显示锁定按钮并跳转到识别模式 (Auto → BPSK125) / DecoderPanel shows lock button and jumps to detected mode");
        }

        var familyStub = new PolicyStubReceiver(SignalScopeControl.CreateEmptySnapshot());
        using (var panel = new DecoderPanel(familyStub, UiLanguage.En))
        {
            StopTimers(panel);
            panel.CreateControl();
            foreach (Control child in panel.Controls) child.CreateControl();

            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            ComboBox? categoryCombo = typeof(DecoderPanel).GetField("_categoryCombo", flags)?.GetValue(panel) as ComboBox;
            Control? lockButton = typeof(DecoderPanel).GetField("_lockModeButton", flags)?.GetValue(panel) as Control;
            MethodInfo? renderMethod = typeof(DecoderPanel).GetMethod("RenderSnapshot", flags, binder: null, [typeof(Snapshot), typeof(bool)], modifiers: null);
            MethodInfo? lockClick = typeof(DecoderPanel).GetMethod("OnLockDetectedModeClicked", flags);
            bool familyLockOk = categoryCombo is not null && lockButton is not null &&
                                renderMethod is not null && lockClick is not null;
            if (familyLockOk)
            {
                for (int i = 0; i < categoryCombo!.Items.Count; i++)
                {
                    if (categoryCombo.Items[i]?.ToString()?.Contains("BPSK", StringComparison.Ordinal) == true)
                    {
                        categoryCombo.SelectedIndex = i;
                        break;
                    }
                }

                Application.DoEvents();
                Snapshot detected = SpoofedTextOnly(Mode.Bpsk250, clip);
                familyStub.Current = detected;
                renderMethod!.Invoke(panel, [detected, true]);
                bool shown = lockButton!.Visible && lockButton.Text.Contains("BPSK250", StringComparison.Ordinal);
                lockClick!.Invoke(panel, [panel, EventArgs.Empty]);
                Application.DoEvents();
                familyLockOk = shown && familyStub.LastMode == Mode.Bpsk250 &&
                               familyStub.LastQuality == Quality.Balanced && !lockButton.Visible;
            }

            check(familyLockOk,
                "DecoderPanel 族自动识别后锁定按钮跳转到具体子模式 (BPSK Auto → BPSK250) / DecoderPanel family-auto lock button jumps to concrete mode");
        }

        using (var fonts = new UiFontSet())
        using (var viewer = new LiveViewerControl(StudioUi.CreateDarkTheme(), fonts, UiLanguage.En))
        {
            viewer.Size = new Size(800, 500);
            viewer.CreateControl();

            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            Control? quickCropBtn = typeof(LiveViewerControl).GetField("_quickCropButton", flags)?.GetValue(viewer) as Control;
            Control? quickAlignBtn = typeof(LiveViewerControl).GetField("_quickAlignButton", flags)?.GetValue(viewer) as Control;

            bool tvToolsHidden = quickCropBtn is not null && quickAlignBtn is not null;
            if (tvToolsHidden)
            {
                foreach (Mode tvMode in TvModes)
                {
                    viewer.UpdateSnapshot(SpoofedImageOnly(tvMode, clip, pixels));
                    if (quickCropBtn!.Visible || quickAlignBtn!.Visible)
                    {
                        tvToolsHidden = false;
                    }
                }
            }

            viewer.UpdateSnapshot(ValidFaxSnapshot(clip, pixels, Mode.Fax120));
            bool faxToolsVisible = quickCropBtn is { Visible: true, Enabled: true } &&
                                   quickAlignBtn is { Visible: true, Enabled: true };

            check(tvToolsHidden && faxToolsVisible,
                "LiveViewerControl 在 TV 模式隐藏裁剪/对齐工具并在传真模式启用 / LiveViewerControl hides crop/align in TV modes and enables them for Fax");
        }

        using (var fonts = new UiFontSet())
        using (var dialog = new AdvancedSettingsDialog(
            StudioUi.CreateDarkTheme(),
            fonts,
            UiLanguage.ZhHans,
            new Tuning { ImmediateImage = false, TvFm = true, TvInvert = true }))
        {
            dialog.CreateControl();
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            CheckBox? immCheck = typeof(AdvancedSettingsDialog).GetField("_immediateImageCheck", flags)?.GetValue(dialog) as CheckBox;
            CheckBox? tvFmCheck = typeof(AdvancedSettingsDialog).GetField("_tvFmCheck", flags)?.GetValue(dialog) as CheckBox;
            CheckBox? tvInvCheck = typeof(AdvancedSettingsDialog).GetField("_tvInvertCheck", flags)?.GetValue(dialog) as CheckBox;
            check(dialog.Result is { ImmediateImage: false, TvFm: true, TvInvert: true } &&
                  immCheck is { Checked: false } &&
                  tvFmCheck is { Checked: true } &&
                  tvInvCheck is { Checked: true },
                "高级设置对话框保留 ImmediateImage/TvFm/TvInvert 开关 / AdvancedSettingsDialog exposes ImmediateImage, TvFm and TvInvert toggles");
        }
    }

    private static void StorageAndTuningSanitizeChecks(Action<bool, string> check)
    {
        var defaults = new Tuning();
        check(defaults.ImmediateImage && !defaults.TvFm && !defaults.TvInvert && defaults.QuickCrop,
            "Tuning 新增字段默认值正确 (ImmediateImage=true, TvFm=false, TvInvert=false) / Tuning defaults match contract");

        Tuning preserved = StudioSettingsStore.Sanitize(new Tuning
        {
            ImmediateImage = false,
            TvFm = true,
            TvInvert = true,
            QuickCrop = false,
            Headerless = false,
            AntiTear = false
        });
        check(!preserved.ImmediateImage && preserved.TvFm && preserved.TvInvert &&
              !preserved.QuickCrop && !preserved.Headerless && !preserved.AntiTear,
            "StudioSettingsStore.Sanitize 保留所有布尔设置项 / StudioSettingsStore.Sanitize preserves boolean Tuning flags");

        Tuning repaired = StudioSettingsStore.Sanitize(new Tuning
        {
            Alignment = (AlignmentMode)777,
            ClockPpm = double.NaN,
            PhaseMs = double.PositiveInfinity,
            LoopGain = double.NegativeInfinity,
            HoldoverLines = -5,
            CwPitchHz = 50,
            CwWpm = 120,
            CwSnrDb = 99.0,
            GateDb = -999.0,
            MinConfidence = 0.01,
            AudioHistorySeconds = 99999
        });
        check(repaired.Alignment == AlignmentMode.Adaptive &&
              repaired.ClockPpm == 0.0 &&
              repaired.PhaseMs == 0.0 &&
              repaired.LoopGain == 1.0 &&
              repaired.HoldoverLines == 1 &&
              repaired.CwPitchHz == 250 &&
              repaired.CwWpm == 50 &&
              repaired.CwSnrDb == 24.0 &&
              repaired.GateDb == -120.0 &&
              repaired.MinConfidence == 0.35 &&
              repaired.AudioHistorySeconds == 900,
            "StudioSettingsStore.Sanitize 修正 NaN/无穷/越界参数 / StudioSettingsStore.Sanitize clamps and repairs invalid Tuning values");

        Tuning autoCw = StudioSettingsStore.Sanitize(new Tuning { CwPitchHz = -20, CwWpm = -3 });
        check(autoCw.CwPitchHz == 0 && autoCw.CwWpm == 0,
            "StudioSettingsStore.Sanitize 将负 CW 参数归零为自动 / StudioSettingsStore.Sanitize normalizes negative CW settings to auto");

        string root = Directory.CreateTempSubdirectory("superdecoder-policy-storage-").FullName;
        try
        {
            string cards = Directory.CreateDirectory(Path.Combine(root, "Cards")).FullName;
            string temp = Directory.CreateDirectory(Path.Combine(root, "Temp")).FullName;
            string settings = Directory.CreateDirectory(Path.Combine(root, "Settings")).FullName;

            string validFaxStage = Path.Combine(cards, ".card-20260101-120000000Z-Fax120-12786000Hz-a1b2c3d4.tmp");
            string validCwStage = Path.Combine(cards, ".card-20260101-120000001Z-CW-7025000Hz-b1b2c3d4.tmp");
            string autoStage = Path.Combine(cards, ".card-20260101-120000002Z-Auto-c1b2c3d4.tmp");
            string dtvStage = Path.Combine(cards, ".card-20260101-120000003Z-LiveDigitalTv-d1b2c3d4.tmp");
            string bogusModeStage = Path.Combine(cards, ".card-20260101-120000004Z-NotAMode-e1b2c3d4.tmp");

            foreach (string path in new[] { validFaxStage, validCwStage, autoStage, dtvStage, bogusModeStage })
            {
                File.WriteAllText(path, "stage");
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-3));
            }

            int removed = StorageMaintenance.CleanupTemporaryFiles(cards, temp, settings, TimeSpan.FromHours(1), DateTime.UtcNow);
            check(removed == 2 &&
                  !File.Exists(validFaxStage) && !File.Exists(validCwStage) &&
                  File.Exists(autoStage) && File.Exists(dtvStage) && File.Exists(bogusModeStage),
                $"StorageMaintenance 按模式校验清理暂存文件 / StorageMaintenance validates staging mode names (removed={removed})");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static void StopTimers(object target)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        foreach (FieldInfo field in target.GetType().GetFields(flags))
        {
            if (field.GetValue(target) is System.Windows.Forms.Timer timer)
            {
                timer.Stop();
            }
        }
    }

    private sealed class PolicyStubReceiver(Snapshot initial) : IReceiver
    {
        public Snapshot Current { get; set; } = initial;
        public int SaveCalls { get; private set; }
        public int SetOptionsCalls { get; private set; }
        public Mode LastMode { get; private set; } = Mode.Auto;
        public Quality LastQuality { get; private set; } = Quality.Balanced;
        public string CardDirectory => string.Empty;

        public void SetOptions(Mode mode, Quality quality)
        {
            SetOptionsCalls++;
            LastMode = mode;
            LastQuality = quality;
        }
        public void Start() { }
        public void Pause() { }
        public void Reset() { }
        public void Import(string path, InputKind kind, int sampleRate) { }
        public void CancelImport() { }
        public Snapshot Read() => Current;
        public int QuickCrop(int topRow) => 0;
        public int QuickAlign() => -1;

        public string Save(Snapshot snapshot, string notes, CardFormat format, CardTemplate template)
        {
            SaveCalls++;
            throw new InvalidOperationException("PolicyStubReceiver.Save should not be called for blocked modes.");
        }
    }
}
