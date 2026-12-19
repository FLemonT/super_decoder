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
        private int _mode;
        internal Mode Mode
        {
            get => (Mode)Volatile.Read(ref _mode);
            set => Volatile.Write(ref _mode, (int)value);
        }
        internal readonly Quality Quality;
        internal readonly Tuning Settings;
        internal readonly long Frequency;
        internal readonly string Detector;
        internal readonly string? Path;
        internal readonly InputKind Kind;
        internal readonly int Rate;
        internal readonly long Source;
        internal readonly bool HasMetadata;
        internal readonly bool Paused;
        // Updated under gate on every accepted block, not only on a new session.
        internal long LastSequence;
        internal long LastDrops;
        internal long BridgeDrops;
        internal readonly CancellationTokenSource Cancel = new();
        internal volatile Results Results;
        internal volatile Bank? Bank;
        // Set only for live quick reprocessing; cleared by the worker after seeding.
        internal volatile Bank? SeedBank;
        internal volatile AnalogTvDecoder? Tv;
        internal volatile bool Finished;
        internal volatile string? Error;
        internal double Progress;
        internal long Drops;

        internal Session(Mode mode, Quality quality, long frequency, string detector, Tuning settings,
                         string? path = null, InputKind kind = InputKind.Wav, int sampleRate = 0,
                         long source = 0, bool hasMetadata = false, long lastSequence = 0, long lastDrops = 0,
                         long bridgeDrops = 0, long drops = 0, bool paused = false, Bank? seedBank = null)
        {
            _mode = (int)mode;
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
            Paused = paused;
            SeedBank = seedBank;
            Results = new(ModeRules.ForResults(mode));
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
    private readonly Slot[] slots = Enumerable.Range(0, 64).Select(_ => new Slot()).ToArray();
    private readonly AutoResetEvent wake = new(false);
    private readonly Thread thread;
    private readonly object gate = new();
    private volatile Session current;
    private Tuning settings;
    private long liveSource;
    private bool sourceDisconnected;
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
        if (stopping || Volatile.Read(ref sourceDisconnected)) return;
        Session s = current;
        if (s.Path != null || s.Paused || s.Cancel.IsCancellationRequested || s.Finished) return;
        if (ModeRules.IsTv(s.Mode))
        {
            if (!string.Equals(s.Detector, "ATV", StringComparison.Ordinal) || !AnalogTvFile.IsSupportedRate(rate))
                return;
        }
        Enqueue(s, stereo, rate);
    }

    // Live bridge ingress. Metadata is immutable per block; discontinuities publish a fresh session.
    // Analog TV keeps its acquisition session across drop/sequence gaps so sync does not reset.
    internal void OfferLive(ReadOnlySpan<float> stereo, in LiveMetadata meta)
    {
        if (stereo.Length < 2 || meta.Rate <= 0 || string.IsNullOrEmpty(meta.Detector)) return;
        lock (gate)
        {
            if (stopping || sourceDisconnected || meta.Source != liveSource) return;
            Session s = current;
            if (s.Path != null || s.Paused || s.Cancel.IsCancellationRequested || s.Finished || s.Source != meta.Source) return;
            bool isTvMode = ModeRules.IsTv(s.Mode);
            bool isAtvMeta = string.Equals(meta.Detector, "ATV", StringComparison.Ordinal);
            if (isTvMode)
            {
                if (!isAtvMeta || !AnalogTvFile.IsSupportedRate(meta.Rate)) return;
            }
            else if (isAtvMeta)
            {
                return;
            }

            bool sameStream = s.HasMetadata &&
                s.Rate == meta.Rate &&
                s.Frequency == meta.Frequency &&
                string.Equals(s.Detector, meta.Detector, StringComparison.Ordinal);
            bool continuous = sameStream &&
                (isTvMode ||
                 (s.LastDrops == meta.Drops &&
                  s.LastSequence != long.MaxValue &&
                  s.LastSequence + 1 == meta.Sequence));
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
            else if (isTvMode)
            {
                s.LastDrops = meta.Drops;
                Volatile.Write(ref s.BridgeDrops, meta.Drops);
            }
            s.LastSequence = meta.Sequence;
            Enqueue(s, stereo, meta.Rate);
        }
    }

    private void Enqueue(Session s, ReadOnlySpan<float> stereo, int rate)
    {
        bool enqueued = false;
        while (stereo.Length >= 2)
        {
            int next = (write + 1) & (slots.Length - 1);
            if (next == read)
            {
                gap++;
                Interlocked.Increment(ref s.Drops);
                break;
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
            enqueued = true;
        }
        if (enqueued)
        {
            try { wake.Set(); } catch (ObjectDisposedException) { }
        }
    }

    private void Work()
    {
        Session? active = null;
        AudioConverter? converter = null;
        RawDemodulator? raw = null;
        AnalogTvDecoder? tvDecoder = null;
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
                        tvDecoder = null;
                        rate = 0;
                        epoch = 0;
                        active = s;
                        if (s.Path != null)
                        {
                            if (!s.Cancel.IsCancellationRequested && !s.Finished)
                            {
                                if (ModeRules.IsTv(s.Mode))
                                {
                                    AnalogTvFile.ValidateInput(s.Kind, s.Rate);
                                    var tv = new AnalogTvDecoder(s.Mode, s.Rate, s.Quality, s.Settings);
                                    s.Tv = tv;
                                    AnalogTvFile.Decode(s.Path, s.Kind, s.Rate, tv, p => Volatile.Write(ref s.Progress, p), s.Cancel.Token);
                                }
                                else
                                {
                                    s.Bank = new(s.Mode, s.Quality, s.Results, captureAudio: true, tuning: s.Settings);
                                    AudioFile.Decode(s.Path, s.Kind, s.Rate, s.Bank, p => Volatile.Write(ref s.Progress, p), s.Cancel.Token);
                                }
                                Volatile.Write(ref s.Progress, 1);
                                s.Finished = true;
                            }
                            continue;
                        }
                        if (!ModeRules.IsTv(s.Mode))
                        {
                            var bank = new Bank(s.Mode, s.Quality, s.Results, captureAudio: true, tuning: s.Settings);
                            s.Bank = bank;
                            if (s.SeedBank is { } seed && !s.Cancel.IsCancellationRequested)
                            {
                                Replay.Seed(bank, seed.History?.Capture(), s.Cancel.Token);
                                s.SeedBank = null;
                            }
                        }
                    }
                    if (read == write) { wake.WaitOne(); continue; }
                    var slot = slots[read];
                    try
                    {
                        if (slot.Owner != s || s.Paused || s.Cancel.IsCancellationRequested || s.Finished) continue;
                        if (ModeRules.IsTv(s.Mode))
                        {
                            if (!AnalogTvFile.IsSupportedRate(slot.Rate)) continue;
                            if (tvDecoder == null || slot.Rate != rate)
                            {
                                rate = slot.Rate;
                                epoch = slot.Gap;
                                tvDecoder = new AnalogTvDecoder(s.Mode, rate, s.Quality, s.Settings);
                                s.Tv = tvDecoder;
                            }
                            else if (slot.Gap != epoch)
                            {
                                epoch = slot.Gap;
                            }
                            tvDecoder.PushIq(slot.Stereo.AsSpan(0, slot.Count * 2));
                        }
                        else
                        {
                            if (converter == null || slot.Rate != rate || slot.Gap != epoch)
                            {
                                if (converter != null)
                                {
                                    s.Results = new(ModeRules.ForResults(s.Mode));
                                    s.Bank = new(s.Mode, s.Quality, s.Results, captureAudio: true, tuning: s.Settings);
                                }
                                rate = slot.Rate;
                                epoch = slot.Gap;
                                var bank = s.Bank;
                                if (bank == null)
                                {
                                    bank = new Bank(s.Mode, s.Quality, s.Results, captureAudio: true, tuning: s.Settings);
                                    s.Bank = bank;
                                }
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
        sourceDisconnected = false;
        var (hz, detector) = tuning();
        SwitchLocked(new Session(mode, quality, hz, detector, Volatile.Read(ref settings), source: liveSource));
    }

    internal void SetLiveSource(long source, bool resetLive)
    {
        lock (gate)
        {
            liveSource = source;
            Volatile.Write(ref sourceDisconnected, !resetLive && source == 0);
            if (!resetLive || stopping) return;
            Session s = current;
            if (s.Path != null || s.Paused || s.Cancel.IsCancellationRequested) return;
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
                ReopenFileLocked(s, s.Mode, s.Quality, value);
                return;
            }
            ReconfigureLocked(s, s.Mode, s.Quality, value);
        }
    }

    private void ReopenFileLocked(Session s, Mode nextMode, Quality nextQuality, Tuning value)
    {
        if (s.Cancel.IsCancellationRequested) return;
        SwitchLocked(new Session(nextMode, nextQuality, s.Frequency, s.Detector, value,
            s.Path, s.Kind, s.Rate));
    }

    // Publishes a live reprocess session; the worker seeds its new bank from recent PCM16 history.
    private void ReconfigureLocked(Session s, Mode nextMode, Quality nextQuality, Tuning value)
    {
        bool sameSource = !sourceDisconnected && s.Source == liveSource;
        bool retuned = false;
        long frequency = s.Frequency;
        string detector = s.Detector;
        if (watchTuning)
        {
            var (hz, currentDetector) = tuning();
            if (hz != s.Frequency || !string.Equals(currentDetector, s.Detector, StringComparison.Ordinal))
            {
                retuned = true;
                frequency = hz;
                detector = currentDetector;
            }
        }
        bool preserve = sameSource && !retuned;
        bool paused = s.Paused || s.Cancel.IsCancellationRequested;
        Bank? seed = preserve && !s.Finished && !ModeRules.IsTv(nextMode)
            ? s.SeedBank ?? s.Bank
            : null;
        var next = new Session(nextMode, nextQuality,
            preserve ? s.Frequency : retuned ? frequency : 0,
            preserve ? s.Detector : retuned ? detector : string.Empty,
            value,
            sampleRate: preserve ? s.Rate : 0,
            source: preserve ? s.Source : liveSource,
            hasMetadata: preserve && s.HasMetadata,
            lastSequence: preserve ? s.LastSequence : 0,
            lastDrops: preserve ? s.LastDrops : 0,
            bridgeDrops: preserve ? Volatile.Read(ref s.BridgeDrops) : 0,
            drops: preserve ? Interlocked.Read(ref s.Drops) : 0,
            paused: paused,
            seedBank: seed);
        SwitchLocked(next);
    }

    internal Diagnostics Inspect() => current.Bank?.Metrics.Read() ?? Diagnostics.Empty;

    private static bool IsFileCompatible(Mode targetMode, InputKind kind, int sampleRate)
    {
        if (ModeRules.IsTv(targetMode))
            return AnalogTvFile.IsSupportedInputKind(kind) && AnalogTvFile.IsSupportedRate(sampleRate);
        if (kind == InputKind.Wav)
            return true;
        bool iq = kind is InputKind.IQ8Fm or InputKind.IQ16Fm or InputKind.IQFloatFm or InputKind.IQ16Usb or InputKind.IQ16Lsb;
        return sampleRate >= 8000 && sampleRate <= (iq ? 2_400_000 : 384_000);
    }

    private static bool MatchesFamily(Mode familyMode, Mode target) => familyMode switch
    {
        Mode.SstvAuto => target is >= Mode.Martin1 and <= Mode.PD290,
        Mode.FaxAuto => target is >= Mode.Fax60 and <= Mode.Fax240,
        Mode.RttyAuto => target is >= Mode.Rtty45 and <= Mode.Rtty75,
        Mode.BpskAuto => target is >= Mode.Bpsk31 and <= Mode.Bpsk250,
        _ => false
    };

    public bool LockMode(Mode target)
    {
        if (!Enum.IsDefined(target) ||
            target == Mode.Auto ||
            target == Mode.LiveDigitalTv ||
            ModeRules.IsFamily(target) ||
            ModeRules.IsTv(target))
        {
            return false;
        }

        lock (gate)
        {
            if (stopping) return false;
            Session s = current;
            if (ModeRules.IsTv(s.Mode)) return false;

            if (this.mode != Mode.Auto &&
                (!ModeRules.IsFamily(this.mode) || !MatchesFamily(this.mode, target)))
            {
                return false;
            }

            Bank? bank = s.Bank;
            if (bank?.IsProvisional == true)
            {
                return false;
            }

            if (!s.Results.LockTo(target))
            {
                return false;
            }

            bank?.LockTo(target);
            s.Mode = target;
            this.mode = target;
            return true;
        }
    }

    public void SetOptions(Mode mode, Quality quality)
    {
        lock (gate)
        {
            if (this.mode == mode && this.quality == quality) return;
            this.mode = mode;
            this.quality = quality;
            if (stopping) return;
            Session s = current;
            Tuning value = Volatile.Read(ref settings);
            if (s.Path != null)
            {
                // A cancelled import must not be silently reopened or replaced by live mode.
                if (s.Cancel.IsCancellationRequested) return;
                if (IsFileCompatible(mode, s.Kind, s.Rate))
                {
                    ReopenFileLocked(s, mode, quality, value);
                    return;
                }
                StartLocked();
                return;
            }
            ReconfigureLocked(s, mode, quality, value);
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
        ArgumentNullException.ThrowIfNull(snapshot);
        if (ModeRules.IsTv(snapshot.Mode) || snapshot.Mode is Mode.Ft8 or Mode.Ft4)
        {
            throw new InvalidOperationException(
                "Analog TV, FT8, and FT4 cannot be saved as reception cards. / 模拟电视、FT8 与 FT4 不支持保存为接收卡片。");
        }
        try { StorageMaintenance.CleanupTemporaryFiles(CardDirectory); } catch { }
        return Cards.Save(CardDirectory, snapshot, notes, format, template);
    }

    public int QuickCrop(int topRow)
    {
        var s = current;
        if (ModeRules.IsTv(s.Mode)) return -1;
        Results results = s.Bank?.DisplayResults ?? s.Results;
        return results.QuickCrop(topRow);
    }

    public int QuickAlign()
    {
        var s = current;
        if (ModeRules.IsTv(s.Mode)) return -1;
        Results results = s.Bank?.DisplayResults ?? s.Results;
        return results.QuickAlignFax();
    }

    public Snapshot Read()
    {
        var s = current;
        if (watchTuning && s.Path == null && !s.Paused && !s.Cancel.IsCancellationRequested && !s.Finished)
        {
            var (hz, detector) = tuning();
            if (hz != s.Frequency || detector != s.Detector)
            {
                lock (gate)
                {
                    s = current;
                    if (s.Path == null && !s.Paused && !s.Cancel.IsCancellationRequested && !s.Finished &&
                        (hz != s.Frequency || detector != s.Detector))
                    {
                        SwitchLocked(new Session(s.Mode, s.Quality, hz, detector, s.Settings, source: s.Source));
                        s = current;
                    }
                }
            }
        }
        bool running = !s.Paused && !s.Cancel.IsCancellationRequested && !s.Finished;
        long drops = Interlocked.Read(ref s.Drops) + Volatile.Read(ref s.BridgeDrops);
        string source = s.Path == null ? "SDR#" : Path.GetFileName(s.Path);
        if (ModeRules.IsTv(s.Mode))
        {
            var tv = s.Tv;
            if (tv != null)
            {
                var tvSnap = tv.Read();
                return tvSnap with
                {
                    Frequency = s.Frequency,
                    Detector = s.Detector ?? string.Empty,
                    Source = source,
                    Drops = drops,
                    Progress = s.Path != null ? Volatile.Read(ref s.Progress) : tvSnap.Progress,
                    Error = s.Error ?? tvSnap.Error,
                    Importing = s.Path != null && running,
                    Running = s.Path == null && running,
                    Audio = null
                };
            }
            return new Snapshot(
                s.Frequency,
                s.Detector ?? string.Empty,
                source,
                s.Mode,
                0.0,
                string.Empty,
                null,
                0,
                0,
                drops,
                0.0,
                Volatile.Read(ref s.Progress),
                s.Error,
                s.Path != null && running,
                s.Path == null && running,
                []);
        }
        var bank = s.Bank;
        var results = bank?.DisplayResults ?? s.Results;
        var snapshot = results.Read(s.Frequency, s.Detector, source,
            drops, bank?.Level ?? 0, Volatile.Read(ref s.Progress), s.Error,
            s.Path != null && running, s.Path == null && running, bank?.Wave() ?? []);
        if (bank?.IsProvisional == true)
            snapshot = snapshot with { Provisional = true };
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
