namespace SuperDecoder;

internal enum AlignmentMode { Adaptive, Stable, Manual }

// Immutable session contract. Every value is applied to both file and live decoding.
internal sealed record Tuning
{
    public AlignmentMode Alignment { get; init; } = AlignmentMode.Adaptive;
    public double ClockPpm { get; init; } // -6000..6000
    public double PhaseMs { get; init; } // -100..100
    public double LoopGain { get; init; } = 1; // 0.1..2
    public int HoldoverLines { get; init; } = 8; // 1..40
    public bool Headerless { get; init; } = true;
    public bool AntiTear { get; init; } = true;
    public bool QuickCrop { get; init; } = true;
    public bool ImmediateImage { get; init; } = true;
    public bool TvFm { get; init; } = false;
    public bool TvInvert { get; init; } = false;
    public int CwPitchHz { get; init; } // auto=0, 250..1400
    public int CwWpm { get; init; } // auto=0, 5..50
    public double CwSnrDb { get; init; } = 7; // 3..24
    public double GateDb { get; init; } = -85; // -120..-20 dBFS, spectral gate
    public double MinConfidence { get; init; } = .55; // 0.35..0.95 auto acceptance
    public int AudioHistorySeconds { get; init; } = 300; // 10..900 seconds of captured decoder audio
}
internal readonly record struct Candidate(string Name, double Score);
internal sealed record Diagnostics(double DriftPpm, double ErrorMs, int Missed, bool Locked, Mode TrackedMode,
    double PitchHz, double Wpm, double SnrDb, float[] Spectrum, Candidate[] Candidates)
{
    internal static readonly Diagnostics Empty = new(0,0,0,false,Mode.Auto,0,0,0,[],[]);
}
