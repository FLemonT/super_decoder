using System.Runtime.CompilerServices;

namespace SuperDecoder;

/// <summary>
/// Shared allocation-free DSP primitives for streaming 12 kHz digital mode decoders.
/// </summary>
internal static class DigitalDsp
{
    public const double SampleRate = 12000.0;
    public const double TwoPi = 2.0 * Math.PI;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double Sanitize(float sample) => float.IsFinite(sample) ? sample : 0.0;

    /// <summary>
    /// Quadratic interpolation of a spectral peak offset in [-0.5, +0.5] bins.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double ParabolicPeakOffset(double left, double center, double right)
    {
        double denom = left - 2.0 * center + right;
        if (Math.Abs(denom) <= 1e-18)
            return 0.0;
        return Math.Clamp(0.5 * (left - right) / denom, -0.5, 0.5);
    }

    /// <summary>
    /// Computes the Windowed-Sinc lowpass FIR kernel normalized to unity DC gain.
    /// </summary>
    public static double[] CreateLowPassFir(int taps, double sampleRate, double cutoffHz)
    {
        var h = new double[taps];
        int mid = taps / 2;
        double normCutoff = cutoffHz / sampleRate;
        double sum = 0.0;

        for (int i = 0; i < taps; i++)
        {
            int k = i - mid;
            double sinc = k == 0
                ? 2.0 * normCutoff
                : Math.Sin(TwoPi * normCutoff * k) / (Math.PI * k);

            // Blackman-Harris / Hann blend: exact Hann window gives clean -44 dB stopband and narrow transition.
            double window = 0.5 - 0.5 * Math.Cos(TwoPi * (i + 0.5) / taps);
            double val = sinc * window;
            h[i] = val;
            sum += val;
        }

        if (Math.Abs(sum) > 1e-12)
        {
            double inv = 1.0 / sum;
            for (int i = 0; i < taps; i++)
                h[i] *= inv;
        }

        return h;
    }

    /// <summary>
    /// In-place iterative Radix-2 Cooley-Tukey complex forward FFT (power-of-two length, zero allocations).
    /// </summary>
    public static void Fft(Span<double> re, Span<double> im)
    {
        int n = re.Length;
        if (n <= 1 || im.Length != n)
            return;

        // Bit-reversal permutation.
        int j = 0;
        for (int i = 1; i < n; i++)
        {
            int bit = n >> 1;
            while ((j & bit) != 0)
            {
                j ^= bit;
                bit >>= 1;
            }
            j ^= bit;

            if (i < j)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }

        // Butterfly stages.
        for (int len = 2; len <= n; len <<= 1)
        {
            int half = len >> 1;
            double angle = -TwoPi / len;
            (double wStepIm, double wStepRe) = Math.SinCos(angle);

            for (int i = 0; i < n; i += len)
            {
                double wRe = 1.0;
                double wIm = 0.0;

                for (int k = 0; k < half; k++)
                {
                    int u = i + k;
                    int v = u + half;

                    double tRe = wRe * re[v] - wIm * im[v];
                    double tIm = wRe * im[v] + wIm * re[v];

                    re[v] = re[u] - tRe;
                    im[v] = im[u] - tIm;
                    re[u] += tRe;
                    im[u] += tIm;

                    double nextWRe = wRe * wStepRe - wIm * wStepIm;
                    wIm = wRe * wStepIm + wIm * wStepRe;
                    wRe = nextWRe;
                }
            }
        }
    }

    /// <summary>
    /// Direct Form II Transposed biquad IIR filter in double precision.
    /// </summary>
    internal struct Biquad
    {
        private double _b0, _b1, _b2, _a1, _a2;
        private double _z1, _z2;

        public static Biquad CreateLowPass(double sampleRate, double cutoffHz, double q = 0.7071067811865476)
        {
            double w0 = TwoPi * Math.Clamp(cutoffHz, 1.0, 0.49 * sampleRate) / sampleRate;
            (double s, double c) = Math.SinCos(w0);
            double alpha = s / (2.0 * q);
            double invA0 = 1.0 / (1.0 + alpha);
            double b1 = (1.0 - c) * invA0;

            return new Biquad
            {
                _b0 = 0.5 * b1,
                _b1 = b1,
                _b2 = 0.5 * b1,
                _a1 = -2.0 * c * invA0,
                _a2 = (1.0 - alpha) * invA0
            };
        }

        public static Biquad CreateHighPass(double sampleRate, double cutoffHz, double q = 0.7071067811865476)
        {
            double w0 = TwoPi * Math.Clamp(cutoffHz, 1.0, 0.49 * sampleRate) / sampleRate;
            (double s, double c) = Math.SinCos(w0);
            double alpha = s / (2.0 * q);
            double invA0 = 1.0 / (1.0 + alpha);
            double half = 0.5 * (1.0 + c) * invA0;

            return new Biquad
            {
                _b0 = half,
                _b1 = -2.0 * half,
                _b2 = half,
                _a1 = -2.0 * c * invA0,
                _a2 = (1.0 - alpha) * invA0
            };
        }

        public static Biquad CreateBandPass(double sampleRate, double centerHz, double q)
        {
            double w0 = TwoPi * Math.Clamp(centerHz, 1.0, 0.49 * sampleRate) / sampleRate;
            (double s, double c) = Math.SinCos(w0);
            double alpha = s / (2.0 * q);
            double invA0 = 1.0 / (1.0 + alpha);

            return new Biquad
            {
                _b0 = alpha * invA0,
                _b1 = 0.0,
                _b2 = -alpha * invA0,
                _a1 = -2.0 * c * invA0,
                _a2 = (1.0 - alpha) * invA0
            };
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public double Step(double x)
        {
            double y = _b0 * x + _z1;
            _z1 = _b1 * x - _a1 * y + _z2;
            _z2 = _b2 * x - _a2 * y;
            return y;
        }

        public void Reset()
        {
            _z1 = 0.0;
            _z2 = 0.0;
        }
    }

    /// <summary>
    /// Quadrature complex phasor oscillator with periodic Newton-Raphson unit-circle renormalization.
    /// </summary>
    internal struct Phasor
    {
        private double _re;
        private double _im;
        private double _stepCos;
        private double _stepSin;
        private double _freqHz;
        private int _renormCounter;

        public readonly double FrequencyHz => _freqHz;

        public static Phasor Create(double freqHz, double sampleRate)
        {
            var p = new Phasor { _re = 1.0, _im = 0.0 };
            p.SetFrequency(freqHz, sampleRate);
            return p;
        }

        public void SetFrequency(double freqHz, double sampleRate)
        {
            _freqHz = freqHz;
            double rad = TwoPi * freqHz / sampleRate;
            (_stepSin, _stepCos) = Math.SinCos(rad);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Next(out double cos, out double sin)
        {
            cos = _re;
            sin = _im;

            double nextRe = _re * _stepCos - _im * _stepSin;
            double nextIm = _re * _stepSin + _im * _stepCos;
            _re = nextRe;
            _im = nextIm;

            if ((++_renormCounter & 255) == 0)
            {
                double normSq = _re * _re + _im * _im;
                double inv = 1.5 - 0.5 * normSq;
                _re *= inv;
                _im *= inv;
            }
        }
    }
}
