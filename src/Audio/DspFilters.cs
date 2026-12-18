using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace SuperDecoder;

/// <summary>
/// Core DSP math, Kaiser-windowed FIR design, SIMD dot-product helpers,
/// half-band multistage decimators, and polyphase anti-alias resampling primitives.
/// </summary>
internal static class DspMath
{
    /// <summary>
    /// Evaluates the zeroth-order modified Bessel function of the first kind I0(x)
    /// via its convergent power series to full IEEE-754 double precision.
    /// </summary>
    public static double BesselI0(double x)
    {
        double halfX = 0.5 * x;
        double halfX2 = halfX * halfX;
        double sum = 1.0;
        double term = 1.0;

        for (int k = 1; k <= 64; k++)
        {
            term *= halfX2 / ((double)k * k);
            sum += term;
            if (term <= sum * 1e-16)
            {
                break;
            }
        }

        return sum;
    }

    /// <summary>
    /// Computes the greatest common divisor of two positive 64-bit integers.
    /// </summary>
    public static long Gcd(long a, long b)
    {
        while (b != 0)
        {
            long t = a % b;
            a = b;
            b = t;
        }

        return a;
    }

    /// <summary>
    /// Returns true if all samples in <paramref name="samples"/> are finite IEEE-754 numbers.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool AllFinite(ReadOnlySpan<float> samples)
    {
        for (int i = 0; i < samples.Length; i++)
        {
            if (!float.IsFinite(samples[i]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Copies <paramref name="source"/> into <paramref name="destination"/>, replacing NaN/Infinity with 0.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void SanitizeCopy(ReadOnlySpan<float> source, Span<float> destination)
    {
        for (int i = 0; i < source.Length; i++)
        {
            float v = source[i];
            destination[i] = float.IsFinite(v) ? v : 0f;
        }
    }

    /// <summary>
    /// Computes a hardware-accelerated SIMD inner product over two equal-length spans.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float DotProduct(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        int len = a.Length;
        int i = 0;
        float sum = 0f;

        if (Vector.IsHardwareAccelerated && len >= Vector<float>.Count)
        {
            int width = Vector<float>.Count;
            int width2 = width * 2;
            int limit2 = len - (len % width2);
            int limit = len - (len % width);

            Vector<float> acc0 = Vector<float>.Zero;
            Vector<float> acc1 = Vector<float>.Zero;

            for (; i < limit2; i += width2)
            {
                acc0 += new Vector<float>(a.Slice(i, width)) * new Vector<float>(b.Slice(i, width));
                acc1 += new Vector<float>(a.Slice(i + width, width)) * new Vector<float>(b.Slice(i + width, width));
            }

            for (; i < limit; i += width)
            {
                acc0 += new Vector<float>(a.Slice(i, width)) * new Vector<float>(b.Slice(i, width));
            }

            sum = Vector.Sum(acc0 + acc1);
        }

        for (; i < len; i++)
        {
            sum += a[i] * b[i];
        }

        return sum;
    }

    /// <summary>
    /// Designs an odd-length symmetric linear-phase lowpass FIR filter using a Kaiser window,
    /// normalized for unity DC gain.
    /// </summary>
    /// <param name="tapCount">Odd number of taps (2*M + 1).</param>
    /// <param name="normalizedCutoff">Cutoff frequency relative to sample rate (0 &lt; fc &lt; 0.5).</param>
    /// <param name="kaiserBeta">Kaiser shape parameter beta.</param>
    public static float[] DesignLowpassFir(int tapCount, double normalizedCutoff, double kaiserBeta)
    {
        int half = tapCount / 2;
        double invI0Beta = 1.0 / BesselI0(kaiserBeta);
        double[] raw = new double[tapCount];
        double sum = 0.0;

        for (int k = 0; k < tapCount; k++)
        {
            int m = k - half;
            double sinc = m == 0
                ? 2.0 * normalizedCutoff
                : Math.Sin(2.0 * Math.PI * normalizedCutoff * m) / (Math.PI * m);

            double u = half > 0 ? (double)m / half : 0.0;
            double rad = Math.Max(0.0, 1.0 - (u * u));
            double window = BesselI0(kaiserBeta * Math.Sqrt(rad)) * invI0Beta;

            double val = sinc * window;
            raw[k] = val;
            sum += val;
        }

        float[] taps = new float[tapCount];
        double invSum = sum != 0.0 ? 1.0 / sum : 1.0;
        for (int k = 0; k < tapCount; k++)
        {
            taps[k] = (float)(raw[k] * invSum);
        }

        return taps;
    }
}

/// <summary>
/// Streaming 2:1 linear-phase half-band FIR decimator.
/// Exploits half-band zero taps and symmetry so an N-tap filter requires only (N + 1) / 4 + 1 multiplies per output.
/// </summary>
internal sealed class HalfBandDecimator
{
    // Precomputed odd-offset coefficient pairs for 19-tap (5 pairs, >104 dB alias rejection for wide transition bands)
    // and 31-tap (8 pairs, >88-117 dB alias rejection for intermediate stages).
    private static readonly float[] Coeffs19 = DesignHalfBandPairs(pairCount: 5, kaiserBeta: 8.5);
    private static readonly float[] Coeffs31 = DesignHalfBandPairs(pairCount: 8, kaiserBeta: 9.0);

    private readonly float[] _pairs;
    private readonly int _center;
    private readonly int _tapLength;
    private readonly bool _use19Tap;
    private readonly float[] _buf;
    private int _count;
    private bool _hasInput;

    public HalfBandDecimator(bool wideTransition)
    {
        _use19Tap = wideTransition;
        _pairs = wideTransition ? Coeffs19 : Coeffs31;
        _center = (_pairs.Length * 2) - 1; // 9 for 19-tap, 15 for 31-tap
        _tapLength = (_center * 2) + 1;    // 19 or 31
        _buf = new float[_tapLength + 4096];
        Reset();
    }

    public void Reset()
    {
        Array.Clear(_buf, 0, _center);
        _count = _center;
        _hasInput = false;
    }

    /// <summary>
    /// Appends <paramref name="input"/> (up to internal capacity) and writes decimated samples to <paramref name="output"/>.
    /// </summary>
    public int Process(ReadOnlySpan<float> input, Span<float> output)
    {
        if (input.IsEmpty)
        {
            return 0;
        }

        input.CopyTo(_buf.AsSpan(_count));
        _count += input.Length;
        _hasInput = true;
        return Drain(output);
    }

    /// <summary>
    /// Flushes remaining causal group delay so N total inputs yield ceil(N / 2) outputs, then resets state.
    /// </summary>
    public int Flush(Span<float> output)
    {
        if (!_hasInput)
        {
            Reset();
            return 0;
        }

        _buf.AsSpan(_count, _center).Clear();
        _count += _center;
        int produced = Drain(output);
        Reset();
        return produced;
    }

    private int Drain(Span<float> output)
    {
        int outIdx = 0;
        int pos = 0;
        int limit = _count - _tapLength;
        float[] buf = _buf;

        if (_use19Tap)
        {
            float[] c = _pairs;
            float c0 = c[0], c1 = c[1], c2 = c[2], c3 = c[3], c4 = c[4];

            while (pos <= limit)
            {
                int idx = pos + 9;
                output[outIdx++] = (buf[idx] * 0.5f)
                    + (c0 * (buf[idx - 1] + buf[idx + 1]))
                    + (c1 * (buf[idx - 3] + buf[idx + 3]))
                    + (c2 * (buf[idx - 5] + buf[idx + 5]))
                    + (c3 * (buf[idx - 7] + buf[idx + 7]))
                    + (c4 * (buf[idx - 9] + buf[idx + 9]));
                pos += 2;
            }
        }
        else
        {
            float[] c = _pairs;
            float c0 = c[0], c1 = c[1], c2 = c[2], c3 = c[3];
            float c4 = c[4], c5 = c[5], c6 = c[6], c7 = c[7];

            while (pos <= limit)
            {
                int idx = pos + 15;
                output[outIdx++] = (buf[idx] * 0.5f)
                    + (c0 * (buf[idx - 1] + buf[idx + 1]))
                    + (c1 * (buf[idx - 3] + buf[idx + 3]))
                    + (c2 * (buf[idx - 5] + buf[idx + 5]))
                    + (c3 * (buf[idx - 7] + buf[idx + 7]))
                    + (c4 * (buf[idx - 9] + buf[idx + 9]))
                    + (c5 * (buf[idx - 11] + buf[idx + 11]))
                    + (c6 * (buf[idx - 13] + buf[idx + 13]))
                    + (c7 * (buf[idx - 15] + buf[idx + 15]));
                pos += 2;
            }
        }

        if (pos > 0)
        {
            int rem = _count - pos;
            if (rem > 0)
            {
                buf.AsSpan(pos, rem).CopyTo(buf);
            }

            _count = rem;
        }

        return outIdx;
    }

    private static float[] DesignHalfBandPairs(int pairCount, double kaiserBeta)
    {
        double denom = 2.0 * pairCount;
        double invI0 = 1.0 / DspMath.BesselI0(kaiserBeta);
        double[] raw = new double[pairCount];
        double pairSum = 0.0;

        for (int j = 0; j < pairCount; j++)
        {
            int m = (2 * j) + 1;
            double ideal = Math.Sin(0.5 * Math.PI * m) / (Math.PI * m);
            double u = m / denom;
            double window = DspMath.BesselI0(kaiserBeta * Math.Sqrt(Math.Max(0.0, 1.0 - (u * u)))) * invI0;
            double v = ideal * window;
            raw[j] = v;
            pairSum += v;
        }

        // Normalize odd pairs so 0.5 (center) + 2 * sum(pairs) == 1.0 (unity DC gain, exact zero at Nyquist).
        double scale = 0.25 / pairSum;
        float[] pairs = new float[pairCount];
        for (int j = 0; j < pairCount; j++)
        {
            pairs[j] = (float)(raw[j] * scale);
        }

        return pairs;
    }
}

/// <summary>
/// Immutable, thread-safe multistage decimation and polyphase Kaiser-sinc filter plan.
/// </summary>
internal sealed class ResamplerPlan
{
    public const int TargetRate = 12_000;
    private const int MaxExactPhases = 512;
    private const int InterpolatedPhases = 512;
    private const int MaxCachedPlans = 32;
    private const double KaiserBeta = 8.5;
    private const double KaiserAttenuationDb = 85.0;

    private static readonly ConcurrentDictionary<int, ResamplerPlan> Cache = new();

    public bool IsPassthrough { get; }
    public bool[] HalfBandWideFlags { get; }
    public int TapsPerPhase { get; }
    public int HalfTaps { get; }
    public bool IsExactRational { get; }
    public int PhaseCount { get; }
    public int BaseAdvance { get; }
    public int PhaseStep { get; }
    public double Ratio { get; }
    public float[] Coeffs { get; }
    public int MaxInputChunk { get; }

    private ResamplerPlan(double inputRate)
    {
        MaxInputChunk = Math.Clamp((int)(1024.0 * inputRate / TargetRate), 16, 2048);

        if (inputRate == TargetRate)
        {
            IsPassthrough = true;
            HalfBandWideFlags = [];
            Coeffs = [];
            return;
        }

        // Build multistage 2:1 half-band decimation chain while stage rate >= 44 kHz.
        List<bool> stages = [];
        double stageRate = inputRate;
        while (stageRate >= 44_000.0)
        {
            // Stage input >= 96 kHz has >= 0.375 transition bandwidth relative to 6 kHz final Nyquist -> 19-tap (>104 dB);
            // Stage input in [44 kHz, 96 kHz) uses 31-tap (>115 dB).
            stages.Add(stageRate >= 96_000.0);
            stageRate *= 0.5;
        }

        HalfBandWideFlags = stages.ToArray();

        double ratio = stageRate / TargetRate;
        Ratio = ratio;

        // Choose kernel length (multiple of 16 for dual-vector AVX2/SSE2 SIMD alignment).
        int rawTaps = ratio >= 1.0 ? (int)Math.Ceiling(56.0 * ratio) : 64;
        int halfTaps = ((rawTaps + 15) / 16) * 8;
        int tapsPerPhase = halfTaps * 2;
        HalfTaps = halfTaps;
        TapsPerPhase = tapsPerPhase;

        // Place -85 dB stopband right at min(F_stage, F_target) / 2 to suppress both aliasing and imaging.
        double halfTransition = (KaiserAttenuationDb - 8.0) / (2.0 * 2.285 * 2.0 * Math.PI * (tapsPerPhase - 1));
        double nyquist = ratio > 1.0 ? (0.5 / ratio) : 0.5;
        double cutoff = Math.Max(0.01, nyquist - halfTransition);

        // Use exact drift-free rational polyphase stepping whenever reduced output denominator <= 512
        // (covers all standard audio and SDR rates: 8k, 11.025k, 16k, 22.05k, 24k, 32k, 44.1k, 48k..384k, 250k..2.4M).
        if (stageRate == Math.Floor(stageRate))
        {
            long inInt = (long)stageRate;
            long g = DspMath.Gcd(inInt, TargetRate);
            long m = inInt / g;
            long l = TargetRate / g;

            if (l <= MaxExactPhases)
            {
                IsExactRational = true;
                PhaseCount = (int)l;
                BaseAdvance = (int)(m / l);
                PhaseStep = (int)(m % l);
                Coeffs = BuildPolyphaseTable(PhaseCount, includeGuardPhase: false, tapsPerPhase, halfTaps, cutoff);
                return;
            }
        }

        // Arbitrary non-rational or large-denominator rates use 512-phase linearly interpolated polyphase kernel.
        IsExactRational = false;
        PhaseCount = InterpolatedPhases;
        Coeffs = BuildPolyphaseTable(InterpolatedPhases, includeGuardPhase: true, tapsPerPhase, halfTaps, cutoff);
    }

    public static ResamplerPlan ForRate(int sampleRate)
    {
        if (Cache.TryGetValue(sampleRate, out ResamplerPlan? cached))
        {
            return cached;
        }

        ResamplerPlan plan = new(sampleRate);
        if (Cache.Count < MaxCachedPlans)
        {
            Cache.TryAdd(sampleRate, plan);
        }

        return plan;
    }

    public static ResamplerPlan ForExactRate(double sampleRate)
    {
        if (sampleRate == Math.Floor(sampleRate) && sampleRate <= int.MaxValue)
        {
            return ForRate((int)sampleRate);
        }

        return new ResamplerPlan(sampleRate);
    }

    private static float[] BuildPolyphaseTable(int phaseCount, bool includeGuardPhase, int tapsPerPhase, int halfTaps, double cutoff)
    {
        int rows = includeGuardPhase ? phaseCount + 1 : phaseCount;
        float[] table = new float[rows * tapsPerPhase];
        double[] rowScratch = new double[tapsPerPhase];
        double invI0Beta = 1.0 / DspMath.BesselI0(KaiserBeta);

        for (int p = 0; p < rows; p++)
        {
            double mu = (double)p / phaseCount;
            double sum = 0.0;

            for (int k = 0; k < tapsPerPhase; k++)
            {
                // Continuous time offset tau = (H - 1 - k) + mu in [-H, +H].
                double tau = (halfTaps - 1 - k) + mu;
                double u = tau / halfTaps;
                double val;

                if (Math.Abs(u) >= 1.0)
                {
                    val = 0.0;
                }
                else
                {
                    double sinc = Math.Abs(tau) < 1e-12
                        ? 2.0 * cutoff
                        : Math.Sin(2.0 * Math.PI * cutoff * tau) / (Math.PI * tau);
                    double window = DspMath.BesselI0(KaiserBeta * Math.Sqrt(Math.Max(0.0, 1.0 - (u * u)))) * invI0Beta;
                    val = sinc * window;
                }

                rowScratch[k] = val;
                sum += val;
            }

            // Normalize each polyphase branch individually to exact unity DC gain (eliminates phase-rate DC ripple).
            double invSum = sum != 0.0 ? 1.0 / sum : 1.0;
            int rowOffset = p * tapsPerPhase;
            for (int k = 0; k < tapsPerPhase; k++)
            {
                table[rowOffset + k] = (float)(rowScratch[k] * invSum);
            }
        }

        return table;
    }
}

/// <summary>
/// Stateful streaming resampler pipeline executing 0..N half-band 2:1 stages followed by a polyphase FIR stage
/// using strictly bounded preallocated scratch buffers (zero heap allocations during streaming).
/// </summary>
internal sealed class ResamplerPipeline
{
    public const int OutputBufferRequired = 2048;

    private readonly ResamplerPlan _plan;
    private readonly HalfBandDecimator[] _decimators;
    private readonly float[] _scratchA;
    private readonly float[] _scratchB;
    private readonly float[] _polyBuf;
    private int _polyCount;
    private int _phaseIndex;
    private double _fracPos;
    private bool _hasInput;

    public ResamplerPipeline(ResamplerPlan plan)
    {
        _plan = plan;

        if (plan.IsPassthrough)
        {
            _decimators = [];
            _scratchA = [];
            _scratchB = [];
            _polyBuf = [];
            return;
        }

        bool[] flags = plan.HalfBandWideFlags;
        _decimators = new HalfBandDecimator[flags.Length];
        for (int i = 0; i < flags.Length; i++)
        {
            _decimators[i] = new HalfBandDecimator(flags[i]);
        }

        _scratchA = new float[OutputBufferRequired];
        _scratchB = flags.Length > 0 ? new float[OutputBufferRequired] : [];
        _polyBuf = new float[plan.TapsPerPhase + OutputBufferRequired + 256];
        Reset();
    }

    public int MaxInputChunk => _plan.MaxInputChunk;

    public bool IsPassthrough => _plan.IsPassthrough;

    public void Reset()
    {
        if (_plan.IsPassthrough)
        {
            _hasInput = false;
            return;
        }

        for (int i = 0; i < _decimators.Length; i++)
        {
            _decimators[i].Reset();
        }

        int leadZeros = _plan.HalfTaps - 1;
        Array.Clear(_polyBuf, 0, leadZeros);
        _polyCount = leadZeros;
        _phaseIndex = 0;
        _fracPos = 0.0;
        _hasInput = false;
    }

    /// <summary>
    /// Processes up to <see cref="MaxInputChunk"/> input samples and writes 12 kHz output samples into <paramref name="output12k"/>
    /// (which must have length &gt;= <see cref="OutputBufferRequired"/>).
    /// </summary>
    public int ProcessChunk(ReadOnlySpan<float> input, Span<float> output12k)
    {
        if (input.IsEmpty)
        {
            return 0;
        }

        _hasInput = true;

        if (_plan.IsPassthrough)
        {
            DspMath.SanitizeCopy(input, output12k);
            return input.Length;
        }

        // Sanitize input into _scratchA, then cascade through half-band 2:1 stages.
        DspMath.SanitizeCopy(input, _scratchA);
        ReadOnlySpan<float> current = _scratchA.AsSpan(0, input.Length);

        for (int s = 0; s < _decimators.Length; s++)
        {
            float[] dstArr = (s & 1) == 0 ? _scratchB : _scratchA;
            int n = _decimators[s].Process(current, dstArr);
            current = dstArr.AsSpan(0, n);
            if (n == 0)
            {
                return 0;
            }
        }

        return ProcessPolyphase(current, output12k);
    }

    /// <summary>
    /// Drains all multistage filter delay lines into <paramref name="output12k"/> and resets state.
    /// </summary>
    public int Flush(Span<float> output12k)
    {
        if (!_hasInput)
        {
            Reset();
            return 0;
        }

        if (_plan.IsPassthrough)
        {
            Reset();
            return 0;
        }

        int totalOut = 0;

        // Flush each half-band stage in order, forwarding its drained samples through all downstream stages.
        for (int s = 0; s < _decimators.Length; s++)
        {
            float[] dstArr = _scratchA;
            int n = _decimators[s].Flush(dstArr);
            ReadOnlySpan<float> current = dstArr.AsSpan(0, n);

            for (int down = s + 1; down < _decimators.Length && !current.IsEmpty; down++)
            {
                float[] nextArr = ((down - s) & 1) == 1 ? _scratchB : _scratchA;
                int m = _decimators[down].Process(current, nextArr);
                current = nextArr.AsSpan(0, m);
            }

            if (!current.IsEmpty)
            {
                totalOut += ProcessPolyphase(current, output12k.Slice(totalOut));
            }
        }

        // Append H trailing zeros to flush the final polyphase kernel's causal group delay.
        int tailZeros = _plan.HalfTaps;
        _polyBuf.AsSpan(_polyCount, tailZeros).Clear();
        _polyCount += tailZeros;
        totalOut += DrainPolyphase(output12k.Slice(totalOut));

        Reset();
        return totalOut;
    }

    private int ProcessPolyphase(ReadOnlySpan<float> stageSamples, Span<float> output12k)
    {
        if (stageSamples.IsEmpty)
        {
            return 0;
        }

        stageSamples.CopyTo(_polyBuf.AsSpan(_polyCount));
        _polyCount += stageSamples.Length;
        return DrainPolyphase(output12k);
    }

    private int DrainPolyphase(Span<float> output12k)
    {
        int taps = _plan.TapsPerPhase;
        int limit = _polyCount - taps;
        if (limit < 0)
        {
            return 0;
        }

        int outIdx = 0;
        int pos = 0;
        ReadOnlySpan<float> coeffs = _plan.Coeffs;
        ReadOnlySpan<float> buf = _polyBuf;

        if (_plan.IsExactRational)
        {
            int phase = _phaseIndex;
            int phaseCount = _plan.PhaseCount;
            int baseAdv = _plan.BaseAdvance;
            int phaseStep = _plan.PhaseStep;

            while (pos <= limit)
            {
                ReadOnlySpan<float> row = coeffs.Slice(phase * taps, taps);
                output12k[outIdx++] = DspMath.DotProduct(row, buf.Slice(pos, taps));

                pos += baseAdv;
                phase += phaseStep;
                if (phase >= phaseCount)
                {
                    phase -= phaseCount;
                    pos++;
                }
            }

            _phaseIndex = phase;
        }
        else
        {
            double frac = _fracPos;
            double ratio = _plan.Ratio;
            int phaseCount = _plan.PhaseCount;

            while (pos <= limit)
            {
                double scaled = frac * phaseCount;
                int p = (int)scaled;
                float alpha = (float)(scaled - p);

                int rowOffset = p * taps;
                ReadOnlySpan<float> window = buf.Slice(pos, taps);
                float y0 = DspMath.DotProduct(coeffs.Slice(rowOffset, taps), window);
                float y1 = DspMath.DotProduct(coeffs.Slice(rowOffset + taps, taps), window);
                output12k[outIdx++] = y0 + (alpha * (y1 - y0));

                frac += ratio;
                int adv = (int)frac;
                pos += adv;
                frac -= adv;
            }

            _fracPos = frac;
        }

        if (pos > 0)
        {
            int rem = _polyCount - pos;
            if (rem > 0)
            {
                _polyBuf.AsSpan(pos, rem).CopyTo(_polyBuf);
            }

            _polyCount = rem;
        }

        return outIdx;
    }
}
