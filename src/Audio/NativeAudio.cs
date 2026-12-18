using System.Runtime.InteropServices;

namespace SuperDecoder;

/// <summary>
/// Thin unsafe P/Invoke bridge to the native block DSP kernels.
/// Pointers are pinned only for the duration of each call.
/// </summary>
internal static unsafe class NativeAudio
{
    private const int MaxHalfBandPairs = 0x0FFFFFFF;

    [DllImport("SuperDecoder.Dsp", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sd_halfband_drain(
        float* pairs,
        int pairCount,
        float* buffer,
        int bufferCapacity,
        int* countIo,
        float* output,
        int outputCapacity);

    [DllImport("SuperDecoder.Dsp", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sd_polyphase_exact(
        float* coeffs,
        int coeffCount,
        int phaseCount,
        int taps,
        float* buffer,
        int bufferCapacity,
        int* countIo,
        int baseAdvance,
        int phaseStep,
        int* phaseIo,
        float* output,
        int outputCapacity);

    [DllImport("SuperDecoder.Dsp", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sd_polyphase_interp(
        float* coeffs,
        int coeffCount,
        int phaseCount,
        int taps,
        float* buffer,
        int bufferCapacity,
        int* countIo,
        double ratio,
        double* fracIo,
        float* output,
        int outputCapacity);

    public static int HalfBandDrain(float[] pairs, float[] buffer, ref int count, Span<float> output)
    {
        if (pairs is null)
        {
            throw new ArgumentNullException(nameof(pairs));
        }

        if (buffer is null)
        {
            throw new ArgumentNullException(nameof(buffer));
        }

        int pairCount = pairs.Length;
        if (pairCount <= 0 || pairCount > MaxHalfBandPairs)
        {
            throw new ArgumentException("Invalid half-band coefficient pair count.", nameof(pairs));
        }

        int c = count;
        if ((uint)c > (uint)buffer.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(count), "Half-band buffer count is out of range.");
        }

        int tapLength = (pairCount * 4) - 1;
        int required = c >= tapLength ? ((c - tapLength) >> 1) + 1 : 0;
        if (output.Length < required)
        {
            throw new ArgumentException("Output span is too small for half-band drain.", nameof(output));
        }

        fixed (float* pPairs = pairs)
        {
            fixed (float* pBuffer = buffer)
            {
                fixed (float* pOutput = output)
                {
                    int result = sd_halfband_drain(
                        pPairs,
                        pairCount,
                        pBuffer,
                        buffer.Length,
                        &c,
                        pOutput,
                        output.Length);
                    if (result < 0)
                    {
                        throw new InvalidOperationException($"Native half-band drain failed with code {result}.");
                    }

                    count = c;
                    return result;
                }
            }
        }
    }

    public static int PolyphaseExact(
        float[] coeffs,
        float[] buffer,
        ref int count,
        ref int phase,
        int phaseCount,
        int taps,
        int baseAdvance,
        int phaseStep,
        Span<float> output)
    {
        if (coeffs is null)
        {
            throw new ArgumentNullException(nameof(coeffs));
        }

        if (buffer is null)
        {
            throw new ArgumentNullException(nameof(buffer));
        }

        if (phaseCount <= 0 || taps <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(taps), "Polyphase plan dimensions must be positive.");
        }

        if ((long)phaseCount * taps > coeffs.Length)
        {
            throw new ArgumentException("Polyphase coefficient table is too small for the plan.", nameof(coeffs));
        }

        int c = count;
        int p = phase;
        if ((uint)c > (uint)buffer.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(count), "Polyphase buffer count is out of range.");
        }

        if ((uint)p >= (uint)phaseCount)
        {
            throw new ArgumentOutOfRangeException(nameof(phase), "Polyphase phase index is out of range.");
        }

        if (baseAdvance < 0 || phaseStep < 0 || phaseStep >= phaseCount || (baseAdvance == 0 && phaseStep == 0))
        {
            throw new ArgumentOutOfRangeException(nameof(baseAdvance), "Invalid polyphase stepping configuration.");
        }

        fixed (float* pCoeffs = coeffs)
        {
            fixed (float* pBuffer = buffer)
            {
                fixed (float* pOutput = output)
                {
                    int result = sd_polyphase_exact(
                        pCoeffs,
                        coeffs.Length,
                        phaseCount,
                        taps,
                        pBuffer,
                        buffer.Length,
                        &c,
                        baseAdvance,
                        phaseStep,
                        &p,
                        pOutput,
                        output.Length);
                    if (result < 0)
                    {
                        throw new InvalidOperationException($"Native polyphase drain failed with code {result}.");
                    }

                    count = c;
                    phase = p;
                    return result;
                }
            }
        }
    }

    public static int PolyphaseInterpolated(
        float[] coeffs,
        float[] buffer,
        ref int count,
        ref double frac,
        int phaseCount,
        int taps,
        double ratio,
        Span<float> output)
    {
        if (coeffs is null)
        {
            throw new ArgumentNullException(nameof(coeffs));
        }

        if (buffer is null)
        {
            throw new ArgumentNullException(nameof(buffer));
        }

        if (phaseCount <= 0 || taps <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(taps), "Polyphase plan dimensions must be positive.");
        }

        if ((((long)phaseCount + 1) * taps) > coeffs.Length)
        {
            throw new ArgumentException("Polyphase coefficient table is too small for the plan.", nameof(coeffs));
        }

        if (!(ratio > 0.0 && ratio < 1048576.0))
        {
            throw new ArgumentOutOfRangeException(nameof(ratio), "Polyphase ratio is out of range.");
        }

        int c = count;
        double f = frac;
        if ((uint)c > (uint)buffer.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(count), "Polyphase buffer count is out of range.");
        }

        if (!(f >= 0.0 && f < 1.0))
        {
            throw new ArgumentOutOfRangeException(nameof(frac), "Polyphase fractional position is out of range.");
        }

        fixed (float* pCoeffs = coeffs)
        {
            fixed (float* pBuffer = buffer)
            {
                fixed (float* pOutput = output)
                {
                    int result = sd_polyphase_interp(
                        pCoeffs,
                        coeffs.Length,
                        phaseCount,
                        taps,
                        pBuffer,
                        buffer.Length,
                        &c,
                        ratio,
                        &f,
                        pOutput,
                        output.Length);
                    if (result < 0)
                    {
                        throw new InvalidOperationException($"Native polyphase drain failed with code {result}.");
                    }

                    count = c;
                    frac = f;
                    return result;
                }
            }
        }
    }
}
