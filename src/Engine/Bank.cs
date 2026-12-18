namespace SuperDecoder;

// A manual selection actually removes all the other demodulators from the hot path.
internal sealed class Bank : IDecoder
{
    private readonly IDecoder[] decoders;
    private readonly SignalAnalyzer analyzer;
    internal Results? Results { get; }
    internal AudioHistory? History { get; }
    public Telemetry Metrics { get; }
    private readonly float[] scope = new float[256];
    private int version;
    public double Level { get; private set; }

    public Bank(Mode mode, Quality quality, ISink sink, bool captureAudio = false, Tuning? tuning = null)
    {
        tuning ??= new Tuning();
        Metrics = new Telemetry();
        bool auto = mode == Mode.Auto;
        Results = sink as Results;
        Results?.Configure(tuning, Metrics);
        History = captureAudio ? new AudioHistory(tuning.AudioHistorySeconds) : null;
        List<IDecoder> selected = [];
        if (auto || mode is >= Mode.Martin1 and <= Mode.PD290) selected.Add(new SstvDecoder(mode, quality, sink, tuning, Metrics));
        if (auto || mode is >= Mode.Fax60 and <= Mode.Fax240) selected.Add(new FaxDecoder(mode, quality, sink, tuning, Metrics));
        if (auto || mode == Mode.CW) selected.Add(new CwDecoder(mode, quality, sink, tuning, Metrics));
        if (auto || mode is >= Mode.Rtty45 and <= Mode.Rtty75) selected.Add(new RttyDecoder(mode, quality, sink));
        if (auto || mode is Mode.Bpsk31 or Mode.Bpsk63) selected.Add(new PskDecoder(mode, quality, sink));
        if (auto || mode == Mode.Ax25) selected.Add(new PacketDecoder(mode, quality, sink));
        if (auto || mode == Mode.Dtmf) selected.Add(new DtmfDecoder(mode, quality, sink));
        if (selected.Count == 0) throw new ArgumentOutOfRangeException(nameof(mode));
        decoders = selected.ToArray();
        analyzer = new SignalAnalyzer(tuning, Metrics);
    }

    public void Push(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty) return;
        History?.Append(samples);
        Results?.Advance(samples.Length);
        analyzer.Push(samples);
        var tail = samples[^Math.Min(samples.Length, scope.Length)..];
        Interlocked.Increment(ref version);
        scope.AsSpan(tail.Length).CopyTo(scope);
        tail.CopyTo(scope.AsSpan(scope.Length - tail.Length));
        float sum = 0;
        foreach (float sample in scope) sum += sample * sample;
        Level = Math.Sqrt(sum / scope.Length);
        Volatile.Write(ref version, version + 1);
        foreach (var decoder in decoders) decoder.Push(samples);
        History?.SetIdle(Results?.ResultIdle == true);
    }

    public float[] Wave()
    {
        float[] copy = new float[scope.Length];
        for (int i = 0; i < 3; i++)
        {
            int before = Volatile.Read(ref version);
            scope.CopyTo(copy, 0);
            if ((before & 1) == 0 && before == Volatile.Read(ref version)) break;
        }
        return copy;
    }

    public void Flush()
    {
        foreach (var decoder in decoders) decoder.Flush();
        History?.SetIdle(Results?.ResultIdle == true);
    }
}
