using SuperDecoder;

internal static class SstvFreeChecks
{
    private sealed class CaptureSink : ISink
    {
        public readonly List<(Mode Mode, double Confidence)> Detects = [];
        public readonly List<(Mode Mode, int Y, int Height, int Width)> Lines = [];
        public int[]? FirstLine;
        public int[]? LastLine;
        public int MinRed = 255;
        public int MaxRed;

        public void Detect(Mode mode, double confidence) => Detects.Add((mode, confidence));

        public void Line(Mode mode, int y, int height, ReadOnlySpan<int> argb)
        {
            Lines.Add((mode, y, height, argb.Length));
            if (FirstLine is null)
                FirstLine = argb.ToArray();
            LastLine = argb.ToArray();
            for (int i = 0; i < argb.Length; i++)
            {
                int r = (argb[i] >> 16) & 255;
                if (r < MinRed) MinRed = r;
                if (r > MaxRed) MaxRed = r;
            }
        }

        public void Text(Mode mode, string text) { }
    }

    private static void Feed(SstvDecoder decoder, ReadOnlySpan<float> samples, int chunkSize = 512)
    {
        for (int offset = 0; offset < samples.Length; offset += chunkSize)
            decoder.Push(samples.Slice(offset, Math.Min(chunkSize, samples.Length - offset)));
    }

    public static void Run(Action<bool, string> check)
    {
        // 1. Direct free-run on real Martin1 signal (no VIS, Headerless=false, no Flush) extracts real pixels from first full scan.
        {
            var sig = new Signals(noise: 0.01);
            sig.Martin(2);
            var sink = new CaptureSink();
            var telemetry = new Telemetry();
            var decoder = new SstvDecoder(
                Mode.Martin1, Quality.Balanced, sink,
                new Tuning { Headerless = false }, telemetry, freeRun: true);
            Feed(decoder, sig.Samples());

            bool pixelOk = false;
            if (sink.FirstLine is { Length: 320 } row0)
            {
                int leftR = (row0[80] >> 16) & 255;
                int rightR = (row0[240] >> 16) & 255;
                int rightG = (row0[240] >> 8) & 255;
                int rightB = row0[240] & 255;
                pixelOk = leftR < 50 && rightR > 190 && rightG < 50 && rightB < 50;
            }

            Diagnostics diag = telemetry.Read();
            bool lowConf = sink.Detects.Count > 0 &&
                           sink.Detects.All(d => d.Mode == Mode.Martin1 && d.Confidence is > 0.0 and <= 0.35);
            check(sink.Lines.Count >= 1 && sink.Lines[0] == (Mode.Martin1, 0, 256, 320) &&
                  pixelOk && lowConf && !diag.Locked,
                $"SSTV free-run first-scan real pixel extraction without Flush (lines={sink.Lines.Count}, pixelOk={pixelOk}, locked={diag.Locked})");
        }

        // 2. Auto and SstvAuto fall back to Martin1 in free-run without VIS/sync or Flush.
        foreach (Mode autoMode in new[] { Mode.Auto, Mode.SstvAuto })
        {
            var noise = new Signals(noise: 0.25);
            noise.Tone(0, 1200);
            var sink = new CaptureSink();
            var telemetry = new Telemetry();
            var decoder = new SstvDecoder(autoMode, Quality.Eco, sink, null, telemetry, freeRun: true);
            Feed(decoder, noise.Samples());

            Diagnostics diag = telemetry.Read();
            bool lowConf = sink.Detects.Count > 0 &&
                           sink.Detects.All(d => d.Mode == Mode.Martin1 && d.Confidence is > 0.0 and <= 0.35);
            check(sink.Lines.Count >= 2 && sink.Lines[0] == (Mode.Martin1, 0, 256, 320) &&
                  sink.Lines[1].Y == 1 && lowConf && !diag.Locked,
                $"SSTV free-run {autoMode} defaults to Martin1 without Flush (lines={sink.Lines.Count}, locked={diag.Locked})");
        }

        // 3. Explicit requested SSTV mode honored in free-run on silence without Flush.
        {
            var sink = new CaptureSink();
            var telemetry = new Telemetry();
            var decoder = new SstvDecoder(Mode.Robot36, Quality.Eco, sink, null, telemetry, freeRun: true);
            Feed(decoder, new float[12000]);

            Diagnostics diag = telemetry.Read();
            bool lowConf = sink.Detects.Count > 0 &&
                           sink.Detects.All(d => d.Mode == Mode.Robot36 && d.Confidence is > 0.0 and <= 0.35);
            check(sink.Lines.Count >= 4 && sink.Lines[0] == (Mode.Robot36, 0, 240, 320) &&
                  lowConf && !diag.Locked,
                $"SSTV free-run honors fixed Robot36 on silence without Flush (lines={sink.Lines.Count}, locked={diag.Locked})");
        }

        // 4. Bypass abort-on-sync-loss on extended silence and broadband noise (> 4.0 s abort threshold, no Flush).
        {
            // Martin2 nominal line is 226.798 ms -> normal minAbortLines = 18 (~4.08 s). Feed 6.5 s (~28 lines).
            var sinkSilence = new CaptureSink();
            var telSilence = new Telemetry();
            var decSilence = new SstvDecoder(Mode.Martin2, Quality.Eco, sinkSilence, null, telSilence, freeRun: true);
            Feed(decSilence, new float[12000 * 6 + 6000], chunkSize: 1024);

            bool silenceContiguous = sinkSilence.Lines.Count >= 25;
            for (int i = 0; i < sinkSilence.Lines.Count && silenceContiguous; i++)
                silenceContiguous = sinkSilence.Lines[i].Mode == Mode.Martin2 && sinkSilence.Lines[i].Y == i;

            Diagnostics diagSilence = telSilence.Read();
            bool silenceLowConf = sinkSilence.Detects.Count > 0 &&
                                  sinkSilence.Detects.All(d => d.Confidence is > 0.0 and <= 0.35);
            check(silenceContiguous && silenceLowConf && !diagSilence.Locked,
                $"SSTV free-run bypasses abort-on-sync-loss on 6.5 s silence without Flush (lines={sinkSilence.Lines.Count}, locked={diagSilence.Locked})");

            var noiseSig = new Signals(noise: 0.45);
            noiseSig.Tone(0, 6500);
            var sinkNoise = new CaptureSink();
            var telNoise = new Telemetry();
            var decNoise = new SstvDecoder(Mode.Martin2, Quality.Eco, sinkNoise, null, telNoise, freeRun: true);
            Feed(decNoise, noiseSig.Samples(), chunkSize: 1024);

            Diagnostics diagNoise = telNoise.Read();
            bool noiseLowConf = sinkNoise.Detects.Count > 0 &&
                                sinkNoise.Detects.All(d => d.Confidence is > 0.0 and <= 0.35);
            check(sinkNoise.Lines.Count >= 25 && (sinkNoise.MaxRed - sinkNoise.MinRed) > 40 &&
                  noiseLowConf && !diagNoise.Locked,
                $"SSTV free-run bypasses abort-on-sync-loss on 6.5 s noise without Flush (lines={sinkNoise.Lines.Count}, redSpan={sinkNoise.MaxRed - sinkNoise.MinRed}, locked={diagNoise.Locked})");
        }

        // 5. Frame repeat wraps seamlessly after full frame without Flush and never pretends lock.
        {
            // Robot36: 240 lines * 1800 samples = 432,000 samples per frame. Feed 252 lines (453,600 samples).
            var sink = new CaptureSink();
            var telemetry = new Telemetry();
            var decoder = new SstvDecoder(Mode.Robot36, Quality.Eco, sink, null, telemetry, freeRun: true);
            float[] block = new float[2048];
            for (int remaining = 456_000; remaining > 0; )
            {
                int n = Math.Min(block.Length, remaining);
                decoder.Push(block.AsSpan(0, n));
                remaining -= n;
            }

            int wrapIndex = -1;
            for (int i = 1; i < sink.Lines.Count; i++)
            {
                if (sink.Lines[i - 1].Y == 239 && sink.Lines[i].Y == 0)
                {
                    wrapIndex = i;
                    break;
                }
            }

            Diagnostics diag = telemetry.Read();
            bool lowConf = sink.Detects.Count > 0 &&
                           sink.Detects.All(d => d.Mode == Mode.Robot36 && d.Confidence is > 0.0 and <= 0.35);
            check(wrapIndex >= 240 && sink.Lines.Count >= 250 && sink.Lines[^1].Y >= 8 &&
                  lowConf && !diag.Locked,
                $"SSTV free-run repeats frames seamlessly without Flush (lines={sink.Lines.Count}, wrapAt={wrapIndex}, lastY={(sink.Lines.Count > 0 ? sink.Lines[^1].Y : -1)}, locked={diag.Locked})");
        }

        // 6. Normal freeRun=false path stays silent on silence and noise.
        {
            var sink = new CaptureSink();
            var telemetry = new Telemetry();
            var decoder = new SstvDecoder(Mode.Martin1, Quality.Eco, sink, null, telemetry);
            Feed(decoder, new float[12000 * 6], chunkSize: 1024);
            var noise = new Signals(noise: 0.45);
            noise.Tone(0, 6000);
            Feed(decoder, noise.Samples(), chunkSize: 1024);

            check(sink.Lines.Count == 0 && sink.Detects.Count == 0 && !telemetry.Read().Locked,
                $"SSTV normal path unchanged on silence/noise (lines={sink.Lines.Count}, detects={sink.Detects.Count})");
        }
    }
}
