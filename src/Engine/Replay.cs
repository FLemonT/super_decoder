namespace SuperDecoder;

// Replays the newest portion of a rolling capture into a freshly configured bank on the worker thread.
internal static class Replay
{
    internal const int MaxSeconds = 30;
    internal const int MaxSamples = AudioHistory.Rate * MaxSeconds;

    internal static void Seed(Bank bank, AudioClip? clip, CancellationToken token)
    {
        if (clip == null || clip.Samples <= 0) return;

        int take = Math.Min(clip.Samples, MaxSamples);
        int start = clip.Skip + clip.Samples - take;
        int page = 0;
        while (page < clip.Pages.Length && start >= clip.Pages[page].Length)
        {
            start -= clip.Pages[page].Length;
            page++;
        }
        if (page >= clip.Pages.Length) return;

        Span<float> chunk = stackalloc float[2048];
        int remaining = take;
        while (remaining > 0 && page < clip.Pages.Length)
        {
            token.ThrowIfCancellationRequested();
            short[] source = clip.Pages[page];
            int count = Math.Min(remaining, Math.Min(chunk.Length, source.Length - start));
            for (int i = 0; i < count; i++)
                chunk[i] = source[start + i] * (1f / 32768f);
            bank.Push(chunk[..count]);
            start += count;
            remaining -= count;
            if (start >= source.Length)
            {
                start = 0;
                page++;
            }
        }
    }
}
