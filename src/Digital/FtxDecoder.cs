using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace SuperDecoder;

// Streaming FT8/FT4 decoder backed by vendored ft8_lib (SuperDecoder.Ftx.dll).
// Evaluates bounded rolling windows on a sub-slot stride so arbitrary start offsets decode
// without UTC alignment, zero-pads partial first/last windows, skips silence, and deduplicates
// overlapping detections within one transmission while allowing repeats on the next full slot.
internal sealed class FtxDecoder : IDecoder
{
    private const int SampleRate = 12000;
    private const int Ft8SlotSamples = 15 * SampleRate;         // 15.00 s (180,000)
    private const int Ft8StrideSamples = 18_000;                //  1.50 s
    private const int Ft8CaptureSamples = 172_800;              // 14.40 s (12.64 s tx + 1.76 s slack)
    private const int Ft8FirstTriggerSamples = 162_000;         // 13.50 s (first partial window)
    private const int Ft8MinFlushSamples = 11 * SampleRate;     // 11.00 s

    private const int Ft4SlotSamples = 90_000;                  //  7.50 s
    private const int Ft4StrideSamples = 8_640;                 //  0.72 s
    private const int Ft4CaptureSamples = 70_848;               //  5.904 s (5.04 s tx + 0.864 s slack)
    private const int Ft4FirstTriggerSamples = 69_120;          //  5.76 s (first partial window)
    private const int Ft4MinFlushSamples = 54_000;              //  4.50 s

    private const float SilencePeakThreshold = 1e-5f;
    private const double SilenceMeanSquareThreshold = 1e-11;
    private const int OutputCapacity = 8192;
    private const int FrequencyDedupToleranceHz = 15;
    private const int MaxRecentEntries = 128;

    private readonly Mode mode;
    private readonly bool isFt4;
    private readonly int quality;
    private readonly ISink sink;

    private readonly int slotSamples;
    private readonly int strideSamples;
    private readonly int captureSamples;
    private readonly int minFlushSamples;
    private readonly long dedupWindowSamples;

    private readonly float[] ring;
    private readonly float[] work;
    private readonly byte[] outputBuffer = new byte[OutputCapacity];
    private readonly List<RecentEmission> recent = new(16);

    private int ringPos;
    private int ringCount;
    private long totalSamples;
    private long nextDecodeSample;
    private long lastDecodedSample = -1;
    private long lastNonSilentSample = -1;

    private readonly record struct RecentEmission(string Message, bool HasFreq, int FreqHz, long EmittedAtSample);

    public FtxDecoder(Mode mode, Quality quality, ISink sink)
    {
        if (mode is not (Mode.Ft8 or Mode.Ft4))
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "FT8 or FT4 mode required / 需要 FT8 或 FT4 模式");

        this.mode = mode;
        isFt4 = mode == Mode.Ft4;
        this.quality = Math.Clamp((int)quality, 0, 2);
        this.sink = sink ?? throw new ArgumentNullException(nameof(sink));

        if (isFt4)
        {
            slotSamples = Ft4SlotSamples;
            strideSamples = Ft4StrideSamples;
            captureSamples = Ft4CaptureSamples;
            minFlushSamples = Ft4MinFlushSamples;
            nextDecodeSample = Ft4FirstTriggerSamples;
        }
        else
        {
            slotSamples = Ft8SlotSamples;
            strideSamples = Ft8StrideSamples;
            captureSamples = Ft8CaptureSamples;
            minFlushSamples = Ft8MinFlushSamples;
            nextDecodeSample = Ft8FirstTriggerSamples;
        }

        // Suppress overlapping rolling-window hits from the same transmission,
        // while allowing repeats on the next full slot (7.5 s FT4 / 15.0 s FT8).
        dedupWindowSamples = (long)(slotSamples * 0.70);
        ring = new float[captureSamples];
        work = new float[slotSamples];
    }

    public void Push(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty)
            return;

        int offset = 0;
        while (offset < samples.Length)
        {
            long remainingToTrigger = nextDecodeSample - totalSamples;
            int take = (int)Math.Min(samples.Length - offset, remainingToTrigger);
            AppendToRing(samples.Slice(offset, take));
            offset += take;

            if (totalSamples >= nextDecodeSample)
            {
                DecodeCurrentWindow();
                nextDecodeSample += strideSamples;
            }
        }
    }

    public void Flush()
    {
        if (totalSamples >= minFlushSamples && totalSamples > lastDecodedSample)
            DecodeCurrentWindow();
    }

    private void AppendToRing(ReadOnlySpan<float> chunk)
    {
        int pos = ringPos;
        int cap = captureSamples;
        long sampleIndex = totalSamples;
        long nonSilent = lastNonSilentSample;

        for (int i = 0; i < chunk.Length; i++)
        {
            float s = chunk[i];
            if (!float.IsFinite(s))
                s = 0f;
            else if (MathF.Abs(s) >= SilencePeakThreshold)
                nonSilent = sampleIndex;

            ring[pos] = s;
            if (++pos == cap)
                pos = 0;
            sampleIndex++;
        }

        ringPos = pos;
        ringCount = (int)Math.Min(cap, (long)ringCount + chunk.Length);
        totalSamples = sampleIndex;
        lastNonSilentSample = nonSilent;
    }

    private void DecodeCurrentWindow()
    {
        lastDecodedSample = totalSamples;
        int count = ringCount;
        if (count < minFlushSamples)
            return;

        long windowStart = totalSamples - count;
        if (lastNonSilentSample < windowStart)
            return;

        int start = ringPos - count;
        if (start < 0)
            start += captureSamples;

        int firstPart = Math.Min(count, captureSamples - start);
        ring.AsSpan(start, firstPart).CopyTo(work.AsSpan(0, firstPart));
        if (firstPart < count)
            ring.AsSpan(0, count - firstPart).CopyTo(work.AsSpan(firstPart, count - firstPart));

        double sumSq = 0.0;
        for (int i = 0; i < count; i++)
        {
            double v = work[i];
            sumSq += v * v;
        }

        if (sumSq < count * SilenceMeanSquareThreshold)
            return;

        if (count < slotSamples)
            work.AsSpan(count, slotSamples - count).Clear();

        int bytes = InvokeDecode(work, slotSamples, isFt4, quality, outputBuffer);
        if (bytes <= 0)
            return;

        if (bytes > outputBuffer.Length)
            bytes = outputBuffer.Length;

        EmitDecodedLines(Encoding.ASCII.GetString(outputBuffer, 0, bytes));
    }

    private void EmitDecodedLines(string payload)
    {
        PruneRecent();
        StringBuilder? batch = null;
        ReadOnlySpan<char> remaining = payload.AsSpan();

        while (!remaining.IsEmpty)
        {
            int nl = remaining.IndexOf('\n');
            ReadOnlySpan<char> rawLine;
            if (nl >= 0)
            {
                rawLine = remaining[..nl];
                remaining = remaining[(nl + 1)..];
            }
            else
            {
                rawLine = remaining;
                remaining = ReadOnlySpan<char>.Empty;
            }

            ReadOnlySpan<char> line = rawLine.Trim();
            if (line.IsEmpty)
                continue;

            ParseCandidate(line, out bool hasFreq, out int freqHz, out string message);
            if (message.Length == 0 || IsDuplicate(message, hasFreq, freqHz))
                continue;

            if (recent.Count >= MaxRecentEntries)
                recent.RemoveAt(0);
            recent.Add(new RecentEmission(message, hasFreq, freqHz, totalSamples));

            batch ??= new StringBuilder(line.Length + 4);
            batch.Append(line).Append("\r\n");
        }

        if (batch is { Length: > 0 })
        {
            sink.Detect(mode, 1.0);
            sink.Text(mode, batch.ToString());
        }
    }

    private static void ParseCandidate(ReadOnlySpan<char> line, out bool hasFreq, out int freqHz, out string message)
    {
        int hzIdx = line.IndexOf("Hz", StringComparison.OrdinalIgnoreCase);
        if (hzIdx > 0)
        {
            ReadOnlySpan<char> freqPart = line[..hzIdx].Trim();
            ReadOnlySpan<char> msgPart = line[(hzIdx + 2)..].Trim();
            if (int.TryParse(freqPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out freqHz) && !msgPart.IsEmpty)
            {
                hasFreq = true;
                message = msgPart.ToString();
                return;
            }
        }

        hasFreq = false;
        freqHz = 0;
        message = line.ToString();
    }

    private void PruneRecent()
    {
        long cutoff = totalSamples - dedupWindowSamples;
        int write = 0;
        for (int i = 0; i < recent.Count; i++)
        {
            if (recent[i].EmittedAtSample > cutoff)
                recent[write++] = recent[i];
        }
        if (write < recent.Count)
            recent.RemoveRange(write, recent.Count - write);
    }

    private bool IsDuplicate(string message, bool hasFreq, int freqHz)
    {
        for (int i = 0; i < recent.Count; i++)
        {
            RecentEmission entry = recent[i];
            if (!string.Equals(entry.Message, message, StringComparison.Ordinal))
                continue;
            if (!hasFreq || !entry.HasFreq || Math.Abs(entry.FreqHz - freqHz) <= FrequencyDedupToleranceHz)
                return true;
        }
        return false;
    }

    private static unsafe int InvokeDecode(float[] samples, int count, bool ft4, int quality, byte[] output)
    {
        fixed (float* samplePtr = samples)
        fixed (byte* outPtr = output)
            return sd_ftx_decode(samplePtr, count, ft4 ? 1 : 0, quality, outPtr, output.Length);
    }

    internal static unsafe int GetTestTones(bool ft4, Span<byte> tones)
    {
        if (tones.IsEmpty)
            return -1;
        fixed (byte* tonePtr = tones)
            return sd_ftx_tones(ft4 ? 1 : 0, tonePtr, tones.Length);
    }

    [DllImport("SuperDecoder.Ftx", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern unsafe int sd_ftx_decode(
        float* samples, int count, int ft4, int quality, byte* output, int capacity);

    [DllImport("SuperDecoder.Ftx", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern unsafe int sd_ftx_tones(int ft4, byte* tones, int capacity);
}
