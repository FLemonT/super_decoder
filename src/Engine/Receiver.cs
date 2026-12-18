namespace SuperDecoder;

// Immutable metadata for one live audio block.
internal readonly record struct LiveMetadata(
    int Rate,
    long Frequency,
    string Detector,
    long Sequence,
    long Drops,
    long Source);

// Thread ownership: UI publishes sessions, host fills ring slots, one worker owns DSP and file I/O.
// Switching sessions invalidates queued data without racing the producer or blocking the UI.
internal sealed class Receiver : IReceiver, IDisposable
{
    private sealed class Session
    {
        internal readonly Mode Mode;
        internal readonly Quality Quality;
        internal readonly Tuning Settings;
        internal readonly long Frequency;
        internal readonly string Detector;
        internal readonly string? Path;
        internal readonly InputKind Kind;
        internal readonly int Rate;
        internal readonly long Source;
        internal readonly bool HasMetadata;
        // Updated under gate on every accepted block, not only on a new session.
        internal long LastSequence;
        internal readonly long LastDrops;
        internal readonly long BridgeDrops;
        internal readonly CancellationTokenSource Cancel = new();
        internal volatile Results Results;
        internal volatile Bank? Bank;
        internal volatile bool Finished;
        internal volatile string? Error;
        internal double Progress;
        internal long Drops;

        internal Session(Mode mode, Quality quality, long frequency, string detector, Tuning settings,
                         string? path = null, InputKind kind = InputKind.Wav, int sampleRate = 0,
                         long source = 0, bool hasMetadata = false, long lastSequence = 0, long lastDrops = 0,
                         long bridgeDrops = 0, long drops = 0)
        {
            Mode = mode;
            Quality = quality;
            Frequency = frequency;
            Detector = detector;
            Settings = settings;
            Path = path;
            Kind = kind;
            Rate = sampleRate;
            Source = source;
            HasMetadata = hasMetadata;
            LastSequence = lastSequence;
            LastDrops = lastDrops;
            BridgeDrops = bridgeDrops;
            Drops = drops;
            Results = new(mode);
        }
    }

    private sealed class Slot
    {
        internal readonly float[] Audio = new float[4096];
        internal readonly float[] Stereo = new float[8192];
        internal Session? Owner;
        internal int Count, Rate, Gap;
    }

    private readonly Func<(long Frequency, string Detector)> tuning;
    private readonly bool watchTuning;
    private readonly Slot[] slots = Enumerable.Range(0, 32).Select(_ => new Slot()).ToArray();
    private readonly AutoResetEvent wake = new(false);
    private readonly Thread thread;
    private readonly object gate = new();
    private volatile Session current;
    private Tuning settings;
    private long liveSource;
    private volatile int read, write;
    private int gap;
    private volatile bool stopping;
    private Mode mode = Mode.Auto;
    private Quality quality = Quality.Balanced;
    public string CardDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SuperDecoder", "Cards");

    internal Receiver(Func<(long, string)> tuning) : this(tuning, new Tuning()) { }

    internal Receiver(Func<(long, string)> tuning, Tuning settings, bool watchTuning = true)
    {
        ArgumentNullException.ThrowIfNull(tuning);
        ArgumentNullException.ThrowIfNull(settings);
        this.tuning = tuning;
        this.settings = settings;
        this.watchTuning = watchTuning;
        var (hz, detector) = tuning();
        current = new(mode, quality, hz, detector, settings);
        thread = new Thread(Work) { Name = "Super Decoder", IsBackground = true, Priority = ThreadPriority.BelowNormal };
        thread.Start();
    }

    internal Tuning Settings => Volatile.Read(ref settings);

    // The only entry point from the SDR# audio callback. No allocations, waiting, host calls or exceptions.
    internal void Offer(ReadOnlySpan<float> stereo, int rate)
    {
        if (stopping) return;
        Session s = current;
        if (s.Path != null || s.Cancel.IsCancellationRequested || s.Finished) return;
        Enqueue(s, stereo, rate);
    }

    // Live bridge ingress. Metadata is immutable per block; discontinuities publish a fresh session.
    internal void OfferLive(ReadOnlySpan<float> stereo, in LiveMetadata meta)
    {
        if (stereo.Length < 2 || meta.Rate <= 0 || string.IsNullOrEmpty(meta.Detector)) return;
        lock (gate)
        {
            if (stopping || meta.Source != liveSource) return;
            Session s = current;
            if (s.Path != null || s.Cancel.IsCancellationRequested || s.Finished || s.Source != meta.Source) return;
            bool continuous = s.HasMetadata &&
                s.Rate == meta.Rate &&
                s.Frequency == meta.Frequency &&
                string.Equals(s.Detector, meta.Detector, StringComparison.Ordinal) &&
                s.LastDrops == meta.Drops &&
                s.LastSequence != long.MaxValue &&
                s.LastSequence + 1 == meta.Sequence;
            if (!continuous)
            {
                long localDrops = s.HasMetadata ? Interlocked.Read(ref s.Drops) : 0;
                var next = new Session(s.Mode, s.Quality, meta.Frequency, meta.Detector, s.Settings,
                    sampleRate: meta.Rate, source: meta.Source, hasMetadata: true,
                    lastSequence: meta.Sequence, lastDrops: meta.Drops, bridgeDrops: meta.Drops,
                    drops: localDrops);
                SwitchLocked(next);
                s = next;
            }
            s.LastSequence = meta.Sequence;
            Enqueue(s, stereo, meta.Rate);
        }
    }

    private void Enqueue(Session s, ReadOnlySpan<float> stereo, int rate)
    {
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
            try { wake.Set(); } catch (ObjectDisposedException) { }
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
                            s.Bank = new(s.Mode, s.Quality, s.Results, captureAudio: true, tuning: s.Settings);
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
                            var results = s.Results;
                            var bank = new Bank(s.Mode, s.Quality, results, captureAudio: true, tuning: s.Settings);
                            s.Bank = bank;
                            converter = new AudioConverter(rate, bank);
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

    private void SwitchLocked(Session next)
    {
        current.Cancel.Cancel();
        current = next;
        try { wake.Set(); } catch (ObjectDisposedException) { }
    }

    private void StartLocked()
    {
        var (hz, detector) = tuning();
        SwitchLocked(new Session(mode, quality, hz, detector, Volatile.Read(ref settings), source: liveSource));
    }

    internal void SetLiveSource(long source, bool resetLive)
    {
        lock (gate)
        {
            liveSource = source;
            if (!resetLive || stopping) return;
            Session s = current;
            if (s.Path != null || s.Cancel.IsCancellationRequested) return;
            SwitchLocked(new Session(s.Mode, s.Quality, 0, string.Empty, Volatile.Read(ref settings), source: source));
        }
    }

    internal void ApplySettings(Tuning value)
    {
        ArgumentNullException.ThrowIfNull(value);
        lock (gate)
        {
            Volatile.Write(ref settings, value);
            if (stopping) return;
            Session s = current;
            if (s.Path != null)
            {
                SwitchLocked(new Session(s.Mode, s.Quality, s.Frequency, s.Detector, value,
                    s.Path, s.Kind, s.Rate));
                return;
            }
            bool keep = s.Source == liveSource && s.HasMetadata;
            var next = new Session(s.Mode, s.Quality,
                keep ? s.Frequency : 0,
                keep ? s.Detector : string.Empty, value,
                sampleRate: keep ? s.Rate : 0,
                source: liveSource,
                hasMetadata: keep,
                lastSequence: keep ? s.LastSequence : 0,
                lastDrops: keep ? s.LastDrops : 0,
                bridgeDrops: keep ? s.BridgeDrops : 0,
                drops: keep ? Interlocked.Read(ref s.Drops) : 0);
            SwitchLocked(next);
        }
    }

    internal Diagnostics Inspect() => current.Bank?.Metrics.Read() ?? Diagnostics.Empty;

    public void SetOptions(Mode mode, Quality quality)
    {
        lock (gate)
        {
            if (this.mode == mode && this.quality == quality) return;
            this.mode = mode;
            this.quality = quality;
            StartLocked();
        }
    }

    public void Start()
    {
        lock (gate) StartLocked();
    }

    public void Pause()
    {
        lock (gate) current.Cancel.Cancel();
    }

    public void Reset() => Start();

    public void Import(string path, InputKind kind, int sampleRate)
    {
        lock (gate)
        {
            SwitchLocked(new Session(mode, quality, 0, kind.ToString(), Volatile.Read(ref settings),
                path, kind, sampleRate));
        }
    }

    public void CancelImport()
    {
        lock (gate)
        {
            if (current.Path != null) current.Cancel.Cancel();
        }
    }

    public string Save(Snapshot snapshot, string notes, CardFormat format, CardTemplate template)
    {
        try { StorageMaintenance.CleanupTemporaryFiles(CardDirectory); } catch { }
        return Cards.Save(CardDirectory, snapshot, notes, format, template);
    }

    public Snapshot Read()
    {
        var s = current;
        if (watchTuning && s.Path == null && !s.Cancel.IsCancellationRequested && !s.Finished)
        {
            var (hz, detector) = tuning();
            if (hz != s.Frequency || detector != s.Detector)
            {
                lock (gate)
                {
                    s = current;
                    if (s.Path == null && !s.Cancel.IsCancellationRequested && !s.Finished &&
                        (hz != s.Frequency || detector != s.Detector))
                    {
                        SwitchLocked(new Session(s.Mode, s.Quality, hz, detector, s.Settings, source: s.Source));
                        s = current;
                    }
                }
            }
        }
        var bank = s.Bank;
        bool running = !s.Cancel.IsCancellationRequested && !s.Finished;
        long drops = Interlocked.Read(ref s.Drops) + s.BridgeDrops;
        var snapshot = (bank?.Results ?? s.Results).Read(s.Frequency, s.Detector, s.Path == null ? "SDR#" : Path.GetFileName(s.Path),
            drops, bank?.Level ?? 0, Volatile.Read(ref s.Progress), s.Error,
            s.Path != null && running, s.Path == null && running, bank?.Wave() ?? []);
        return snapshot.CanSave ? snapshot with { Audio = bank?.History?.Capture() } : snapshot;
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (stopping) return;
            stopping = true;
            current.Cancel.Cancel();
        }
        try { wake.Set(); } catch (ObjectDisposedException) { }
        thread.Join(1000);
    }
}
