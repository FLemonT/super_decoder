namespace SuperDecoder;

// Owned by one decoder worker. Completed pages and the visible prefix of the last
// page are immutable. Saving can stream them to disk without holding a capture lock.
internal sealed class AudioHistory
{
    internal const int Rate = 12000;
    internal const int Seconds = 300;
    internal const int MinSeconds = 10;
    internal const int MaxAllowedSeconds = 900;

    private readonly int maxSeconds;
    private readonly short[][] pages;
    private readonly object gate = new();
    private int current = -1, used = Rate;
    private long count;
    private short[][]? ordered;
    private AudioClip? held;

    public AudioHistory(int seconds = Seconds)
    {
        maxSeconds = Math.Clamp(seconds, MinSeconds, MaxAllowedSeconds);
        pages = new short[maxSeconds + 1][];
    }

    internal int MaxSeconds => maxSeconds;

    // Preserve a result through a long silence or a file with a long unrelated tail.
    // The writer keeps collecting a rolling history in case a new signal arrives.
    public void SetIdle(bool idle)
    {
        if (idle == (held != null)) return;
        lock (gate)
            held = idle ? Capture() : null;
    }

    public void Append(ReadOnlySpan<float> samples)
    {
        lock (gate)
        {
            while (!samples.IsEmpty)
            {
                if (used == Rate)
                {
                    current = (current + 1) % pages.Length;
                    pages[current] = new short[Rate];
                    ordered = null;
                    used = 0;
                }
                var page = pages[current];
                int n = Math.Min(samples.Length, Rate - used);
                for (int j = 0; j < n; j++)
                    page[used + j] = (short)Math.Clamp(MathF.Round(samples[j] * 32768), -32768, 32767);
                used += n;
                count += n;
                samples = samples[n..];
            }
        }
    }

    public AudioClip? Capture()
    {
        lock (gate)
        {
            if (held != null) return held;
            if (count == 0) return null;
            if (ordered == null)
            {
                int length = (int)Math.Min((count + Rate - 1) / Rate, pages.Length);
                ordered = new short[length][];
                for (int j = 0; j < length; j++)
                    ordered[j] = pages[(current + 1 - length + j + pages.Length) % pages.Length];
            }
            int samples = (int)Math.Min(count, Rate * maxSeconds);
            int skip = (ordered.Length - 1) * Rate + used - samples;
            return new AudioClip(ordered, skip, samples, count > samples, maxSeconds);
        }
    }
}

internal sealed record AudioClip(short[][] Pages, int Skip, int Samples, bool Truncated, int MaxSeconds = AudioHistory.Seconds)
{
    public void WriteWave(string path)
    {
        using var writer = new BinaryWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None));
        writer.Write("RIFF"u8);
        writer.Write(36 + 2 * Samples);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(AudioHistory.Rate);
        writer.Write(AudioHistory.Rate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(2 * Samples);
        int left = Samples, start = Skip;
        foreach (var page in Pages)
        {
            int n = Math.Min(left, page.Length - start);
            writer.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(page.AsSpan(start, n)));
            left -= n;
            start = 0;
        }
        if (left != 0) throw new InvalidDataException("Incomplete audio snapshot.");
    }
}
