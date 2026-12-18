namespace SuperDecoder;

// Time-smoothed diagnostics store. Worker updates are allocation-free; Read returns isolated snapshots.
internal sealed class Telemetry
{
    private const int SpectrumBins = 256;
    private const int FamilyCount = 7;
    private const float SpectrumFloorDb = -160f;
    private const double SmoothingAlpha = 0.35;
    private const float SmoothingAlphaF = (float)SmoothingAlpha;
    private const double NeutralScore = 0.5;
    private const double StaleFadeThreshold = 0.02;
    private const long StaleScoresMs = 10_000;
    private const double Ln2 = 0.6931471805599453;

    private static readonly string[] FamilyNames =
        ["SSTV", "WEFAX", "CW", "RTTY", "BPSK", "AX25", "DTMF"];

    private readonly object _gate = new();
    private readonly Func<long>? _clock;
    private readonly float[] _spectrum = new float[SpectrumBins];
    private readonly double[] _familyScores = new double[FamilyCount];

    public Telemetry()
    {
    }

    internal Telemetry(Func<long> clock)
    {
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    private long NowMs() => _clock is not null ? _clock() : Environment.TickCount64;

    private bool _hasMorse;
    private double _pitchHz;
    private double _wpm;
    private double _snrDb;
    private long _morseTick;

    private bool _hasAlignment;
    private Mode _trackedMode = Mode.Auto;
    private double _driftPpm;
    private double _errorMs;
    private double _missed;
    private bool _locked;
    private long _alignmentTick;

    private bool _hasSpectrum;
    private long _spectrumTick;

    private bool _hasScores;
    private long _scoresTick;

    public void Morse(double pitchHz, double wpm, double snrDb)
    {
        double pitch = SanitizeNonNegative(pitchHz);
        double speed = SanitizeNonNegative(wpm);
        double snr = double.IsFinite(snrDb) ? snrDb : 0.0;

        lock (_gate)
        {
            long now = NowMs();
            if (!_hasMorse)
            {
                _hasMorse = true;
                _pitchHz = pitch;
                _wpm = speed;
                _snrDb = snr;
            }
            else
            {
                double fade = FadeFactor(now, _morseTick, 3000.0);
                _pitchHz = Blend(_pitchHz * fade, pitch);
                _wpm = Blend(_wpm * fade, speed);
                _snrDb = Blend(_snrDb * fade, snr);
            }

            _morseTick = now;
        }
    }

    public void Alignment(Mode mode, double driftPpm, double errorMs, int missed, bool locked)
    {
        double drift = double.IsFinite(driftPpm) ? driftPpm : 0.0;
        double error = double.IsFinite(errorMs) ? errorMs : 0.0;
        double missedValue = Math.Max(0, missed);

        lock (_gate)
        {
            long now = NowMs();
            if (!_hasAlignment || mode != _trackedMode)
            {
                _hasAlignment = true;
                _trackedMode = mode;
                _driftPpm = drift;
                _errorMs = error;
                _missed = missedValue;
            }
            else
            {
                double fade = FadeFactor(now, _alignmentTick, 3000.0);
                _driftPpm = Blend(_driftPpm * fade, drift);
                _errorMs = Blend(_errorMs * fade, error);
                _missed = Blend(_missed * fade, missedValue);
            }

            _locked = locked;
            _alignmentTick = now;
        }
    }

    public void Spectrum(ReadOnlySpan<float> db, ReadOnlySpan<double> scores)
    {
        bool updateSpectrum = !db.IsEmpty;
        bool updateScores = !scores.IsEmpty;
        if (!updateSpectrum && !updateScores)
        {
            return;
        }

        lock (_gate)
        {
            long now = NowMs();
            bool sameTick = updateSpectrum && updateScores && _hasSpectrum && _hasScores && _spectrumTick == _scoresTick;
            double sharedFade = sameTick ? FadeFactor(now, _spectrumTick, 2000.0) : 1.0;

            if (updateSpectrum)
            {
                double fade = sameTick
                    ? sharedFade
                    : _hasSpectrum ? FadeFactor(now, _spectrumTick, 2000.0) : 1.0;
                float fadeFactor = (float)fade;
                int count = Math.Min(SpectrumBins, db.Length);
                if (!_hasSpectrum)
                {
                    for (int i = 0; i < SpectrumBins; i++)
                    {
                        float incoming = i < count ? db[i] : SpectrumFloorDb;
                        _spectrum[i] = (!float.IsFinite(incoming) || incoming < SpectrumFloorDb)
                            ? SpectrumFloorDb
                            : incoming;
                    }
                }
                else if (fadeFactor >= 1.0f)
                {
                    for (int i = 0; i < SpectrumBins; i++)
                    {
                        float incoming = i < count ? db[i] : SpectrumFloorDb;
                        if (!float.IsFinite(incoming) || incoming < SpectrumFloorDb)
                        {
                            incoming = SpectrumFloorDb;
                        }

                        float old = _spectrum[i];
                        _spectrum[i] = old + (incoming - old) * SmoothingAlphaF;
                    }
                }
                else
                {
                    for (int i = 0; i < SpectrumBins; i++)
                    {
                        float incoming = i < count ? db[i] : SpectrumFloorDb;
                        if (!float.IsFinite(incoming) || incoming < SpectrumFloorDb)
                        {
                            incoming = SpectrumFloorDb;
                        }

                        float old = SpectrumFloorDb + (_spectrum[i] - SpectrumFloorDb) * fadeFactor;
                        _spectrum[i] = old + (incoming - old) * SmoothingAlphaF;
                    }
                }

                _hasSpectrum = true;
                _spectrumTick = now;
            }

            if (updateScores)
            {
                double fade = sameTick
                    ? sharedFade
                    : _hasScores ? FadeFactor(now, _scoresTick, 2000.0) : 1.0;
                int count = Math.Min(FamilyCount, scores.Length);
                for (int i = 0; i < FamilyCount; i++)
                {
                    double incoming = i < count ? scores[i] : NeutralScore;
                    if (!double.IsFinite(incoming))
                    {
                        incoming = NeutralScore;
                    }
                    else
                    {
                        incoming = Math.Clamp(incoming, 0.0, 1.0);
                    }

                    if (!_hasScores)
                    {
                        _familyScores[i] = incoming;
                    }
                    else
                    {
                        double old = fade >= 1.0
                            ? _familyScores[i]
                            : NeutralScore + (_familyScores[i] - NeutralScore) * fade;
                        _familyScores[i] = Blend(old, incoming);
                    }
                }

                _hasScores = true;
                _scoresTick = now;
            }
        }
    }

    public Diagnostics Read()
    {
        lock (_gate)
        {
            if (!_hasMorse && !_hasAlignment && !_hasSpectrum && !_hasScores)
            {
                return Diagnostics.Empty;
            }

            long now = NowMs();

            double pitch = 0.0;
            double wpm = 0.0;
            double snr = 0.0;
            if (_hasMorse)
            {
                double fade = FadeFactor(now, _morseTick, 3000.0);
                if (fade >= StaleFadeThreshold)
                {
                    pitch = _pitchHz * fade;
                    wpm = _wpm * fade;
                    snr = _snrDb * fade;
                }
            }

            double drift = 0.0;
            double error = 0.0;
            int missed = 0;
            bool locked = false;
            Mode trackedMode = Mode.Auto;
            if (_hasAlignment)
            {
                double fade = FadeFactor(now, _alignmentTick, 3000.0);
                if (fade >= StaleFadeThreshold)
                {
                    trackedMode = _trackedMode;
                    drift = _driftPpm * fade;
                    error = _errorMs * fade;
                    double missedValue = _missed * fade;
                    missed = missedValue <= 0.0
                        ? 0
                        : (int)Math.Round(Math.Min(int.MaxValue, missedValue), MidpointRounding.AwayFromZero);
                    locked = _locked && fade >= 0.5;
                }
            }

            float[] spectrum = [];
            if (_hasSpectrum)
            {
                double fade = FadeFactor(now, _spectrumTick, 2000.0);
                if (fade >= StaleFadeThreshold)
                {
                    spectrum = new float[SpectrumBins];
                    if (fade >= 1.0)
                    {
                        _spectrum.CopyTo(spectrum, 0);
                    }
                    else
                    {
                        float fadeFactor = (float)fade;
                        for (int i = 0; i < SpectrumBins; i++)
                        {
                            spectrum[i] = SpectrumFloorDb + (_spectrum[i] - SpectrumFloorDb) * fadeFactor;
                        }
                    }
                }
            }

            Candidate[] candidates = [];
            if (_hasScores)
            {
                long elapsedMs = now > _scoresTick ? now - _scoresTick : 0;
                double fade = FadeFactor(now, _scoresTick, 2000.0);
                if (elapsedMs < StaleScoresMs && fade >= StaleFadeThreshold)
                {
                    Span<double> values = stackalloc double[FamilyCount];
                    Span<int> order = stackalloc int[FamilyCount];
                    for (int i = 0; i < FamilyCount; i++)
                    {
                        values[i] = Math.Clamp(_familyScores[i] * fade, 0.0, 1.0);
                        order[i] = i;
                    }

                    // Stable insertion sort, highest score first, family order breaks ties.
                    for (int i = 1; i < FamilyCount; i++)
                    {
                        int key = order[i];
                        double keyScore = values[key];
                        int j = i - 1;
                        while (j >= 0 && values[order[j]] < keyScore)
                        {
                            order[j + 1] = order[j];
                            j--;
                        }

                        order[j + 1] = key;
                    }

                    candidates = new Candidate[FamilyCount];
                    for (int i = 0; i < FamilyCount; i++)
                    {
                        int family = order[i];
                        candidates[i] = new Candidate(FamilyNames[family], values[family]);
                    }
                }
            }

            return new Diagnostics(
                drift,
                error,
                missed,
                locked,
                trackedMode,
                pitch,
                wpm,
                snr,
                spectrum,
                candidates);
        }
    }

    internal bool TryGetFamilyScore(int familyIndex, out double score)
    {
        if ((uint)familyIndex >= (uint)FamilyCount)
        {
            score = 0.0;
            return false;
        }

        lock (_gate)
        {
            if (!_hasScores)
            {
                score = 0.0;
                return false;
            }

            long now = NowMs();
            long elapsedMs = now > _scoresTick ? now - _scoresTick : 0;
            double fade = FadeFactor(now, _scoresTick, 2000.0);
            if (elapsedMs >= StaleScoresMs || fade < StaleFadeThreshold)
            {
                score = 0.0;
                return false;
            }

            score = Math.Clamp(NeutralScore + (_familyScores[familyIndex] - NeutralScore) * fade, 0.0, 1.0);
            return true;
        }
    }

    private static double Blend(double previous, double incoming) =>
        previous + (incoming - previous) * SmoothingAlpha;

    private static double SanitizeNonNegative(double value) =>
        double.IsFinite(value) ? Math.Max(0.0, value) : 0.0;

    private static double FadeFactor(
        long now,
        long lastTick,
        double halfLifeMs)
    {
        double elapsedMs = now > lastTick ? now - lastTick : 0.0;
        if (elapsedMs <= 0.0)
        {
            return 1.0;
        }

        double units = elapsedMs / halfLifeMs;
        if (units > 64.0)
        {
            return 0.0;
        }

        return Math.Exp(-Ln2 * units);
    }
}
