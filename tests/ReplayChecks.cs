using SuperDecoder;

internal static class ReplayChecks
{
    public static void Run(Action<bool, string> check)
    {
        var source = new Signals(rate: 12000);
        source.Rtty(45.4545);
        float[] mono = source.Samples();
        float[] stereo = Stereo(mono);

        DirectLive(check, stereo);
        BridgePaused(check, stereo);
        NoReplayOnDiscontinuity(check, stereo);
        FileImport(check, mono);
        ReplayWindowAndCancellation(check);
    }

    private static float[] Stereo(float[] mono)
    {
        var stereo = new float[mono.Length * 2];
        for (int i = 0; i < mono.Length; i++)
            stereo[2 * i] = stereo[2 * i + 1] = mono[i];
        return stereo;
    }

    private static void FeedDirect(Receiver rx, float[] stereo, int rate)
    {
        const int frames = 2048;
        for (int pos = 0; pos < stereo.Length / 2; pos += frames)
        {
            int n = Math.Min(frames, stereo.Length / 2 - pos);
            rx.Offer(stereo.AsSpan(pos * 2, n * 2), rate);
        }
    }

    private static void FeedLive(Receiver rx, float[] stereo, long source, ref int sequence, long drops, int rate = 12000)
    {
        const int frames = 2048;
        for (int pos = 0; pos < stereo.Length / 2; pos += frames)
        {
            int n = Math.Min(frames, stereo.Length / 2 - pos);
            var meta = new LiveMetadata(rate, 14080000, "USB", sequence++, drops, source);
            rx.OfferLive(stereo.AsSpan(pos * 2, n * 2), meta);
        }
    }

    private static void DirectLive(Action<bool, string> check, float[] stereo)
    {
        long hz = 7074000;
        using var rx = new Receiver(() => (hz, "USB"));
        FeedDirect(rx, stereo, 12000);
        bool decoded = SpinWait.SpinUntil(() => rx.Read().Text.Contains("HELLO"), 5000);
        var before = rx.Read();

        rx.ApplySettings(new Tuning { ClockPpm = 35, HoldoverLines = 4 });
        bool tuningReplayed = SpinWait.SpinUntil(() => rx.Read().Text.Contains("HELLO"), 5000);
        var tuned = rx.Read();

        rx.SetOptions(Mode.Rtty45, Quality.Detail);
        bool optionsReplayed = SpinWait.SpinUntil(
            () => rx.Read().Mode == Mode.Rtty45 && rx.Read().Text.Contains("HELLO"), 5000);
        var configured = rx.Read();

        check(decoded && before.Drops == 0 && tuningReplayed && tuned.Frequency == hz &&
            tuned.Drops == 0 && optionsReplayed && configured.Frequency == hz &&
            configured.Audio is { Samples: > 0 },
            "live tuning/mode/quality reprocesses recent capture");
    }

    private static void BridgePaused(Action<bool, string> check, float[] stereo)
    {
        long source = 17;
        using var rx = new Receiver(static () => (0L, string.Empty), new Tuning(), watchTuning: false);
        rx.SetLiveSource(source, true);
        int sequence = 0;
        FeedLive(rx, stereo, source, ref sequence, 5);
        bool decoded = SpinWait.SpinUntil(() => rx.Read().Text.Contains("HELLO"), 5000);

        rx.ApplySettings(new Tuning { ClockPpm = 12 });
        bool tuned = SpinWait.SpinUntil(() => rx.Read().Text.Contains("HELLO"), 5000);
        var nextMeta = new LiveMetadata(12000, 14080000, "USB", sequence++, 5, source);
        rx.OfferLive(stereo.AsSpan(0, 2048), nextMeta);
        Thread.Sleep(100);
        var continuous = rx.Read();
        check(decoded && tuned && continuous.Text.Contains("HELLO") &&
            continuous.Frequency == 14080000 && continuous.Drops == 5,
            "live settings preserve sequence metadata continuity");

        rx.Pause();
        bool paused = SpinWait.SpinUntil(() => !rx.Read().Running, 1000);
        rx.SetOptions(Mode.Rtty45, Quality.Eco);
        bool replayed = SpinWait.SpinUntil(() =>
        {
            var snap = rx.Read();
            return snap.Mode == Mode.Rtty45 && snap.Text.Contains("HELLO");
        }, 5000);
        var after = rx.Read();
        check(decoded && paused && replayed && !after.Running && after.Frequency == 14080000 &&
            after.Drops == 5, "paused live reprocesses capture without going live");

        var held = rx.Read();
        var meta = new LiveMetadata(12000, 14080000, "USB", sequence++, 5, source);
        rx.OfferLive(stereo.AsSpan(0, 2048), meta);
        Thread.Sleep(100);
        var still = rx.Read();
        check(!still.Running && still.Text == held.Text && still.Drops == held.Drops,
            "paused live rejects new ingress");
    }

    private static void NoReplayOnDiscontinuity(Action<bool, string> check, float[] stereo)
    {
        long hz = 7074000;
        using var direct = new Receiver(() => (hz, "USB"));
        FeedDirect(direct, stereo, 12000);
        bool decoded = SpinWait.SpinUntil(() => direct.Read().Text.Contains("HELLO"), 5000);
        hz += 250;
        var retuned = direct.Read();
        Thread.Sleep(150);
        var retuneLater = direct.Read();
        check(decoded && retuned.Frequency == hz && retuned.Text == "" && retuned.Audio == null &&
            retuneLater.Text == "", "retune clears without replay");

        FeedDirect(direct, stereo, 12000);
        bool reacquired = SpinWait.SpinUntil(() => direct.Read().Text.Contains("HELLO"), 5000);
        direct.Reset();
        var reset = direct.Read();
        Thread.Sleep(150);
        var resetLater = direct.Read();
        check(reacquired && reset.Text == "" && reset.Audio == null && resetLater.Text == "",
            "reset clears without replay");

        using var bridge = new Receiver(static () => (0L, string.Empty), new Tuning(), watchTuning: false);
        bridge.SetLiveSource(3, true);
        int sequence = 0;
        FeedLive(bridge, stereo, 3, ref sequence, 2);
        bool bridgeDecoded = SpinWait.SpinUntil(() => bridge.Read().Text.Contains("HELLO"), 5000);
        bridge.SetLiveSource(0, false);
        bridge.ApplySettings(new Tuning { ClockPpm = 50 });
        Thread.Sleep(150);
        var disconnected = bridge.Read();
        check(bridgeDecoded && disconnected.Text == "" && disconnected.Audio == null,
            "disconnect clears without replay");

        bridge.SetLiveSource(4, true);
        int dropSequence = 0;
        FeedLive(bridge, stereo, 4, ref dropSequence, 2);
        bool redone = SpinWait.SpinUntil(() => bridge.Read().Text.Contains("HELLO"), 5000);
        var jump = new LiveMetadata(12000, 14080000, "USB", dropSequence++, 9, 4);
        bridge.OfferLive(stereo.AsSpan(0, 2048), jump);
        Thread.Sleep(150);
        check(redone && !bridge.Read().Text.Contains("HELLO"), "drop discontinuity clears without replay");
    }

    private static void FileImport(Action<bool, string> check, float[] mono)
    {
        string file = Path.Combine(Path.GetTempPath(), "superdecoder-replay-" + Guid.NewGuid().ToString("N") + ".raw");
        string big = Path.Combine(Path.GetTempPath(), "superdecoder-replay-" + Guid.NewGuid().ToString("N") + ".raw");
        try
        {
            using (var writer = new BinaryWriter(File.Create(file)))
            foreach (float sample in mono)
                writer.Write((short)Math.Clamp((int)Math.Round(sample * 32768), -32768, 32767));

            using (var writer = new BinaryWriter(File.Create(big)))
            for (int repeat = 0; repeat < 30; repeat++)
            foreach (float sample in mono)
                writer.Write((short)Math.Clamp((int)Math.Round(sample * 32768), -32768, 32767));

            long hz = 7074000;
            using var rx = new Receiver(() => (hz, "USB"));
            rx.Import(file, InputKind.Pcm16, 12000);
            bool imported = SpinWait.SpinUntil(() => !rx.Read().Importing && rx.Read().Progress == 1, 5000);
            var first = rx.Read();

            rx.SetOptions(Mode.Rtty45, Quality.Detail);
            bool rerun = SpinWait.SpinUntil(() =>
            {
                var snap = rx.Read();
                return !snap.Importing && snap.Progress == 1 && snap.Mode == Mode.Rtty45 &&
                    snap.Text.Contains("HELLO");
            }, 5000);
            var second = rx.Read();

            rx.ApplySettings(new Tuning { ClockPpm = 30 });
            bool tuningRerun = SpinWait.SpinUntil(() =>
            {
                var snap = rx.Read();
                return !snap.Importing && snap.Progress == 1 && snap.Text.Contains("HELLO");
            }, 5000);
            var third = rx.Read();
            check(imported && first.Text.Contains("HELLO") && rerun &&
                second.Source == Path.GetFileName(file) && second.Frequency == 0 &&
                tuningRerun && third.Source == second.Source,
                "file mode/quality and tuning rerun preserves import");

            rx.Import(big, InputKind.Pcm16, 12000);
            rx.CancelImport();
            bool stopped = SpinWait.SpinUntil(() => !rx.Read().Importing, 1000);
            var canceled = rx.Read();
            rx.ApplySettings(new Tuning { ClockPpm = 40 });
            rx.SetOptions(Mode.CW, Quality.Eco);
            Thread.Sleep(100);
            var afterCancel = rx.Read();
            check(stopped && !afterCancel.Importing && afterCancel.Progress == canceled.Progress &&
                afterCancel.Source == Path.GetFileName(big),
                "cancelled import is not reopened by settings or options");

            rx.Start();
            var live = rx.Read();
            check(!live.Importing && live.Running && live.Source == "SDR#" && live.Frequency == hz,
                "Start returns to live after file import");
        }
        finally
        {
            try { File.Delete(file); } catch { }
            try { File.Delete(big); } catch { }
        }
    }

    private static void ReplayWindowAndCancellation(Action<bool, string> check)
    {
        var pages = new short[40][];
        for (int p = 0; p < pages.Length; p++)
        {
            pages[p] = new short[AudioHistory.Rate];
            Array.Fill(pages[p], (short)(p + 1));
        }
        var clip = new AudioClip(pages, 0, pages.Length * AudioHistory.Rate, false);
        var bank = new Bank(Mode.CW, Quality.Eco, new Results(Mode.CW), captureAudio: true);
        Replay.Seed(bank, clip, CancellationToken.None);
        var captured = bank.History!.Capture();
        check(captured is { Samples: Replay.MaxSamples } &&
            captured.Pages.Length == 30 && captured.Pages[0][0] == 11 &&
            captured.Pages[^1][AudioHistory.Rate - 1] == 40,
            "replay uses newest 30 seconds of PCM16 history");

        var canceledBank = new Bank(Mode.CW, Quality.Eco, new Results(Mode.CW), captureAudio: true);
        bool canceled = false;
        try
        {
            Replay.Seed(canceledBank, clip, new CancellationToken(true));
        }
        catch (OperationCanceledException)
        {
            canceled = true;
        }
        check(canceled && canceledBank.History!.Capture() == null, "replay honors cancellation");
    }
}
