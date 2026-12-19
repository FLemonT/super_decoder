using System.Numerics;
using System.Runtime.CompilerServices;

namespace SuperDecoder;

/// <summary>
/// Streaming 12 kHz SSTV decoder supporting all 14 Martin, Scottie, Robot, and PD modes
/// with parity-checked VIS, headerless sync-consensus lock with buffer replay, sub-sample
/// anti-tear flywheel PLL, quadrature FM demodulation, and selectable quality post-processing.
/// </summary>
internal sealed class SstvDecoder(Mode mode, Quality quality, ISink sink, Tuning? tuning = null, Telemetry? metrics = null, bool freeRun = false) : IDecoder
{
    private readonly Tuning _tuning = tuning ?? new Tuning();
    private readonly Telemetry? _telemetry = metrics;
    private readonly AlignmentMode _alignment = (tuning ?? new Tuning()).Alignment;
    private readonly double _clockPpm = Math.Clamp(double.IsFinite((tuning ?? new Tuning()).ClockPpm) ? (tuning ?? new Tuning()).ClockPpm : 0.0, -6000.0, 6000.0);
    private readonly double _loopGain = Math.Clamp(double.IsFinite((tuning ?? new Tuning()).LoopGain) ? (tuning ?? new Tuning()).LoopGain : 1.0, 0.1, 2.0);
    private readonly int _holdoverLines = Math.Clamp((tuning ?? new Tuning()).HoldoverLines, 1, 40);
    private readonly double _phaseMs = Math.Clamp(double.IsFinite((tuning ?? new Tuning()).PhaseMs) ? (tuning ?? new Tuning()).PhaseMs : 0.0, -100.0, 100.0);
    private readonly bool _headerless = (tuning ?? new Tuning()).Headerless;
    private readonly bool _antiTear = (tuning ?? new Tuning()).AntiTear;

    private double ManualLinePeriod(in ModeSpec spec) =>
        spec.LineSamples * (1.0 + Math.Clamp(_clockPpm, -6000.0, 6000.0) * 1e-6);

    private double ManualPhaseSamples(double samplesPerMsScale) =>
        _alignment == AlignmentMode.Manual ? Math.Clamp(_phaseMs, -100.0, 100.0) * samplesPerMsScale : 0.0;

    private const double SampleRate = 12000.0;
    private const double SamplesPerMs = SampleRate / 1000.0; // 12.0 samples/ms
    private const float CenterFreq = 1700.0f;
    private const float RadToHz = (float)(SampleRate / (2.0 * Math.PI));

    // Power-of-two ring buffer (~21.85 s at 12 kHz) holds >20 full ScottieDX lines for headerless replay.
    private const int RingSize = 262144;
    private const int RingMask = RingSize - 1;
    private const int SyncHalfWin = 7; // 15-sample (1.25 ms) zero-phase symmetric box smoother
    private const int StatsBlockSamples = 600; // 50 ms spectral/envelope validation blocks
    private const int StatsRingSize = 512;
    private const int StatsRingMask = StatsRingSize - 1;
    private const int MaxWidth = 800;
    private const double FreeRunConfidence = 0.20;

    private enum ModeFamily : byte { Martin, Scottie, Robot36, Robot72, Pd }
    private enum DecoderState : byte { Searching, Decoding }

    private readonly record struct ModeSpec(
        Mode Mode,
        byte Vis7,
        ModeFamily Family,
        int Width,
        int Height,
        double SyncMs,
        double PorchMs,
        double SepMs,
        double ChanMs,
        double LineMs,
        double SyncEndOffsetMs,
        double PostVisExtraMs)
    {
        public double LineSamples => LineMs * SamplesPerMs;
        public double SyncEndOffsetSamples => SyncEndOffsetMs * SamplesPerMs;
        public double PostVisExtraSamples => PostVisExtraMs * SamplesPerMs;
        public int ScanUnits => Family == ModeFamily.Pd ? Height / 2 : Height;
    }

    // Complete specification table for all 14 SSTV modes (Dayton / ITU-R BT.601 SSTV timings).
    private static readonly ModeSpec[] Modes =
    [
        new(Mode.Martin1,   44, ModeFamily.Martin,  320, 256,  4.862, 0.572, 0.572, 146.432,  446.446,   4.862, 0.0),
        new(Mode.Martin2,   40, ModeFamily.Martin,  320, 256,  4.862, 0.572, 0.572,  73.216,  226.798,   4.862, 0.0),
        new(Mode.Scottie1,  60, ModeFamily.Scottie, 320, 256,  9.000, 1.500, 1.500, 138.240,  428.220, 288.480, 9.0),
        new(Mode.Scottie2,  56, ModeFamily.Scottie, 320, 256,  9.000, 1.500, 1.500,  88.064,  277.692, 188.128, 9.0),
        new(Mode.ScottieDx, 76, ModeFamily.Scottie, 320, 256,  9.000, 1.500, 1.500, 345.600, 1050.300, 703.200, 9.0),
        new(Mode.Robot36,    8, ModeFamily.Robot36, 320, 240,  9.000, 3.000, 4.500,  88.000,  150.000,   9.000, 0.0),
        new(Mode.Robot72,   12, ModeFamily.Robot72, 320, 240,  9.000, 3.000, 4.500, 138.000,  300.000,   9.000, 0.0),
        new(Mode.PD50,      93, ModeFamily.Pd,      320, 256, 20.000, 2.080, 0.000,  91.520,  388.160,  20.000, 0.0),
        new(Mode.PD90,      99, ModeFamily.Pd,      320, 256, 20.000, 2.080, 0.000, 170.240,  703.040,  20.000, 0.0),
        new(Mode.PD120,     95, ModeFamily.Pd,      640, 496, 20.000, 2.080, 0.000, 121.600,  508.480,  20.000, 0.0),
        new(Mode.PD160,     98, ModeFamily.Pd,      512, 400, 20.000, 2.080, 0.000, 195.584,  804.416,  20.000, 0.0),
        new(Mode.PD180,     96, ModeFamily.Pd,      640, 496, 20.000, 2.080, 0.000, 183.040,  754.240,  20.000, 0.0),
        new(Mode.PD240,     97, ModeFamily.Pd,      640, 496, 20.000, 2.080, 0.000, 244.480, 1000.000,  20.000, 0.0),
        new(Mode.PD290,     94, ModeFamily.Pd,      800, 616, 20.000, 2.080, 0.000, 228.800,  937.280,  20.000, 0.0)
    ];

    private struct ComplexBiquad
    {
        private readonly float _b0, _b1, _b2, _a1, _a2;
        private float _z1I, _z2I, _z1Q, _z2Q;

        public ComplexBiquad(double fc, double fs, double alpha)
        {
            double k = Math.Tan(Math.PI * fc / fs);
            double k2 = k * k;
            double norm = 1.0 / (1.0 + alpha * k + k2);
            _b0 = (float)(k2 * norm);
            _b1 = (float)(2.0 * k2 * norm);
            _b2 = _b0;
            _a1 = (float)(2.0 * (k2 - 1.0) * norm);
            _a2 = (float)((1.0 - alpha * k + k2) * norm);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Process(ref float i, ref float q)
        {
            float outI = _b0 * i + _z1I;
            _z1I = _b1 * i - _a1 * outI + _z2I;
            _z2I = _b2 * i - _a2 * outI;
            i = outI;

            float outQ = _b0 * q + _z1Q;
            _z1Q = _b1 * q - _a1 * outQ + _z2Q;
            _z2Q = _b2 * q - _a2 * outQ;
            q = outQ;
        }
    }

    private readonly record struct SyncPulse(double EdgeSample, float WidthMs, float Quality);

    private struct StatsBlock
    {
        public long BlockId;
        public float RawEnergy;
        public float InBandEnergy;
        public ushort ActiveCount;
        public ushort SyncCount;
        public ushort VideoCount;
    }

    private readonly record struct SpanStats(float InBandRatio, float ActiveFrac, float SyncFrac, float VideoFrac);

    private static readonly double OscStepI = Math.Cos(-2.0 * Math.PI * CenterFreq / SampleRate);
    private static readonly double OscStepQ = Math.Sin(-2.0 * Math.PI * CenterFreq / SampleRate);

    private readonly Mode _requestedMode = mode;
    private readonly Quality _quality = quality;
    private readonly ISink _sink = sink;
    private readonly bool _freeRun = freeRun;
    private volatile int _fixedModeIndex = freeRun && IsAutoMode(mode) ? FindModeIndex(Mode.Martin1) : FindModeIndex(mode);
    private readonly bool _unsupportedMode = !IsAutoMode(mode) && FindModeIndex(mode) < 0;

    internal void LockTo(Mode target)
    {
        int idx = FindModeIndex(target);
        if (idx >= 0)
        {
            _fixedModeIndex = idx;
        }
    }

    // 6th-order Butterworth complex baseband lowpass (fc = 1050 Hz -> 650..2750 Hz RF passband, >51 dB image rejection).
    private ComplexBiquad _lp0 = new(1050.0, SampleRate, 2.0 * Math.Sin(Math.PI * 1.0 / 12.0));
    private ComplexBiquad _lp1 = new(1050.0, SampleRate, 2.0 * Math.Sin(Math.PI * 3.0 / 12.0));
    private ComplexBiquad _lp2 = new(1050.0, SampleRate, 2.0 * Math.Sin(Math.PI * 5.0 / 12.0));

    private double _oscI = 1.0, _oscQ = 0.0;
    private int _oscRenormCounter;
    private float _prevI, _prevQ;
    private float _lastValidFreq = CenterFreq;
    private float _avgEnv;

    private readonly float[] _videoFreq = new float[RingSize];
    private readonly float[] _syncFreq = new float[RingSize];
    private readonly float[] _envBuf = new float[RingSize];
    private readonly byte[] _validRing = new byte[RingSize];
    private readonly byte[] _dropMask = new byte[MaxWidth];
    private readonly float[][] _prevCleanChannel = [new float[MaxWidth], new float[MaxWidth], new float[MaxWidth], new float[MaxWidth], new float[MaxWidth], new float[MaxWidth]];
    private readonly bool[] _hasPrevCleanChannel = new bool[6];
    private readonly StatsBlock[] _statsRing = new StatsBlock[StatsRingSize];
    private readonly List<SyncPulse> _pulses = new(64);

    private float _syncWinSum;
    private long _rawCount;
    private long _readySample = -1;
    private long _processedSample;
    private long _lastVisCheck = -24;
    private long _lastVisLockSample = -100000;
    private long _searchMinSample;

    // Current 50 ms stats block accumulators
    private float _accRawE, _accInE;
    private ushort _accActive, _accSync, _accVideo;
    private int _accSamples;

    // Streaming sync pulse detector state
    private bool _inSync;
    private long _syncStart;
    private int _syncGap;
    private float _syncFreqSum;
    private int _syncToneCount;
    private bool _pulseAdded;

    // Frame decoding & anti-tear flywheel PLL state
    private DecoderState _state = DecoderState.Searching;
    private ModeSpec _spec;
    private int _scanIndex;
    private double _lineStart;
    private double _linePeriod;
    private double _confidence;
    private int _missedSyncs;
    private bool _fromVisFirstLine;
    private Mode _reportedMode = Mode.Auto;
    private double _reportedConfidence = -1.0;

    // Robot 36 alternating chroma state & 1-line vertical interpolation buffer
    private int _r36ParityFlip;
    private double _r36ParityScore;
    private bool _r36HasCr, _r36HasCb, _r36HasPending, _r36PendingIsCr;
    private int _r36PendingY;
    private readonly float[] _r36LastCr = new float[320];
    private readonly float[] _r36LastCb = new float[320];
    private readonly float[] _r36PendingYBuf = new float[320];

    // Reusable zero-allocation scanline scratch buffers
    private readonly float[] _ch0 = new float[MaxWidth];
    private readonly float[] _ch1 = new float[MaxWidth];
    private readonly float[] _ch2 = new float[MaxWidth];
    private readonly float[] _ch3 = new float[MaxWidth];
    private readonly float[] _work = new float[MaxWidth];
    private readonly int[] _argb = new int[MaxWidth];

    private readonly double[] _timingState = new double[NativeTiming.StateDoubles];

    private long EarliestSample => Math.Max(0L, _rawCount - RingSize + 16);

    public void Push(ReadOnlySpan<float> samples)
    {
        if (_unsupportedMode || samples.IsEmpty)
            return;

        // Chunk input so arbitrary block sizes (1 sample or multi-minute WAV buffer) never overrun the ring.
        while (!samples.IsEmpty)
        {
            int chunk = Math.Min(samples.Length, 2048);
            DemodulateChunk(samples[..chunk]);
            ProcessReadySamples();
            samples = samples[chunk..];
        }
    }

    public void Flush()
    {
        if (_unsupportedMode || _rawCount == 0)
            return;

        // Drain the final SyncHalfWin samples of the zero-phase smoother.
        while (_readySample < _rawCount - 1)
        {
            long s = _readySample + 1;
            long lo = Math.Max(0L, s - SyncHalfWin);
            long hi = Math.Min(_rawCount - 1, s + SyncHalfWin);
            float sum = 0f;
            for (long k = lo; k <= hi; k++)
                sum += _videoFreq[(int)(k & RingMask)];
            _syncFreq[(int)(s & RingMask)] = sum / (hi - lo + 1);
            _readySample = s;
        }

        ProcessReadySamples();

        // For explicitly selected fixed modes, allow locking on short 1-2 line test clips at EOF.
        if (!_freeRun && _state == DecoderState.Searching && _fixedModeIndex >= 0)
        {
            if (TryHeaderlessLock(relaxedFixedFlush: true))
                ProcessActiveFrame();
        }

        // Emit nearly-complete or partial trailing scanline (>= 40% received) at end of stream.
        if (_state == DecoderState.Decoding && _scanIndex < _spec.ScanUnits)
        {
            double available = _readySample - _lineStart;
            if (available >= _linePeriod * 0.40)
            {
                ReportDetectIfNeeded();
                DecodeScanUnit(clampToReady: true);
                _lineStart += _linePeriod;
                _scanIndex++;
            }
        }

        FlushPendingRobot36();
    }

    private void DemodulateChunk(ReadOnlySpan<float> samples)
    {
        for (int idx = 0; idx < samples.Length; idx++)
        {
            float raw = samples[idx];
            if (!float.IsFinite(raw))
                raw = 0f;

            // Quadrature heterodyne downconversion centered at 1700 Hz.
            float i = (float)(raw * _oscI);
            float q = (float)(raw * _oscQ);
            double nextI = _oscI * OscStepI - _oscQ * OscStepQ;
            double nextQ = _oscI * OscStepQ + _oscQ * OscStepI;
            if (++_oscRenormCounter >= 1024)
            {
                _oscRenormCounter = 0;
                double inv = 1.0 / Math.Sqrt(nextI * nextI + nextQ * nextQ);
                nextI *= inv;
                nextQ *= inv;
            }
            _oscI = nextI;
            _oscQ = nextQ;

            _lp0.Process(ref i, ref q);
            _lp1.Process(ref i, ref q);
            _lp2.Process(ref i, ref q);

            float envSq = i * i + q * q;
            float env = MathF.Sqrt(envSq);
            _avgEnv = _avgEnv == 0f ? env : _avgEnv + 0.002f * (env - _avgEnv);
            float fadeThreshold = _avgEnv * 0.14f;

            // Conjugate-product phase-difference FM discriminator with deep-fade click suppression.
            float freq = _lastValidFreq;
            if (env > 1e-9f)
            {
                float cross = q * _prevI - i * _prevQ;
                float dot = i * _prevI + q * _prevQ;
                float rawFreq = Math.Clamp(CenterFreq + MathF.Atan2(cross, dot) * RadToHz, 960f, 2520f);
                if (env >= fadeThreshold)
                {
                    freq = rawFreq;
                    _lastValidFreq = rawFreq;
                }
                else
                {
                    float w = env / Math.Max(fadeThreshold, 1e-9f);
                    freq = _lastValidFreq + w * (rawFreq - _lastValidFreq);
                }
            }
            _prevI = i;
            _prevQ = q;

            long wIdx = _rawCount;
            int slot = (int)(wIdx & RingMask);
            _videoFreq[slot] = freq;
            _envBuf[slot] = env;
            _validRing[slot] = (byte)(env > 1e-9f && env >= fadeThreshold ? 1 : 0);

            // Update 15-sample zero-phase sliding box sum for phase-aligned sync/VIS estimation.
            _syncWinSum += freq;
            const int fullWin = 2 * SyncHalfWin + 1;
            if (wIdx >= fullWin)
                _syncWinSum -= _videoFreq[(int)((wIdx - fullWin) & RingMask)];

            if ((wIdx & 65535) == 65535)
            {
                float exact = 0f;
                for (long k = wIdx - fullWin + 1; k <= wIdx; k++)
                    exact += _videoFreq[(int)(k & RingMask)];
                _syncWinSum = exact;
            }

            if (wIdx >= SyncHalfWin)
            {
                long center = wIdx - SyncHalfWin;
                int count = (int)Math.Min(wIdx + 1, fullWin);
                _syncFreq[(int)(center & RingMask)] = _syncWinSum / count;
                _readySample = center;
            }

            // Update 50 ms spectral occupancy block for false-positive rejection.
            _accRawE += raw * raw;
            _accInE += 2.0f * envSq;
            float gate = Math.Max(1e-8f, _avgEnv * 0.16f);
            if (env > gate)
            {
                _accActive++;
                if (freq >= 1085f && freq <= 1320f) _accSync++;
                else if (freq >= 1400f && freq <= 2420f) _accVideo++;
            }

            if (++_accSamples == StatsBlockSamples)
            {
                long blockId = wIdx / StatsBlockSamples;
                _statsRing[(int)(blockId & StatsRingMask)] = new StatsBlock
                {
                    BlockId = blockId,
                    RawEnergy = _accRawE,
                    InBandEnergy = _accInE,
                    ActiveCount = _accActive,
                    SyncCount = _accSync,
                    VideoCount = _accVideo
                };
                _accRawE = _accInE = 0f;
                _accActive = _accSync = _accVideo = 0;
                _accSamples = 0;
            }

            _rawCount++;
        }
    }

    private void ProcessReadySamples()
    {
        if (_freeRun)
        {
            ProcessFreeRun();
            return;
        }

        while (_processedSample <= _readySample)
        {
            long s = _processedSample++;

            // Evaluate sync pulses 24 samples (2.0 ms) behind ready head so post-sync porch can be verified.
            long ps = s - 24;
            if (ps >= 0)
                UpdateSyncPulseDetector(ps);

            // Continuously monitor for parity-checked VIS headers (handles initial lock & repeated pictures).
            if (s - _lastVisCheck >= 24 && s - EarliestSample >= 5400 && s - _lastVisLockSample > 4200)
            {
                _lastVisCheck = s;
                if (TryDetectVis(s, out ModeSpec visSpec, out double visEndSample, out double visConf))
                {
                    _lastVisLockSample = s;
                    StartFrame(visSpec, visEndSample + visSpec.PostVisExtraSamples, visSpec.LineSamples, visConf, fromVis: true);
                }
            }

            if (_state == DecoderState.Searching && _pulseAdded)
            {
                _pulseAdded = false;
                TryHeaderlessLock(relaxedFixedFlush: false);
            }

            if (_state == DecoderState.Decoding)
                ProcessActiveFrame();
        }
    }

    private void UpdateSyncPulseDetector(long ps)
    {
        int slot = (int)(ps & RingMask);
        float sf = _syncFreq[slot];
        float env = _envBuf[slot];
        float gate = Math.Max(1e-8f, _avgEnv * 0.15f);
        bool isSync = env > gate && sf >= 1085f && sf <= 1315f;

        if (_inSync)
        {
            if (isSync)
            {
                _syncGap = 0;
                _syncFreqSum += sf;
                _syncToneCount++;
            }
            else if (++_syncGap > 12) // Bridge <= 1.0 ms HF static dropouts inside sync pulse
            {
                long pulseEnd = ps - _syncGap + 1;
                long len = pulseEnd - _syncStart;
                _inSync = false;

                if (len >= 32 && len <= 330 && _syncToneCount >= 24)
                {
                    // Require genuine upward transition into >= 1375 Hz sync porch / active video.
                    float porchSum = 0f;
                    for (long k = pulseEnd + 4; k <= pulseEnd + 24; k++)
                        porchSum += SyncAt(k);
                    float porchMean = porchSum / 21.0f;

                    if (porchMean >= 1375f && porchMean <= 2430f)
                    {
                        double edge = RefineCrossingUp(pulseEnd - 6, pulseEnd + 10, 1350f, pulseEnd);
                        float meanSync = _syncFreqSum / _syncToneCount;
                        float q = Math.Clamp(1.0f - MathF.Abs(meanSync - 1200f) / 95f, 0.1f, 1.0f);

                        long earliest = EarliestSample;
                        while (_pulses.Count > 0 && (_pulses[0].EdgeSample < earliest || _pulses.Count >= 96))
                            _pulses.RemoveAt(0);

                        _pulses.Add(new SyncPulse(edge, (float)(len / SamplesPerMs), q));
                        _pulseAdded = true;
                    }
                }
            }
        }
        else if (isSync)
        {
            _inSync = true;
            _syncStart = ps;
            _syncGap = 0;
            _syncFreqSum = sf;
            _syncToneCount = 1;
        }
    }

    private bool TryDetectVis(long s, out ModeSpec detectedSpec, out double visEndSample, out double confidence)
    {
        detectedSpec = default;
        visEndSample = 0;
        confidence = 0;

        // Fast 4-sample pre-filter: 1900 Hz leader, 1200 Hz start bit (+15 ms), and 1200 Hz stop bit (+285 ms).
        long approxStart = s - 3600;
        if (approxStart - 1740 < EarliestSample)
            return false;

        float fLeadA = SyncAt(approxStart - 600);
        if (fLeadA < 1820f || fLeadA > 1980f) return false;
        float fLeadB = SyncAt(approxStart - 1500);
        if (fLeadB < 1820f || fLeadB > 1980f) return false;
        float fStartMid = SyncAt(approxStart + 180);
        if (fStartMid < 1120f || fStartMid > 1280f) return false;
        float fStopMid = SyncAt(approxStart + 3420);
        if (fStopMid < 1120f || fStopMid > 1280f) return false;

        // Pin exact downward 1900 -> 1200 Hz leader-to-start crossing (1550 Hz midpoint).
        double tStart = -1.0;
        for (long k = approxStart - 48; k <= approxStart + 48; k++)
        {
            float f0 = SyncAt(k - 1);
            float f1 = SyncAt(k);
            if (f0 >= 1550f && f1 < 1550f)
            {
                double frac = (1550.0 - f0) / (f1 - f0);
                tStart = (k - 1) + Math.Clamp(frac, 0.0, 1.0);
                break;
            }
        }
        if (tStart < 0 || tStart + 3600.0 > s + 6.0 || tStart + 3600.0 < s - 36.0)
            return false;

        // Validate second 1900 Hz leader stability and envelope.
        long lead0 = (long)Math.Round(tStart) - 1680;
        long lead1 = (long)Math.Round(tStart) - 72;
        float leadMean = MeanSync(lead0, lead1, out float leadMad, out float leadEnv);
        if (leadMean < 1840f || leadMean > 1960f || leadMad > 55f || leadEnv <= Math.Max(1e-8f, _avgEnv * 0.18f))
            return false;

        // Validate 30 ms start bit and 30 ms stop bit (inner 60% = +6..+24 ms).
        long baseIdx = (long)Math.Round(tStart);
        float startHz = MeanSync(baseIdx + 72, baseIdx + 288, out _, out _);
        float stopHz = MeanSync(baseIdx + 9 * 360 + 72, baseIdx + 9 * 360 + 288, out _, out _);
        if (startHz < 1135f || startHz > 1265f || stopHz < 1135f || stopHz > 1265f)
            return false;

        // Decode 7 LSB-first data bits + 1 even parity bit (1100 Hz = 1, 1300 Hz = 0).
        int vis8 = 0;
        float marginSum = 0f;
        for (int b = 0; b < 8; b++)
        {
            long cell = baseIdx + (b + 1) * 360;
            float bitHz = MeanSync(cell + 72, cell + 288, out _, out _);
            if (bitHz < 1010f || bitHz > 1390f)
                return false;
            float margin = MathF.Abs(bitHz - 1200f);
            if (margin < 25f) // Reject steady 1200 Hz tone masquerading as VIS bits
                return false;
            marginSum += margin;
            if (bitHz < 1200f)
                vis8 |= 1 << b;
        }

        // Strict even parity check across all 8 VIS bits.
        if ((BitOperations.PopCount((uint)vis8) & 1) != 0)
            return false;

        int specIdx = FindModeByVis((byte)(vis8 & 0x7F));
        if (specIdx < 0 || (_fixedModeIndex >= 0 && specIdx != _fixedModeIndex))
            return false;

        // Optional bonus confidence if 10 ms 1200 Hz break + first 1900 Hz leader precede the second leader.
        double bonus = 0.0;
        if (baseIdx - 4800 >= EarliestSample)
        {
            float brkHz = MeanSync(baseIdx - 3696, baseIdx - 3624, out _, out _);
            float firstLeadHz = MeanSync(baseIdx - 4800, baseIdx - 3800, out _, out _);
            if (brkHz >= 1120f && brkHz <= 1280f && firstLeadHz >= 1830f && firstLeadHz <= 1970f)
                bonus = 0.03;
        }

        detectedSpec = Modes[specIdx];
        visEndSample = tStart + 3600.0;
        confidence = Math.Clamp(0.84 + 0.12 * Math.Min(1.0, (marginSum / 8.0) / 90.0) + bonus, 0.84, 0.99);
        return true;
    }

    private bool TryHeaderlessLock(bool relaxedFixedFlush)
    {
        if (!_headerless)
            return false;
        long minSample = Math.Max(EarliestSample, _searchMinSample);
        int pulseCount = _pulses.Count;
        if (pulseCount == 0)
            return false;

        int fixedModeIndex = _fixedModeIndex;
        int startMode = fixedModeIndex >= 0 ? fixedModeIndex : 0;
        int endMode = fixedModeIndex >= 0 ? fixedModeIndex : Modes.Length - 1;

        int bestIdx = -1;
        double bestScore = 0.0;
        double bestLineStart = 0.0;
        double bestPeriod = 0.0;
        double bestConf = 0.0;

        Span<int> kBuf = stackalloc int[16];
        Span<double> eBuf = stackalloc double[16];

        for (int m = startMode; m <= endMode; m++)
        {
            ref readonly ModeSpec spec = ref Modes[m];
            double nomPeriod = spec.LineSamples;
            int minHits = fixedModeIndex >= 0 ? (relaxedFixedFlush ? 1 : 3) : (spec.LineMs >= 750.0 ? 5 : 6);

            if (pulseCount < minHits)
                continue;

            // Try the last 2 pulses as lattice anchors so a single trailing noise spike cannot block lock.
            int triedAnchors = 0;
            for (int aIdx = pulseCount - 1; aIdx >= 0 && triedAnchors < 2; aIdx--)
            {
                SyncPulse anchor = _pulses[aIdx];
                if (anchor.EdgeSample < minSample || !IsSyncWidthCompatible(anchor.WidthMs, spec.SyncMs))
                    continue;
                triedAnchors++;

                if (minHits == 1)
                {
                    double ls = anchor.EdgeSample - spec.SyncEndOffsetSamples;
                    if (ls < minSample) continue;
                    SpanStats st = GetSpanStats((long)ls, Math.Min(_readySample, (long)(ls + nomPeriod)));
                    if (st.ActiveFrac >= 0.65f && st.VideoFrac >= 0.50f)
                    {
                        StartFrame(spec, ls, nomPeriod, 0.72, fromVis: false);
                        return true;
                    }
                    continue;
                }

                // Seed period estimate from nearest valid k = 1 or k = 2 neighbor within +-0.6% clock tolerance.
                double seedPeriod = 0.0;
                for (int p = aIdx - 1; p >= 0; p--)
                {
                    SyncPulse prev = _pulses[p];
                    if (prev.EdgeSample < minSample) break;
                    if (!IsSyncWidthCompatible(prev.WidthMs, spec.SyncMs)) continue;
                    double dt = anchor.EdgeSample - prev.EdgeSample;
                    if (dt > nomPeriod * 2.15) break;
                    int kGuess = (int)Math.Round(dt / nomPeriod);
                    if (kGuess is 1 or 2 && Math.Abs(dt / kGuess - nomPeriod) <= nomPeriod * 0.006)
                    {
                        seedPeriod = dt / kGuess;
                        break;
                    }
                }
                if (seedPeriod == 0.0)
                    continue;

                // Collect aligned sync lattice backwards up to 12 lines.
                kBuf[0] = 0;
                eBuf[0] = anchor.EdgeSample;
                int hits = 1;
                float qualitySum = anchor.Quality;
                double curPeriod = seedPeriod;

                for (int k = 1; k <= 12 && hits < 16; k++)
                {
                    double pred = anchor.EdgeSample - k * curPeriod;
                    if (pred < minSample - 24.0)
                        break;

                    int matchIdx = FindBestPulseNear(pred, 27.0, spec.SyncMs, minSample - 24.0);
                    if (matchIdx >= 0)
                    {
                        kBuf[hits] = -k;
                        eBuf[hits] = _pulses[matchIdx].EdgeSample;
                        qualitySum += _pulses[matchIdx].Quality;
                        curPeriod = (anchor.EdgeSample - eBuf[hits]) / k;
                        hits++;
                    }
                }

                if (hits < minHits)
                    continue;

                int spanLines = -kBuf[hits - 1];
                if (fixedModeIndex < 0 && hits < 0.74 * (spanLines + 1))
                    continue;

                // Least-squares linear regression for exact clock-drift period and phase intercept.
                double sumX = 0, sumY = 0;
                for (int i = 0; i < hits; i++) { sumX += kBuf[i]; sumY += eBuf[i]; }
                double meanX = sumX / hits, meanY = sumY / hits;
                double num = 0, den = 0;
                for (int i = 0; i < hits; i++)
                {
                    double dx = kBuf[i] - meanX;
                    num += dx * (eBuf[i] - meanY);
                    den += dx * dx;
                }
                if (den <= 0.0) continue;

                double fittedPeriod = num / den;
                if (_alignment == AlignmentMode.Manual)
                {
                    fittedPeriod = ManualLinePeriod(spec);
                    if (Math.Abs(fittedPeriod - nomPeriod) > nomPeriod * 0.006 + 1e-6)
                        continue;
                }
                else if (Math.Abs(fittedPeriod - nomPeriod) > nomPeriod * 0.006)
                {
                    continue;
                }

                double fittedAnchor = meanY - fittedPeriod * meanX;
                double sqErr = 0;
                for (int i = 0; i < hits; i++)
                {
                    double err = eBuf[i] - (fittedAnchor + kBuf[i] * fittedPeriod);
                    sqErr += err * err;
                }
                double rms = Math.Sqrt(sqErr / hits);
                if (rms > 18.0) // Require <= 1.5 ms RMS lattice phase residual
                    continue;

                // Reject 2x harmonic lock (e.g. Robot72 = 300 ms matching every 2nd pulse of Robot36 = 150 ms).
                int halfHits = 0;
                for (int k = 0; k < spanLines; k++)
                {
                    double mid = fittedAnchor - (k + 0.5) * fittedPeriod;
                    if (FindBestPulseNear(mid, 30.0, spec.SyncMs, minSample) >= 0)
                        halfHits++;
                }
                if (halfHits * 2 >= spanLines)
                    continue;

                // Validate true SSTV spectral occupancy (eliminates noise, speech, CW, RTTY, AX.25, and WEFAX).
                long spanStart = Math.Max(minSample, (long)(fittedAnchor - spanLines * fittedPeriod));
                long spanEnd = Math.Min(_readySample, (long)fittedAnchor);
                SpanStats stats = GetSpanStats(spanStart, spanEnd);
                if (fixedModeIndex < 0)
                {
                    if (stats.InBandRatio < 0.28f || stats.ActiveFrac < 0.78f || stats.SyncFrac > 0.14f || stats.VideoFrac < 0.60f)
                        continue;
                }
                else if (stats.ActiveFrac < 0.55f || stats.VideoFrac < 0.42f)
                {
                    continue;
                }

                // Rewind through ring buffer to exact Line 0 of the transmission for lossless buffer replay.
                double clockRatio = fittedPeriod / nomPeriod;
                double syncOffset = spec.SyncEndOffsetSamples * clockRatio;
                double firstSyncEnd = fittedAnchor - spanLines * fittedPeriod;
                double lineStart = firstSyncEnd - syncOffset;

                while (lineStart < minSample && firstSyncEnd + fittedPeriod <= fittedAnchor + 1.0)
                {
                    firstSyncEnd += fittedPeriod;
                    lineStart += fittedPeriod;
                }

                // Recover Line 0 if its initial sync pulse at start-of-recording was slightly clipped, without stepping into noise/silence.
                if (lineStart - fittedPeriod >= minSample - 18.0)
                {
                    long prevVid0 = Math.Max(minSample, (long)(lineStart - fittedPeriod + Math.Min(syncOffset, spec.SyncMs * SamplesPerMs)));
                    SpanStats prevStats = GetSpanStats(prevVid0, (long)lineStart);
                    if (prevStats.ActiveFrac >= 0.80f && prevStats.VideoFrac >= 0.66f && prevStats.SyncFrac <= 0.13f)
                        lineStart -= fittedPeriod;
                }
                if (lineStart < EarliestSample)
                    lineStart += fittedPeriod;
                if (lineStart < EarliestSample)
                    continue;

                double density = (double)hits / (spanLines + 1);
                double score = hits * density * (qualitySum / hits) * (1.0 - rms / 36.0) * stats.VideoFrac;
                if (score > bestScore)
                {
                    bestScore = score;
                    bestIdx = m;
                    bestLineStart = lineStart;
                    bestPeriod = fittedPeriod;
                    bestConf = Math.Clamp(0.68 + 0.03 * Math.Min(hits, 8) + 0.08 * (1.0 - rms / 18.0), 0.72, 0.94);
                }
            }
        }

        if (bestIdx < 0)
            return false;

        StartFrame(Modes[bestIdx], bestLineStart, bestPeriod, bestConf, fromVis: false);
        return true;
    }

    private void StartFrame(ModeSpec spec, double lineStart, double linePeriod, double confidence, bool fromVis)
    {
        FlushPendingRobot36();

        _state = DecoderState.Decoding;
        _spec = spec;
        _scanIndex = 0;
        _lineStart = Math.Max(EarliestSample, lineStart);
        _linePeriod = _alignment == AlignmentMode.Manual ? ManualLinePeriod(spec) : linePeriod;
        _confidence = confidence;
        _missedSyncs = 0;
        _fromVisFirstLine = fromVis;
        NativeTiming.SstvReset(
            _timingState,
            spec.LineSamples,
            _linePeriod,
            (int)_alignment,
            _clockPpm,
            _loopGain,
            _holdoverLines);

        // Reset Robot 36 chroma state; if headerless, pre-inspect buffered 4.5 ms even/odd separators for true Cr/Cb polarity.
        ResetRobot36State();
        Array.Clear(_hasPrevCleanChannel);

        if (spec.Family == ModeFamily.Robot36 && !fromVis)
        {
            double score = 0.0;
            double ratio = _linePeriod / spec.LineSamples;
            for (int k = 0; k < 6; k++)
            {
                double ls = _lineStart + k * _linePeriod;
                long sep0 = (long)(ls + 101.0 * SamplesPerMs * ratio);
                long sep1 = (long)(ls + 103.6 * SamplesPerMs * ratio);
                if (sep1 > _readySample) break;
                float sepHz = MeanSync(sep0, sep1, out _, out _);
                score += (k & 1) == 0 ? (sepHz - 1900.0) : (1900.0 - sepHz);
            }
            if (score > 120.0)
                _r36ParityFlip = 1;
        }

        ReportDetectIfNeeded();
    }

    private void StartFreeRunFrame(ModeSpec spec, double lineStart, double linePeriod)
    {
        FlushPendingRobot36();

        _state = DecoderState.Decoding;
        _spec = spec;
        _scanIndex = 0;
        _lineStart = Math.Max(EarliestSample, lineStart);
        _linePeriod = linePeriod;
        _confidence = FreeRunConfidence;
        _missedSyncs = 0;
        _fromVisFirstLine = false;
        ResetRobot36State();
        Array.Clear(_hasPrevCleanChannel);
    }

    private void ResetRobot36State()
    {
        _r36ParityFlip = 0;
        _r36ParityScore = 0.0;
        _r36HasCr = _r36HasCb = _r36HasPending = false;
        Array.Fill(_r36LastCr, 128f);
        Array.Fill(_r36LastCb, 128f);
    }

    private void ProcessFreeRun()
    {
        if (_readySample < 0)
            return;

        if (_state != DecoderState.Decoding)
        {
            ModeSpec spec = Modes[_fixedModeIndex];
            double period = _alignment == AlignmentMode.Manual ? ManualLinePeriod(spec) : spec.LineSamples;
            StartFreeRunFrame(spec, lineStart: 0.0, linePeriod: period);
        }

        int totalScans = _spec.ScanUnits;
        while (_state == DecoderState.Decoding)
        {
            long neededSample = (long)Math.Ceiling(_lineStart + _linePeriod) + 4;
            if (_readySample < neededSample)
                break;

            if (_lineStart < EarliestSample)
                _lineStart = EarliestSample;

            if (_missedSyncs < int.MaxValue)
                _missedSyncs++;

            double driftPpm = _alignment == AlignmentMode.Manual ? _clockPpm : 0.0;
            _telemetry?.Alignment(_spec.Mode, driftPpm, 0.0, _missedSyncs, locked: false);

            ReportDetectIfNeeded();
            DecodeScanUnit(clampToReady: false);

            _lineStart += _linePeriod;
            _scanIndex++;

            if (_scanIndex >= totalScans)
            {
                FlushPendingRobot36();
                _scanIndex = 0;
                ResetRobot36State();
                Array.Clear(_hasPrevCleanChannel);
            }
        }
    }

    private void ProcessActiveFrame()
    {
        int totalScans = _spec.ScanUnits;
        while (_state == DecoderState.Decoding && _scanIndex < totalScans)
        {
            long neededSample = (long)Math.Ceiling(_lineStart + _linePeriod) + 4;
            if (_readySample < neededSample)
                break;

            double clockRatio = _linePeriod / _spec.LineSamples;
            double expectedSyncEnd = _lineStart + _spec.SyncEndOffsetSamples * clockRatio;
            double searchWin = _fromVisFirstLine ? 54.0 : Math.Clamp(_spec.LineSamples * 0.035, 72.0, 210.0);
            if (!_fromVisFirstLine && _missedSyncs > _holdoverLines)
            {
                // Past configured holdover, broaden acquisition around the coasted flywheel without moving phase.
                searchWin = Math.Min(searchWin * 1.5, 420.0);
            }

            bool foundSync = false;
            double measuredEdge = 0.0;
            float syncQuality = 0.7f;

            int pIdx = FindBestPulseNear(expectedSyncEnd, searchWin, _spec.SyncMs, EarliestSample);
            if (pIdx >= 0)
            {
                foundSync = true;
                measuredEdge = _pulses[pIdx].EdgeSample;
                syncQuality = _pulses[pIdx].Quality;
            }
            else if (_fromVisFirstLine)
            {
                // Line 0 sync pulse merges directly with the 30 ms 1200 Hz VIS stop bit; locate its 1200->1500 Hz porch edge directly.
                if (TryFindMergedFirstSyncEdge(expectedSyncEnd, 48, out measuredEdge))
                {
                    foundSync = true;
                    syncQuality = 0.9f;
                }
            }

            if (foundSync)
            {
                double err = measuredEdge - expectedSyncEnd;
                if (_fromVisFirstLine)
                {
                    if (Math.Abs(err) <= 48.0)
                        _lineStart += 0.75 * err;
                    _fromVisFirstLine = false;
                }

                double lineStart = _lineStart;
                double linePeriod = _linePeriod;
                NativeTiming.SstvAlignUpdate(
                    _timingState,
                    _scanIndex,
                    ref lineStart,
                    ref linePeriod,
                    foundSync: true,
                    measuredEdge: measuredEdge,
                    quality: syncQuality,
                    nominalPeriod: _spec.LineSamples,
                    syncOffsetNominal: _spec.SyncEndOffsetSamples,
                    mode: (int)_alignment,
                    clockPpm: _clockPpm,
                    loopGain: _loopGain,
                    holdoverLines: _holdoverLines,
                    out double syncError,
                    out double driftPpm,
                    out int missed,
                    out int locked,
                    out bool _);
                if (_alignment == AlignmentMode.Manual)
                    linePeriod = ManualLinePeriod(_spec);
                _lineStart = lineStart;
                _linePeriod = linePeriod;
                _missedSyncs = missed;
                _confidence = Math.Min(0.99, _confidence * 0.92 + (0.86 + 0.13 * syncQuality) * 0.08);
                _telemetry?.Alignment(_spec.Mode, driftPpm, syncError / SamplesPerMs, missed, locked != 0);
            }
            else
            {
                // Missing pulse: native holdover coasts at tracked clock drift without horizontal phase jump.
                _fromVisFirstLine = false;

                double lineStart = _lineStart;
                double linePeriod = _linePeriod;
                NativeTiming.SstvAlignUpdate(
                    _timingState,
                    _scanIndex,
                    ref lineStart,
                    ref linePeriod,
                    foundSync: false,
                    measuredEdge: 0.0,
                    quality: syncQuality,
                    nominalPeriod: _spec.LineSamples,
                    syncOffsetNominal: _spec.SyncEndOffsetSamples,
                    mode: (int)_alignment,
                    clockPpm: _clockPpm,
                    loopGain: _loopGain,
                    holdoverLines: _holdoverLines,
                    out double syncError,
                    out double driftPpm,
                    out int missed,
                    out int locked,
                    out bool _);
                if (_alignment == AlignmentMode.Manual)
                    linePeriod = ManualLinePeriod(_spec);
                _lineStart = lineStart;
                _linePeriod = linePeriod;
                _missedSyncs = missed;

                SpanStats lineStats = GetSpanStats((long)_lineStart, (long)(_lineStart + _linePeriod));
                if (_missedSyncs >= 4 || _missedSyncs > _holdoverLines)
                    _confidence = Math.Max(0.40, _confidence - 0.03);
                _telemetry?.Alignment(_spec.Mode, driftPpm, syncError / SamplesPerMs, missed, locked != 0);

                // Abort truncated frame only after >= 6 missed lines AND >= 4.0 s of genuine loss of SSTV signal.
                int minAbortLines = Math.Max(6, (int)Math.Ceiling(48000.0 / _spec.LineSamples));
                if (_missedSyncs >= minAbortLines && (lineStats.ActiveFrac < 0.25f || lineStats.VideoFrac < 0.25f))
                {
                    FlushPendingRobot36();
                    _state = DecoderState.Searching;
                    _searchMinSample = (long)_lineStart;
                    break;
                }
            }

            if (_lineStart < EarliestSample)
                _lineStart = EarliestSample;

            ReportDetectIfNeeded();
            DecodeScanUnit(clampToReady: false);

            _lineStart += _linePeriod;
            _scanIndex++;

            if (_scanIndex >= totalScans)
            {
                FlushPendingRobot36();
                _state = DecoderState.Searching;
                _searchMinSample = (long)Math.Floor(_lineStart) - 48;
                break;
            }
        }
    }

    private void DecodeScanUnit(bool clampToReady)
    {
        int w = _spec.Width;
        double scale = (_linePeriod / _spec.LineSamples) * SamplesPerMs;
        double baseLine = _lineStart + ManualPhaseSamples(scale);

        switch (_spec.Family)
        {
            case ModeFamily.Martin:
            {
                double chan = _spec.ChanMs * scale;
                double sep = _spec.SepMs * scale;
                double g0 = baseLine + (_spec.SyncMs + _spec.PorchMs) * scale;
                double b0 = g0 + chan + sep;
                double r0 = b0 + chan + sep;

                ExtractChannel(r0, chan, w, _ch0, 0f, clampToReady, 0);
                ExtractChannel(g0, chan, w, _ch1, 0f, clampToReady, 1);
                ExtractChannel(b0, chan, w, _ch2, 0f, clampToReady, 2);
                PostProcessLumaOrRgb(_ch0.AsSpan(0, w));
                PostProcessLumaOrRgb(_ch1.AsSpan(0, w));
                PostProcessLumaOrRgb(_ch2.AsSpan(0, w));
                PackRgb(w, _ch0, _ch1, _ch2, _argb);
                _sink.Line(_spec.Mode, _scanIndex, _spec.Height, _argb.AsSpan(0, w));
                break;
            }
            case ModeFamily.Scottie:
            {
                // Scottie places 9.0 ms sync between Blue and Red; baseLine begins at Green's 1.5 ms separator.
                double chan = _spec.ChanMs * scale;
                double g0 = baseLine + 1.5 * scale;
                double b0 = baseLine + (3.0 + _spec.ChanMs) * scale;
                double r0 = baseLine + (13.5 + 2.0 * _spec.ChanMs) * scale;

                ExtractChannel(r0, chan, w, _ch0, 0f, clampToReady, 0);
                ExtractChannel(g0, chan, w, _ch1, 0f, clampToReady, 1);
                ExtractChannel(b0, chan, w, _ch2, 0f, clampToReady, 2);
                PostProcessLumaOrRgb(_ch0.AsSpan(0, w));
                PostProcessLumaOrRgb(_ch1.AsSpan(0, w));
                PostProcessLumaOrRgb(_ch2.AsSpan(0, w));
                PackRgb(w, _ch0, _ch1, _ch2, _argb);
                _sink.Line(_spec.Mode, _scanIndex, _spec.Height, _argb.AsSpan(0, w));
                break;
            }
            case ModeFamily.Robot72:
            {
                ExtractChannel(baseLine + 12.0 * scale, 138.0 * scale, w, _ch0, 16f, clampToReady, 0);
                ExtractChannel(baseLine + 156.0 * scale, 69.0 * scale, w, _ch1, 128f, clampToReady, 1);
                ExtractChannel(baseLine + 231.0 * scale, 69.0 * scale, w, _ch2, 128f, clampToReady, 2);
                PostProcessLumaOrRgb(_ch0.AsSpan(0, w));
                PostProcessChroma(_ch1.AsSpan(0, w));
                PostProcessChroma(_ch2.AsSpan(0, w));
                PackYCrCb(w, _ch0, _ch1, _ch2, _argb);
                _sink.Line(_spec.Mode, _scanIndex, _spec.Height, _argb.AsSpan(0, w));
                break;
            }
            case ModeFamily.Robot36:
            {
                ExtractChannel(baseLine + 12.0 * scale, 88.0 * scale, w, _ch0, 16f, clampToReady, 0);

                // Track 4.5 ms separator (1500 Hz = R-Y/Cr, 2300 Hz = B-Y/Cb) on the detected lineStart so
                // manual display phase shifts never disturb detection polarity.
                long sep0 = (long)(_lineStart + 101.0 * scale);
                long sep1 = Math.Min(_readySample, (long)(_lineStart + 103.6 * scale));
                if (sep1 > sep0 + 6)
                {
                    float sepHz = MeanSync(sep0, sep1, out _, out _);
                    double signed = ((_scanIndex ^ _r36ParityFlip) & 1) == 0 ? (sepHz - 1900.0) : (1900.0 - sepHz);
                    _r36ParityScore = _r36ParityScore * 0.80 + signed;
                    if (_r36ParityScore > 260.0)
                    {
                        _r36ParityFlip ^= 1;
                        _r36ParityScore = 0.0;
                    }
                }

                bool isCr = ((_scanIndex ^ _r36ParityFlip) & 1) == 0;
                ExtractChannel(baseLine + 106.0 * scale, 44.0 * scale, w, _ch1, 128f, clampToReady, isCr ? 4 : 5);
                PostProcessLumaOrRgb(_ch0.AsSpan(0, w));
                PostProcessChroma(_ch1.AsSpan(0, w));
                EmitRobot36Line(_scanIndex, _ch0.AsSpan(0, w), _ch1.AsSpan(0, w), isCr);
                break;
            }
            case ModeFamily.Pd:
            {
                // PD dual-line: [Y0, R-Y (Cr), B-Y (Cb), Y1] emit two consecutive rows sharing Cr/Cb.
                double chan = _spec.ChanMs * scale;
                double y0Start = baseLine + 22.080 * scale;
                double crStart = y0Start + chan;
                double cbStart = crStart + chan;
                double y1Start = cbStart + chan;

                ExtractChannel(y0Start, chan, w, _ch0, 16f, clampToReady, 0);
                ExtractChannel(crStart, chan, w, _ch1, 128f, clampToReady, 1);
                ExtractChannel(cbStart, chan, w, _ch2, 128f, clampToReady, 2);
                ExtractChannel(y1Start, chan, w, _ch3, 16f, clampToReady, 3);

                PostProcessLumaOrRgb(_ch0.AsSpan(0, w));
                PostProcessChroma(_ch1.AsSpan(0, w));
                PostProcessChroma(_ch2.AsSpan(0, w));
                PostProcessLumaOrRgb(_ch3.AsSpan(0, w));

                int yRow = _scanIndex * 2;
                PackYCrCb(w, _ch0, _ch1, _ch2, _argb);
                _sink.Line(_spec.Mode, yRow, _spec.Height, _argb.AsSpan(0, w));
                PackYCrCb(w, _ch3, _ch1, _ch2, _argb);
                _sink.Line(_spec.Mode, yRow + 1, _spec.Height, _argb.AsSpan(0, w));
                break;
            }
        }
    }

    private void EmitRobot36Line(int y, ReadOnlySpan<float> luma, ReadOnlySpan<float> chroma, bool isCr)
    {
        const int w = 320;
        if (_r36HasPending)
        {
            Span<float> crSpan = _ch2.AsSpan(0, w);
            Span<float> cbSpan = _ch3.AsSpan(0, w);
            bool blend = _quality != Quality.Eco;

            if (_r36PendingIsCr)
            {
                _r36LastCr.AsSpan(0, w).CopyTo(crSpan);
                if (!isCr && _r36HasCb && blend)
                {
                    for (int x = 0; x < w; x++)
                        cbSpan[x] = 0.5f * (_r36LastCb[x] + chroma[x]);
                }
                else if (!isCr)
                {
                    chroma.CopyTo(cbSpan);
                }
                else
                {
                    _r36LastCb.AsSpan(0, w).CopyTo(cbSpan);
                }
            }
            else
            {
                _r36LastCb.AsSpan(0, w).CopyTo(cbSpan);
                if (isCr && _r36HasCr && blend)
                {
                    for (int x = 0; x < w; x++)
                        crSpan[x] = 0.5f * (_r36LastCr[x] + chroma[x]);
                }
                else if (isCr)
                {
                    chroma.CopyTo(crSpan);
                }
                else
                {
                    _r36LastCr.AsSpan(0, w).CopyTo(crSpan);
                }
            }

            PackYCrCb(w, _r36PendingYBuf, _ch2, _ch3, _argb);
            _sink.Line(_spec.Mode, _r36PendingY, _spec.Height, _argb.AsSpan(0, w));
        }

        if (isCr)
        {
            chroma.CopyTo(_r36LastCr);
            _r36HasCr = true;
        }
        else
        {
            chroma.CopyTo(_r36LastCb);
            _r36HasCb = true;
        }

        luma.CopyTo(_r36PendingYBuf);
        _r36PendingY = y;
        _r36PendingIsCr = isCr;
        _r36HasPending = true;

        if (y >= _spec.Height - 1)
            FlushPendingRobot36();
    }

    private void FlushPendingRobot36()
    {
        if (!_r36HasPending)
            return;
        _r36HasPending = false;
        PackYCrCb(320, _r36PendingYBuf, _r36LastCr, _r36LastCb, _argb);
        _sink.Line(_spec.Mode, _r36PendingY, _spec.Height, _argb.AsSpan(0, 320));
    }

    private void ExtractChannel(double startSample, double durationSamples, int width, float[] dest, float missingFill, bool clampToReady, int channel)
    {
        long baseIndex = EarliestSample;
        double windowSamples = Math.Max(0.0, _readySample - baseIndex);
        if (width <= MaxWidth &&
            NativeTiming.SstvExtractChannel(
                _videoFreq,
                _validRing,
                RingMask,
                (int)(baseIndex & RingMask),
                windowSamples,
                startSample - baseIndex,
                durationSamples,
                width,
                (int)_quality,
                clampToReady,
                missingFill,
                _antiTear,
                _prevCleanChannel[channel],
                _hasPrevCleanChannel[channel],
                dest,
                _dropMask,
                out int dropoutPixels))
        {
            if (dropoutPixels < width / 10)
            {
                Array.Copy(dest, _prevCleanChannel[channel], width);
                _hasPrevCleanChannel[channel] = true;
            }
            return;
        }

        ExtractChannelManaged(startSample, durationSamples, width, dest.AsSpan(0, width), missingFill, clampToReady);
    }

    private void ExtractChannelManaged(double startSample, double durationSamples, int width, Span<float> dest, float missingFill, bool clampToReady)
    {
        double step = durationSamples / width;
        const float hzToByte = 255.0f / 800.0f;

        for (int x = 0; x < width; x++)
        {
            double a = startSample + x * step;
            double b = a + step;
            if (clampToReady && a > _readySample)
            {
                dest[x] = missingFill;
                continue;
            }

            float hz;
            if (_quality == Quality.Eco)
            {
                hz = SampleVideoLinear(0.5 * (a + b));
            }
            else if (_quality == Quality.Detail && step < 3.4)
            {
                // 2-point Gauss-Legendre quadrature over 4-tap Catmull-Rom cubic reconstruction for fast high-res modes.
                double mid = 0.5 * (a + b);
                double off = 0.2886751346 * step;
                hz = 0.5f * (SampleVideoCubic(mid - off) + SampleVideoCubic(mid + off));
            }
            else
            {
                // Exact shift-invariant fractional-endpoint box integration over [a, b].
                double end = clampToReady ? Math.Min(b, _readySample) : b;
                if (end <= a + 1e-4)
                {
                    hz = SampleVideoLinear(a);
                }
                else
                {
                    long i0 = (long)Math.Floor(a);
                    long i1 = (long)Math.Floor(end);
                    if (i0 == i1)
                    {
                        hz = SampleVideoLinear(0.5 * (a + end));
                    }
                    else
                    {
                        double sum = ((i0 + 1) - a) * VideoAt(i0);
                        for (long k = i0 + 1; k < i1; k++)
                            sum += VideoAt(k);
                        sum += (end - i1) * VideoAt(i1);
                        hz = (float)(sum / (end - a));
                    }
                }
            }

            dest[x] = Math.Clamp((hz - 1500.0f) * hzToByte, 0.0f, 255.0f);
        }
    }

    private void PostProcessLumaOrRgb(Span<float> buf)
    {
        if (_quality == Quality.Eco || buf.Length < 5)
            return;

        int n = buf.Length;
        Span<float> src = _work.AsSpan(0, n);
        buf.CopyTo(src);

        if (_quality == Quality.Balanced)
        {
            // Edge-preserving 3-tap bilateral filter removes low-amplitude FM hiss while preserving 1-px text strokes.
            for (int x = 1; x < n - 1; x++)
            {
                float c = src[x];
                float dl = src[x - 1] - c;
                float dr = src[x + 1] - c;
                float wl = MathF.Abs(dl) < 22f ? 0.22f * (1f - MathF.Abs(dl) / 22f) : 0f;
                float wr = MathF.Abs(dr) < 22f ? 0.22f * (1f - MathF.Abs(dr) / 22f) : 0f;
                buf[x] = Math.Clamp(c + wl * dl + wr * dr, 0f, 255f);
            }
        }
        else
        {
            // Detail quality: 5-tap bilateral noise suppression + gated halo-free unsharp detail recovery.
            for (int x = 2; x < n - 2; x++)
            {
                float c = src[x];
                float sum = c;
                float wSum = 1.0f;
                for (int d = -2; d <= 2; d++)
                {
                    if (d == 0) continue;
                    float v = src[x + d];
                    float diff = MathF.Abs(v - c);
                    if (diff < 20f)
                    {
                        float kw = (d is -1 or 1 ? 0.35f : 0.15f) * (1f - diff / 20f);
                        sum += kw * v;
                        wSum += kw;
                    }
                }
                float smooth = sum / wSum;
                float localMean = 0.25f * src[x - 1] + 0.50f * c + 0.25f * src[x + 1];
                float detail = c - localMean;
                float boost = MathF.Abs(detail) > 6.5f ? 0.26f * detail : 0f;
                buf[x] = Math.Clamp(smooth + boost, 0f, 255f);
            }
        }
    }

    private void PostProcessChroma(Span<float> buf)
    {
        if (_quality == Quality.Eco || buf.Length < 5)
            return;

        int n = buf.Length;
        Span<float> src = _work.AsSpan(0, n);
        buf.CopyTo(src);

        if (_quality == Quality.Balanced)
        {
            for (int x = 1; x < n - 1; x++)
                buf[x] = 0.25f * src[x - 1] + 0.50f * src[x] + 0.25f * src[x + 1];
        }
        else
        {
            // 5-tap edge-aware chroma filter suppresses colored FM speckles while keeping sharp color-bar transitions.
            for (int x = 2; x < n - 2; x++)
            {
                float c = src[x];
                float sum = c;
                float wSum = 1.0f;
                for (int d = -2; d <= 2; d++)
                {
                    if (d == 0) continue;
                    float v = src[x + d];
                    float diff = MathF.Abs(v - c);
                    if (diff < 42f)
                    {
                        float kw = (d is -1 or 1 ? 0.55f : 0.28f) * (1f - diff / 42f);
                        sum += kw * v;
                        wSum += kw;
                    }
                }
                buf[x] = sum / wSum;
            }
        }
    }

    private static void PackRgb(int width, ReadOnlySpan<float> rBuf, ReadOnlySpan<float> gBuf, ReadOnlySpan<float> bBuf, Span<int> dst)
    {
        for (int x = 0; x < width; x++)
        {
            int r = Math.Clamp((int)(rBuf[x] + 0.5f), 0, 255);
            int g = Math.Clamp((int)(gBuf[x] + 0.5f), 0, 255);
            int b = Math.Clamp((int)(bBuf[x] + 0.5f), 0, 255);
            dst[x] = unchecked((int)0xFF000000) | (r << 16) | (g << 8) | b;
        }
    }

    // ITU-R BT.601 / Dayton SSTV Y, R-Y (Cr), B-Y (Cb) -> opaque ARGB conversion.
    private static void PackYCrCb(int width, ReadOnlySpan<float> yBuf, ReadOnlySpan<float> crBuf, ReadOnlySpan<float> cbBuf, Span<int> dst)
    {
        for (int x = 0; x < width; x++)
        {
            float y = 1.16438356f * (yBuf[x] - 16.0f);
            float cr = crBuf[x] - 128.0f;
            float cb = cbBuf[x] - 128.0f;

            int r = Math.Clamp((int)(y + 1.59602678f * cr + 0.5f), 0, 255);
            int g = Math.Clamp((int)(y - 0.81296765f * cr - 0.39176229f * cb + 0.5f), 0, 255);
            int b = Math.Clamp((int)(y + 2.01723214f * cb + 0.5f), 0, 255);
            dst[x] = unchecked((int)0xFF000000) | (r << 16) | (g << 8) | b;
        }
    }

    private void ReportDetectIfNeeded()
    {
        double c = Math.Clamp(_confidence, 0.0, 1.0);
        if (_reportedMode != _spec.Mode || Math.Abs(c - _reportedConfidence) >= 0.03)
        {
            _reportedMode = _spec.Mode;
            _reportedConfidence = c;
            _sink.Detect(_spec.Mode, c);
        }
    }

    private bool TryFindMergedFirstSyncEdge(double expectedEdge, int halfRange, out double refinedEdge)
    {
        refinedEdge = expectedEdge;
        long center = (long)Math.Round(expectedEdge);
        long lo = Math.Max(EarliestSample + 20, center - halfRange);
        long hi = Math.Min(_readySample - 20, center + halfRange);

        for (long k = lo; k <= hi; k++)
        {
            if (SyncAt(k - 1) < 1350f && SyncAt(k) >= 1350f)
            {
                float before = MeanSync(k - 18, k - 3, out _, out _);
                float after = MeanSync(k + 3, k + 18, out _, out _);
                if (before >= 1110f && before <= 1295f && after >= 1390f && after <= 2420f)
                {
                    refinedEdge = RefineCrossingUp(k - 2, k + 2, 1350f, k);
                    return true;
                }
            }
        }
        return false;
    }

    private double RefineCrossingUp(long lo, long hi, float threshold, long fallback)
    {
        long min = EarliestSample + 1;
        lo = Math.Max(lo, min);
        hi = Math.Min(hi, _readySample);
        for (long k = lo; k <= hi; k++)
        {
            float f0 = SyncAt(k - 1);
            float f1 = SyncAt(k);
            if (f0 < threshold && f1 >= threshold)
            {
                double frac = (threshold - f0) / (f1 - f0);
                return (k - 1) + Math.Clamp(frac, 0.0, 1.0);
            }
        }
        return fallback;
    }

    private int FindBestPulseNear(double target, double maxDist, double expectedSyncMs, double minEdge)
    {
        int best = -1;
        double bestScore = double.MaxValue;
        for (int i = _pulses.Count - 1; i >= 0; i--)
        {
            SyncPulse p = _pulses[i];
            if (p.EdgeSample < target - maxDist)
                break;
            if (p.EdgeSample < minEdge || p.EdgeSample > target + maxDist)
                continue;
            if (!IsSyncWidthCompatible(p.WidthMs, expectedSyncMs))
                continue;

            double dist = Math.Abs(p.EdgeSample - target) / (0.5 + 0.5 * p.Quality);
            if (dist < bestScore)
            {
                bestScore = dist;
                best = i;
            }
        }
        return best;
    }

    private static bool IsSyncWidthCompatible(float measuredMs, double nominalMs) => nominalMs switch
    {
        < 6.0 => measuredMs is >= 2.6f and <= 7.6f,   // Martin (4.862 ms)
        < 14.0 => measuredMs is >= 5.3f and <= 13.8f, // Scottie & Robot (9.0 ms)
        _ => measuredMs is >= 13.0f and <= 27.5f      // PD (20.0 ms)
    };

    private SpanStats GetSpanStats(long startSample, long endSample)
    {
        long b0 = Math.Max(0L, startSample / StatsBlockSamples);
        long b1 = Math.Max(b0, (endSample - 1) / StatsBlockSamples);
        float rawE = 0f, inE = 0f;
        int active = 0, sync = 0, video = 0, total = 0;

        for (long b = b0; b <= b1; b++)
        {
            ref readonly StatsBlock blk = ref _statsRing[(int)(b & StatsRingMask)];
            if (blk.BlockId != b)
                continue;
            rawE += blk.RawEnergy;
            inE += blk.InBandEnergy;
            active += blk.ActiveCount;
            sync += blk.SyncCount;
            video += blk.VideoCount;
            total += StatsBlockSamples;
        }

        if (total == 0)
            return new SpanStats(0f, 0f, 1f, 0f);

        float invTotal = 1.0f / total;
        float inRatio = rawE > 1e-12f ? Math.Min(1.0f, inE / rawE) : 0f;
        return new SpanStats(inRatio, active * invTotal, sync * invTotal, video * invTotal);
    }

    private float MeanSync(long s0, long s1, out float mad, out float meanEnv)
    {
        s0 = Math.Max(s0, EarliestSample);
        s1 = Math.Min(s1, _readySample);
        if (s1 < s0) { mad = 999f; meanEnv = 0f; return 0f; }

        float sum = 0f, envSum = 0f;
        long count = s1 - s0 + 1;
        for (long k = s0; k <= s1; k++)
        {
            int slot = (int)(k & RingMask);
            sum += _syncFreq[slot];
            envSum += _envBuf[slot];
        }
        float mean = sum / count;
        float devSum = 0f;
        for (long k = s0; k <= s1; k++)
            devSum += MathF.Abs(_syncFreq[(int)(k & RingMask)] - mean);

        mad = devSum / count;
        meanEnv = envSum / count;
        return mean;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private float VideoAt(long idx)
    {
        long min = EarliestSample;
        if (idx < min) idx = min;
        else if (idx > _readySample) idx = _readySample;
        return _videoFreq[(int)(idx & RingMask)];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private float SyncAt(long idx)
    {
        long min = EarliestSample;
        if (idx < min) idx = min;
        else if (idx > _readySample) idx = _readySample;
        return _syncFreq[(int)(idx & RingMask)];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private float SampleVideoLinear(double pos)
    {
        long i = (long)Math.Floor(pos);
        float frac = (float)(pos - i);
        float v0 = VideoAt(i);
        return v0 + frac * (VideoAt(i + 1) - v0);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private float SampleVideoCubic(double pos)
    {
        long i = (long)Math.Floor(pos);
        float t = (float)(pos - i);
        float p0 = VideoAt(i - 1);
        float p1 = VideoAt(i);
        float p2 = VideoAt(i + 1);
        float p3 = VideoAt(i + 2);
        float a = -0.5f * p0 + 1.5f * p1 - 1.5f * p2 + 0.5f * p3;
        float b = p0 - 2.5f * p1 + 2.0f * p2 - 0.5f * p3;
        float c = -0.5f * p0 + 0.5f * p2;
        return ((a * t + b) * t + c) * t + p1;
    }

    private static bool IsAutoMode(Mode target) => target is Mode.Auto or Mode.SstvAuto;

    private static int FindModeIndex(Mode target)
    {
        for (int i = 0; i < Modes.Length; i++)
            if (Modes[i].Mode == target)
                return i;
        return -1;
    }

    private static int FindModeByVis(byte vis7)
    {
        for (int i = 0; i < Modes.Length; i++)
            if (Modes[i].Vis7 == vis7)
                return i;
        return -1;
    }
}
