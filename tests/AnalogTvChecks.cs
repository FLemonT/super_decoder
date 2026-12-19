using SuperDecoder;

internal static class AnalogTvChecks
{
    private const double PalLineUs = 64.0;
    private const double NtscLineUs = 1_000_000.0 / (4_500_000.0 / 286.0);

    public static void Run(Action<bool, string> check)
    {
        StreamingPal625Check(check);
        StreamingNtsc525Check(check);
        AutoStandardAndDriftCheck(check);
        NoiseFreeRunCheck(check);
        WidebandIqAmAndInvertCheck(check);
        WidebandIqFmCheck(check);
        AutoLevelsAttackReleaseCheck(check);
        ImmutableFramesCheck(check);
    }

    private static void StreamingPal625Check(Action<bool, string> check)
    {
        const int rate = 2_000_000;
        var decoder = new AnalogTvDecoder(Mode.Tv625, rate, Quality.Balanced, new Tuning());

        // Stream 12 fields (~240 ms) in irregular blocks with NO Flush().
        float[] video = GenerateComposite(is525: false, rate: rate, fields: 12,
            pattern: static (u, _) => u < 0.5 ? 0.05f : 0.95f);

        StreamChunks(video, chunk => decoder.PushVideo(chunk), seed: 11);

        Snapshot snap = decoder.Read();
        double leftMean = MeanLuma(snap, 0.15, 0.35, 0.20, 0.80);
        double rightMean = MeanLuma(snap, 0.65, 0.85, 0.20, 0.80);

        check(snap.Mode == Mode.Tv625 && !snap.Provisional &&
              snap.Argb is not null && snap.Width == 720 && snap.Height == 576 &&
              snap.ImageRevision >= 2 && snap.ImageRevision <= 5 &&
              snap.Level > 0.1 && snap.Wave.Length == 256 &&
              leftMean < 45 && rightMean > 205,
            $"PAL 625 streaming (no Flush): mode={snap.Mode}, prov={snap.Provisional}, {snap.Width}x{snap.Height}, rev={snap.ImageRevision}, L={leftMean:F1}, R={rightMean:F1}");
    }

    private static void StreamingNtsc525Check(Action<bool, string> check)
    {
        const int rate = 2_000_000;
        var decoder = new AnalogTvDecoder(Mode.Tv525, rate, Quality.Balanced, new Tuning());

        // Top half bright, bottom half dark to verify vertical sync alignment as well.
        float[] video = GenerateComposite(is525: true, rate: rate, fields: 14,
            pattern: static (_, v) => v < 0.5 ? 0.95f : 0.05f);

        StreamChunks(video, chunk => decoder.PushVideo(chunk), seed: 23);

        Snapshot snap = decoder.Read();
        double topMean = MeanLuma(snap, 0.20, 0.80, 0.15, 0.38);
        double botMean = MeanLuma(snap, 0.20, 0.80, 0.62, 0.85);

        check(snap.Mode == Mode.Tv525 && !snap.Provisional &&
              snap.Argb is not null && snap.Width == 640 && snap.Height == 480 &&
              snap.ImageRevision >= 2 && snap.ImageRevision <= 5 &&
              topMean > 205 && botMean < 45,
            $"NTSC 525 streaming (no Flush): mode={snap.Mode}, prov={snap.Provisional}, {snap.Width}x{snap.Height}, rev={snap.ImageRevision}, T={topMean:F1}, B={botMean:F1}");
    }

    private static void AutoStandardAndDriftCheck(Action<bool, string> check)
    {
        const int rate = 1_500_000;

        // Auto mode discriminating PAL 625 at Eco quality.
        var autoPal = new AnalogTvDecoder(Mode.AnalogTv, rate, Quality.Eco, new Tuning());
        float[] pal = GenerateComposite(is525: false, rate: rate, fields: 12,
            pattern: static (u, _) => u < 0.5 ? 0.10f : 0.90f, stretch: 1.002);
        StreamChunks(pal, chunk => autoPal.PushVideo(chunk), seed: 31);
        Snapshot palSnap = autoPal.Read();
        double palL = MeanLuma(palSnap, 0.15, 0.35, 0.20, 0.80);
        double palR = MeanLuma(palSnap, 0.65, 0.85, 0.20, 0.80);

        check(palSnap.Mode == Mode.Tv625 && !palSnap.Provisional &&
              palSnap.Width == 384 && palSnap.Height == 288 &&
              palL < 55 && palR > 195,
            $"Auto TV -> Tv625 (+2000ppm): mode={palSnap.Mode}, prov={palSnap.Provisional}, {palSnap.Width}x{palSnap.Height}, L={palL:F1}, R={palR:F1}");

        // Auto mode discriminating NTSC 525 from recurring H-sync intervals.
        var autoNtsc = new AnalogTvDecoder(Mode.AnalogTv, rate, Quality.Eco, new Tuning());
        float[] ntsc = GenerateComposite(is525: true, rate: rate, fields: 14,
            pattern: static (u, _) => u < 0.5 ? 0.90f : 0.10f);
        StreamChunks(ntsc, chunk => autoNtsc.PushVideo(chunk), seed: 37);
        Snapshot ntscSnap = autoNtsc.Read();
        double ntscL = MeanLuma(ntscSnap, 0.15, 0.35, 0.20, 0.80);
        double ntscR = MeanLuma(ntscSnap, 0.65, 0.85, 0.20, 0.80);

        check(ntscSnap.Mode == Mode.Tv525 && !ntscSnap.Provisional &&
              ntscSnap.Width == 320 && ntscSnap.Height == 240 &&
              ntscL > 195 && ntscR < 55,
            $"Auto TV -> Tv525: mode={ntscSnap.Mode}, prov={ntscSnap.Provisional}, {ntscSnap.Width}x{ntscSnap.Height}, L={ntscL:F1}, R={ntscR:F1}");
    }

    private static void NoiseFreeRunCheck(Action<bool, string> check)
    {
        const int rate = 1_000_000;
        var decoder = new AnalogTvDecoder(Mode.AnalogTv, rate, Quality.Eco, new Tuning());

        var rand = new Random(101);
        float[] noise = new float[260_000]; // 260 ms of pure wideband noise
        for (int i = 0; i < noise.Length; i++)
        {
            noise[i] = (rand.NextSingle() - 0.5f) * 0.8f;
        }

        StreamChunks(noise, chunk => decoder.PushVideo(chunk), seed: 41);

        Snapshot snap = decoder.Read();
        (int minG, int maxG) = LumaMinMax(snap);

        check(snap.Mode is Mode.Tv625 or Mode.Tv525 &&
              snap.Provisional &&
              snap.Argb is not null && snap.Width > 0 && snap.Height > 0 &&
              snap.ImageRevision >= 2 &&
              (maxG - minG) > 60,
            $"Noise free-running raster (no Flush): mode={snap.Mode}, prov={snap.Provisional}, rev={snap.ImageRevision}, range={minG}..{maxG}");
    }

    private static void WidebandIqAmAndInvertCheck(Action<bool, string> check)
    {
        const int rate = 2_000_000;
        float[] comp = GenerateComposite(is525: false, rate: rate, fields: 12,
            pattern: static (u, _) => u < 0.5 ? 0.05f : 0.95f);

        // Standard negative AM modulation: sync tip = high carrier (1.0), white = low carrier (0.2).
        float[] negAmIq = ModulateIqAm(comp, negativeModulation: true, rate: rate);
        var amDecoder = new AnalogTvDecoder(Mode.AnalogTv, rate, Quality.Eco, new Tuning { TvFm = false, TvInvert = false });
        StreamIqChunks(negAmIq, chunk => amDecoder.PushIq(chunk), seed: 53);
        Snapshot amSnap = amDecoder.Read();
        double amL = MeanLuma(amSnap, 0.15, 0.35, 0.20, 0.80);
        double amR = MeanLuma(amSnap, 0.65, 0.85, 0.20, 0.80);

        check(amSnap.Mode == Mode.Tv625 && !amSnap.Provisional && amL < 50 && amR > 200 && amSnap.Level > 0.2,
            $"IQ negative AM envelope: mode={amSnap.Mode}, prov={amSnap.Provisional}, L={amL:F1}, R={amR:F1}, lvl={amSnap.Level:F2}");

        // Positive AM modulation decoded with TvInvert = true.
        float[] posAmIq = ModulateIqAm(comp, negativeModulation: false, rate: rate);
        var invDecoder = new AnalogTvDecoder(Mode.Tv625, rate, Quality.Eco, new Tuning { TvFm = false, TvInvert = true });
        StreamIqChunks(posAmIq, chunk => invDecoder.PushIq(chunk), seed: 59);
        Snapshot invSnap = invDecoder.Read();
        double invL = MeanLuma(invSnap, 0.15, 0.35, 0.20, 0.80);
        double invR = MeanLuma(invSnap, 0.65, 0.85, 0.20, 0.80);

        check(invSnap.Mode == Mode.Tv625 && !invSnap.Provisional && invL < 50 && invR > 200,
            $"IQ positive AM + TvInvert: mode={invSnap.Mode}, prov={invSnap.Provisional}, L={invL:F1}, R={invR:F1}");
    }

    private static void WidebandIqFmCheck(Action<bool, string> check)
    {
        const int rate = 2_000_000;
        float[] comp = GenerateComposite(is525: true, rate: rate, fields: 14,
            pattern: static (u, _) => u < 0.5 ? 0.95f : 0.05f);

        float[] fmIq = ModulateIqFm(comp, rate: rate, deviationHz: 450_000.0);
        var fmDecoder = new AnalogTvDecoder(Mode.AnalogTv, rate, Quality.Eco, new Tuning { TvFm = true, TvInvert = false });
        StreamIqChunks(fmIq, chunk => fmDecoder.PushIq(chunk), seed: 67);

        Snapshot fmSnap = fmDecoder.Read();
        double fmL = MeanLuma(fmSnap, 0.15, 0.35, 0.20, 0.80);
        double fmR = MeanLuma(fmSnap, 0.65, 0.85, 0.20, 0.80);

        check(fmSnap.Mode == Mode.Tv525 && !fmSnap.Provisional && fmL > 200 && fmR < 50 && fmSnap.Level > 0.5,
            $"IQ FM quadrature discriminator: mode={fmSnap.Mode}, prov={fmSnap.Provisional}, L={fmL:F1}, R={fmR:F1}");
    }

    private static void AutoLevelsAttackReleaseCheck(Action<bool, string> check)
    {
        const int rate = 1_500_000;
        var decoder = new AnalogTvDecoder(Mode.Tv625, rate, Quality.Eco, new Tuning());

        // Phase 1: full amplitude signal.
        float[] loud = GenerateComposite(is525: false, rate: rate, fields: 8,
            pattern: static (u, _) => u < 0.5 ? 0.05f : 0.95f, gain: 1.0f, offset: 0.0f);
        StreamChunks(loud, chunk => decoder.PushVideo(chunk), seed: 71);
        Snapshot sLoud = decoder.Read();
        double loudL = MeanLuma(sLoud, 0.15, 0.35, 0.20, 0.80);
        double loudR = MeanLuma(sLoud, 0.65, 0.85, 0.20, 0.80);

        // Phase 2: 5x quieter signal; release AGC must restore full contrast.
        float[] quiet = GenerateComposite(is525: false, rate: rate, fields: 16,
            pattern: static (u, _) => u < 0.5 ? 0.05f : 0.95f, gain: 0.20f, offset: 0.05f);
        StreamChunks(quiet, chunk => decoder.PushVideo(chunk), seed: 73);
        Snapshot sQuiet = decoder.Read();
        double quietL = MeanLuma(sQuiet, 0.15, 0.35, 0.20, 0.80);
        double quietR = MeanLuma(sQuiet, 0.65, 0.85, 0.20, 0.80);

        check(!sLoud.Provisional && loudL < 50 && loudR > 200 &&
              !sQuiet.Provisional && quietL < 65 && quietR > 180,
            $"Auto levels attack/release: loud=({loudL:F1},{loudR:F1}), quiet=({quietL:F1},{quietR:F1})");
    }

    private static void ImmutableFramesCheck(Action<bool, string> check)
    {
        const int rate = 1_500_000;
        var decoder = new AnalogTvDecoder(Mode.Tv625, rate, Quality.Eco, new Tuning());

        float[] firstSignal = GenerateComposite(is525: false, rate: rate, fields: 10,
            pattern: static (u, _) => u < 0.5 ? 0.05f : 0.95f);
        StreamChunks(firstSignal, chunk => decoder.PushVideo(chunk), seed: 79);

        Snapshot first = decoder.Read();
        int[] firstCopy = first.Argb is not null ? (int[])first.Argb.Clone() : [];

        // Push a second inverted pattern without Flush() and verify first.Argb was never mutated.
        float[] secondSignal = GenerateComposite(is525: false, rate: rate, fields: 12,
            pattern: static (u, _) => u < 0.5 ? 0.95f : 0.05f);
        StreamChunks(secondSignal, chunk => decoder.PushVideo(chunk), seed: 83);

        Snapshot second = decoder.Read();
        bool unchanged = first.Argb is not null && first.Argb.AsSpan().SequenceEqual(firstCopy);
        double secondL = MeanLuma(second, 0.15, 0.35, 0.20, 0.80);
        double secondR = MeanLuma(second, 0.65, 0.85, 0.20, 0.80);

        check(first.Argb is not null && second.Argb is not null &&
              !ReferenceEquals(first.Argb, second.Argb) &&
              second.ImageRevision > first.ImageRevision &&
              unchanged &&
              secondL > 195 && secondR < 55,
            $"Immutable frames: rev {first.ImageRevision}->{second.ImageRevision}, unchanged={unchanged}, new=({secondL:F1},{secondR:F1})");
    }

    private static float[] GenerateComposite(
        bool is525,
        int rate,
        int fields,
        Func<double, double, float> pattern,
        double stretch = 1.0,
        float gain = 1.0f,
        float offset = 0.0f)
    {
        double lineUs = is525 ? NtscLineUs : PalLineUs;
        double fieldLines = is525 ? 262.5 : 312.5;
        double activeStartUs = is525 ? 9.4 : 10.5;
        double activeWidthUs = is525 ? 52.65 : 52.0;
        double activeEndUs = activeStartUs + activeWidthUs;
        double vBroadEnd = is525 ? 5.5 : 5.0;
        double vPostEnd = is525 ? 8.5 : 7.5;
        double firstActive = is525 ? 21.0 : 23.0;
        double activeFieldLines = is525 ? 240.0 : 288.0;

        double totalUs = fields * fieldLines * lineUs * stretch;
        int totalSamples = (int)Math.Ceiling(totalUs * (rate / 1_000_000.0));
        float[] samples = new float[totalSamples];

        double usPerSample = (1_000_000.0 / rate) / stretch;
        double halfLineUs = lineUs * 0.5;

        for (int n = 0; n < totalSamples; n++)
        {
            double tUs = n * usPerSample;
            double totalLinePos = tUs / lineUs;
            double fieldIdx = Math.Floor(totalLinePos / fieldLines);
            double lineInField = totalLinePos - fieldIdx * fieldLines;

            float level;
            if (lineInField < 2.5 || (lineInField >= vBroadEnd && lineInField < vPostEnd))
            {
                // Pre- and post-equalizing pulses at half-line spacing.
                double halfPos = (lineInField * 2.0 - Math.Floor(lineInField * 2.0)) * halfLineUs;
                level = halfPos < 2.35 ? 0.0f : 0.30f;
            }
            else if (lineInField < vBroadEnd)
            {
                // Vertical sync broad pulses at half-line spacing.
                double halfPos = (lineInField * 2.0 - Math.Floor(lineInField * 2.0)) * halfLineUs;
                level = halfPos < 27.2 ? 0.0f : 0.30f;
            }
            else
            {
                double hPhaseUs = (totalLinePos - Math.Floor(totalLinePos)) * lineUs;
                if (hPhaseUs < 4.7)
                {
                    level = 0.0f;
                }
                else if (hPhaseUs < activeStartUs || hPhaseUs >= activeEndUs ||
                         lineInField < firstActive || lineInField >= firstActive + activeFieldLines)
                {
                    level = 0.30f;
                }
                else
                {
                    double u = (hPhaseUs - activeStartUs) / activeWidthUs;
                    double v = (lineInField - firstActive) / activeFieldLines;
                    level = 0.30f + 0.70f * Math.Clamp(pattern(u, v), 0.0f, 1.0f);
                }
            }

            samples[n] = offset + gain * level;
        }

        return samples;
    }

    private static float[] ModulateIqAm(float[] composite, bool negativeModulation, int rate)
    {
        float[] iq = new float[composite.Length * 2];
        double omega = 2.0 * Math.PI * 35_000.0 / rate; // slight carrier offset
        double phase = 0.0;

        for (int n = 0; n < composite.Length; n++)
        {
            float c = Math.Clamp(composite[n], 0.0f, 1.0f);
            float env = negativeModulation ? (1.0f - 0.80f * c) : (0.20f + 0.80f * c);
            iq[n * 2] = env * (float)Math.Cos(phase);
            iq[n * 2 + 1] = env * (float)Math.Sin(phase);
            phase += omega;
            if (phase > Math.PI * 2.0) phase -= Math.PI * 2.0;
        }

        return iq;
    }

    private static float[] ModulateIqFm(float[] composite, int rate, double deviationHz)
    {
        float[] iq = new float[composite.Length * 2];
        double scale = 2.0 * Math.PI * deviationHz / rate;
        double phase = 0.0;

        for (int n = 0; n < composite.Length; n++)
        {
            double norm = Math.Clamp(composite[n], 0.0f, 1.0f) * 2.0 - 1.0; // -1 (sync) .. +1 (white)
            phase += norm * scale;
            if (phase > Math.PI) phase -= 2.0 * Math.PI;
            else if (phase < -Math.PI) phase += 2.0 * Math.PI;
            iq[n * 2] = 0.85f * (float)Math.Cos(phase);
            iq[n * 2 + 1] = 0.85f * (float)Math.Sin(phase);
        }

        return iq;
    }

    private delegate void PushSamples(ReadOnlySpan<float> samples);

    private static void StreamChunks(float[] data, PushSamples push, int seed)
    {
        var rand = new Random(seed);
        int pos = 0;
        while (pos < data.Length)
        {
            int block = Math.Min(rand.Next(257, 16384), data.Length - pos);
            push(data.AsSpan(pos, block));
            pos += block;
        }
    }

    private static void StreamIqChunks(float[] interleaved, PushSamples push, int seed)
    {
        var rand = new Random(seed);
        int pairs = interleaved.Length / 2;
        int pos = 0;
        while (pos < pairs)
        {
            int blockPairs = Math.Min(rand.Next(257, 16384), pairs - pos);
            push(interleaved.AsSpan(pos * 2, blockPairs * 2));
            pos += blockPairs;
        }
    }

    private static double MeanLuma(Snapshot snap, double u0, double u1, double v0, double v1)
    {
        if (snap.Argb is null || snap.Width <= 0 || snap.Height <= 0)
        {
            return -1.0;
        }

        int x0 = Math.Clamp((int)(snap.Width * u0), 0, snap.Width - 1);
        int x1 = Math.Clamp((int)(snap.Width * u1), x0 + 1, snap.Width);
        int y0 = Math.Clamp((int)(snap.Height * v0), 0, snap.Height - 1);
        int y1 = Math.Clamp((int)(snap.Height * v1), y0 + 1, snap.Height);

        long sum = 0;
        long count = 0;
        for (int y = y0; y < y1; y++)
        {
            int row = y * snap.Width;
            for (int x = x0; x < x1; x++)
            {
                sum += (snap.Argb[row + x] >> 16) & 255;
                count++;
            }
        }

        return count > 0 ? (double)sum / count : -1.0;
    }

    private static (int Min, int Max) LumaMinMax(Snapshot snap)
    {
        if (snap.Argb is null || snap.Width <= 0 || snap.Height <= 0)
        {
            return (0, 0);
        }

        int min = 255;
        int max = 0;
        int total = snap.Width * snap.Height;
        for (int i = 0; i < total; i++)
        {
            int g = (snap.Argb[i] >> 16) & 255;
            if (g < min) min = g;
            if (g > max) max = g;
        }

        return (min, max);
    }
}
