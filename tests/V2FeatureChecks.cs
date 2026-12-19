using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using SuperDecoder;

// Extended v2 coverage: native anti-tear kernels, signal-family analysis, configurable
// audio retention, temp-file cleanup, tuning-change prompts, archive previews/reprocess
// and desktop UI construction.
internal static class V2FeatureChecks
{
    public static void Run(Action<bool, string> check)
    {
        NativeKernelChecks(check);
        AnalyzerFamilyChecks(check);
        AnalyzerEdgeAndIdleChecks(check);
        RetentionAndStorageChecks(check);
        TuningChangeChecks(check);
        ReprocessChecks(check);
        CwRobustnessChecks(check);
        QuickToolsChecks(check);
        ArchiveAndUiChecks(check);
    }

    private static Snapshot Snap(long hz, string detector, string source, Mode mode, string text) =>
        new(hz, detector, source, mode, 0.9, text, null, 0, 0, 0, 0, 1, null, false, true, []);

    private static void NativeKernelChecks(Action<bool, string> check)
    {
        const int mask = 255;
        var video = new float[256];
        var valid = new byte[256];
        for (int i = 0; i < video.Length; i++)
        {
            video[i] = 1500f;
            valid[i] = 1;
        }

        video[3] = 2300f;
        video[5] = 2300f;
        valid[3] = 0;
        valid[5] = 0;
        var prev = new float[8];
        Array.Fill(prev, 42f);
        var dest = new float[8];
        var maskBytes = new byte[8];

        bool sstvTrue = NativeTiming.SstvExtractChannel(
            video, valid, mask, 0, 15.0, 0.0, 8.0, 4, 0, false, 0f, true, prev, true, dest, maskBytes, out int dropsTrue);
        check(sstvTrue && dropsTrue == 2 && maskBytes[2] >= 96 && dest[2] > 100f && dest[2] < 220f,
            $"native SSTV anti-tear blends invalid samples (drops={dropsTrue}, value={dest[2]:F1})");

        bool sstvFalse = NativeTiming.SstvExtractChannel(
            video, valid, mask, 0, 15.0, 0.0, 8.0, 4, 0, false, 0f, false, prev, true, dest, maskBytes, out int dropsFalse);
        check(sstvFalse && dropsFalse == 2 && dest[2] > 240f,
            $"native SSTV anti-tear off keeps raw pixels (drops={dropsFalse}, value={dest[2]:F1})");

        var lum = new float[256];
        var drop = new byte[256];
        for (int i = 0; i < lum.Length; i++) lum[i] = 0.2f;
        lum[2] = 0.8f;
        drop[2] = 1;
        var prevClean = new float[4];
        Array.Fill(prevClean, 0.5f);
        var line = new float[4];
        bool faxTrue = NativeTiming.FaxResampleLine(
            lum, drop, mask, 0, 15.0, 0.0, 4.0, 4, 1, true, true, prevClean, line, out int faxDrops);
        check(faxTrue && faxDrops == 1 && Math.Abs(line[2] - 0.665f) < 0.02f,
            $"native WEFAX anti-tear blends dropout scanlines (drops={faxDrops}, value={line[2]:F3})");

        bool faxFalse = NativeTiming.FaxResampleLine(
            lum, drop, mask, 0, 15.0, 0.0, 4.0, 4, 1, false, true, prevClean, line, out int faxDropsOff);
        check(faxFalse && faxDropsOff == 1 && Math.Abs(line[2] - 0.8f) < 0.02f,
            $"native WEFAX anti-tear off keeps raw scanline (drops={faxDropsOff}, value={line[2]:F3})");
    }

    private static (string Name, double Score, int Count) TopFamily(Action<Signals> make)
    {
        var signal = new Signals(noise: .01);
        make(signal);
        var telemetry = new Telemetry();
        var analyzer = new SignalAnalyzer(new Tuning(), telemetry);
        float[] samples = signal.Samples();
        foreach (float[] chunk in samples.Chunk(512)) analyzer.Push(chunk);
        Diagnostics data = telemetry.Read();
        Candidate top = data.Candidates[0];
        return (top.Name, top.Score, data.Spectrum.Length);
    }

    private static void AnalyzerFamilyChecks(Action<bool, string> check)
    {
        var cases = new (string Expected, Action<Signals> Make)[]
        {
            ("RTTY", s => s.Rtty(45.4545)),
            ("RTTY", s => s.Rtty(45.4545, false, null, 1700, 2125)),
            ("BPSK", s => s.Psk(31.25)),
            ("CW", s => s.Morse(700, 15)),
            ("AX25", s => s.Packet(false)),
            ("SSTV", s => { s.Vis(44); s.Martin(5); }),
            ("WEFAX", s => s.Fax(120, true))
        };

        foreach (var (expected, make) in cases)
        {
            var (name, score, bins) = TopFamily(make);
            check(name == expected && score >= 0.70 && bins == 256,
                $"signal family {expected}: top={name} {score:F2}, bins={bins}");
        }

        var low = new Signals();
        var high = new Signals();
        foreach (int row in new[] { 697, 770, 852, 941 })
        foreach (int column in new[] { 1209, 1336, 1477, 1633 })
        {
            low.Tone(row, 90); low.Tone(0, 65);
            high.Tone(column, 90); high.Tone(0, 65);
        }

        float[] dtmf = low.Samples().Zip(high.Samples(), (a, b) => (a + b) * .5f).ToArray();
        var telemetry = new Telemetry();
        var analyzer = new SignalAnalyzer(new Tuning(), telemetry);
        foreach (float[] chunk in dtmf.Chunk(512)) analyzer.Push(chunk);
        Diagnostics dtmfData = telemetry.Read();
        check(dtmfData.Candidates[0].Name == "DTMF" && dtmfData.Candidates[0].Score >= 0.70,
            $"signal family DTMF: top={dtmfData.Candidates[0].Name} {dtmfData.Candidates[0].Score:F2}");
    }

    private static void AnalyzerEdgeAndIdleChecks(Action<bool, string> check)
    {
        static Diagnostics Feed(ReadOnlySpan<float> samples, Tuning? tuning = null, Telemetry? telemetry = null)
        {
            telemetry ??= new Telemetry();
            var analyzer = new SignalAnalyzer(tuning ?? new Tuning(), telemetry);
            for (int offset = 0; offset < samples.Length; offset += 512)
            {
                analyzer.Push(samples.Slice(offset, Math.Min(512, samples.Length - offset)));
            }

            return telemetry.Read();
        }

        // Zero input (silence) must not produce strong candidates.
        Diagnostics silence = Feed(new float[12000 * 2]);
        double silenceTop = silence.Candidates.Length > 0 ? silence.Candidates[0].Score : 0.0;
        check(silenceTop <= 0.55 && silence.Spectrum.Length == 256,
            $"silence reports no strong candidates (top={silenceTop:F2})");

        // Broadband noise must not produce strong candidates.
        foreach (double noiseLevel in new[] { 0.08, 0.50 })
        {
            var noise = new Signals(noise: noiseLevel);
            noise.Tone(0, 3000);
            Diagnostics noiseData = Feed(noise.Samples());
            double noiseTop = noiseData.Candidates.Length > 0 ? noiseData.Candidates[0].Score : 0.0;
            check(noiseTop <= 0.55,
                $"broadband noise ({noiseLevel:F2}) reports no strong candidates (top={noiseTop:F2})");
        }

        // Steady unmodulated carriers (continuous or after a brief silence) must not produce strong candidates.
        foreach (int hz in new[] { 700, 1000, 1200, 1500, 1900, 2300 })
        {
            var carrier = new Signals(noise: 0.01);
            carrier.Tone(0, 200);
            carrier.Tone(hz, 2500);
            Diagnostics carrierData = Feed(carrier.Samples());
            double carrierTop = carrierData.Candidates.Length > 0 ? carrierData.Candidates[0].Score : 0.0;
            check(carrierTop <= 0.55,
                $"steady carrier {hz} Hz reports no strong candidates (top={carrierTop:F2})");
        }

        // Gate threshold suppresses signals below GateDb.
        var quietRtty = new Signals(noise: 0.0);
        quietRtty.Rtty(45.4545);
        float[] attenuated = quietRtty.Samples();
        for (int i = 0; i < attenuated.Length; i++) attenuated[i] *= 0.005f; // ~ -52 dB
        Diagnostics gated = Feed(attenuated, new Tuning { GateDb = -30 });
        double gatedTop = gated.Candidates.Length > 0 ? gated.Candidates[0].Score : 0.0;
        check(gatedTop <= 0.55,
            $"gate threshold suppresses quiet signal below GateDb (top={gatedTop:F2})");

        // Sample-time idle after a strong signal clears stale recommendations.
        var afterSignal = new Signals(noise: 0.01);
        afterSignal.Rtty(45.4545);
        afterSignal.Tone(0, 2500);
        Diagnostics afterIdle = Feed(afterSignal.Samples());
        double afterIdleTop = afterIdle.Candidates.Length > 0 ? afterIdle.Candidates[0].Score : 0.0;
        check(afterIdleTop <= 0.55,
            $"analyzer clears stale recommendations after idle tail (top={afterIdleTop:F2})");

        // Wall-clock idle in Telemetry suppresses stale recommendations and family score adjustments.
        long nowMs = 10_000;
        var timedTelemetry = new Telemetry(() => nowMs);
        var rtty = new Signals(noise: 0.01);
        rtty.Rtty(45.4545);
        Diagnostics fresh = Feed(rtty.Samples(), telemetry: timedTelemetry);
        bool freshOk = fresh.Candidates.Length > 0 && fresh.Candidates[0].Name == "RTTY" &&
            fresh.Candidates[0].Score >= 0.70 &&
            timedTelemetry.TryGetFamilyScore(3, out double freshScore) && freshScore >= 0.70;
        nowMs += 15_000;
        Diagnostics stale = timedTelemetry.Read();
        bool staleSuppressed = stale.Candidates.Length == 0 && !timedTelemetry.TryGetFamilyScore(3, out _);
        check(freshOk && staleSuppressed,
            $"telemetry suppresses stale recommendations after long idle (freshOk={freshOk}, staleCount={stale.Candidates.Length})");
    }

    private static void RetentionAndStorageChecks(Action<bool, string> check)
    {
        var history = new AudioHistory(10);
        check(history.MaxSeconds == 10, "audio history custom retention limit");
        var block = new float[AudioHistory.Rate];
        Array.Fill(block, 0.25f);
        for (int i = 0; i < 12; i++) history.Append(block);
        AudioClip? clip = history.Capture();
        check(clip is { MaxSeconds: 10, Truncated: true } && clip.Samples == AudioHistory.Rate * 10,
            $"audio history trims to configured 10 s ({clip?.Samples})");

        string tempRoot = Directory.CreateTempSubdirectory("superdecoder-retention-").FullName;
        try
        {
            string wave = Path.Combine(tempRoot, "ten.wav");
            clip!.WriteWave(wave);
            check(new FileInfo(wave).Length == 44 + 2L * AudioHistory.Rate * 10,
                "custom retention WAV length matches 10 s");
            File.Delete(wave);
        }
        finally
        {
            Directory.Delete(tempRoot, true);
        }

        var settings = new Tuning { AudioHistorySeconds = 9999 };
        check(StudioSettingsStore.Sanitize(settings).AudioHistorySeconds == 900 &&
              StudioSettingsStore.Sanitize(new Tuning { AudioHistorySeconds = 1 }).AudioHistorySeconds == 10,
            "audio retention settings range clamp 10..900");

        string root = Directory.CreateTempSubdirectory("superdecoder-cleanup-").FullName;
        try
        {
            string cards = Path.Combine(root, "Cards");
            string temp = Path.Combine(root, "Temp");
            string settingsDir = Path.Combine(root, "Settings");
            Directory.CreateDirectory(cards);
            Directory.CreateDirectory(temp);
            Directory.CreateDirectory(settingsDir);

            string oldStageDir = Path.Combine(cards, ".card-20260101-120000000Z-CW-14070000Hz-a1b2c3d4.tmp");
            Directory.CreateDirectory(oldStageDir);
            File.WriteAllText(Path.Combine(oldStageDir, "index.html"), "x");
            File.WriteAllText(Path.Combine(oldStageDir, "audio.wav"), "x");

            string oldEmptyStageDir = Path.Combine(cards, ".card-20260101-120000001Z-Martin1-deadbeef.tmp");
            Directory.CreateDirectory(oldEmptyStageDir);

            string oldStageFile = Path.Combine(cards, ".card-20260101-120000002Z-Rtty45-14080000Hz-01234567.tmp");
            File.WriteAllText(oldStageFile, "x");

            string newStageFile = Path.Combine(cards, ".card-20260101-120000003Z-CW-fedcba98.tmp");
            File.WriteAllText(newStageFile, "x");

            string normalCard = Path.Combine(cards, "card-20260101-120000000Z-CW-14070000Hz-a1b2c3d4.html");
            File.WriteAllText(normalCard, "x");

            string foreignDotDir = Path.Combine(cards, ".card-old.tmp");
            Directory.CreateDirectory(foreignDotDir);
            string foreignDotDirFile = Path.Combine(foreignDotDir, "keep.txt");
            File.WriteAllText(foreignDotDirFile, "keep");

            string foreignDotFile = Path.Combine(cards, ".notes.tmp");
            File.WriteAllText(foreignDotFile, "keep");

            string stageWithForeignFile = Path.Combine(cards, ".card-20260101-120000004Z-CW-11223344.tmp");
            Directory.CreateDirectory(stageWithForeignFile);
            string stageForeignIndex = Path.Combine(stageWithForeignFile, "index.html");
            string stageForeignExtra = Path.Combine(stageWithForeignFile, "foreign.txt");
            File.WriteAllText(stageForeignIndex, "x");
            File.WriteAllText(stageForeignExtra, "keep");

            string stageWithNestedDir = Path.Combine(cards, ".card-20260101-120000005Z-CW-55667788.tmp");
            string nestedSubDir = Path.Combine(stageWithNestedDir, "sub");
            Directory.CreateDirectory(nestedSubDir);
            string nestedFile = Path.Combine(nestedSubDir, "nested.txt");
            File.WriteAllText(nestedFile, "keep");

            string oldStudioSettingsTmp = Path.Combine(settingsDir, "studio-settings.json.tmp");
            File.WriteAllText(oldStudioSettingsTmp, "x");
            string oldUiSettingsTmp = Path.Combine(settingsDir, "ui-settings.json.tmp");
            File.WriteAllText(oldUiSettingsTmp, "x");
            string liveStudioSettings = Path.Combine(settingsDir, "studio-settings.json");
            File.WriteAllText(liveStudioSettings, "{}");
            string liveUiSettings = Path.Combine(settingsDir, "ui-settings.json");
            File.WriteAllText(liveUiSettings, "{}");
            string foreignSettingsTmp = Path.Combine(settingsDir, "other.tmp");
            File.WriteAllText(foreignSettingsTmp, "keep");

            string oldAppTemp = Path.Combine(temp, "superdecoder-scratch.tmp");
            File.WriteAllText(oldAppTemp, "x");
            string newAppTemp = Path.Combine(temp, "superdecoder-fresh.tmp");
            File.WriteAllText(newAppTemp, "x");
            string unknownTemp = Path.Combine(temp, "preview.bin");
            File.WriteAllText(unknownTemp, "keep");
            string unrelatedTempTmp = Path.Combine(temp, "other.tmp");
            File.WriteAllText(unrelatedTempTmp, "keep");
            string tempDirWithPrefix = Path.Combine(temp, "superdecoder-dir.tmp");
            Directory.CreateDirectory(tempDirWithPrefix);
            string tempDirFile = Path.Combine(tempDirWithPrefix, "keep.txt");
            File.WriteAllText(tempDirFile, "keep");

            DateTime now = DateTime.UtcNow;
            DateTime old = now.AddHours(-3);
            Directory.SetLastWriteTimeUtc(oldStageDir, old);
            Directory.SetLastWriteTimeUtc(oldEmptyStageDir, old);
            File.SetLastWriteTimeUtc(oldStageFile, old);
            File.SetLastWriteTimeUtc(normalCard, old);
            Directory.SetLastWriteTimeUtc(foreignDotDir, old);
            File.SetLastWriteTimeUtc(foreignDotFile, old);
            Directory.SetLastWriteTimeUtc(stageWithForeignFile, old);
            Directory.SetLastWriteTimeUtc(stageWithNestedDir, old);
            File.SetLastWriteTimeUtc(oldStudioSettingsTmp, old);
            File.SetLastWriteTimeUtc(oldUiSettingsTmp, old);
            File.SetLastWriteTimeUtc(liveStudioSettings, old);
            File.SetLastWriteTimeUtc(liveUiSettings, old);
            File.SetLastWriteTimeUtc(foreignSettingsTmp, old);
            File.SetLastWriteTimeUtc(oldAppTemp, old);
            File.SetLastWriteTimeUtc(unknownTemp, old);
            File.SetLastWriteTimeUtc(unrelatedTempTmp, old);
            Directory.SetLastWriteTimeUtc(tempDirWithPrefix, old);

            int removed = StorageMaintenance.CleanupTemporaryFiles(cards, temp, settingsDir, TimeSpan.FromHours(1), now);
            check(removed == 6 &&
                  !Directory.Exists(oldStageDir) && !Directory.Exists(oldEmptyStageDir) &&
                  !File.Exists(oldStageFile) && !File.Exists(oldStudioSettingsTmp) &&
                  !File.Exists(oldUiSettingsTmp) && !File.Exists(oldAppTemp),
                $"temporary file cleanup removes genuine stale app stages only (removed={removed})");
            check(File.Exists(newStageFile) && File.Exists(newAppTemp) && File.Exists(normalCard) &&
                  File.Exists(foreignDotDirFile) && File.Exists(foreignDotFile) &&
                  File.Exists(stageForeignIndex) && File.Exists(stageForeignExtra) && File.Exists(nestedFile) &&
                  File.Exists(liveStudioSettings) && File.Exists(liveUiSettings) && File.Exists(foreignSettingsTmp) &&
                  File.Exists(unknownTemp) && File.Exists(unrelatedTempTmp) && File.Exists(tempDirFile),
                "temporary file cleanup preserves fresh, foreign, nested, settings and unknown Temp files");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static void TuningChangeChecks(Action<bool, string> check)
    {
        var monitor = new TuningChangeMonitor();
        Snapshot first = Snap(14230000, "USB", "SDR#", Mode.Rtty45, "HELLO");
        Snapshot retuned = Snap(14231000, "LSB", "SDR#", Mode.Auto, "");
        check(monitor.Observe(first) is null, "tuning monitor first result has no prompt");
        check(monitor.Observe(first) is null, "tuning monitor stable result has no prompt");
        TuningChangeNotice? notice = monitor.Observe(retuned);
        check(notice is not null && notice.OldFrequency == 14230000 && notice.NewFrequency == 14231000 &&
              notice.FrequencyChanged && notice.DetectorChanged && notice.Previous.Text == "HELLO",
            "tuning monitor detects frequency+detector change with previous result");
        check(monitor.Observe(retuned) is null, "tuning monitor prompts only once");

        var detectorMonitor = new TuningChangeMonitor();
        detectorMonitor.Observe(Snap(7074000, "USB", "SDR#", Mode.CW, "SOS"));
        TuningChangeNotice? detectorNotice = detectorMonitor.Observe(Snap(7074000, "LSB", "SDR#", Mode.Auto, ""));
        check(detectorNotice is not null && detectorNotice.DetectorChanged && !detectorNotice.FrequencyChanged,
            "tuning monitor detects detector-only change");

        var importMonitor = new TuningChangeMonitor();
        importMonitor.Observe(Snap(0, "Float32", "cw.raw", Mode.CW, "SOS"));
        check(importMonitor.Observe(Snap(0, "Wav", "other.wav", Mode.Auto, "")) is null,
            "tuning monitor ignores file imports");

        string root = Directory.CreateTempSubdirectory("superdecoder-prompt-save-").FullName;
        try
        {
            string saved = Cards.Save(root, notice!.Previous, "auto", CardFormat.Html, CardTemplate.Studio);
            string html = File.ReadAllText(saved);
            check(html.Contains("14.230 MHz") && html.Contains("HELLO") && html.Contains("auto"),
                "tuning prompt previous snapshot saves with old frequency metadata");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static void ReprocessChecks(Action<bool, string> check)
    {
        string root = Directory.CreateTempSubdirectory("superdecoder-reprocess-").FullName;
        try
        {
            var signal = new Signals(noise: .05);
            signal.Morse(700, 15);
            float[] samples = signal.Samples();
            string path = Path.Combine(root, "cw.raw");
            File.WriteAllBytes(path, MemoryMarshal.AsBytes(samples.AsSpan()).ToArray());

            using var rx = new Receiver(() => (0, "Float32"), new Tuning { CwPitchHz = 1200, CwWpm = 15 });
            rx.Import(path, InputKind.Float32, 12000);
            SpinWait.SpinUntil(() => !rx.Read().Importing, 6000);
            string wrong = rx.Read().Text;
            rx.ApplySettings(new Tuning { CwPitchHz = 700, CwWpm = 15 });
            SpinWait.SpinUntil(() => !rx.Read().Importing, 6000);
            Snapshot right = rx.Read();
            Diagnostics diag = rx.Inspect();
            check(!wrong.Contains("SOS") && right.Text.Contains("SOS") &&
                  Math.Abs(diag.PitchHz - 700) < 40 && diag.Spectrum.Length == 256,
                $"ApplySettings reprocesses imported file and refreshes diagnostics (pitch={diag.PitchHz:F0})");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static void CwRobustnessChecks(Action<bool, string> check)
    {
        // Quiet SDR# audio (tone well below the old absolute envelope gate) with receiver noise.
        var generator = new Signals(noise: 0.0);
        generator.Morse(700, 18);
        float[] samples = generator.Samples();
        var random = new Random(77);
        for (int i = 0; i < samples.Length; i++)
        {
            float noise = (float)((random.NextDouble() * 2.0 - 1.0) * 0.01);
            samples[i] = samples[i] * 0.08f + noise;
        }

        var results = new Results(Mode.CW);
        var bank = new Bank(Mode.CW, Quality.Balanced, results);
        foreach (float[] chunk in samples.Chunk(373))
        {
            bank.Push(chunk);
        }

        bank.Flush();
        Snapshot snapshot = results.Read(0, "USB", "Test", 0, 0, 0, null, false, false, []);
        Diagnostics diagnostics = bank.Metrics.Read();
        check(snapshot.Mode == Mode.CW && snapshot.Text.Contains("SOS", StringComparison.Ordinal),
            $"quiet low-volume CW audio decodes automatically (text=[{snapshot.Text.Trim()}])");
        check(diagnostics.TrackedMode == Mode.CW && diagnostics.Locked &&
              Math.Abs(diagnostics.PitchHz - 700) < 30 && Math.Abs(diagnostics.Wpm - 18) < 3,
            $"CW publishes lock, pitch, speed and SNR diagnostics (mode={diagnostics.TrackedMode}, locked={diagnostics.Locked}, pitch={diagnostics.PitchHz:F0}, wpm={diagnostics.Wpm:F1})");
    }

    private static int Gray(int gray) => unchecked((int)(0xFF000000u | ((uint)Math.Clamp(gray, 0, 255) * 0x010101u)));

    private static int GrayAt(Snapshot snapshot, int row, int column) =>
        snapshot.Argb is { } pixels
            ? (pixels[row * snapshot.Width + column] >> 16) & 255
            : -1;

    private static int[] FaxTestLine(int width, int blackStart, int blackWidth, int row)
    {
        int[] line = new int[width];
        for (int x = 0; x < width; x++)
        {
            bool inBar = blackWidth > 0 &&
                ((x - blackStart + width) % width) < blackWidth;
            line[x] = inBar
                ? Gray(0)
                : Gray(150 + ((x * 7 + row * 13) % 80));
        }

        return line;
    }

    private static void QuickToolsChecks(Action<bool, string> check)
    {
        check(new Tuning().QuickCrop && !new Tuning { QuickCrop = false }.QuickCrop &&
              !StudioSettingsStore.Sanitize(new Tuning { QuickCrop = false }).QuickCrop,
            "quick crop setting defaults on and survives sanitize");

        // RadioFax quick crop shifts remaining rows up and keeps future rows appended below.
        var fax = new Results(Mode.Fax120);
        int[] line = new int[32];
        for (int y = 0; y < 12; y++)
        {
            Array.Fill(line, Gray(y * 20));
            fax.Line(Mode.Fax120, y, 2048, line);
        }

        Snapshot beforeCrop = fax.Read(0, "USB", "SDR#", 0, 0, 0, null, false, true, []);
        int removed = fax.QuickCrop(5);
        Snapshot afterCrop = fax.Read(0, "USB", "SDR#", 0, 0, 0, null, false, true, []);
        bool cropRows = afterCrop.Height == 7;
        for (int r = 0; r < afterCrop.Height && cropRows; r++)
        {
            cropRows = GrayAt(afterCrop, r, 0) == (r + 5) * 20;
        }

        check(removed == 5 && cropRows && beforeCrop.Height == 12 && GrayAt(beforeCrop, 0, 0) == 0,
            $"fax quick crop removes rows above line and keeps snapshots immutable (removed={removed}, h={afterCrop.Height})");

        Array.Fill(line, Gray(240));
        fax.Line(Mode.Fax120, 12, 2048, line);
        Snapshot afterAppend = fax.Read(0, "USB", "SDR#", 0, 0, 0, null, false, true, []);
        check(afterAppend.Height == 8 && GrayAt(afterAppend, 7, 0) == 240,
            $"fax quick crop keeps mapping following rows below cropped image (h={afterAppend.Height})");

        int removedAll = fax.QuickCrop(100);
        Snapshot cleared = fax.Read(0, "USB", "SDR#", 0, 0, 0, null, false, true, []);
        Array.Fill(line, Gray(77));
        fax.Line(Mode.Fax120, 13, 2048, line);
        Snapshot restarted = fax.Read(0, "USB", "SDR#", 0, 0, 0, null, false, true, []);
        check(removedAll == 8 && cleared.Argb is null && restarted.Height == 1 && GrayAt(restarted, 0, 0) == 77,
            $"fax quick crop can clear all rows and start again on next line (h={restarted.Height})");

        Array.Fill(line, Gray(33));
        fax.Line(Mode.Fax120, 0, 2048, line);
        Snapshot newPage = fax.Read(0, "USB", "SDR#", 0, 0, 0, null, false, true, []);
        check(newPage.Height == 1 && GrayAt(newPage, 0, 0) == 33,
            $"fax new page resets quick crop row offset (h={newPage.Height})");

        // RadioFax quick align rotates existing and following rows so the black bar starts at x = 0,
        // then resets at the next image start (y = 0).
        const int width = 1000;
        const int barStart = 300;
        const int barWidth = 42;
        var align = new Results(Mode.Fax120);
        for (int y = 0; y < 16; y++)
        {
            align.Line(Mode.Fax120, y, 2048, FaxTestLine(width, barStart, barWidth, y));
        }

        int shift = align.QuickAlignFax();
        Snapshot aligned = align.Read(0, "USB", "SDR#", 0, 0, 0, null, false, true, []);
        bool alignedBar = aligned.Height == 16 && aligned.Width == width;
        for (int y = 0; y < aligned.Height && alignedBar; y++)
        {
            for (int x = 0; x < barWidth && alignedBar; x++)
            {
                alignedBar = GrayAt(aligned, y, x) < 20;
            }

            alignedBar &= GrayAt(aligned, y, barWidth + 5) > 100;
        }

        check(shift == barStart && alignedBar,
            $"fax quick align moves black strip to left edge (shift={shift})");

        align.Line(Mode.Fax120, 16, 2048, FaxTestLine(width, barStart, barWidth, 16));
        Snapshot alignedAppend = align.Read(0, "USB", "SDR#", 0, 0, 0, null, false, true, []);
        bool followingAligned = alignedAppend.Height == 17;
        for (int x = 0; x < barWidth && followingAligned; x++)
        {
            followingAligned = GrayAt(alignedAppend, 16, x) < 20;
        }

        check(followingAligned,
            "fax quick align keeps applying to following scanlines until new image start");

        int[] markerLine = new int[width];
        Array.Fill(markerLine, Gray(10));
        markerLine[0] = Gray(10);
        markerLine[500] = Gray(200);
        align.Line(Mode.Fax120, 0, 2048, markerLine);
        Snapshot newfaxPage = align.Read(0, "USB", "SDR#", 0, 0, 0, null, false, true, []);
        check(newfaxPage.Height == 1 && GrayAt(newfaxPage, 0, 500) == 200,
            "fax quick align resets when the next image start signal begins a new page");

        // Wrapped black strip detection.
        var wrapped = new Results(Mode.Fax120);
        for (int y = 0; y < 12; y++)
        {
            wrapped.Line(Mode.Fax120, y, 2048, FaxTestLine(width, width - 30, 42, y));
        }

        int wrappedShift = wrapped.QuickAlignFax();
        Snapshot wrappedSnap = wrapped.Read(0, "USB", "SDR#", 0, 0, 0, null, false, true, []);
        check(wrappedShift == width - 30 && GrayAt(wrappedSnap, 4, 0) < 20 && GrayAt(wrappedSnap, 4, 12) < 20 &&
              GrayAt(wrappedSnap, 4, barWidth + 3) > 100,
            $"fax quick align handles black strip wrapped across line boundary (shift={wrappedShift})");

        var uniform = new Results(Mode.Fax120);
        int[] flat = new int[width];
        Array.Fill(flat, Gray(120));
        for (int y = 0; y < 8; y++) uniform.Line(Mode.Fax120, y, 2048, flat);
        check(uniform.QuickAlignFax() == -1, "fax quick align rejects images without a black bar");

        var sstv = new Results(Mode.Martin1);
        sstv.Line(Mode.Martin1, 0, 4, FaxTestLine(width, barStart, barWidth, 0));
        check(sstv.QuickAlignFax() == -1, "quick align is RadioFax-only");

        // Quick crop also works on fixed-height images and resets on a repeated frame.
        var frame = new Results(Mode.Martin1);
        int[] frameLine = new int[16];
        for (int y = 0; y < 4; y++)
        {
            Array.Fill(frameLine, Gray(y * 40 + 10));
            frame.Line(Mode.Martin1, y, 256, frameLine);
        }

        int frameRemoved = frame.QuickCrop(1);
        Snapshot croppedFrame = frame.Read(0, "USB", "SDR#", 0, 0, 0, null, false, true, []);
        check(frameRemoved == 1 && croppedFrame.Height == 255 && GrayAt(croppedFrame, 0, 0) == 50 &&
              GrayAt(croppedFrame, 2, 0) == 130,
            $"quick crop compacts fixed-height image rows (h={croppedFrame.Height})");
        Array.Fill(frameLine, Gray(222));
        frame.Line(Mode.Martin1, 0, 256, frameLine);
        Snapshot resetFrame = frame.Read(0, "USB", "SDR#", 0, 0, 0, null, false, true, []);
        check(resetFrame.Height == 256 && GrayAt(resetFrame, 0, 0) == 222,
            $"fixed-height new frame resets quick crop (h={resetFrame.Height})");
    }

    private static void ArchiveAndUiChecks(Action<bool, string> check)
    {
        string root = Directory.CreateTempSubdirectory("superdecoder-archive-").FullName;
        try
        {
            var clipHistory = new AudioHistory();
            clipHistory.Append([0f, .5f, -.5f, .25f]);
            AudioClip clip = clipHistory.Capture()!;
            Snapshot textSnap = Snap(14230000, "USB", "SDR#", Mode.CW, "CQ TEST MESSAGE") with { Audio = clip };
            string bundle = Cards.Save(root, textSnap, "<NOTE123>", CardFormat.HtmlWithAudio, CardTemplate.Studio);
            int[] pixels = [-1, -1, -1, -1];
            Snapshot imageSnap = Snap(14230000, "USB", "SDR#", Mode.Martin1, "") with
            {
                Argb = pixels, Width = 2, Height = 2
            };
            string png = Cards.Save(root, imageSnap, "", CardFormat.Png, CardTemplate.Midnight);

            var entries = ReceptionLibrary.LoadEntries(root);
            var dirEntry = entries.FirstOrDefault(e => e.IsDirectory && e.HasAudio);
            var pngEntry = entries.FirstOrDefault(e => !e.IsDirectory && e.Path.EndsWith(".png", StringComparison.OrdinalIgnoreCase));
            check(entries.Count == 2 && dirEntry is not null && pngEntry is not null &&
                  dirEntry.AudioPath == Path.Combine(bundle, "audio.wav"),
                "archive lists HTML+WAV bundles and PNG cards");

            var htmlPreview = ReceptionLibrary.ReadPreview(dirEntry!);
            check(htmlPreview.Text.Contains("CQ TEST MESSAGE") && htmlPreview.Text.Contains("<NOTE123>"),
                "archive extracts decoded text and notes preview");
            htmlPreview.Image?.Dispose();

            var pngPreview = ReceptionLibrary.ReadPreview(pngEntry!);
            check(pngPreview.Image is { Width: > 0, Height: > 0 },
                "archive decodes PNG preview thumbnail");
            pngPreview.Image?.Dispose();
        }
        finally
        {
            Directory.Delete(root, true);
        }

        try
        {
            using var form = new StudioForm(null, UiLanguage.En);
            form.CreateControl();
            foreach (Control child in form.Controls) child.CreateControl();
            Application.DoEvents();
            using var bitmap = new Bitmap(form.Width, form.Height);
            form.DrawToBitmap(bitmap, new Rectangle(Point.Empty, form.Size));
            check(bitmap.Width == form.Width, "desktop StudioForm constructs and paints with diagnostics");

            using var fonts = new UiFontSet();
            using var dialog = new AdvancedSettingsDialog(
                StudioUi.CreateDarkTheme(), fonts, UiLanguage.ZhHans,
                new Tuning { AudioHistorySeconds = 600, QuickCrop = false });
            dialog.CreateControl();
            CheckBox? quickCropCheck = typeof(AdvancedSettingsDialog)
                .GetField("_quickCropCheck", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.GetValue(dialog) as CheckBox;
            check(dialog.Result.AudioHistorySeconds == 600 && dialog.Result.QuickCrop == false &&
                  quickCropCheck is { Checked: false },
                "advanced settings dialog exposes quick crop toggle and audio retention value");
        }
        catch (Exception ex)
        {
            check(false, "desktop UI construction failed: " + ex.Message);
        }
    }
}
