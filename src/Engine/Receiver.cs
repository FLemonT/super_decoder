namespace SuperDecoder;

// Thread ownership: UI publishes sessions, host fills ring slots, one worker owns DSP and file I/O.
// Switching sessions invalidates queued data without racing the producer or blocking the UI.
internal sealed class Receiver : IReceiver, IDisposable
{
    private sealed class Session(Mode mode, Quality quality, long frequency, string detector, string? path = null,
                                 InputKind kind = InputKind.Wav, int sampleRate = 0)
    {
        internal readonly Mode Mode = mode;
        internal readonly Quality Quality = quality;
        internal readonly long Frequency = frequency;
        internal readonly string Detector = detector;
        internal readonly string? Path = path;
        internal readonly InputKind Kind = kind;
        internal readonly int Rate = sampleRate;
        internal readonly CancellationTokenSource Cancel = new();
        internal volatile Results Results = new(mode);
        internal volatile Bank? Bank;
        internal volatile bool Finished;
        internal volatile string? Error;
        internal double Progress;
        internal long Drops;
    }

    private sealed class Slot
    {
        internal readonly float[] Audio = new float[4096];
        internal readonly float[] Stereo = new float[8192];
        internal Session? Owner;
        internal int Count, Rate, Gap;
    }

    private readonly Func<(long Frequency, string Detector)> tuning;
    private readonly Slot[] slots = Enumerable.Range(0, 32).Select(_ => new Slot()).ToArray();
    private readonly AutoResetEvent wake = new(false);
    private readonly Thread thread;
    private volatile Session current;
    private volatile int read, write;
    private int gap;
    private volatile bool stopping;
    private Mode mode = Mode.Auto;
    private Quality quality = Quality.Balanced;
    public string CardDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SuperDecoder", "Cards");

    internal Receiver(Func<(long, string)> tuning)
    {
        this.tuning = tuning;
        var (hz, detector) = tuning();
        current = new(mode, quality, hz, detector);
        thread = new Thread(Work) { Name = "Super Decoder", IsBackground = true, Priority = ThreadPriority.BelowNormal };
        thread.Start();
    }

    // The only entry point from the SDR# audio callback. No allocations, waiting, host calls or exceptions.
    internal void Offer(ReadOnlySpan<float> stereo, int rate)
    {
        Session s = current;
        if (s.Path != null || s.Cancel.IsCancellationRequested || s.Finished) return;
        while (stereo.Length >= 2)
        {
            int next = (write + 1) & (slots.Length - 1);
            if (next == read)
            {
                gap++;
                Interlocked.Increment(ref s.Drops);
                return;
            }
            var slot = slots[write];
            int count = Math.Min(stereo.Length / 2, slot.Audio.Length);
            stereo[..(2 * count)].CopyTo(slot.Stereo);
            stereo = stereo[(2 * count)..];
            slot.Owner = s;
            slot.Rate = rate;
            slot.Gap = gap;
            slot.Count = count;
            write = next;
            wake.Set();
        }
    }

    private void Work()
    {
        Session? active = null;
        AudioConverter? converter = null;
        RawDemodulator? raw = null;
        int rate = 0, epoch = 0;
        try
        {
            while (!stopping)
            {
                var s = current;
                try
                {
                    if (active != s)
                    {
                        converter = null;
                        raw = null;
                        active = s;
                        if (s.Path != null && !s.Cancel.IsCancellationRequested)
                        {
                            s.Bank = new(s.Mode, s.Quality, s.Results, captureAudio: true);
                            AudioFile.Decode(s.Path, s.Kind, s.Rate, s.Bank, p => Volatile.Write(ref s.Progress, p), s.Cancel.Token);
                            Volatile.Write(ref s.Progress, 1);
                            s.Finished = true;
                            continue;
                        }
                    }
                    if (read == write) { wake.WaitOne(); continue; }
                    var slot = slots[read];
                    try
                    {
                        if (slot.Owner != s || s.Cancel.IsCancellationRequested || s.Finished) continue;
                        if (converter == null || slot.Rate != rate || slot.Gap != epoch)
                        {
                            rate = slot.Rate;
                            epoch = slot.Gap;
                            if (converter != null) s.Results = new(s.Mode);
                            s.Bank = new(s.Mode, s.Quality, s.Results, captureAudio: true);
                            converter = new AudioConverter(rate, s.Bank);
                            raw = s.Detector == "RAW" ? new RawDemodulator(rate) : null;
                        }
                        if (raw != null)
                            raw.Demodulate(slot.Stereo.AsSpan(0, slot.Count * 2), slot.Audio.AsSpan(0, slot.Count));
                        else
                            for (int i = 0; i < slot.Count; i++)
                                slot.Audio[i] = (slot.Stereo[i * 2] + slot.Stereo[i * 2 + 1]) * .5f;
                        converter.Push(slot.Audio.AsSpan(0, slot.Count));
                    }
                    finally
                    {
                        slot.Owner = null;
                        read = (read + 1) & (slots.Length - 1);
                    }
                }
                catch (OperationCanceledException) when (s.Cancel.IsCancellationRequested) { }
                catch (Exception ex) { s.Error = ex.Message; s.Finished = true; }
            }
        }
        finally { wake.Dispose(); }
    }

    private void Switch(Session next)
    {
        current.Cancel.Cancel();
        current = next;
        wake.Set();
    }

    public void SetOptions(Mode mode, Quality quality)
    {
        if (this.mode == mode && this.quality == quality) return;
        this.mode = mode;
        this.quality = quality;
        Reset();
    }

    public void Start()
    {
        var (hz, detector) = tuning();
        Switch(new(mode, quality, hz, detector));
    }

    public void Pause() => current.Cancel.Cancel();
    public void Reset() => Start();
    public void Import(string path, InputKind kind, int sampleRate) =>
        Switch(new(mode, quality, 0, kind.ToString(), path, kind, sampleRate));
    public void CancelImport() { if (current.Path != null) Pause(); }
    public string Save(Snapshot snapshot, string notes, CardFormat format, CardTemplate template) =>
        Cards.Save(CardDirectory, snapshot, notes, format, template);

    public Snapshot Read()
    {
        var s = current;
        if (s.Path == null && !s.Cancel.IsCancellationRequested && !s.Finished)
        {
            var (hz, detector) = tuning();
            if (hz != s.Frequency || detector != s.Detector)
            {
                Switch(new(mode, quality, hz, detector));
                s = current;
            }
        }
        var bank = s.Bank;
        bool running = !s.Cancel.IsCancellationRequested && !s.Finished;
        var snapshot = (bank?.Results ?? s.Results).Read(s.Frequency, s.Detector, s.Path == null ? "SDR#" : Path.GetFileName(s.Path),
            Interlocked.Read(ref s.Drops), bank?.Level ?? 0, Volatile.Read(ref s.Progress), s.Error,
            s.Path != null && running, s.Path == null && running, bank?.Wave() ?? []);
        return snapshot.CanSave ? snapshot with { Audio = bank?.History?.Capture() } : snapshot;
    }

    public void Dispose()
    {
        if (stopping) return;
        current.Cancel.Cancel();
        stopping = true;
        try { wake.Set(); } catch (ObjectDisposedException) { }
        thread.Join(1000);
    }
}
