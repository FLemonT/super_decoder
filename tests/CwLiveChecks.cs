using SuperDecoder;

// Live streaming CW checks: feed continuous chunks with no Flush() and assert
// real-time decoded text before EOF across gain, chunking, silence tail,
// manual/Auto, pitch offset/reacquire, and pure-noise rejection scenarios.
internal static class CwLiveChecks
{
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
    private static readonly string[] MorseTable = (
        ".- -... -.-. -.. . ..-. --. .... .. .--- -.- .-.. -- -. --- .--. --.- .-. ... - ..- ...- .-- -..- -.-- --.. " +
        "----- .---- ..--- ...-- ....- ..... -.... --... ---.. ----.").Split(' ');

    internal static void Run(Action<bool, string> check)
    {
        LiveBeforeEofChecks(check);
        ArbitrarySplitChecks(check);
        SilenceTailFinalCharChecks(check);
        VeryLowGainChecks(check);
        LowGain48kPrefixChecks(check);
        OffsetAndReacquireChecks(check);
        PureNoiseRejectionChecks(check);
    }

    private static void AppendMorse(Signals signal, string text, int pitchHz, int wpm, bool leadingGap = false)
    {
        double dot = 1200.0 / wpm;
        if (leadingGap)
        {
            signal.Tone(0, 500);
        }

        foreach (char c in text)
        {
            if (c == ' ')
            {
                signal.Tone(0, dot * 4.0);
                continue;
            }

            int idx = Alphabet.IndexOf(char.ToUpperInvariant(c));
            if (idx < 0)
            {
                continue;
            }

            foreach (char symbol in MorseTable[idx])
            {
                signal.Tone(pitchHz, symbol == '.' ? dot : dot * 3.0);
                signal.Tone(0, dot);
            }

            signal.Tone(0, dot * 2.0);
        }
    }

    private static Snapshot ReadLive(Results results) =>
        results.Read(14025000, "CW", "Live", 0, 0, 0, null, false, true, []);

    private static void PushArbitrary(Bank bank, ReadOnlySpan<float> audio, int seed, int minChunk = 1, int maxChunk = 1493)
    {
        var rng = new Random(seed);
        int pos = 0;
        while (pos < audio.Length)
        {
            int size = Math.Min(rng.Next(minChunk, maxChunk + 1), audio.Length - pos);
            bank.Push(audio.Slice(pos, size));
            pos += size;
        }
    }

    private static float[] Scale(float[] samples, float gain)
    {
        var scaled = new float[samples.Length];
        for (int i = 0; i < samples.Length; i++)
        {
            scaled[i] = samples[i] * gain;
        }

        return scaled;
    }

    private static void LiveBeforeEofChecks(Action<bool, string> check)
    {
        foreach (Mode mode in new[] { Mode.CW, Mode.Auto })
        {
            var part1 = new Signals(noise: 0.04);
            AppendMorse(part1, "CQ CQ DE TEST ", 700, 18, leadingGap: true);
            float[] firstSamples = part1.Samples();

            var part2 = new Signals(noise: 0.04);
            AppendMorse(part2, "73", 700, 18);
            part2.Tone(0, 650);
            float[] tailSamples = part2.Samples();

            var results = new Results(mode);
            var bank = new Bank(mode, Quality.Balanced, results);

            PushArbitrary(bank, firstSamples, seed: 11);
            Snapshot mid = ReadLive(results);
            bool midOk = mid.Mode == Mode.CW && mid.Text.Contains("CQ", StringComparison.Ordinal) &&
                         mid.Text.Contains("DE", StringComparison.Ordinal);

            PushArbitrary(bank, tailSamples, seed: 17);
            Snapshot end = ReadLive(results);
            bool endOk = end.Mode == Mode.CW &&
                         end.Text.Contains("CQ CQ DE TEST 73", StringComparison.Ordinal);

            check(midOk && endOk,
                $"CW live stream before EOF ({mode}, no Flush): mid=[{mid.Text.Trim()}], end=[{end.Text.Trim()}]");
        }
    }

    private static void ArbitrarySplitChecks(Action<bool, string> check)
    {
        var signal = new Signals(noise: 0.03);
        AppendMorse(signal, "CQ DE K1ABC", 780, 22, leadingGap: true);
        signal.Tone(0, 600);
        float[] samples = signal.Samples();

        int[] tinyPattern = [1, 2, 3, 5, 7, 11, 13, 19, 29, 43];
        var tinyResults = new Results(Mode.CW);
        var tinyBank = new Bank(Mode.CW, Quality.Balanced, tinyResults);
        int pos = 0;
        int step = 0;
        while (pos < samples.Length)
        {
            int n = Math.Min(tinyPattern[step++ % tinyPattern.Length], samples.Length - pos);
            tinyBank.Push(samples.AsSpan(pos, n));
            pos += n;
        }

        Snapshot tinySnap = ReadLive(tinyResults);

        var oddResults = new Results(Mode.Auto);
        var oddBank = new Bank(Mode.Auto, Quality.Balanced, oddResults);
        PushArbitrary(oddBank, samples, seed: 99, minChunk: 3, maxChunk: 2111);
        Snapshot oddSnap = ReadLive(oddResults);

        check(tinySnap.Text.Trim() == "CQ DE K1ABC" &&
              oddSnap.Mode == Mode.CW && oddSnap.Text.Trim() == "CQ DE K1ABC",
            $"CW arbitrary chunk splits (no Flush): tiny=[{tinySnap.Text.Trim()}], oddAuto=[{oddSnap.Text.Trim()}]");
    }

    private static void SilenceTailFinalCharChecks(Action<bool, string> check)
    {
        var body = new Signals(noise: 0.03);
        body.Tone(0, 500);
        AppendMorse(body, "CQ DE K1", 720, 20);
        // Append final 'Z' (--..) with only a 1-dot mark gap after the last dot, no inter-letter gap yet.
        double dot = 1200.0 / 20.0;
        foreach (char s in "--..")
        {
            body.Tone(720, s == '.' ? dot : dot * 3.0);
            body.Tone(0, dot);
        }

        var silence = new Signals(noise: 0.03);
        silence.Tone(0, 500);

        foreach (Mode mode in new[] { Mode.CW, Mode.Auto })
        {
            var results = new Results(mode);
            var bank = new Bank(mode, Quality.Balanced, results);
            PushArbitrary(bank, body.Samples(), seed: 31, minChunk: 17, maxChunk: 401);
            Snapshot beforeTail = ReadLive(results);

            PushArbitrary(bank, silence.Samples(), seed: 37, minChunk: 17, maxChunk: 401);
            Snapshot afterTail = ReadLive(results);

            bool ok = afterTail.Mode == Mode.CW &&
                      beforeTail.Text.Contains("CQ DE K1", StringComparison.Ordinal) &&
                      !beforeTail.Text.Trim().EndsWith("K1Z", StringComparison.Ordinal) &&
                      afterTail.Text.Trim().EndsWith("K1Z", StringComparison.Ordinal);
            check(ok,
                $"CW silence tail emits final char ({mode}, no Flush): before=[{beforeTail.Text.Trim()}], after=[{afterTail.Text.Trim()}]");
        }
    }

    private static void VeryLowGainChecks(Action<bool, string> check)
    {
        foreach (float gain in new[] { 0.002f, 0.0001f })
        {
            var part1 = new Signals(noise: 0.03);
            AppendMorse(part1, "CQ DE TEST ", 680, 18, leadingGap: true);
            float[] first = Scale(part1.Samples(), gain);

            var part2 = new Signals(noise: 0.03);
            AppendMorse(part2, "73", 680, 18);
            part2.Tone(0, 600);
            float[] second = Scale(part2.Samples(), gain);

            foreach (Mode mode in new[] { Mode.CW, Mode.Auto })
            {
                var results = new Results(mode);
                var bank = new Bank(mode, Quality.Balanced, results);

                PushArbitrary(bank, first, seed: 53);
                Snapshot mid = ReadLive(results);

                PushArbitrary(bank, second, seed: 59);
                Snapshot end = ReadLive(results);

                bool ok = mid.Mode == Mode.CW && mid.Text.Contains("CQ", StringComparison.Ordinal) &&
                          end.Mode == Mode.CW && end.Text.Contains("CQ DE TEST 73", StringComparison.Ordinal);
                check(ok,
                    $"CW very low gain {gain:0.####} ({mode}, no Flush): mid=[{mid.Text.Trim()}], end=[{end.Text.Trim()}]");
            }
        }
    }

    private static void LowGain48kPrefixChecks(Action<bool, string> check)
    {
        const string expected = "SOS SOS SOS SOS";
        var silentBlock = new float[480];
        var cwSrc = new Signals(noise: 0.03, rate: 48000);
        cwSrc.Morse(700, 18);
        float[] scaled = Scale(cwSrc.Samples(), 0.005f);

        foreach (Mode mode in new[] { Mode.CW, Mode.Auto })
        {
            var results = new Results(mode);
            var bank = new Bank(mode, Quality.Balanced, results);
            var converter = new AudioConverter(48000, bank);

            for (int i = 0; i < 12; i++)
            {
                converter.Push(silentBlock);
            }

            for (int pos = 0; pos < scaled.Length; pos += 1920)
            {
                int n = Math.Min(1920, scaled.Length - pos);
                converter.Push(scaled.AsSpan(pos, n));
            }

            Snapshot snap = ReadLive(results);
            Diagnostics diag = bank.Metrics.Read();
            string text = snap.Text.Trim();
            bool ok = snap.Mode == Mode.CW &&
                      snap.CanSave &&
                      text == expected &&
                      diag.TrackedMode == Mode.CW &&
                      diag.Locked &&
                      diag.PitchHz is >= 620.0 and <= 760.0 &&
                      diag.Wpm is >= 13.0 and <= 23.0;
            check(ok,
                $"桥接低增益 48 kHz CW 实时首字符精确匹配 / CW 48 kHz AudioConverter low-gain 0.005 exact prefix ({mode}, no Flush): text=[{text}], mode={snap.Mode}, locked={diag.Locked}, pitch={diag.PitchHz:F0}, wpm={diag.Wpm:F1}");
        }
    }

    private static void OffsetAndReacquireChecks(Action<bool, string> check)
    {
        // 1. Auto-pitch live reacquire after short gap and large pitch + speed jump.
        var first = new Signals(noise: 0.03);
        AppendMorse(first, "CQ DE TEST", 700, 18, leadingGap: true);
        first.Tone(0, 1200);

        var second = new Signals(noise: 0.03);
        AppendMorse(second, "SOS DE K1", 980, 22);
        second.Tone(0, 650);

        foreach (Mode mode in new[] { Mode.CW, Mode.Auto })
        {
            var results = new Results(mode);
            var bank = new Bank(mode, Quality.Balanced, results);

            PushArbitrary(bank, first.Samples(), seed: 71);
            Snapshot beforeJump = ReadLive(results);

            PushArbitrary(bank, second.Samples(), seed: 73);
            Snapshot afterJump = ReadLive(results);
            Diagnostics diag = bank.Metrics.Read();

            bool ok = beforeJump.Mode == Mode.CW &&
                      beforeJump.Text.Contains("CQ DE TEST", StringComparison.Ordinal) &&
                      afterJump.Mode == Mode.CW &&
                      afterJump.Text.Contains("SOS", StringComparison.Ordinal) &&
                      afterJump.Text.Contains("K1", StringComparison.Ordinal) &&
                      Math.Abs(diag.PitchHz - 980.0) < 35.0;
            check(ok,
                $"CW pitch/speed reacquire ({mode}, no Flush): before=[{beforeJump.Text.Trim()}], after=[{afterJump.Text.Trim()}], pitch={diag.PitchHz:F0}");
        }

        // 2. Auto-pitch unlock and reacquire after long idle (> 3.5 s) at a different pitch.
        var idleStream = new Signals(noise: 0.03);
        AppendMorse(idleStream, "CQ DE W1", 620, 16, leadingGap: true);
        idleStream.Tone(0, 3800);
        AppendMorse(idleStream, "TEST 73", 1040, 24);
        idleStream.Tone(0, 600);

        var idleResults = new Results(Mode.CW);
        var idleBank = new Bank(Mode.CW, Quality.Balanced, idleResults);
        PushArbitrary(idleBank, idleStream.Samples(), seed: 79);
        Snapshot idleSnap = ReadLive(idleResults);
        check(idleSnap.Text.Contains("CQ DE W1", StringComparison.Ordinal) &&
              idleSnap.Text.Contains("TEST 73", StringComparison.Ordinal),
            $"CW long-idle unlock and reacquire (no Flush): [{idleSnap.Text.Trim()}]");

        // 3. Manual pitch tolerates modest frequency offset (+18 Hz) and still rejects far-off carrier.
        var offsetSig = new Signals(noise: 0.04);
        AppendMorse(offsetSig, "CQ DE TEST", 718, 18, leadingGap: true);
        offsetSig.Tone(0, 600);

        var manualResults = new Results(Mode.CW);
        var manualBank = new Bank(Mode.CW, Quality.Balanced, manualResults,
            tuning: new Tuning { CwPitchHz = 700, CwWpm = 18 });
        PushArbitrary(manualBank, offsetSig.Samples(), seed: 83);
        Snapshot manualSnap = ReadLive(manualResults);
        check(manualSnap.Text.Contains("CQ DE TEST", StringComparison.Ordinal),
            $"CW manual pitch +18 Hz offset decodes live (no Flush): [{manualSnap.Text.Trim()}]");

        var farSig = new Signals(noise: 0.04);
        AppendMorse(farSig, "CQ DE TEST", 1150, 18, leadingGap: true);
        farSig.Tone(0, 600);

        var farResults = new Results(Mode.CW);
        var farBank = new Bank(Mode.CW, Quality.Balanced, farResults,
            tuning: new Tuning { CwPitchHz = 700, CwWpm = 18 });
        PushArbitrary(farBank, farSig.Samples(), seed: 89);
        Snapshot farSnap = ReadLive(farResults);
        check(string.IsNullOrWhiteSpace(farSnap.Text),
            $"CW manual pitch rejects far-off 1150 Hz carrier (no Flush): [{farSnap.Text.Trim()}]");
    }

    private static void PureNoiseRejectionChecks(Action<bool, string> check)
    {
        foreach (double noiseLevel in new[] { 0.005, 0.08, 0.40 })
        {
            var noise = new Signals(noise: noiseLevel);
            noise.Tone(0, 10000);
            float[] samples = noise.Samples();

            foreach (var (label, mode, tuning) in new (string, Mode, Tuning?)[]
            {
                ("Auto", Mode.Auto, null),
                ("CW", Mode.CW, null),
                ("CW manual", Mode.CW, new Tuning { CwPitchHz = 700, CwWpm = 18 })
            })
            {
                var results = new Results(mode);
                var bank = new Bank(mode, Quality.Balanced, results, tuning: tuning);
                PushArbitrary(bank, samples, seed: 101);
                Snapshot snap = ReadLive(results);
                check(string.IsNullOrWhiteSpace(snap.Text) && !snap.CanSave,
                    $"CW pure noise {noiseLevel:0.###} rejected ({label}, no Flush): mode={snap.Mode}, text=[{snap.Text.Trim()}]");
            }
        }
    }
}
