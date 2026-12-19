using SuperDecoder;

internal static class DigitalReleaseChecks
{
    private const int SampleRate = 12000;

    public static void Run(Action<bool, string> check)
    {
        NavtexProtocolChecks(check);
        NavtexFalsePositiveChecks(check);
        PskReleaseChecks(check);
    }

    private sealed class StreamingSink : ISink
    {
        private readonly List<(Mode Mode, double Confidence)> _detects = [];
        private readonly Dictionary<Mode, string> _texts = [];

        public void Detect(Mode mode, double confidence) => _detects.Add((mode, confidence));

        public void Line(Mode mode, int y, int height, ReadOnlySpan<int> argb) { }

        public void Text(Mode mode, string text)
        {
            if (!_texts.TryGetValue(mode, out string? existing))
            {
                existing = string.Empty;
            }

            _texts[mode] = existing + text;
        }

        public bool HasDetect(Mode mode, double minConfidence = 0.55) =>
            _detects.Exists(d => d.Mode == mode && d.Confidence >= minConfidence);

        public string GetText(Mode mode) => _texts.TryGetValue(mode, out string? t) ? t : string.Empty;
    }

    private static Snapshot DecodeBank(Mode mode, float[] audio, bool flush = true)
    {
        var results = new Results(mode);
        var bank = new Bank(mode, Quality.Balanced, results);
        PushChunked(bank, audio, seed: 37);
        if (flush)
        {
            bank.Flush();
        }

        return results.Read(518000, "USB", "ReleaseCheck", 0, 0, 1, null, false, false, []);
    }

    private static void PushChunked(IDecoder decoder, float[] audio, int seed)
    {
        int pos = 0;
        var rng = new Random(seed);
        while (pos < audio.Length)
        {
            int block = Math.Min(rng.Next(48, 1300), audio.Length - pos);
            decoder.Push(audio.AsSpan(pos, block));
            pos += block;
        }
    }

    private static float[] BuildNavtexAudio(
        string message,
        bool inverted = false,
        double offsetHz = 0.0,
        int phasingPairs = 8,
        int trailingIdlePairs = 3,
        double leadingNoiseSec = 0.0,
        double noise = 0.012,
        int damageDxPair = -1,
        int damageDxBit = 0,
        int damageRxPair = -1,
        int damageRxBit = 0,
        int seed = 101)
    {
        // Independent ITU-R M.476-5 7-unit code table (transmission order, B=0 high tone, Y=1 low tone).
        const string ph1 = "BBBBYYY"; // alpha / RQ / Phasing Signal 1
        const string ph2 = "YBBYYBB"; // beta  / Phasing Signal 2
        const string ltrs = "YBYBBYB";
        const string figs = "YBBYBBY";
        const string sp = "YYBBBYB";
        const string cr = "YYYBBBB";
        const string lf = "YYBBYBB";

        var letterMap = new Dictionary<char, string>
        {
            ['A'] = "BBBYYYB", ['B'] = "YBYYBBB", ['C'] = "BYBBBYY", ['D'] = "BBYYBYB",
            ['E'] = "YBBYBYB", ['F'] = "BBYBBYY", ['G'] = "BYBYBBY", ['H'] = "BYYBYBB",
            ['I'] = "BYBBYYB", ['J'] = "BBBYBYY", ['K'] = "YBBBBYY", ['L'] = "BYBYYBB",
            ['M'] = "BYYBBBY", ['N'] = "BYYBBYB", ['O'] = "BYYYBBB", ['P'] = "BYBBYBY",
            ['Q'] = "YBBBYBY", ['R'] = "BYBYBYB", ['S'] = "BBYBYYB", ['T'] = "YYBYBBB",
            ['U'] = "YBBBYYB", ['V'] = "YYBBBBY", ['W'] = "BBBYYBY", ['X'] = "YBYBBBY",
            ['Y'] = "BBYBYBY", ['Z'] = "BBYYYBB"
        };
        var figureMap = new Dictionary<char, string>
        {
            ['-'] = "BBBYYYB", ['?'] = "YBYYBBB", [':'] = "BYBBBYY", ['3'] = "YBBYBYB",
            ['8'] = "BYBBYYB", ['('] = "YBBBBYY", [')'] = "BYBYYBB", ['.'] = "BYYBBBY",
            [','] = "BYYBBYB", ['9'] = "BYYYBBB", ['0'] = "BYBBYBY", ['1'] = "YBBBYBY",
            ['4'] = "BYBYBYB", ['\''] = "BBYBYYB", ['5'] = "YYBYBBB", ['7'] = "YBBBYYB",
            ['='] = "YYBBBBY", ['2'] = "BBBYYBY", ['/'] = "YBYBBBY", ['6'] = "BBYBYBY",
            ['+'] = "BBYYYBB"
        };

        var dx = new List<string>();
        for (int i = 0; i < phasingPairs; i++) dx.Add(ph2);
        dx.Add(ltrs);
        bool inFigs = false;
        foreach (char ch in message.ToUpperInvariant())
        {
            if (ch == '\n') { dx.Add(cr); dx.Add(lf); continue; }
            if (ch == ' ') { dx.Add(sp); continue; }
            if (letterMap.TryGetValue(ch, out string? lw))
            {
                if (inFigs) { dx.Add(ltrs); inFigs = false; }
                dx.Add(lw);
            }
            else if (figureMap.TryGetValue(ch, out string? fw))
            {
                if (!inFigs) { dx.Add(figs); inFigs = true; }
                dx.Add(fw);
            }
        }
        for (int i = 0; i < trailingIdlePairs; i++) dx.Add(ph1);

        var slots = new List<string>(dx.Count * 2);
        for (int k = 0; k < dx.Count; k++)
        {
            string dxWord = dx[k];
            string rxWord = k >= 2 ? dx[k - 2] : ph1;
            if (rxWord == ph2) rxWord = ph1;
            if (k == damageDxPair) dxWord = FlipBit(dxWord, damageDxBit);
            if (k == damageRxPair) rxWord = FlipBit(rxWord, damageRxBit);
            slots.Add(dxWord);
            slots.Add(rxWord);
        }

        var samples = new List<float>();
        var rng = new Random(seed);
        double phase = 0.0;
        int lead = (int)Math.Round(leadingNoiseSec * SampleRate);
        for (int i = 0; i < lead; i++)
        {
            samples.Add((float)((rng.NextDouble() * 2.0 - 1.0) * Math.Max(noise, 0.03)));
        }

        const int bitSamples = SampleRate / 100; // 100 Bd = 120 samples/bit
        double markHz = (inverted ? 1785.0 : 1615.0) + offsetHz; // Y
        double spaceHz = (inverted ? 1615.0 : 1785.0) + offsetHz; // B
        foreach (string word in slots)
        {
            foreach (char unit in word)
            {
                double freq = unit == 'Y' ? markHz : spaceHz;
                double step = 2.0 * Math.PI * freq / SampleRate;
                for (int n = 0; n < bitSamples; n++)
                {
                    phase += step;
                    double v = 0.55 * Math.Sin(phase) + (rng.NextDouble() * 2.0 - 1.0) * noise;
                    samples.Add((float)v);
                }
            }
        }

        return samples.ToArray();
    }

    private static string FlipBit(string word, int index)
    {
        char[] chars = word.ToCharArray();
        int i = Math.Clamp(index, 0, chars.Length - 1);
        chars[i] = chars[i] == 'Y' ? 'B' : 'Y';
        return new string(chars);
    }

    private static void NavtexProtocolChecks(Action<bool, string> check)
    {
        const string msg = "ZCZC EA42 GALE WARNING 518 NNNN";

        // 1. Real-time streaming BEFORE Flush().
        var streamSink = new StreamingSink();
        var decoder = new NavtexDecoder(Mode.Navtex, Quality.Balanced, streamSink);
        PushChunked(decoder, BuildNavtexAudio(msg), seed: 11);
        string liveText = streamSink.GetText(Mode.Navtex);
        check(streamSink.HasDetect(Mode.Navtex) &&
              liveText.Contains("ZCZC EA42 GALE WARNING 518 NNNN"),
            $"NAVTEX streams full bulletin before Flush(): {liveText.Replace("\n", " | ")}");

        // 2. Inverted polarity (Mark/Space swapped: Y=1785 Hz, B=1615 Hz).
        var invSnap = DecodeBank(Mode.Navtex, BuildNavtexAudio(msg, inverted: true));
        check(invSnap.Mode == Mode.Navtex &&
              invSnap.Text.Contains("ZCZC EA42 GALE WARNING 518 NNNN"),
            $"NAVTEX inverted polarity decode: {invSnap.Text.Replace("\n", " | ")}");

        // 3. Global Auto locks onto independent vector before Flush().
        var autoSnap = DecodeBank(Mode.Auto, BuildNavtexAudio(msg, phasingPairs: 10), flush: false);
        check(autoSnap.Mode == Mode.Navtex && autoSnap.Text.Contains("GALE WARNING 518"),
            $"NAVTEX Auto lock before Flush ({autoSnap.Mode}): {autoSnap.Text.Replace("\n", " | ")}");

        // 4. FEC diversity: single-bit DX error and RX error recovered, plus corrupted idle RX does not invent chars.
        int firstZPair = 8 + 1;
        int endIdlePair = 8 + 1 + msg.Length + 2; // inside trailing idle after 'N'
        var fecAudio = BuildNavtexAudio(
            msg,
            trailingIdlePairs: 4,
            damageDxPair: firstZPair,
            damageDxBit: 1,
            damageRxPair: endIdlePair,
            damageRxBit: 3);
        var fecSnap = DecodeBank(Mode.Navtex, fecAudio);
        check(fecSnap.Mode == Mode.Navtex &&
              fecSnap.Text.Contains("ZCZC EA42 GALE WARNING 518 NNNN"),
            $"NAVTEX FEC diversity & idle guard: {fecSnap.Text.Replace("\n", " | ")}");

        // 5. Truncated stream (no trailing idle Phasing1) still flushes last pending DX chars on Flush().
        var truncSnap = DecodeBank(Mode.Navtex, BuildNavtexAudio("ZCZC AB01 TEST", trailingIdlePairs: 0));
        check(truncSnap.Mode == Mode.Navtex && truncSnap.Text.Contains("TEST"),
            $"NAVTEX truncated stream Flush recovers tail: {truncSnap.Text.Replace("\n", " | ")}");

        // 6. 100 Bd shifts (+85 Hz and -95 Hz) and leading noise recovery.
        var hiShift = DecodeBank(Mode.Navtex, BuildNavtexAudio(msg, offsetHz: 85.0));
        check(hiShift.Mode == Mode.Navtex && hiShift.Text.Contains("GALE WARNING 518"),
            $"NAVTEX +85 Hz shift: {hiShift.Text.Replace("\n", " | ")}");

        var loShift = DecodeBank(Mode.Navtex, BuildNavtexAudio(msg, offsetHz: -95.0));
        check(loShift.Mode == Mode.Navtex && loShift.Text.Contains("GALE WARNING 518"),
            $"NAVTEX -95 Hz shift: {loShift.Text.Replace("\n", " | ")}");

        var noiseRec = DecodeBank(Mode.Navtex, BuildNavtexAudio(msg, phasingPairs: 10, leadingNoiseSec: 1.5, noise: 0.025));
        check(noiseRec.Mode == Mode.Navtex && noiseRec.Text.Contains("GALE WARNING 518"),
            $"NAVTEX noise recovery: {noiseRec.Text.Replace("\n", " | ")}");
    }

    private static void NavtexFalsePositiveChecks(Action<bool, string> check)
    {
        var rng = new Random(999);

        // White noise control.
        var white = new float[SampleRate * 6];
        for (int i = 0; i < white.Length; i++) white[i] = (float)((rng.NextDouble() * 2.0 - 1.0) * 0.15);
        var whiteSnap = DecodeBank(Mode.Navtex, white);
        check(string.IsNullOrWhiteSpace(whiteSnap.Text),
            $"NAVTEX false-positive control (white noise): '{whiteSnap.Text}'");

        // Pure carrier control (1615 Hz).
        var carrier = new float[SampleRate * 6];
        for (int i = 0; i < carrier.Length; i++) carrier[i] = (float)(0.5 * Math.Sin(2.0 * Math.PI * 1615.0 * i / SampleRate));
        var carrierSnap = DecodeBank(Mode.Navtex, carrier);
        check(string.IsNullOrWhiteSpace(carrierSnap.Text),
            $"NAVTEX false-positive control (carrier): '{carrierSnap.Text}'");

        // Random 100 Bd 170 Hz FSK (no phasing preamble).
        var randomFsk = new float[SampleRate * 6];
        double phase = 0.0;
        for (int sym = 0; sym < 600; sym++)
        {
            double hz = rng.Next(2) == 0 ? 1615.0 : 1785.0;
            double step = 2.0 * Math.PI * hz / SampleRate;
            for (int n = 0; n < 120; n++)
            {
                phase += step;
                randomFsk[sym * 120 + n] = (float)(0.5 * Math.Sin(phase));
            }
        }
        var fskSnap = DecodeBank(Mode.Navtex, randomFsk);
        check(string.IsNullOrWhiteSpace(fskSnap.Text),
            $"NAVTEX false-positive control (random FSK): '{fskSnap.Text}'");
    }

    private static float[] BuildPskAudio(double baud, string text, double offsetHz = 0.0, double noise = 0.01)
    {
        var varicode = new Dictionary<char, string>
        {
            [' '] = "1", ['c'] = "101111", ['q'] = "110111111", ['d'] = "101101",
            ['e'] = "11", ['k'] = "10111111", ['s'] = "10111", ['t'] = "101",
            ['o'] = "111", ['a'] = "1011", ['n'] = "1111"
        };

        var bits = new List<int>();
        for (int i = 0; i < 48; i++) bits.Add(0); // idle preamble
        foreach (char ch in text.ToLowerInvariant())
        {
            if (!varicode.TryGetValue(ch, out string? code)) continue;
            foreach (char b in code) bits.Add(b == '1' ? 1 : 0);
            bits.Add(0);
            bits.Add(0);
        }
        for (int i = 0; i < 16; i++) bits.Add(0);

        var rng = new Random(77);
        double symSamples = SampleRate / baud;
        double clock = 0.0;
        double phase = 0.0;
        double step = 2.0 * Math.PI * (1000.0 + offsetHz) / SampleRate;
        int polarity = 1;
        var samples = new List<float>();
        foreach (int bit in bits)
        {
            if (bit == 0) polarity = -polarity;
            clock += symSamples;
            int end = (int)Math.Round(clock);
            while (samples.Count < end)
            {
                phase += step;
                samples.Add((float)(0.55 * polarity * Math.Sin(phase) + (rng.NextDouble() * 2.0 - 1.0) * noise));
            }
        }

        return samples.ToArray();
    }

    private static void PskReleaseChecks(Action<bool, string> check)
    {
        const string text = "cq test cq test cq test ";
        foreach ((Mode mode, double baud) in new[] { (Mode.Bpsk125, 125.0), (Mode.Bpsk250, 250.0) })
        {
            var direct = DecodeBank(mode, BuildPskAudio(baud, text), flush: false);
            check(direct.Mode == mode && direct.Text.Contains("test", StringComparison.OrdinalIgnoreCase),
                $"{mode} direct stream before Flush ({direct.Mode}): {direct.Text.Trim()}");

            var auto = DecodeBank(Mode.BpskAuto, BuildPskAudio(baud, text), flush: false);
            check(auto.Mode == mode && auto.Text.Contains("test", StringComparison.OrdinalIgnoreCase),
                $"BpskAuto locks {mode} before Flush ({auto.Mode}): {auto.Text.Trim()}");
        }

        // Pure carrier false-positive control for BPSK.
        var carrier = new float[SampleRate * 2];
        for (int i = 0; i < carrier.Length; i++) carrier[i] = (float)(0.5 * Math.Sin(2.0 * Math.PI * 1000.0 * i / SampleRate));
        var carrierSnap = DecodeBank(Mode.BpskAuto, carrier);
        check(string.IsNullOrWhiteSpace(carrierSnap.Text),
            $"BpskAuto false-positive control (carrier): '{carrierSnap.Text}'");
    }
}
