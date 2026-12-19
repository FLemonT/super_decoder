using SuperDecoder;

internal static class FtxChecks
{
    private const int SampleRate = 12000;
    private const string ExpectedTestMessage = "CQ K1ABC FN42";
    private const string ExpectedRealWavMessage = "GJ0KYZ RK9AX MO05";
    private static readonly string[] ExpectedSecondRealWavMessages =
    [
        "CQ R7IW LN35",
        "CQ TA6CQ KN70",
        "OH3NIV ZS6S -03",
        "CQ DX R6WA LN32"
    ];

    private sealed class CollectingSink : ISink
    {
        public readonly List<string> Lines = [];
        public readonly List<(Mode Mode, double Confidence)> Detections = [];

        public void Detect(Mode mode, double confidence) => Detections.Add((mode, confidence));

        public void Line(Mode mode, int y, int height, ReadOnlySpan<int> argb) { }

        public void Text(Mode mode, string text)
        {
            foreach (string raw in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (line.Length > 0)
                    Lines.Add(line);
            }
        }
    }

    public static void Run(Action<bool, string> check)
    {
        byte[] ft8Tones = new byte[79];
        int ft8Count = FtxDecoder.GetTestTones(ft4: false, ft8Tones);
        check(ft8Count == 79 && ft8Tones.All(t => t < 8), $"FT8 test tone vector count={ft8Count}");

        byte[] ft4Tones = new byte[105];
        int ft4Count = FtxDecoder.GetTestTones(ft4: true, ft4Tones);
        check(ft4Count == 105 && ft4Tones.All(t => t < 4), $"FT4 test tone vector count={ft4Count}");

        float[] ft8Tx = Synthesize(ft8Tones, ft4: false, baseHz: 1500.0, amplitude: 0.5f);
        float[] ft4Tx = Synthesize(ft4Tones, ft4: true, baseHz: 1400.0, amplitude: 0.5f);

        // FT8: arbitrary chunk splits + leading offset, NO Flush, NO duplicates.
        {
            float[] stream = PlaceWithOffsets(ft8Tx, leadingSamples: (int)(3.7 * SampleRate), trailingSamples: (int)(2.5 * SampleRate));
            var sink = new CollectingSink();
            var decoder = new FtxDecoder(Mode.Ft8, Quality.Balanced, sink);
            PushArbitraryChunks(decoder, stream, seed: 101);
            check(sink.Lines.Count == 1 &&
                  sink.Lines[0].Contains(ExpectedTestMessage, StringComparison.Ordinal) &&
                  sink.Detections.Count > 0 && sink.Detections.All(d => d.Mode == Mode.Ft8),
                $"FT8 offset streaming without Flush or duplicates ({sink.Lines.Count}: {string.Join(" | ", sink.Lines)})");
        }

        // FT4: arbitrary chunk splits + leading offset, NO Flush, NO duplicates.
        {
            float[] stream = PlaceWithOffsets(ft4Tx, leadingSamples: (int)(2.3 * SampleRate), trailingSamples: (int)(1.5 * SampleRate));
            var sink = new CollectingSink();
            var decoder = new FtxDecoder(Mode.Ft4, Quality.Balanced, sink);
            PushArbitraryChunks(decoder, stream, seed: 202);
            check(sink.Lines.Count == 1 &&
                  sink.Lines[0].Contains(ExpectedTestMessage, StringComparison.Ordinal) &&
                  sink.Detections.Count > 0 && sink.Detections.All(d => d.Mode == Mode.Ft4),
                $"FT4 offset streaming without Flush or duplicates ({sink.Lines.Count}: {string.Join(" | ", sink.Lines)})");
        }

        // FT8: partial first/last window decoded via Flush with trailing zero padding.
        {
            var sink = new CollectingSink();
            var decoder = new FtxDecoder(Mode.Ft8, Quality.Balanced, sink);
            PushArbitraryChunks(decoder, ft8Tx, seed: 303);
            decoder.Flush();
            check(sink.Lines.Count == 1 && sink.Lines[0].Contains(ExpectedTestMessage, StringComparison.Ordinal),
                $"FT8 partial window Flush ({sink.Lines.Count}: {string.Join(" | ", sink.Lines)})");
        }

        // Repeats on next full slot are emitted once per slot.
        {
            float[] twoFt8 = new float[31 * SampleRate];
            ft8Tx.CopyTo(twoFt8, (int)(0.8 * SampleRate));
            ft8Tx.CopyTo(twoFt8, (int)(15.8 * SampleRate));
            var sink = new CollectingSink();
            var decoder = new FtxDecoder(Mode.Ft8, Quality.Balanced, sink);
            PushArbitraryChunks(decoder, twoFt8, seed: 404);
            check(sink.Lines.Count == 2 && sink.Lines.All(l => l.Contains(ExpectedTestMessage, StringComparison.Ordinal)),
                $"FT8 repeat on next full slot ({sink.Lines.Count})");
        }
        {
            float[] twoFt4 = new float[(int)(14.5 * SampleRate)];
            ft4Tx.CopyTo(twoFt4, (int)(0.4 * SampleRate));
            ft4Tx.CopyTo(twoFt4, (int)(7.9 * SampleRate));
            var sink = new CollectingSink();
            var decoder = new FtxDecoder(Mode.Ft4, Quality.Balanced, sink);
            PushArbitraryChunks(decoder, twoFt4, seed: 505);
            check(sink.Lines.Count == 2 && sink.Lines.All(l => l.Contains(ExpectedTestMessage, StringComparison.Ordinal)),
                $"FT4 repeat on next full slot ({sink.Lines.Count})");
        }

        // Silence and white noise rejection for both FT8 and FT4 across Balanced and Detail.
        CheckRejects(Mode.Ft8, 20 * SampleRate, Quality.Balanced, check);
        CheckRejects(Mode.Ft8, 20 * SampleRate, Quality.Detail, check);
        CheckRejects(Mode.Ft4, 10 * SampleRate, Quality.Balanced, check);
        CheckRejects(Mode.Ft4, 10 * SampleRate, Quality.Detail, check);

        // Optional independent real FT8 WAV fixtures via AudioFile.
        string? wavPath = Environment.GetEnvironmentVariable("SUPERDECODER_FT8_WAV");
        if (!string.IsNullOrWhiteSpace(wavPath))
        {
            if (!File.Exists(wavPath))
            {
                check(false, $"SUPERDECODER_FT8_WAV not found: {wavPath}");
            }
            else
            {
                var sink = new CollectingSink();
                var decoder = new FtxDecoder(Mode.Ft8, Quality.Detail, sink);
                AudioFile.Decode(wavPath, InputKind.Wav, 0, decoder, _ => { }, CancellationToken.None);
                check(sink.Lines.Any(l => l.Contains(ExpectedRealWavMessage, StringComparison.Ordinal)),
                    $"real FT8 WAV decode Detail ({sink.Lines.Count}: {string.Join(" | ", sink.Lines)})");
            }
        }

        string? secondWavPath = Environment.GetEnvironmentVariable("SUPERDECODER_FT8_SECOND_WAV");
        if (string.IsNullOrWhiteSpace(secondWavPath))
            secondWavPath = Environment.GetEnvironmentVariable("SUPERDECODER_FT8_SECOND");

        if (!string.IsNullOrWhiteSpace(secondWavPath))
        {
            if (!File.Exists(secondWavPath))
            {
                check(false, $"SUPERDECODER_FT8_SECOND_WAV not found: {secondWavPath}");
            }
            else
            {
                var sink = new CollectingSink();
                var decoder = new FtxDecoder(Mode.Ft8, Quality.Balanced, sink);
                AudioFile.Decode(secondWavPath, InputKind.Wav, 0, decoder, _ => { }, CancellationToken.None);
                bool allFound = ExpectedSecondRealWavMessages.All(expected =>
                    sink.Lines.Any(l => l.Contains(expected, StringComparison.Ordinal)));
                check(allFound,
                    $"second real FT8 WAV decode Balanced ({sink.Lines.Count}: {string.Join(" | ", sink.Lines)})");
            }
        }
    }

    private static void CheckRejects(Mode mode, int length, Quality quality, Action<bool, string> check)
    {
        float[] silence = new float[length];
        var silenceSink = new CollectingSink();
        var silenceDecoder = new FtxDecoder(mode, quality, silenceSink);
        silenceDecoder.Push(silence);
        silenceDecoder.Flush();
        check(silenceSink.Lines.Count == 0 && silenceSink.Detections.Count == 0,
            $"{mode} {quality} silence rejection ({silenceSink.Lines.Count} lines)");

        float[] noise = new float[length];
        var rand = new Random(mode == Mode.Ft8 ? 707 : 808);
        for (int i = 0; i < noise.Length; i++)
            noise[i] = (rand.NextSingle() * 2f - 1f) * 0.5f;

        var noiseSink = new CollectingSink();
        var noiseDecoder = new FtxDecoder(mode, quality, noiseSink);
        PushArbitraryChunks(noiseDecoder, noise, seed: 909);
        noiseDecoder.Flush();
        check(noiseSink.Lines.Count == 0 && noiseSink.Detections.Count == 0,
            $"{mode} {quality} white noise rejection ({noiseSink.Lines.Count} lines)");
    }

    private static float[] PlaceWithOffsets(float[] signal, int leadingSamples, int trailingSamples)
    {
        float[] buffer = new float[leadingSamples + signal.Length + trailingSamples];
        signal.CopyTo(buffer, leadingSamples);
        return buffer;
    }

    private static void PushArbitraryChunks(IDecoder decoder, float[] audio, int seed)
    {
        var rand = new Random(seed);
        int pos = 0;
        while (pos < audio.Length)
        {
            int block = Math.Min(rand.Next(1, 2048), audio.Length - pos);
            decoder.Push(audio.AsSpan(pos, block));
            pos += block;
        }
    }

    // Continuous-phase FSK modulation at 12000 Hz matching FT8 (6.25 Hz / 0.160 s) and FT4 (20.833 Hz / 0.048 s).
    private static float[] Synthesize(ReadOnlySpan<byte> tones, bool ft4, double baseHz, float amplitude)
    {
        int symbolSamples = ft4 ? 576 : 1920;
        double toneSpacing = ft4 ? (1.0 / 0.048) : 6.25;
        int total = tones.Length * symbolSamples;
        float[] samples = new float[total];
        int ramp = Math.Min(120, symbolSamples / 4);
        double phase = 0.0;
        int idx = 0;

        for (int sym = 0; sym < tones.Length; sym++)
        {
            double dPhase = 2.0 * Math.PI * (baseHz + tones[sym] * toneSpacing) / SampleRate;
            for (int n = 0; n < symbolSamples; n++)
            {
                phase += dPhase;
                if (phase >= 2.0 * Math.PI)
                    phase -= 2.0 * Math.PI;

                float env = 1f;
                if (idx < ramp)
                    env = 0.5f - 0.5f * MathF.Cos(MathF.PI * idx / ramp);
                else if (idx >= total - ramp)
                    env = 0.5f - 0.5f * MathF.Cos(MathF.PI * (total - 1 - idx) / ramp);

                samples[idx++] = amplitude * env * (float)Math.Sin(phase);
            }
        }

        return samples;
    }
}
