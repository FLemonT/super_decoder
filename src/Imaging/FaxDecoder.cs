namespace SuperDecoder;

/// <summary>
/// Production RadioFax / WEFAX (ITU-R F.473, IOC 576) audio subcarrier FM decoder.
/// Supports 60, 90, 120, and 240 LPM at 12,000 Hz mono input with exact 1500 Hz (black) to
/// 2300 Hz (white) linear frequency demodulation, APT 300/450 Hz detection, phasing-bar pulse
/// lock, harmonic-safe auto-LPM inference (including headerless margin + scanline correlation
/// fallback), anti-tear clock-drift PLL, and strict false-lock rejection on SSTV, CW, tones, and noise.
/// </summary>
internal sealed class FaxDecoder : IDecoder
{
    // --- WEFAX IOC 576 & Sink Geometry Constants ---
    private const double SampleRate = 12000.0;
    private const double CarrierHz = 1900.0;
    private const double DeviationSpanHz = 800.0; // 1500 Hz black (-400 Hz) .. 2300 Hz white (+400 Hz)
    private const float RadToNormLum = (float)(SampleRate / (2.0 * Math.PI * DeviationSpanHz));

    private const int LineWidth = 1810;  // round(pi * 576) for square pixels at IOC 576
    private const int PageHeight = 2048; // Emitted height; sink trims unused trailing rows

    // Nominal samples per scanline at 12,000 Hz: 60->12000, 90->8000, 120->6000, 240->3000.
    private const int BinDecimation = 20; // 600 Hz downsampled profile: 60->600, 90->400, 120->300, 240->150 bins

    // --- Bounded Ring Buffer Capacities (powers of two, allocated once) ---
    private const int IqRingSize = 128;
    private const int IqRingMask = IqRingSize - 1;

    private const int LumRingCapacity = 262_144; // 21.85 seconds at 12 kHz (~1 MB)
    private const int LumRingMask = LumRingCapacity - 1;

    private const int BinRingCapacity = 16_384; // 27.3 seconds at 600 Hz (64 KB)
    private const int BinRingMask = BinRingCapacity - 1;

    private const int BlockHistoryCapacity = 512; // 10.24 seconds of 20 ms blocks
    private const int BlockHistoryMask = BlockHistoryCapacity - 1;

    private const int SstvHistoryCapacity = 256; // 6.4 seconds of 25 ms buckets
    private const int SstvHistoryMask = SstvHistoryCapacity - 1;

    private const int CorrProfileBins = 362; // LineWidth / 5 for 4-quarter sub-pixel drift PLL
    private const int MaxPhasingPulses = 32;

    // --- Static Precomputed DSP Tables (zero runtime trig overhead, zero oscillator drift) ---
    // 1900 / 12000 = 19 / 120 exact rational period of 120 samples.
    private static readonly float[] OscCos = BuildOscillator(cosine: true);
    private static readonly float[] OscSin = BuildOscillator(cosine: false);

    private static readonly float[] IqFirEco = BuildLowPassFir(taps: 29, cutoffHz: 1200.0, blackmanHarris: false);
    private static readonly float[] IqFirBalanced = BuildLowPassFir(taps: 53, cutoffHz: 1260.0, blackmanHarris: false);
    private static readonly float[] IqFirDetail = BuildLowPassFir(taps: 77, cutoffHz: 1320.0, blackmanHarris: true);

    // 5-tap mild post-demodulation raised-cosine filter used in Quality.Detail (cutoff ~2.4 kHz).
    private static readonly float[] VideoFirDetail = [0.0625f, 0.25f, 0.375f, 0.25f, 0.0625f];

    // 60-sample (5.0 ms) Hann-windowed 1200 Hz (k = 6) SSTV sync detector kernel.
    private static readonly float[] Sstv1200Cos = BuildWindowedTone(length: 60, bin: 6, hann: true, cosine: true);
    private static readonly float[] Sstv1200Sin = BuildWindowedTone(length: 60, bin: 6, hann: true, cosine: false);
    private static readonly float[] SstvHannWin = BuildHannWindow(length: 60);

    // 240-sample (20.0 ms) exact-bin APT Start (300 Hz, k = 6) and APT Stop (450 Hz, k = 9) kernels.
    private static readonly float[] Apt300Cos = BuildWindowedTone(length: 240, bin: 6, hann: false, cosine: true);
    private static readonly float[] Apt300Sin = BuildWindowedTone(length: 240, bin: 6, hann: false, cosine: false);
    private static readonly float[] Apt450Cos = BuildWindowedTone(length: 240, bin: 9, hann: false, cosine: true);
    private static readonly float[] Apt450Sin = BuildWindowedTone(length: 240, bin: 9, hann: false, cosine: false);

    private static readonly Mode[] CandidateModes = [Mode.Fax240, Mode.Fax120, Mode.Fax90, Mode.Fax60];
    private static readonly int[] CandidateNominalSamples = [3000, 6000, 8000, 12000];
    private static readonly int[] CandidateNominalBins = [150, 300, 400, 600];

    private enum DecoderState
    {
        Searching,
        PhasingLocked,
        ReceivingImage
    }

    // --- Configuration ---
    private int _requestedMode;
    private readonly Quality _quality;
    private readonly ISink _sink;
    private readonly Tuning _tuning;
    private readonly Telemetry? _telemetry;
    private readonly AlignmentMode _alignment;
    private readonly double _clockPpm;
    private readonly double _loopGain;
    private readonly int _holdoverLines;
    private readonly double _phaseMs;
    private readonly bool _headerlessEnabled;
    private readonly bool _antiTearEnabled;
    private volatile bool _isAuto;
    private readonly bool _disabled;
    private readonly float[] _iqFir;
    private readonly int _iqHalfTaps;
    private readonly int _pipelineDelay;

    // --- Demodulator & Analytic Filter State ---
    private readonly float[] _iqRawI = new float[IqRingSize];
    private readonly float[] _iqRawQ = new float[IqRingSize];
    private int _iqWrite;
    private int _oscIndex;
    private bool _hasPrevIq;
    private float _prevFiltI;
    private float _prevFiltQ;
    private float _lastGoodDphi;
    private float _runningEnvPower;
    private long _pipelineSteps;
    private bool _flushingTail;
    private bool _flushed;

    // Detail-mode post-demodulation 3-tap median & 5-tap symmetric FIR state
    private float _med0 = 0.5f;
    private float _med1 = 0.5f;
    private readonly float[] _vidBuf = [0.5f, 0.5f, 0.5f, 0.5f, 0.5f];
    private int _vidWrite;
    private readonly byte[] _dropDelay = new byte[8];
    private int _dropDelayWrite;

    // --- Demodulated Luminance & 600 Hz Downsampled Profile Rings ---
    private readonly float[] _lumRing = new float[LumRingCapacity];
    private readonly byte[] _dropRing = new byte[LumRingCapacity];
    private long _demodCount;

    private readonly float[] _binRing = new float[BinRingCapacity];
    private float _binAccum;
    private int _binSubCount;
    private long _binCount;

    // --- SSTV 1200 Hz Sync Veto Analyzer (60-sample window stepped every 30 samples) ---
    private readonly float[] _sstvRawRing = new float[64];
    private int _sstvRawWrite;
    private int _sstvStepCounter;
    private float _recentRawAudioPeak = 1e-6f;
    private int _sstvCooldownSamples;
    private readonly byte[] _sstvBucketHits = new byte[SstvHistoryCapacity];
    private int _sstvBucketSamples;
    private int _sstvBucketIndex;
    private int _sstvSyncSum6Sec;

    // --- 20 ms (240-sample) Block Analyzer for APT 300/450 Hz, Carrier Continuity, & Tonal Span ---
    private readonly float[] _aptBlockLum = new float[240];
    private int _aptBlockPos;
    private float _blockRawPowerSum;
    private float _blockIqPowerSum;
    private int _blockInWefaxBandCount;

    private readonly float[] _histBlockPower = new float[BlockHistoryCapacity];
    private readonly float[] _histBlockMeanLum = new float[BlockHistoryCapacity];
    private readonly byte[] _histBlockInBand = new byte[BlockHistoryCapacity];
    private readonly byte[] _histBlockApt300 = new byte[BlockHistoryCapacity];
    private readonly byte[] _histBlockApt450 = new byte[BlockHistoryCapacity];
    private int _histWrite;
    private int _histCount;

    private int _aptStartRecentWindowCount; // countdown in 20 ms blocks after confirmed APT Start
    private int _aptStopStreakBlocks;
    private int _carrierLossBlocks;
    private long _activeSegmentStartSample;
    private readonly float[] _quantileScratch = new float[BlockHistoryCapacity];

    // --- Real-Time Phasing Pulse Edge Tracker (15-sample box filter on _lumRing) ---
    private readonly float[] _phasingSmoothBuf = new float[16];
    private int _phasingSmoothWrite;
    private float _phasingSmoothSum;
    private float _prevSmoothLum = 0.5f;
    private bool _inWhitePulse;
    private double _currPulseRise = -1.0;
    private double _prevValidPulseRise = -1.0;
    private double _prevValidPulseFall = -1.0;
    private double _blackGapLumSum;
    private int _blackGapSampleCount;
    private int _blackGapDarkCount;

    private readonly double[] _pulseRises = new double[MaxPhasingPulses];
    private int _pulseCount;
    private int _phasingLinesWaited;

    // --- Headerless Auto-Lock & Margin Scratch Buffers ---
    private long _lastHeaderlessEvalBin;
    private Mode _pendingHeaderlessMode;
    private int _pendingHeaderlessHits;
    private readonly float[] _colMean = new float[620];
    private readonly float[] _colStd = new float[620];
    private readonly float[] _evenHalf = new float[310];
    private readonly float[] _oddHalf = new float[310];

    // --- Active Decoding, Drift PLL, Anti-Tear, & Sink State ---
    private DecoderState _state;
    private Mode _activeMode;
    private double _samplesPerLine;
    private double _nominalSamplesPerLine;
    private double _readCursor;
    private int _currentY;
    private int _pageLinesEmitted;
    private int _phasingHoldoffLines;
    private bool _phasedThisPage;
    private bool _manualMarginChecked;
    private bool _hasAnchorMargin;

    private readonly float[] _prevCleanLine = new float[LineWidth];
    private readonly float[] _currLineFloat = new float[LineWidth];
    private bool _hasPrevCleanLine;

    private readonly float[] _prevCorrProfile = new float[CorrProfileBins];
    private readonly float[] _currCorrProfile = new float[CorrProfileBins];
    private bool _hasPrevCorrProfile;

    private readonly float[] _marginTemplate = new float[64];
    private readonly float[] _marginProbe = new float[64];
    private bool _hasMarginTemplate;

    private readonly int[] _argbLine = new int[LineWidth];
    private readonly double[] _timingState = new double[NativeTiming.StateDoubles];
    private double _timingLine;
    private double _pendingMarginTrimSamples;
    private Mode _lastReportedMode = Mode.Auto;
    private double _lastReportedConfidence = -1.0;

    private bool FixedManualClock =>
        _alignment == AlignmentMode.Manual && Math.Abs(_clockPpm) >= 0.5;

    private void ResetTimingState()
    {
        _timingLine = 0.0;
        _pendingMarginTrimSamples = 0.0;
        NativeTiming.FaxReset(
            _timingState,
            _nominalSamplesPerLine,
            _samplesPerLine,
            (int)_alignment,
            _clockPpm,
            _loopGain,
            _holdoverLines);
    }

    public FaxDecoder(Mode mode, Quality quality, ISink sink, Tuning? tuning = null, Telemetry? metrics = null)
    {
        _requestedMode = (int)mode;
        _quality = quality;
        _sink = sink;
        _tuning = tuning ?? new Tuning();
        _telemetry = metrics;
        _alignment = _tuning.Alignment;
        _clockPpm = Math.Clamp(double.IsFinite(_tuning.ClockPpm) ? _tuning.ClockPpm : 0.0, -6000.0, 6000.0);
        _loopGain = Math.Clamp(double.IsFinite(_tuning.LoopGain) ? _tuning.LoopGain : 1.0, 0.1, 2.0);
        _holdoverLines = Math.Clamp(_tuning.HoldoverLines, 1, 40);
        _phaseMs = Math.Clamp(double.IsFinite(_tuning.PhaseMs) ? _tuning.PhaseMs : 0.0, -100.0, 100.0);
        _headerlessEnabled = _tuning.Headerless;
        _antiTearEnabled = _tuning.AntiTear;

        if (mode is Mode.Fax60 or Mode.Fax90 or Mode.Fax120 or Mode.Fax240)
        {
            _isAuto = false;
            _disabled = false;
            _activeMode = mode;
            _nominalSamplesPerLine = GetNominalSamplesPerLine(mode);
            _samplesPerLine = FixedManualClock
                ? _nominalSamplesPerLine * (1.0 + _clockPpm * 1e-6)
                : _nominalSamplesPerLine;
            _state = DecoderState.ReceivingImage;
            ResetTimingState();
        }
        else if (mode == Mode.Auto)
        {
            _isAuto = true;
            _disabled = false;
            _activeMode = Mode.Auto;
            _state = DecoderState.Searching;
        }
        else
        {
            _isAuto = false;
            _disabled = true;
            _activeMode = Mode.Auto;
            _state = DecoderState.Searching;
        }

        _iqFir = quality switch
        {
            Quality.Eco => IqFirEco,
            Quality.Detail => IqFirDetail,
            _ => IqFirBalanced
        };
        _iqHalfTaps = (_iqFir.Length - 1) / 2;
        // Compensate exact linear-phase FIR group delay (+3 samples in Detail for 3-tap median + 5-tap video FIR).
        _pipelineDelay = _iqHalfTaps + (quality == Quality.Detail ? 3 : 0);
    }

    public void Push(ReadOnlySpan<float> samples)
    {
        if (_disabled || samples.IsEmpty)
        {
            return;
        }

        if (!_isAuto && _lastReportedMode == Mode.Auto)
        {
            ReportDetect(_activeMode, 0.60);
        }

        // Process in bounded slices to maintain O(1) working memory regardless of input block size.
        int offset = 0;
        while (offset < samples.Length)
        {
            int count = Math.Min(512, samples.Length - offset);
            ReadOnlySpan<float> chunk = samples.Slice(offset, count);
            for (int i = 0; i < chunk.Length; i++)
            {
                float s = chunk[i];
                if (!float.IsFinite(s))
                {
                    s = 0f;
                }
                ProcessAudioSample(s);
            }
            DrainPipeline(isFinalFlush: false);
            offset += count;
        }
    }

    public void Flush()
    {
        if (_disabled || _flushed)
        {
            return;
        }
        _flushed = true;

        if (_pipelineSteps > 0)
        {
            // Push group-delay tail zeros while holding last valid carrier frequency so final scanlines flush completely.
            _flushingTail = true;
            for (int i = 0; i < _pipelineDelay; i++)
            {
                ProcessAudioSample(0f);
            }
            _flushingTail = false;
        }

        if (_isAuto && _state == DecoderState.Searching)
        {
            EvaluateHeaderlessAutoLock(isFlush: true);
        }

        DrainPipeline(isFinalFlush: true);
    }

    // ============================================================================================
    // Stage 1: Analytic Quadrature Mixing (1900 Hz), Linear-Phase FIR, & FM Frequency Discriminator
    // ============================================================================================

    private void ProcessAudioSample(float x)
    {
        if (!_flushingTail)
        {
            UpdateSstv1200Detector(x);
        }

        // Complex baseband shift by exp(-j * 2*pi * 1900 * n / 12000):
        // rawI = x * cos(theta), rawQ = -x * sin(theta).
        float rawI = x * OscCos[_oscIndex];
        float rawQ = -x * OscSin[_oscIndex];
        _oscIndex++;
        if (_oscIndex == 120)
        {
            _oscIndex = 0;
        }

        _iqRawI[_iqWrite] = rawI;
        _iqRawQ[_iqWrite] = rawQ;

        // Exploit FIR symmetry: h[half - k] == h[half + k], halving multiplications.
        int center = (_iqWrite - _iqHalfTaps) & IqRingMask;
        float[] h = _iqFir;
        int half = _iqHalfTaps;
        float filtI = h[half] * _iqRawI[center];
        float filtQ = h[half] * _iqRawQ[center];

        for (int k = 1; k <= half; k++)
        {
            float c = h[half - k];
            int idxA = (center - k) & IqRingMask;
            int idxB = (center + k) & IqRingMask;
            filtI += c * (_iqRawI[idxA] + _iqRawI[idxB]);
            filtQ += c * (_iqRawQ[idxA] + _iqRawQ[idxB]);
        }

        _iqWrite = (_iqWrite + 1) & IqRingMask;

        // Exact instantaneous phase derivative via z[n] * conj(z[n-1]).
        float mag2 = filtI * filtI + filtQ * filtQ;
        float dphi;
        bool isDropout = false;

        if (!_hasPrevIq)
        {
            _hasPrevIq = true;
            dphi = 0f;
            _runningEnvPower = mag2;
        }
        else
        {
            // Fast-attack, moderate-release RF envelope power tracker for deep-fade protection.
            if (!_flushingTail)
            {
                float alpha = mag2 > _runningEnvPower ? 0.08f : 0.004f;
                _runningEnvPower += alpha * (mag2 - _runningEnvPower);
            }

            float minReliableMag2 = MathF.Max(1e-12f, _runningEnvPower * 0.015f);
            if (_flushingTail || mag2 < minReliableMag2)
            {
                // Hold last valid frequency during selective-fading carrier nulls to prevent +-pi FM clicks.
                dphi = _lastGoodDphi;
                isDropout = !_flushingTail && _runningEnvPower > 1e-9f && mag2 < _runningEnvPower * 0.06f;
            }
            else
            {
                float re = filtI * _prevFiltI + filtQ * _prevFiltQ;
                float im = filtQ * _prevFiltI - filtI * _prevFiltQ;
                dphi = MathF.Atan2(im, re);
                _lastGoodDphi = 0.75f * _lastGoodDphi + 0.25f * dphi;

                if (_runningEnvPower > 1e-9f && mag2 < _runningEnvPower * 0.07f)
                {
                    isDropout = true;
                }
            }
        }

        _prevFiltI = filtI;
        _prevFiltQ = filtQ;

        // Linear frequency mapping: 1500 Hz (-400 Hz) -> 0.0 (black), 2300 Hz (+400 Hz) -> 1.0 (white).
        float rawNormLum = 0.5f + dphi * RadToNormLum;
        float outLum = rawNormLum;
        byte outDrop = isDropout ? (byte)1 : (byte)0;

        if (_quality == Quality.Detail)
        {
            // 3-sample median removes isolated single-sample FM impulse spikes while preserving all monotonic edges.
            float m = Median3(_med0, _med1, rawNormLum);
            _med0 = _med1;
            _med1 = rawNormLum;

            _vidBuf[_vidWrite] = m;
            int v0 = _vidWrite;
            int v1 = (v0 + 4) % 5;
            int v2 = (v0 + 3) % 5;
            int v3 = (v0 + 2) % 5;
            int v4 = (v0 + 1) % 5;
            outLum = VideoFirDetail[0] * (_vidBuf[v0] + _vidBuf[v4])
                   + VideoFirDetail[1] * (_vidBuf[v1] + _vidBuf[v3])
                   + VideoFirDetail[2] * _vidBuf[v2];
            _vidWrite = (v0 + 1) % 5;

            _dropDelay[_dropDelayWrite] = outDrop;
            outDrop = _dropDelay[(_dropDelayWrite - 3) & 7];
            _dropDelayWrite = (_dropDelayWrite + 1) & 7;
        }

        // Discard exact FIR startup group-delay samples so demodulated index 0 aligns with input index 0.
        long step = _pipelineSteps++;
        if (step < _pipelineDelay)
        {
            return;
        }

        PushDemodulatedSample(outLum, rawNormLum, outDrop, x * x, mag2);
    }

    private void PushDemodulatedSample(float lum, float rawUnfilteredLum, byte isDropout, float rawSamplePower, float iqPower)
    {
        float clampedLum = Math.Clamp(lum, -0.15f, 1.15f);
        long sampleIdx = _demodCount++;
        int ringIdx = (int)(sampleIdx & LumRingMask);
        _lumRing[ringIdx] = clampedLum;
        _dropRing[ringIdx] = isDropout;

        // Keep _readCursor within valid ring capacity when unlocked / searching over long streams.
        long earliest = EarliestAvailableSample();
        if (_readCursor < earliest)
        {
            _readCursor = earliest;
        }

        // Downsample to 600 Hz (20 samples/bin) for fast multi-LPM correlation and margin tracking.
        _binAccum += Math.Clamp(clampedLum, 0f, 1f);
        _binSubCount++;
        if (_binSubCount == BinDecimation)
        {
            _binRing[(int)(_binCount & BinRingMask)] = _binAccum * (1.0f / BinDecimation);
            _binCount++;
            _binAccum = 0f;
            _binSubCount = 0;
        }

        // Update 20 ms (240-sample) APT Start/Stop & signal quality block analyzer.
        Update20MsSignalBlock(rawUnfilteredLum, rawSamplePower, iqPower, sampleIdx);

        // Update real-time Phasing Pulse Edge Tracker.
        UpdatePhasingPulseTracker(Math.Clamp(clampedLum, 0f, 1f), sampleIdx);
    }

    // ============================================================================================
    // Stage 2: Anti-False-Lock Detectors (SSTV 1200 Hz Sync Veto, APT 300/450 Hz, CW/Noise Gates)
    // ============================================================================================

    private void UpdateSstv1200Detector(float x)
    {
        _sstvRawRing[_sstvRawWrite] = x;
        _sstvRawWrite = (_sstvRawWrite + 1) & 63;

        if (_sstvCooldownSamples > 0)
        {
            _sstvCooldownSamples--;
        }

        // Advance 25 ms (300-sample) sliding bucket counter over 6.4 seconds.
        _sstvBucketSamples++;
        if (_sstvBucketSamples >= 300)
        {
            _sstvBucketSamples = 0;
            _sstvBucketIndex = (_sstvBucketIndex + 1) & SstvHistoryMask;
            _sstvSyncSum6Sec -= _sstvBucketHits[_sstvBucketIndex];
            _sstvBucketHits[_sstvBucketIndex] = 0;
        }

        // Evaluate 60-sample (5.0 ms) 50%-overlapped Hann DFT at exact 1200 Hz (bin 6) every 30 samples.
        // Captures 4.86 ms Martin, 9 ms Scottie/Robot, and 20 ms PD horizontal 1200 Hz sync pulses.
        _sstvStepCounter++;
        if (_sstvStepCounter < 30)
        {
            return;
        }
        _sstvStepCounter = 0;

        float re = 0f;
        float im = 0f;
        float winEnergy = 0f;
        int baseIdx = (_sstvRawWrite - 60) & 63;

        for (int i = 0; i < 60; i++)
        {
            float s = _sstvRawRing[(baseIdx + i) & 63];
            float ws = s * SstvHannWin[i];
            winEnergy += ws * ws;
            re += s * Sstv1200Cos[i];
            im += s * Sstv1200Sin[i];
        }

        _recentRawAudioPeak = MathF.Max(winEnergy, _recentRawAudioPeak * 0.995f);
        if (winEnergy < 1e-7f || winEnergy < _recentRawAudioPeak * 0.12f)
        {
            return;
        }

        // Exact normalized Hann 1-bin power ratio in [0, 1] (for pure 1200 Hz tone, (re^2+im^2)/(20*winEnergy) == 1.0).
        float p1200Ratio = (re * re + im * im) / (20.0f * winEnergy + 1e-12f);
        if (p1200Ratio > 0.64f && _sstvCooldownSamples == 0)
        {
            // Count at most one SSTV sync pulse per 45 ms (540 samples) so a 20 ms PD sync counts as 1 pulse.
            _sstvCooldownSamples = 540;
            if (_sstvBucketHits[_sstvBucketIndex] < 4)
            {
                _sstvBucketHits[_sstvBucketIndex]++;
                _sstvSyncSum6Sec++;
            }
        }
    }

    private void Update20MsSignalBlock(float rawUnfilteredLum, float rawPower, float iqPower, long sampleIdx)
    {
        float clamped = Math.Clamp(rawUnfilteredLum, -0.35f, 1.35f);
        _aptBlockLum[_aptBlockPos++] = clamped;
        _blockRawPowerSum += rawPower;
        _blockIqPowerSum += iqPower;

        // WEFAX signal stays within ~[1350 Hz .. 2450 Hz] => normLum in [-0.1875 .. +1.1875].
        if (rawUnfilteredLum >= -0.20f && rawUnfilteredLum <= 1.20f)
        {
            _blockInWefaxBandCount++;
        }

        if (_aptBlockPos < 240)
        {
            return;
        }
        _aptBlockPos = 0;

        float meanRawPower = _blockRawPowerSum * (1.0f / 240.0f);
        // Factor 2.0 accounts for real-to-analytic baseband power scaling (cos -> 0.5*exp(jw) has |z|^2 = 0.25 vs 0.5).
        float meanInBandPower = 2.0f * _blockIqPowerSum * (1.0f / 240.0f);
        float inBandEnergyRatio = meanInBandPower / (meanRawPower + 1e-12f);
        float wefaxFreqRatio = _blockInWefaxBandCount * (1.0f / 240.0f);

        _blockRawPowerSum = 0f;
        _blockIqPowerSum = 0f;
        _blockInWefaxBandCount = 0;

        float meanLum = 0f;
        for (int i = 0; i < 240; i++)
        {
            meanLum += _aptBlockLum[i];
        }
        meanLum *= (1.0f / 240.0f);

        float acEnergy = 0f;
        float re300 = 0f, im300 = 0f;
        float re450 = 0f, im450 = 0f;
        for (int i = 0; i < 240; i++)
        {
            float v = _aptBlockLum[i] - meanLum;
            acEnergy += v * v;
            re300 += v * Apt300Cos[i];
            im300 += v * Apt300Sin[i];
            re450 += v * Apt450Cos[i];
            im450 += v * Apt450Sin[i];
        }

        bool validCarrier = meanInBandPower > 1e-7f && inBandEnergyRatio >= 0.42f && wefaxFreqRatio >= 0.62f;
        bool isApt300 = false;
        bool isApt450 = false;

        // APT Start (300 Hz) and APT Stop (450 Hz) require symmetric black/white FM alternation around ~1900 Hz.
        if (validCarrier && acEnergy > 240.0f * 0.030f && MathF.Abs(meanLum - 0.5f) < 0.28f)
        {
            float invNorm = 1.0f / (120.0f * acEnergy + 1e-12f);
            float r300 = (re300 * re300 + im300 * im300) * invNorm;
            float r450 = (re450 * re450 + im450 * im450) * invNorm;

            if (r300 > 0.46f && r300 > 3.0f * r450)
            {
                isApt300 = true;
            }
            else if (r450 > 0.46f && r450 > 3.0f * r300)
            {
                isApt450 = true;
            }
        }

        // Record into 512-block (10.24 s) circular history.
        _histBlockPower[_histWrite] = meanInBandPower;
        _histBlockMeanLum[_histWrite] = Math.Clamp(meanLum, -0.25f, 1.25f);
        _histBlockInBand[_histWrite] = validCarrier ? (byte)1 : (byte)0;
        _histBlockApt300[_histWrite] = isApt300 ? (byte)1 : (byte)0;
        _histBlockApt450[_histWrite] = isApt450 ? (byte)1 : (byte)0;
        _histWrite = (_histWrite + 1) & BlockHistoryMask;
        if (_histCount < BlockHistoryCapacity)
        {
            _histCount++;
        }

        // Track active signal segment start so headerless rewind never pulls preceding dead noise/silence.
        if (!validCarrier)
        {
            _carrierLossBlocks++;
            if (_carrierLossBlocks >= 25 && _state == DecoderState.Searching)
            {
                _activeSegmentStartSample = sampleIdx + 1;
            }

            // In Auto mode, 3.5 seconds of complete carrier loss after an image closes the page cleanly.
            if (_isAuto && _state == DecoderState.ReceivingImage && _pageLinesEmitted > 0 && _carrierLossBlocks >= 175)
            {
                EndCurrentPageToSearch(sampleIdx + 1);
            }
        }
        else
        {
            if (_carrierLossBlocks >= 25 && _state == DecoderState.Searching)
            {
                _activeSegmentStartSample = Math.Max(0L, sampleIdx - 240);
            }
            _carrierLossBlocks = 0;
        }

        if (_aptStartRecentWindowCount > 0)
        {
            _aptStartRecentWindowCount--;
        }

        // Check sliding 25-block (0.50 s) window for confirmed APT Start (300 Hz) or APT Stop (450 Hz).
        int win = Math.Min(_histCount, 25);
        if (win >= 18)
        {
            int c300 = 0;
            int c450 = 0;
            for (int k = 1; k <= win; k++)
            {
                int idx = (_histWrite - k) & BlockHistoryMask;
                c300 += _histBlockApt300[idx];
                c450 += _histBlockApt450[idx];
            }

            if (c300 >= 17 && _sstvSyncSum6Sec < 3)
            {
                // Keep APT Start armed for the ensuing 35 seconds of Phasing bars.
                bool newlyArmed = _aptStartRecentWindowCount == 0;
                _aptStartRecentWindowCount = 1750;
                _aptStopStreakBlocks = 0;

                // If a new page's APT Start arrives after an already-decoded Auto page, re-arm for the new page.
                if (_isAuto && _state == DecoderState.ReceivingImage && _pageLinesEmitted >= 6 && c300 >= 21)
                {
                    EndCurrentPageToSearch(sampleIdx + 1);
                    _aptStartRecentWindowCount = 1750;
                }
                else if (!_isAuto && newlyArmed && _pageLinesEmitted >= 6)
                {
                    ReportDetect(_activeMode, Math.Max(_lastReportedConfidence, 0.85));
                }
            }

            if (c450 >= 18)
            {
                _aptStopStreakBlocks++;
                // Confirmed APT Stop (450 Hz) after an active page ends the page cleanly without trailing stop stripes.
                if (_state == DecoderState.ReceivingImage && (_isAuto || _phasedThisPage) && _pageLinesEmitted >= 4 && _aptStopStreakBlocks >= 6)
                {
                    if (_isAuto)
                    {
                        EndCurrentPageToSearch(sampleIdx + 1);
                    }
                    else
                    {
                        // Manual mode: wrap y to 0 for next page while remaining ready to stream non-stop content.
                        ResetForNewPage(resetPhasingFlag: true);
                    }
                }
            }
            else
            {
                _aptStopStreakBlocks = 0;
            }
        }
    }

    internal void LockTo(Mode target)
    {
        if (target is not (Mode.Fax60 or Mode.Fax90 or Mode.Fax120 or Mode.Fax240))
        {
            return;
        }

        Volatile.Write(ref _requestedMode, (int)target);
        _isAuto = false;
    }

    // ============================================================================================
    // Stage 3: Real-Time Phasing Pulse Tracker & Exact Linear-Regression LPM / Phase Lock
    // ============================================================================================

    private void UpdatePhasingPulseTracker(float lum01, long sampleIdx)
    {
        // 15-sample (~1.25 ms) moving average removes high-frequency FM noise while keeping edge precision < 1 pixel.
        int slot = _phasingSmoothWrite;
        _phasingSmoothSum += lum01 - _phasingSmoothBuf[slot];
        _phasingSmoothBuf[slot] = lum01;
        _phasingSmoothWrite = (slot + 1 == 15) ? 0 : slot + 1;

        if (sampleIdx < 15)
        {
            _prevSmoothLum = _phasingSmoothSum * (1.0f / 15.0f);
            return;
        }

        // Compensate 7.0-sample group delay of the 15-sample box filter for exact sub-sample edge timestamps.
        double edgeTime = sampleIdx - 7.0;
        float smooth = _phasingSmoothSum * (1.0f / 15.0f);

        if (!_inWhitePulse)
        {
            _blackGapLumSum += lum01;
            _blackGapSampleCount++;
            if (lum01 < 0.42f)
            {
                _blackGapDarkCount++;
            }

            // Rising edge into white phasing pulse (hysteresis threshold 0.52).
            if (smooth >= 0.52f && _prevSmoothLum < 0.52f)
            {
                double frac = (0.52 - _prevSmoothLum) / Math.Max(1e-5, smooth - _prevSmoothLum);
                _currPulseRise = (edgeTime - 1.0) + Math.Clamp(frac, 0.0, 1.0);
                _inWhitePulse = true;
            }
        }
        else
        {
            // Falling edge back to black bar (hysteresis threshold 0.46).
            if (smooth <= 0.46f && _prevSmoothLum > 0.46f)
            {
                double frac = (_prevSmoothLum - 0.46) / Math.Max(1e-5, _prevSmoothLum - smooth);
                double fallTime = (edgeTime - 1.0) + Math.Clamp(frac, 0.0, 1.0);
                double width = fallTime - _currPulseRise;
                _inWhitePulse = false;

                // Ignore brief < 40-sample (< 3.3 ms) noise spikes or 300/450 Hz APT cycles without disturbing gap stats!
                if (width < 40.0)
                {
                    _blackGapLumSum += width * 0.5;
                    _blackGapSampleCount += (int)width;
                }
                else if (width <= 1550.0)
                {
                    OnCandidatePhasingPulse(_currPulseRise, fallTime, width);
                    _prevValidPulseRise = _currPulseRise;
                    _prevValidPulseFall = fallTime;
                    _blackGapLumSum = 0.0;
                    _blackGapSampleCount = 0;
                    _blackGapDarkCount = 0;
                }
                else
                {
                    // Long white image region (not a narrow 2..11% phasing pulse): reset phasing pulse chain.
                    _pulseCount = 0;
                    _prevValidPulseRise = -1.0;
                    _prevValidPulseFall = fallTime;
                    _blackGapLumSum = 0.0;
                    _blackGapSampleCount = 0;
                    _blackGapDarkCount = 0;
                }
            }
        }

        _prevSmoothLum = smooth;
    }

    private void OnCandidatePhasingPulse(double riseTime, double fallTime, double pulseWidth)
    {
        if (_sstvSyncSum6Sec >= 3)
        {
            _pulseCount = 0;
            return;
        }

        if (_prevValidPulseRise < 0.0 || _blackGapSampleCount < 2200)
        {
            // First pulse in a potential chain (e.g., immediately following APT Start).
            _pulseRises[0] = riseTime;
            _pulseCount = 1;
            return;
        }

        double dt = riseTime - _prevValidPulseRise;
        double blackMean = _blackGapLumSum / Math.Max(1, _blackGapSampleCount);
        double darkRatio = (double)_blackGapDarkCount / Math.Max(1, _blackGapSampleCount);

        // Between consecutive phasing pulses, >= 82% of samples must be dark black (1500 Hz) with mean < 0.30.
        bool validBlackBar = blackMean < 0.30 && darkRatio >= 0.82 && dt >= 2600.0 && dt <= 25000.0;
        if (!validBlackBar)
        {
            _pulseRises[0] = riseTime;
            _pulseCount = 1;
            return;
        }

        // Check if pulse width is 1.5% .. 12% of line period and interval matches an existing chain or starts a pair.
        if (_pulseCount >= 2)
        {
            double prevDt = _pulseRises[_pulseCount - 1] - _pulseRises[_pulseCount - 2];
            bool matchesOneStep = Math.Abs(dt - prevDt) <= prevDt * 0.022;
            bool matchesTwoStep = Math.Abs(dt - 2.0 * prevDt) <= prevDt * 0.030; // tolerates 1 missed noisy pulse
            if (!matchesOneStep && !matchesTwoStep)
            {
                _pulseRises[0] = _prevValidPulseRise;
                _pulseRises[1] = riseTime;
                _pulseCount = 2;
                return;
            }
        }

        if (_pulseCount < MaxPhasingPulses)
        {
            _pulseRises[_pulseCount++] = riseTime;
        }
        else
        {
            Array.Copy(_pulseRises, 1, _pulseRises, 0, MaxPhasingPulses - 1);
            _pulseRises[MaxPhasingPulses - 1] = riseTime;
        }

        TryLockFromPhasingPulses(pulseWidth);
    }

    private void TryLockFromPhasingPulses(double latestPulseWidth)
    {
        if (_pulseCount < 4)
        {
            return;
        }

        // Determine fundamental pulse-to-pulse interval (median of consecutive single-period intervals).
        int candIdx = -1;
        for (int c = 0; c < CandidateModes.Length; c++)
        {
            if (!_isAuto && CandidateModes[c] != (Mode)Volatile.Read(ref _requestedMode))
            {
                continue;
            }

            double nom = CandidateNominalSamples[c];
            double ratioWidth = latestPulseWidth / nom;
            if (ratioWidth < 0.015 || ratioWidth > 0.125)
            {
                continue;
            }

            int directMatches = 0;
            int doubleMatches = 0;
            int invalidIntervals = 0;
            int totalSteps = 0;

            for (int i = 1; i < _pulseCount; i++)
            {
                double dt = _pulseRises[i] - _pulseRises[i - 1];
                if (Math.Abs(dt - nom) <= nom * 0.012)
                {
                    directMatches++;
                    totalSteps += 1;
                }
                else if (Math.Abs(dt - 2.0 * nom) <= nom * 0.018)
                {
                    doubleMatches++;
                    totalSteps += 2;
                }
                else
                {
                    invalidIntervals++;
                }
            }

            // Direct pulse-to-pulse spacing guarantees 120 LPM (dt=6000) never matches 60 LPM (nom=12000), and vice-versa.
            int requiredDirect = (_aptStartRecentWindowCount > 0 || !_isAuto) ? 3 : 4;
            if (invalidIntervals == 0 && directMatches >= requiredDirect && totalSteps >= requiredDirect)
            {
                candIdx = c;
                break;
            }
        }

        if (candIdx < 0)
        {
            return;
        }

        Mode matchedMode = CandidateModes[candIdx];
        double nominal = CandidateNominalSamples[candIdx];

        // Least-squares linear regression t_i = t0 + step_i * T_est for sub-sample phase & drift calibration.
        double stepPos = 0.0;
        double sumX = 0.0, sumY = 0.0, sumXX = 0.0, sumXY = 0.0;
        for (int i = 0; i < _pulseCount; i++)
        {
            if (i > 0)
            {
                double dt = _pulseRises[i] - _pulseRises[i - 1];
                int stepJump = Math.Max(1, (int)Math.Round(dt / nominal));
                stepPos += stepJump;
            }
            sumX += stepPos;
            sumY += _pulseRises[i];
            sumXX += stepPos * stepPos;
            sumXY += stepPos * _pulseRises[i];
        }

        double n = _pulseCount;
        double denom = n * sumXX - sumX * sumX;
        double estPeriod = denom > 1e-6 ? (n * sumXY - sumX * sumY) / denom : nominal;
        estPeriod = Math.Clamp(estPeriod, nominal * 0.994, nominal * 1.006);
        double intercept = (sumY - estPeriod * sumX) / n;
        double latestAlignedStart = intercept + stepPos * estPeriod;

        double conf = _aptStartRecentWindowCount > 0
            ? Math.Min(0.99, 0.91 + 0.015 * _pulseCount)
            : Math.Min(0.97, 0.85 + 0.015 * _pulseCount);

        if (_isAuto)
        {
            _activeMode = matchedMode;
            _nominalSamplesPerLine = nominal;
            _samplesPerLine = FixedManualClock
                ? nominal * (1.0 + _clockPpm * 1e-6)
                : estPeriod;
            ResetTimingState();
            _readCursor = Math.Max(EarliestAvailableSample(), latestAlignedStart);

            if (_state != DecoderState.PhasingLocked)
            {
                _state = DecoderState.PhasingLocked;
                _phasingLinesWaited = 0;
            }

            ReportDetect(_activeMode, conf);
        }
        else
        {
            // Manual mode: lines have been streaming immediately; refine period & phase and arm page-top wrap on image start.
            _samplesPerLine = FixedManualClock
                ? _nominalSamplesPerLine * (1.0 + _clockPpm * 1e-6)
                : estPeriod;
            ResetTimingState();
            if (_state != DecoderState.PhasingLocked && (!_phasedThisPage || _pageLinesEmitted >= 8))
            {
                _state = DecoderState.PhasingLocked;
                _phasingLinesWaited = 0;
            }
            _readCursor = Math.Max(EarliestAvailableSample(), latestAlignedStart);
            ReportDetect(_activeMode, Math.Max(_lastReportedConfidence, conf));
        }
    }

    // ============================================================================================
    // Stage 4: Headerless Fallback via Recurring Margin & Harmonic-Safe Scanline Correlation
    // ============================================================================================

    private void EvaluateHeaderlessAutoLock(bool isFlush)
    {
        if (!_headerlessEnabled)
        {
            return;
        }

        // During live streaming, require >= 9.0 seconds (5400 bins = 9 lines at 60 LPM, 18 at 120 LPM)
        // so all 4 LPMs compete head-to-head. On Flush(), allow >= 4.0 seconds for short test clips.
        long startBin = _activeSegmentStartSample / BinDecimation;
        long availBins = _binCount - startBin;
        int maxWindowBins = Math.Min((int)Math.Min(availBins, BinRingCapacity - 128), 14 * 600); // up to 14 seconds

        int minRequiredBins = isFlush ? 4 * 600 : 9 * 600;
        if (maxWindowBins < minRequiredBins)
        {
            return;
        }

        // Anti-false-lock pre-gates: reject SSTV 1200 Hz sync, CW keying, pure tones, narrow FSK/PSK, APT, and noise.
        if (!PassesHeaderlessSignalPreGates(maxWindowBins))
        {
            _pendingHeaderlessHits = 0;
            return;
        }

        long winStartBin = _binCount - maxWindowBins;

        // Global window mean & standard deviation check.
        double sum = 0.0;
        for (int i = 0; i < maxWindowBins; i++)
        {
            sum += _binRing[(int)((winStartBin + i) & BinRingMask)];
        }
        float globalMean = (float)(sum / maxWindowBins);

        double varSum = 0.0;
        for (int i = 0; i < maxWindowBins; i++)
        {
            float d = _binRing[(int)((winStartBin + i) & BinRingMask)] - globalMean;
            varSum += d * d;
        }
        float globalStd = MathF.Sqrt((float)(varSum / maxWindowBins));
        if (globalStd < 0.055f)
        {
            _pendingHeaderlessHits = 0;
            return;
        }

        // Evaluate all 4 candidate LPMs: 240 (150 bins), 120 (300 bins), 90 (400 bins), 60 (600 bins).
        Span<double> rawCorr = stackalloc double[4];
        Span<double> withinStd = stackalloc double[4];
        Span<double> marginScores = stackalloc double[4];
        Span<double> marginUniq = stackalloc double[4];
        Span<int> bestMarginBin = stackalloc int[4];
        Span<double> bestPeriodSamples = stackalloc double[4];

        for (int c = 0; c < 4; c++)
        {
            int nomBins = CandidateNominalBins[c];
            if (maxWindowBins < nomBins * 4)
            {
                rawCorr[c] = -1.0;
                bestPeriodSamples[c] = CandidateNominalSamples[c];
                continue;
            }

            rawCorr[c] = ComputeBestDriftCorrelation(
                winStartBin, maxWindowBins, nomBins, CandidateNominalSamples[c], globalMean,
                out double estSamplesPerLine, out double meanLineStd);

            bestPeriodSamples[c] = estSamplesPerLine;
            withinStd[c] = meanLineStd;

            ComputeMarginProfileScore(
                winStartBin, maxWindowBins, nomBins, estSamplesPerLine / BinDecimation,
                out double mScore, out double mUniq, out int mBin);

            marginScores[c] = mScore;
            marginUniq[c] = mUniq;
            bestMarginBin[c] = mBin;
        }

        // Require genuine within-line horizontal modulation (rejects slow 1-2 Hz vertical carrier wobble).
        Span<double> adjCorr = stackalloc double[4];
        for (int c = 0; c < 4; c++)
        {
            adjCorr[c] = withinStd[c] >= 0.042 ? rawCorr[c] : rawCorr[c] * 0.25;
        }

        // --- Harmonic Disambiguation: 240 (idx 0, 150b) vs 120 (idx 1, 300b) vs 60 (idx 3, 600b) ---
        // Theorem: If true period is P, Even and Odd P-length segments have matching column profiles (corrEO ~ 1)
        // and 1-line correlation r(P) >= 2-line correlation r(2P). If true period is 2P, Even and Odd P-segments
        // are Left-half vs Right-half of the chart (corrEO low, asymmetry high) and r(2P) >> r(P).
        double corrEO300 = ComputeEvenOddHalfSimilarity(winStartBin, maxWindowBins, halfBins: 300, globalMean, out double diffEO300);
        double corrEO150 = ComputeEvenOddHalfSimilarity(winStartBin, maxWindowBins, halfBins: 150, globalMean, out double diffEO150);

        // 120 LPM vs 60 LPM disambiguation:
        if (adjCorr[3] >= 0.0 && adjCorr[1] >= 0.0)
        {
            bool looksTruly120 = adjCorr[1] >= adjCorr[3] - 0.045 && corrEO300 >= 0.72 && diffEO300 < 0.42;
            bool looksTruly60 = adjCorr[3] > adjCorr[1] + 0.075 || (adjCorr[3] > adjCorr[1] + 0.015 && (corrEO300 < 0.68 || diffEO300 >= 0.45));

            if (looksTruly120)
            {
                // 60 LPM is merely the 2x super-harmonic of 120 LPM; suppress 60 LPM.
                adjCorr[3] *= 0.62;
                marginScores[3] *= 0.62;
            }
            else if (looksTruly60)
            {
                // 120 LPM (and 240 LPM) are half/quarter-line folds of 60 LPM; suppress sub-harmonics.
                adjCorr[1] *= 0.55;
                marginScores[1] *= 0.55;
                adjCorr[0] *= 0.50;
                marginScores[0] *= 0.50;
            }
        }

        // 240 LPM vs 120 LPM disambiguation:
        if (adjCorr[1] >= 0.0 && adjCorr[0] >= 0.0)
        {
            bool looksTruly240 = adjCorr[0] >= adjCorr[1] - 0.045 && corrEO150 >= 0.74 && diffEO150 < 0.40;
            bool looksTruly120Over240 = adjCorr[1] > adjCorr[0] + 0.075 || (adjCorr[1] > adjCorr[0] + 0.015 && (corrEO150 < 0.68 || diffEO150 >= 0.45));

            if (looksTruly240)
            {
                // 120 and 60 LPM are 2x and 4x super-harmonics of 240 LPM; suppress both.
                adjCorr[1] *= 0.62;
                marginScores[1] *= 0.62;
                adjCorr[3] *= 0.55;
                marginScores[3] *= 0.55;
            }
            else if (looksTruly120Over240)
            {
                adjCorr[0] *= 0.55;
                marginScores[0] *= 0.55;
            }
        }

        // Combine scanline correlation and recurring unique margin evidence.
        int bestIdx = -1;
        double bestScore = -1.0;
        double secondBestScore = -1.0;

        for (int c = 0; c < 4; c++)
        {
            if (adjCorr[c] < 0.0)
            {
                continue;
            }
            double effectiveMargin = marginUniq[c] >= 1.8 ? marginScores[c] : marginScores[c] * 0.45;
            double score = 0.74 * adjCorr[c] + 0.26 * effectiveMargin;
            if (score > bestScore)
            {
                secondBestScore = bestScore;
                bestScore = score;
                bestIdx = c;
            }
            else if (score > secondBestScore)
            {
                secondBestScore = score;
            }
        }

        if (bestIdx < 0)
        {
            _pendingHeaderlessHits = 0;
            return;
        }

        double minCorr = marginScores[bestIdx] >= 0.58 && marginUniq[bestIdx] >= 2.5 ? 0.30 : 0.42;
        double minTotalScore = isFlush ? 0.38 : 0.45;
        double separation = bestScore - Math.Max(0.0, secondBestScore);

        if (adjCorr[bestIdx] < minCorr || bestScore < minTotalScore || separation < 0.065)
        {
            _pendingHeaderlessHits = 0;
            return;
        }

        Mode winner = CandidateModes[bestIdx];
        if (!isFlush)
        {
            if (_pendingHeaderlessMode == winner)
            {
                _pendingHeaderlessHits++;
            }
            else
            {
                _pendingHeaderlessMode = winner;
                _pendingHeaderlessHits = 1;
            }

            // Require 2 consecutive 0.5 s confirmations during live streaming for rock-solid immunity to noise bursts.
            if (_pendingHeaderlessHits < 2)
            {
                return;
            }
        }

        // Lock onto headerless WEFAX transmission and rewind _readCursor to the start of the buffered valid signal!
        _activeMode = winner;
        _nominalSamplesPerLine = CandidateNominalSamples[bestIdx];
        _samplesPerLine = FixedManualClock
            ? _nominalSamplesPerLine * (1.0 + _clockPpm * 1e-6)
            : bestPeriodSamples[bestIdx];
        ResetTimingState();
        _state = DecoderState.ReceivingImage;
        ResetForNewPage(resetPhasingFlag: true);

        long earliest = EarliestAvailableSample();
        double baseSample = Math.Max((double)earliest, (double)(winStartBin * BinDecimation));
        double segStart = Math.Max((double)earliest, (double)_activeSegmentStartSample);

        if (marginScores[bestIdx] >= 0.36 && marginUniq[bestIdx] >= 2.2)
        {
            // Align start-of-line phase to the detected recurring dead-sector margin edge back to segment start.
            double marginAnchorSample = winStartBin * (double)BinDecimation + bestMarginBin[bestIdx] * (double)BinDecimation;
            double kBack = Math.Ceiling((marginAnchorSample - segStart) / _samplesPerLine);
            double alignedStart = marginAnchorSample - Math.Max(0.0, kBack) * _samplesPerLine;
            while (alignedStart < segStart)
            {
                alignedStart += _samplesPerLine;
            }
            _readCursor = alignedStart;
            _hasAnchorMargin = true;
        }
        else
        {
            _readCursor = Math.Min(segStart, baseSample);
            _hasAnchorMargin = false;
        }

        double confidence = Math.Clamp(0.55 + 0.42 * bestScore, 0.65, 0.93);
        ReportDetect(_activeMode, confidence);
    }

    private bool PassesHeaderlessSignalPreGates(int windowBins)
    {
        if (_sstvSyncSum6Sec >= 3)
        {
            return false;
        }

        // Each 20 ms block equals 12 bins at 600 Hz.
        int blocksToInspect = Math.Clamp(windowBins / 12, 16, _histCount);
        if (blocksToInspect < 16)
        {
            return false;
        }

        int validInBandCount = 0;
        int aptCount = 0;
        for (int k = 1; k <= blocksToInspect; k++)
        {
            int idx = (_histWrite - k) & BlockHistoryMask;
            _quantileScratch[k - 1] = _histBlockPower[idx];
            validInBandCount += _histBlockInBand[idx];
            aptCount += _histBlockApt300[idx] + _histBlockApt450[idx];
        }

        // Reject if mostly out-of-band energy or currently inside an APT Start/Stop tone burst.
        if (validInBandCount < (int)(blocksToInspect * 0.72) || aptCount > (int)(blocksToInspect * 0.30))
        {
            return false;
        }

        // Compute 90th-percentile carrier power to verify continuous FM carrier duty cycle (anti-CW Morse veto).
        Array.Sort(_quantileScratch, 0, blocksToInspect);
        float p90Power = _quantileScratch[(int)((blocksToInspect - 1) * 0.90)];
        if (p90Power < 1e-7f)
        {
            return false;
        }

        float activeThresh = p90Power * 0.08f;
        int activeCarrierBlocks = 0;
        int keyDropouts = 0;
        bool prevOn = true;

        for (int k = blocksToInspect; k >= 1; k--)
        {
            int idx = (_histWrite - k) & BlockHistoryMask;
            bool isOn = _histBlockPower[idx] >= activeThresh && _histBlockInBand[idx] != 0;
            if (isOn)
            {
                activeCarrierBlocks++;
            }
            else if (prevOn)
            {
                keyDropouts++;
            }
            prevOn = isOn;
        }

        // CW Morse keying has 30..68% duty cycle with frequent key-up gaps; WEFAX is a continuous >= 82% FM subcarrier.
        float dutyCycle = (float)activeCarrierBlocks / blocksToInspect;
        float secondsInspected = blocksToInspect * 0.02f;
        if (dutyCycle < 0.82f || keyDropouts > secondsInspected * 2.2f)
        {
            return false;
        }

        // Check 5th..95th percentile demodulated tonal excursion across active blocks.
        // Pure steady tones (1500/1900/2300 Hz), BPSK31/63, and 170-Hz RTTY have narrow excursion (< 0.28);
        // genuine WEFAX charts span black-to-white (~800 Hz => ~1.0 normalized span, >= 0.34 even on low-contrast charts).
        int lumCount = 0;
        for (int k = 1; k <= blocksToInspect; k++)
        {
            int idx = (_histWrite - k) & BlockHistoryMask;
            if (_histBlockPower[idx] >= activeThresh)
            {
                _quantileScratch[lumCount++] = _histBlockMeanLum[idx];
            }
        }
        if (lumCount < 12)
        {
            return false;
        }

        Array.Sort(_quantileScratch, 0, lumCount);
        float q04 = _quantileScratch[(int)((lumCount - 1) * 0.04)];
        float q96 = _quantileScratch[(int)((lumCount - 1) * 0.96)];
        return (q96 - q04) >= 0.34f;
    }

    private double ComputeBestDriftCorrelation(
        long winStartBin, int windowBins, int nomBins, int nomSamples, float globalMean,
        out double bestPeriodSamples, out double meanWithinLineStd)
    {
        // Search lags within +-0.67% of nominal period to handle transmitter/soundcard clock skew.
        int maxLagDelta = Math.Max(1, (int)Math.Ceiling(nomBins * 0.0067));
        Span<double> corrAtDelta = stackalloc double[9];
        int centerSlot = maxLagDelta;
        double bestCorr = -1.0;
        int bestDelta = 0;

        for (int d = -maxLagDelta; d <= maxLagDelta; d++)
        {
            int lag = nomBins + d;
            int count = windowBins - lag;
            if (count <= nomBins)
            {
                continue;
            }

            double xy = 0.0, xx = 0.0, yy = 0.0;
            for (int i = 0; i < count; i++)
            {
                float a = _binRing[(int)((winStartBin + i) & BinRingMask)] - globalMean;
                float b = _binRing[(int)((winStartBin + i + lag) & BinRingMask)] - globalMean;
                xy += a * b;
                xx += a * a;
                yy += b * b;
            }

            double denom = Math.Sqrt(xx * yy);
            double r = denom > 1e-8 ? xy / denom : 0.0;
            if (d + centerSlot >= 0 && d + centerSlot < corrAtDelta.Length)
            {
                corrAtDelta[d + centerSlot] = r;
            }
            if (r > bestCorr)
            {
                bestCorr = r;
                bestDelta = d;
            }
        }

        // Parabolic sub-bin interpolation around peak lag for accurate initial drift period.
        double fracDelta = bestDelta;
        if (bestDelta > -maxLagDelta && bestDelta < maxLagDelta)
        {
            double cPrev = corrAtDelta[bestDelta - 1 + centerSlot];
            double cMid = corrAtDelta[bestDelta + centerSlot];
            double cNext = corrAtDelta[bestDelta + 1 + centerSlot];
            double denom = cPrev - 2.0 * cMid + cNext;
            if (Math.Abs(denom) > 1e-9 && cMid >= cPrev && cMid >= cNext)
            {
                fracDelta += Math.Clamp(0.5 * (cPrev - cNext) / denom, -0.5, 0.5);
            }
        }

        bestPeriodSamples = Math.Clamp((nomBins + fracDelta) * BinDecimation, nomSamples * 0.994, nomSamples * 1.006);

        // Compute average per-line horizontal standard deviation AND per-line zero-mean Pearson correlation.
        int lines = Math.Min(16, windowBins / nomBins);
        double stdSum = 0.0;
        double lineCorrSum = 0.0;
        int linePairs = 0;
        double periodBins = bestPeriodSamples / BinDecimation;

        float prevMean = 0f;
        float prevStd = 0f;
        long prevBase = 0;

        for (int line = 0; line < lines; line++)
        {
            long lineBase = winStartBin + (long)Math.Round(line * periodBins);
            if (lineBase + nomBins > winStartBin + windowBins)
            {
                break;
            }

            double lSum = 0.0;
            for (int x = 0; x < nomBins; x++)
            {
                lSum += _binRing[(int)((lineBase + x) & BinRingMask)];
            }
            float lMean = (float)(lSum / nomBins);

            double lVar = 0.0;
            for (int x = 0; x < nomBins; x++)
            {
                float diff = _binRing[(int)((lineBase + x) & BinRingMask)] - lMean;
                lVar += diff * diff;
            }
            float lStd = MathF.Sqrt((float)(lVar / nomBins));
            stdSum += lStd;

            if (line > 0 && prevStd > 0.025f && lStd > 0.025f)
            {
                double cov = 0.0;
                for (int x = 0; x < nomBins; x++)
                {
                    float a = _binRing[(int)((prevBase + x) & BinRingMask)] - prevMean;
                    float b = _binRing[(int)((lineBase + x) & BinRingMask)] - lMean;
                    cov += a * b;
                }
                lineCorrSum += cov / (nomBins * prevStd * lStd);
                linePairs++;
            }

            prevBase = lineBase;
            prevMean = lMean;
            prevStd = lStd;
        }

        meanWithinLineStd = lines > 0 ? stdSum / lines : 0.0;
        double perLineCorr = linePairs > 0 ? lineCorrSum / linePairs : bestCorr;
        return 0.60 * bestCorr + 0.40 * perLineCorr;
    }

    private double ComputeEvenOddHalfSimilarity(
        long winStartBin, int windowBins, int halfBins, float globalMean, out double normAsymmetry)
    {
        int totalHalves = windowBins / halfBins;
        int pairs = totalHalves / 2;
        if (pairs < 2)
        {
            normAsymmetry = 0.0;
            return 0.0;
        }

        Array.Clear(_evenHalf, 0, halfBins);
        Array.Clear(_oddHalf, 0, halfBins);

        for (int p = 0; p < pairs; p++)
        {
            long evenBase = winStartBin + (long)(2 * p) * halfBins;
            long oddBase = evenBase + halfBins;
            for (int i = 0; i < halfBins; i++)
            {
                _evenHalf[i] += _binRing[(int)((evenBase + i) & BinRingMask)];
                _oddHalf[i] += _binRing[(int)((oddBase + i) & BinRingMask)];
            }
        }

        float invPairs = 1.0f / pairs;
        double meanE = 0.0, meanO = 0.0;
        for (int i = 0; i < halfBins; i++)
        {
            _evenHalf[i] *= invPairs;
            _oddHalf[i] *= invPairs;
            meanE += _evenHalf[i];
            meanO += _oddHalf[i];
        }
        meanE /= halfBins;
        meanO /= halfBins;

        double xy = 0.0, xx = 0.0, yy = 0.0;
        double diffSq = 0.0, avgSq = 0.0;
        for (int i = 0; i < halfBins; i++)
        {
            double a = _evenHalf[i] - meanE;
            double b = _oddHalf[i] - meanO;
            xy += a * b;
            xx += a * a;
            yy += b * b;

            double diff = _evenHalf[i] - _oddHalf[i];
            double mid = 0.5 * (_evenHalf[i] + _oddHalf[i]) - globalMean;
            diffSq += diff * diff;
            avgSq += mid * mid;
        }

        normAsymmetry = Math.Sqrt(diffSq / halfBins) / (Math.Sqrt(avgSq / halfBins) + 0.045);
        double denom = Math.Sqrt(xx * yy);
        return denom > 1e-8 ? xy / denom : 0.0;
    }

    private void ComputeMarginProfileScore(
        long winStartBin, int windowBins, int nomBins, double periodBins,
        out double bestScore, out double uniquenessRatio, out int bestStartBin)
    {
        int lines = Math.Min(20, (int)((windowBins - nomBins) / periodBins) + 1);
        if (lines < 4)
        {
            bestScore = 0.0;
            uniquenessRatio = 0.0;
            bestStartBin = 0;
            return;
        }

        Array.Clear(_colMean, 0, nomBins);
        Array.Clear(_colStd, 0, nomBins);

        for (int l = 0; l < lines; l++)
        {
            long baseIdx = winStartBin + (long)Math.Round(l * periodBins);
            for (int x = 0; x < nomBins; x++)
            {
                float v = _binRing[(int)((baseIdx + x) & BinRingMask)];
                _colMean[x] += v;
                _colStd[x] += v * v;
            }
        }

        float invLines = 1.0f / lines;
        double totalMean = 0.0;
        double bodyTemporalStdSum = 0.0;
        for (int x = 0; x < nomBins; x++)
        {
            float m = _colMean[x] * invLines;
            float variance = MathF.Max(0f, _colStd[x] * invLines - m * m);
            float s = MathF.Sqrt(variance);
            _colMean[x] = m;
            _colStd[x] = s;
            totalMean += m;
            bodyTemporalStdSum += s;
        }
        totalMean /= nomBins;
        double meanBodyTemporalStd = bodyTemporalStdSum / nomBins;

        // Dead-sector margin width is ~3.5% .. 5.0% of scanline.
        int marginWidth = Math.Max(4, (int)Math.Round(nomBins * 0.042));
        bestScore = 0.0;
        bestStartBin = 0;
        double bestBandStd = 1.0;

        for (int x0 = 0; x0 < nomBins; x0++)
        {
            double bandMean = 0.0;
            double bandStd = 0.0;
            for (int k = 0; k < marginWidth; k++)
            {
                int idx = x0 + k;
                if (idx >= nomBins)
                {
                    idx -= nomBins;
                }
                bandMean += _colMean[idx];
                bandStd += _colStd[idx];
            }
            bandMean /= marginWidth;
            bandStd /= marginWidth;

            // Margin strip must have very low temporal variance across scanlines AND distinct tonal contrast/extremity.
            double stability = Math.Clamp(1.0 - bandStd / 0.13, 0.0, 1.0);
            if (stability <= 0.05)
            {
                continue;
            }

            double restMean = (totalMean * nomBins - bandMean * marginWidth) / Math.Max(1, nomBins - marginWidth);
            double contrastVsPage = Math.Abs(bandMean - restMean);
            double tonalExtremity = Math.Max(0.0, Math.Abs(bandMean - 0.5) * 2.0 - 0.55);

            int leftOut = (x0 - 2 + nomBins) % nomBins;
            int leftIn = (x0 + 1) % nomBins;
            int rightIn = (x0 + marginWidth - 2 + nomBins) % nomBins;
            int rightOut = (x0 + marginWidth + 1) % nomBins;
            double edgeSharpness = 0.5 * (Math.Abs(_colMean[leftIn] - _colMean[leftOut]) + Math.Abs(_colMean[rightOut] - _colMean[rightIn]));

            double distinctiveness = Math.Clamp(contrastVsPage * 1.35 + tonalExtremity * 0.55 + edgeSharpness * 0.70, 0.0, 1.0);
            double score = stability * distinctiveness;
            if (score > bestScore)
            {
                bestScore = score;
                bestStartBin = x0;
                bestBandStd = bandStd;
            }
        }

        // Uniqueness distinguishes a real dead-sector margin on an active 2D chart from static vertical-bar test patterns.
        uniquenessRatio = meanBodyTemporalStd / (bestBandStd + 0.015);
    }

    // ============================================================================================
    // Stage 5: Pipeline Drain, Phasing->Image Transition, Resampling, Anti-Tear PLL, & Line Sink
    // ============================================================================================

    private void DrainPipeline(bool isFinalFlush)
    {
        // Periodically evaluate headerless lock every 0.5 seconds (300 bins) while Searching in Auto mode.
        if (_isAuto && _state == DecoderState.Searching && _binCount - _lastHeaderlessEvalBin >= 300)
        {
            _lastHeaderlessEvalBin = _binCount;
            EvaluateHeaderlessAutoLock(isFlush: false);
        }

        if (_state == DecoderState.Searching)
        {
            return;
        }

        // When isFinalFlush is true, allow +/-0.25 sample floating-point tolerance so exact N*T buffers emit line N-1.
        double marginGuard = isFinalFlush ? -0.25 : 2.0;

        while (_readCursor + _samplesPerLine + marginGuard <= _demodCount)
        {
            double lineStart = _readCursor;
            double lineLen = _samplesPerLine;

            if (_state == DecoderState.PhasingLocked)
            {
                if (IsStillPhasingBarLine(lineStart, lineLen) && _phasingLinesWaited < 80)
                {
                    _phasingLinesWaited++;
                    if (!_isAuto)
                    {
                        // Manual mode requirement: stream immediately even while riding through phasing header.
                        ResampleAndEmitScanline(lineStart, lineLen, allowDriftUpdate: false);
                    }
                    _readCursor += _samplesPerLine;
                    continue;
                }

                // Exact transition from Phasing Bars -> Row 0 of the Chart Image!
                _state = DecoderState.ReceivingImage;
                ResetForNewPage(resetPhasingFlag: false);
                _phasedThisPage = true;
                _hasAnchorMargin = true;
                _phasingHoldoffLines = 3;
                // Do not advance _readCursor: this very first non-phasing scanline is emitted right now as y = 0!
            }

            // Suppress pure 450 Hz APT Stop stripes at the bottom of an active page.
            if ((_isAuto || _phasedThisPage) && _pageLinesEmitted >= 4 && IsPureAptStopLine(lineStart, lineLen))
            {
                _readCursor += _samplesPerLine;
                if (_isAuto)
                {
                    EndCurrentPageToSearch((long)_readCursor);
                    break;
                }
                ResetForNewPage(resetPhasingFlag: true);
                continue;
            }

            ResampleAndEmitScanline(lineStart, lineLen, allowDriftUpdate: true);
            _readCursor += _samplesPerLine;

            // In Manual headerless mode, check once after 8 lines if an unmistakable unique dead-sector margin sits mid-screen.
            if (!_isAuto && _headerlessEnabled && !_phasedThisPage && !_manualMarginChecked && _pageLinesEmitted == 8)
            {
                _manualMarginChecked = true;
                TryAlignManualHeaderlessMargin();
            }
        }
    }

    private void TryAlignManualHeaderlessMargin()
    {
        if (!_headerlessEnabled)
        {
            return;
        }
        int nomBins = (int)Math.Round(_nominalSamplesPerLine / BinDecimation);
        int windowBins = 8 * nomBins;
        if (_binCount < windowBins + 4)
        {
            return;
        }

        long winStartBin = _binCount - windowBins;
        ComputeMarginProfileScore(
            winStartBin, windowBins, nomBins, _samplesPerLine / BinDecimation,
            out double mScore, out double mUniq, out int mBin);

        // Only realign if there is an unmistakable dead-sector bar on a genuinely varying 2D chart (never on vertical test bars!)
        // and the margin is currently split > 3.5% away from x = 0.
        double fracOffset = (double)mBin / nomBins;
        if (mScore < 0.68 || mUniq < 4.5 || fracOffset < 0.035 || fracOffset > 0.965)
        {
            return;
        }

        double anchorSample = winStartBin * (double)BinDecimation + mBin * (double)BinDecimation;
        long earliest = EarliestAvailableSample();
        double rewindStart = anchorSample;
        while (rewindStart - _samplesPerLine >= earliest)
        {
            rewindStart -= _samplesPerLine;
        }

        // Redraw buffered rows from y = 0 aligned cleanly to the dead-sector margin so there is zero horizontal step tear.
        ResetForNewPage(resetPhasingFlag: false);
        _manualMarginChecked = true;
        _hasAnchorMargin = true;
        _readCursor = rewindStart;
        ReportDetect(_activeMode, Math.Max(_lastReportedConfidence, 0.86));
    }

    private bool IsStillPhasingBarLine(double lineStart, double lineLen)
    {
        // Aligned phasing line has a white pulse near [0..12%] (or [97..100%]) and a >= 80% dark black interior [15..93%].
        long maxIdx = _demodCount - 1;
        long earliest = EarliestAvailableSample();
        if ((long)lineStart < earliest || maxIdx <= earliest)
        {
            return false;
        }

        int whiteEdgeSamples = 0;
        int edgeCount = 0;
        int edgeEnd = Math.Max(1, (int)(lineLen * 0.12));
        for (int i = 0; i < edgeEnd; i += 2)
        {
            long sIdx = Math.Clamp((long)(lineStart + i), earliest, maxIdx);
            if (_lumRing[(int)(sIdx & LumRingMask)] > 0.52f)
            {
                whiteEdgeSamples += 2;
            }
            edgeCount += 2;
        }
        int wrapStart = (int)(lineLen * 0.965);
        int lineInt = (int)lineLen;
        for (int i = wrapStart; i < lineInt; i += 2)
        {
            long sIdx = Math.Clamp((long)(lineStart + i), earliest, maxIdx);
            if (_lumRing[(int)(sIdx & LumRingMask)] > 0.52f)
            {
                whiteEdgeSamples += 2;
            }
            edgeCount += 2;
        }

        if (whiteEdgeSamples < 36)
        {
            return false;
        }

        int intStart = (int)(lineLen * 0.15);
        int intEnd = (int)(lineLen * 0.93);
        double intSum = 0.0;
        int intWhite = 0;
        int intTotal = 0;
        for (int i = intStart; i < intEnd; i += 3)
        {
            long sIdx = Math.Clamp((long)(lineStart + i), earliest, maxIdx);
            float v = _lumRing[(int)(sIdx & LumRingMask)];
            intSum += v;
            if (v > 0.50f)
            {
                intWhite++;
            }
            intTotal++;
        }

        if (intTotal <= 0)
        {
            return false;
        }

        double intMean = intSum / intTotal;
        double intWhiteFrac = (double)intWhite / intTotal;
        return intMean < 0.28 && intWhiteFrac < 0.08;
    }

    private bool IsPureAptStopLine(double lineStart, double lineLen)
    {
        // Inspect the 20 ms block history corresponding to this exact scanline for pure 450 Hz APT Stop tone.
        double samplesAgo = _demodCount - lineStart;
        int endBlocksAgo = Math.Max(0, (int)((_demodCount - (lineStart + lineLen)) / 240.0));
        int startBlocksAgo = Math.Min(_histCount, (int)Math.Ceiling(samplesAgo / 240.0));
        int span = startBlocksAgo - endBlocksAgo;
        if (span < 6)
        {
            return false;
        }

        int stopHits = 0;
        for (int b = endBlocksAgo + 1; b <= startBlocksAgo; b++)
        {
            int idx = (_histWrite - b) & BlockHistoryMask;
            stopHits += _histBlockApt450[idx];
        }
        return stopHits >= (int)(span * 0.72);
    }

    private void ResampleAndEmitScanline(double lineStart, double lineLen, bool allowDriftUpdate)
    {
        long earliest = EarliestAvailableSample();
        long maxSample = Math.Max(earliest, _demodCount - 1);
        if (_alignment == AlignmentMode.Manual && _phaseMs != 0.0)
        {
            double ratio = lineLen / Math.Max(1.0, _nominalSamplesPerLine);
            lineStart += _phaseMs * 12.0 * ratio;
        }
        double spp = lineLen / LineWidth;
        int dropoutPixels = 0;

        bool nativeResampled = NativeTiming.FaxResampleLine(
            _lumRing,
            _dropRing,
            LumRingMask,
            (int)(earliest & LumRingMask),
            Math.Max(0.0, maxSample - earliest),
            lineStart - earliest,
            lineLen,
            LineWidth,
            (int)_quality,
            _antiTearEnabled,
            _hasPrevCleanLine,
            _prevCleanLine,
            _currLineFloat,
            out dropoutPixels);

        if (!nativeResampled)
        {
            dropoutPixels = 0;
            if (_quality == Quality.Eco)
            {
                // Fast linear interpolation at each pixel center.
                for (int x = 0; x < LineWidth; x++)
                {
                    double pos = lineStart + (x + 0.5) * spp;
                    long i0 = (long)Math.Floor(pos);
                    float frac = (float)(pos - i0);
                    long c0 = Math.Clamp(i0, earliest, maxSample);
                    long c1 = Math.Clamp(i0 + 1, earliest, maxSample);
                    float v = _lumRing[(int)(c0 & LumRingMask)] * (1.0f - frac) + _lumRing[(int)(c1 & LumRingMask)] * frac;
                    _currLineFloat[x] = Math.Clamp(v, 0f, 1f);
                }
            }
            else
            {
                // Exact fractional area-average box integration across [x * spp, (x + 1) * spp] (optimal LPM-matched anti-aliasing),
                // augmented in Quality.Detail with Catmull-Rom cubic Hermite sub-pixel sharpening + deep-fade anti-tear repair.
                double invSpp = 1.0 / spp;
                bool useDetailCubic = _quality == Quality.Detail;

                for (int x = 0; x < LineWidth; x++)
                {
                    double s0 = lineStart + x * spp;
                    double s1 = s0 + spp;
                    long i0 = (long)Math.Floor(s0);
                    long i1 = (long)Math.Floor(s1);

                    double areaSum;
                    bool hasDrop = false;

                    if (i0 == i1)
                    {
                        long c0 = Math.Clamp(i0, earliest, maxSample);
                        int r0 = (int)(c0 & LumRingMask);
                        areaSum = (s1 - s0) * _lumRing[r0];
                        hasDrop = _dropRing[r0] != 0;
                    }
                    else
                    {
                        long cFirst = Math.Clamp(i0, earliest, maxSample);
                        int rFirst = (int)(cFirst & LumRingMask);
                        areaSum = (1.0 - (s0 - i0)) * _lumRing[rFirst];
                        hasDrop = _dropRing[rFirst] != 0;

                        for (long idx = i0 + 1; idx < i1; idx++)
                        {
                            long cm = Math.Clamp(idx, earliest, maxSample);
                            int rm = (int)(cm & LumRingMask);
                            areaSum += _lumRing[rm];
                            hasDrop |= _dropRing[rm] != 0;
                        }

                        double tailFrac = s1 - i1;
                        if (tailFrac > 1e-9)
                        {
                            long cLast = Math.Clamp(i1, earliest, maxSample);
                            int rLast = (int)(cLast & LumRingMask);
                            areaSum += tailFrac * _lumRing[rLast];
                            hasDrop |= _dropRing[rLast] != 0;
                        }
                    }

                    float v = (float)(areaSum * invSpp);

                    if (useDetailCubic && !hasDrop)
                    {
                        // Blend sub-sample Catmull-Rom cubic evaluation at pixel midpoint for crisp fine text/isobars at 120/240 LPM.
                        double mid = 0.5 * (s0 + s1);
                        long im = (long)Math.Floor(mid);
                        float t = (float)(mid - im);
                        float p0 = _lumRing[(int)(Math.Clamp(im - 1, earliest, maxSample) & LumRingMask)];
                        float p1 = _lumRing[(int)(Math.Clamp(im, earliest, maxSample) & LumRingMask)];
                        float p2 = _lumRing[(int)(Math.Clamp(im + 1, earliest, maxSample) & LumRingMask)];
                        float p3 = _lumRing[(int)(Math.Clamp(im + 2, earliest, maxSample) & LumRingMask)];
                        float cubic = CatmullRom(p0, p1, p2, p3, t);
                        float cubicWeight = spp < 2.5 ? 0.55f : (spp < 4.8 ? 0.30f : 0.15f);
                        v = (1.0f - cubicWeight) * v + cubicWeight * cubic;
                    }

                    v = Math.Clamp(v, 0f, 1f);

                    // Anti-tear vertical repair ONLY on genuine RF carrier-null dropout pixels (zero effect on normal signals).
                    if (hasDrop)
                    {
                        dropoutPixels++;
                        if (_antiTearEnabled && _hasPrevCleanLine)
                        {
                            float blend = _quality == Quality.Detail ? 0.65f : 0.45f;
                            v = (1.0f - blend) * v + blend * _prevCleanLine[x];
                        }
                    }

                    _currLineFloat[x] = v;
                }
            }
        }

        // Convert normalized [0..1] luminance to opaque ARGB32 (0xFF_GG_GG_GG).
        for (int x = 0; x < LineWidth; x++)
        {
            int gray = Math.Clamp((int)(_currLineFloat[x] * 255.0f + 0.5f), 0, 255);
            _argbLine[x] = unchecked((int)(0xFF000000u | ((uint)gray * 0x010101u)));
        }

        int emitY = _currentY;
        _currentY = (_currentY + 1) & (PageHeight - 1); // wraps 2047 -> 0
        _pageLinesEmitted++;

        _sink.Line(_activeMode, emitY, PageHeight, _argbLine);

        // Update previous clean scanline & run anti-tear drift-correction PLL on non-dropout scanlines.
        bool lineClean = dropoutPixels < LineWidth / 10;
        if (lineClean)
        {
            Array.Copy(_currLineFloat, _prevCleanLine, LineWidth);
            _hasPrevCleanLine = true;
        }

        if (allowDriftUpdate && lineClean)
        {
            UpdateDriftAndAntiTearPll();
        }
    }

    private void UpdateDriftAndAntiTearPll()
    {
        // Any margin trim applied after the previous line shifts only the immediately
        // following line's measured residual; undo that known step before reporting
        // line-to-line velocity to the period estimator.
        double appliedMarginTrim = _pendingMarginTrimSamples;
        _pendingMarginTrimSamples = 0.0;

        // Build 362-bin (5 px/bin) profile for 4-quarter sub-pixel consensus correlation.
        for (int b = 0; b < CorrProfileBins; b++)
        {
            int x0 = b * 5;
            _currCorrProfile[b] = 0.2f * (_currLineFloat[x0] + _currLineFloat[x0 + 1] + _currLineFloat[x0 + 2] + _currLineFloat[x0 + 3] + _currLineFloat[x0 + 4]);
        }

        if (_phasingHoldoffLines > 0)
        {
            _phasingHoldoffLines--;
            Array.Copy(_currCorrProfile, _prevCorrProfile, CorrProfileBins);
            _hasPrevCorrProfile = true;
            CaptureOrUpdateMarginTemplate(learningRate: 0.25f);
            return;
        }

        double phaseErrSamples = 0.0;
        double measurementQuality = 0.5;
        bool hasMeasurement = false;

        if (_hasPrevCorrProfile)
        {
            // Divide line into 4 quarters; require cross-quarter consensus so slanted cloud bands or diagonal contours
            // in one region NEVER shear or tear the map horizontally!
            int qLen = CorrProfileBins / 4;
            Span<double> qShifts = stackalloc double[4];
            Span<double> qCorrs = stackalloc double[4];
            int validQuarters = 0;

            int searchRadius = _quality == Quality.Eco ? 2 : 3;
            for (int q = 0; q < 4; q++)
            {
                int start = q * qLen + 4;
                int len = qLen - 8;
                if (TryMeasureSegmentSubBinShift(start, len, searchRadius, out double shiftBins, out double peakCorr))
                {
                    qShifts[validQuarters] = shiftBins;
                    qCorrs[validQuarters] = peakCorr;
                    validQuarters++;
                }
            }

            if (validQuarters >= 2)
            {
                // Sort quarter shifts to take the median (immune to diagonal fronts in 1-2 quarters).
                for (int i = 0; i < validQuarters - 1; i++)
                {
                    for (int j = i + 1; j < validQuarters; j++)
                    {
                        if (qShifts[j] < qShifts[i])
                        {
                            (qShifts[i], qShifts[j]) = (qShifts[j], qShifts[i]);
                        }
                    }
                }

                double medianBins = (validQuarters & 1) == 1
                    ? qShifts[validQuarters / 2]
                    : 0.5 * (qShifts[validQuarters / 2 - 1] + qShifts[validQuarters / 2]);

                // Verify inter-quarter agreement (reject if quarters disagree wildly due to diagonal pattern).
                double spread = qShifts[validQuarters - 1] - qShifts[0];
                if (spread < 1.35 && Math.Abs(medianBins) <= 2.25)
                {
                    double pixelsPerBin = (double)LineWidth / CorrProfileBins; // 5.0 px/bin
                    double samplesPerPixel = _samplesPerLine / LineWidth;
                    phaseErrSamples = medianBins * pixelsPerBin * samplesPerPixel;
                    hasMeasurement = true;

                    // Gently boost confidence when multi-quarter scanline correlation stays consistently high.
                    double avgCorr = 0.0;
                    for (int i = 0; i < validQuarters; i++)
                    {
                        avgCorr += qCorrs[i];
                    }
                    avgCorr /= validQuarters;
                    measurementQuality = Math.Clamp(avgCorr, 0.2, 1.0);
                    if (avgCorr > 0.72 && _pageLinesEmitted % 12 == 0)
                    {
                        ReportDetect(_activeMode, Math.Min(0.97, Math.Max(_lastReportedConfidence, 0.75 + 0.20 * avgCorr)));
                    }
                }
            }
        }

        // Use the immediately preceding scanline as the correlation reference.
        // A multi-line blend lags the local shift and creates a phase-loop limit cycle.
        Array.Copy(_currCorrProfile, _prevCorrProfile, CorrProfileBins);
        _hasPrevCorrProfile = true;

        if (!hasMeasurement)
        {
            measurementQuality = 0.0;
        }
        else
        {
            phaseErrSamples += appliedMarginTrim;
        }

        double samplesPerLine = _samplesPerLine;
        bool updated = NativeTiming.FaxAlignUpdate(
            _timingState,
            _timingLine++,
            hasMeasurement,
            phaseErrSamples,
            measurementQuality,
            _nominalSamplesPerLine,
            ref samplesPerLine,
            (int)_alignment,
            _clockPpm,
            _loopGain,
            _holdoverLines,
            (int)_quality,
            LineWidth,
            out double phaseNudge,
            out double errorSamples,
            out double driftPpm,
            out int missed,
            out int locked,
            out bool stepDetected);

        if (updated)
        {
            if (hasMeasurement)
            {
                _readCursor += phaseNudge;
                _samplesPerLine = FixedManualClock
                    ? _nominalSamplesPerLine * (1.0 + _clockPpm * 1e-6)
                    : samplesPerLine;
            }

            // Stationary dead-sector margin anchor near x = 0 provides a slow absolute
            // phase trim only. It is deliberately kept out of the period/phase block
            // estimator: an absolute position error is not a line-to-line velocity.
            if (_alignment != AlignmentMode.Manual && _hasAnchorMargin &&
                TryMeasureMarginAnchorErrorSamples(out double marginErrSamples))
            {
                double limit = _samplesPerLine * 0.00035;
                double trim = Math.Clamp(marginErrSamples * 0.015, -limit, limit);
                if (double.IsFinite(trim))
                {
                    _readCursor += trim;
                    _pendingMarginTrimSamples = trim;
                }
            }

            _telemetry?.Alignment(_activeMode, driftPpm, errorSamples / 12.0, missed, locked != 0);
        }
    }

    private double FractionalCorrelation(int start, int length, double lag, double meanPrev, double varPrev)
    {
        double sumC = 0.0, sumCC = 0.0, sumPC = 0.0;
        double basePos = start + lag;
        for (int i = 0; i < length; i++)
        {
            double pos = basePos + i;
            int idx = (int)Math.Floor(pos);
            double frac = pos - idx;
            double c = _currCorrProfile[idx] * (1.0 - frac) + _currCorrProfile[idx + 1] * frac;
            double p = _prevCorrProfile[start + i];
            sumC += c;
            sumCC += c * c;
            sumPC += p * c;
        }

        double meanCurr = sumC / length;
        double varCurr = sumCC - length * meanCurr * meanCurr;
        if (varCurr <= 1e-12)
        {
            return 0.0;
        }

        // sum(P - meanP) == 0, so cov = sum(P*C) - meanP*sum(C).
        double xy = sumPC - meanPrev * sumC;
        double denom = Math.Sqrt(varPrev * varCurr);
        return denom > 1e-9 ? xy / denom : 0.0;
    }

    private bool TryMeasureSegmentSubBinShift(int start, int length, int radius, out double shiftBins, out double peakCorr)
    {
        shiftBins = 0.0;
        peakCorr = 0.0;

        double meanPrev = 0.0, meanCurr = 0.0;
        for (int i = 0; i < length; i++)
        {
            meanPrev += _prevCorrProfile[start + i];
            meanCurr += _currCorrProfile[start + i];
        }
        meanPrev /= length;
        meanCurr /= length;

        double varPrev0 = 0.0, varCurr0 = 0.0;
        for (int i = 0; i < length; i++)
        {
            double dp = _prevCorrProfile[start + i] - meanPrev;
            double dc = _currCorrProfile[start + i] - meanCurr;
            varPrev0 += dp * dp;
            varCurr0 += dc * dc;
        }

        // Skip flat featureless regions (e.g. blank white ocean) where shift is unobservable.
        if (varPrev0 < length * 0.0012 || varCurr0 < length * 0.0012)
        {
            return false;
        }

        int bestLag = 0;
        double bestR = -1.0;

        for (int lag = -radius; lag <= radius; lag++)
        {
            double xy = 0.0, xx = 0.0, yy = 0.0;
            for (int i = 0; i < length; i++)
            {
                double p = _prevCorrProfile[start + i] - meanPrev;
                double c = _currCorrProfile[start + i + lag] - meanCurr;
                xy += p * c;
                xx += p * p;
                yy += c * c;
            }
            double denom = Math.Sqrt(xx * yy);
            double r = denom > 1e-9 ? xy / denom : 0.0;
            if (r > bestR)
            {
                bestR = r;
                bestLag = lag;
            }
        }

        if (bestR < 0.58)
        {
            return false;
        }

        // Refine sub-bin shift with continuous linear interpolation of the current
        // profile. Parabolic interpolation over integer 5-px bins is biased by the
        // sub-pixel phase of sharp vertical edges, which otherwise drifts the
        // period estimate by tens of ppm and skews long pages.
        Span<double> fracValues = stackalloc double[5];
        Span<int> fracOffsets = [-2, -1, 0, 1, 2];
        int bestFracIdx = 2;
        double bestFracR = -2.0;
        for (int k = 0; k < 5; k++)
        {
            double frac = fracOffsets[k] * 0.25;
            double r = FractionalCorrelation(start, length, bestLag + frac, meanPrev, varPrev0);
            fracValues[k] = r;
            if (r > bestFracR)
            {
                bestFracR = r;
                bestFracIdx = k;
            }
        }

        double subLag = bestLag + fracOffsets[bestFracIdx] * 0.25;
        if (bestFracIdx > 0 && bestFracIdx < 4)
        {
            double c0 = fracValues[bestFracIdx - 1];
            double c1 = fracValues[bestFracIdx];
            double c2 = fracValues[bestFracIdx + 1];
            double denom = c0 - 2.0 * c1 + c2;
            if (Math.Abs(denom) > 1e-9)
            {
                subLag += Math.Clamp(0.5 * (c0 - c2) / denom, -0.5, 0.5) * 0.25;
            }
        }

        shiftBins = subLag;
        peakCorr = Math.Clamp(bestFracR, 0.0, 1.0);
        return true;
    }

    private void CaptureOrUpdateMarginTemplate(float learningRate)
    {
        // Sample 64 pixels wrapped around x = 0 ([-16 .. +47] at 2-pixel stride => 128-pixel margin neighborhood).
        for (int i = 0; i < 64; i++)
        {
            int px = (i * 2 - 32 + LineWidth) % LineWidth;
            float v = 0.5f * (_currLineFloat[px] + _currLineFloat[(px + 1) % LineWidth]);
            _marginTemplate[i] = _hasMarginTemplate
                ? (1.0f - learningRate) * _marginTemplate[i] + learningRate * v
                : v;
        }
        _hasMarginTemplate = true;
    }

    private bool TryMeasureMarginAnchorErrorSamples(out double errSamples)
    {
        errSamples = 0.0;
        if (!_hasMarginTemplate)
        {
            CaptureOrUpdateMarginTemplate(learningRate: 1.0f);
            return false;
        }

        for (int i = 0; i < 64; i++)
        {
            int px = (i * 2 - 32 + LineWidth) % LineWidth;
            _marginProbe[i] = 0.5f * (_currLineFloat[px] + _currLineFloat[(px + 1) % LineWidth]);
        }

        // Verify template actually contains a distinct margin transition edge (not uniform white/black).
        double meanT = 0.0, meanP = 0.0;
        for (int i = 0; i < 64; i++)
        {
            meanT += _marginTemplate[i];
            meanP += _marginProbe[i];
        }
        meanT /= 64.0;
        meanP /= 64.0;

        double varT = 0.0, varP = 0.0;
        for (int i = 0; i < 64; i++)
        {
            double dt = _marginTemplate[i] - meanT;
            double dp = _marginProbe[i] - meanP;
            varT += dt * dt;
            varP += dp * dp;
        }

        if (varT < 64.0 * 0.012 || varP < 64.0 * 0.012)
        {
            return false;
        }

        const int Radius = 4; // +-8 pixels at 2 px/step
        Span<double> corr = stackalloc double[9];
        int bestLag = 0;
        double bestR = -1.0;
        int innerLen = 64 - 2 * Radius;

        for (int lag = -Radius; lag <= Radius; lag++)
        {
            double xy = 0.0, xx = 0.0, yy = 0.0;
            for (int i = 0; i < innerLen; i++)
            {
                double t = _marginTemplate[Radius + i] - meanT;
                double p = _marginProbe[Radius + i + lag] - meanP;
                xy += t * p;
                xx += t * t;
                yy += p * p;
            }
            double denom = Math.Sqrt(xx * yy);
            double r = denom > 1e-9 ? xy / denom : 0.0;
            corr[lag + Radius] = r;
            if (r > bestR)
            {
                bestR = r;
                bestLag = lag;
            }
        }

        if (bestR < 0.84)
        {
            return false;
        }

        double subLag = bestLag;
        if (bestLag > -Radius && bestLag < Radius)
        {
            double c0 = corr[bestLag - 1 + Radius];
            double c1 = corr[bestLag + Radius];
            double c2 = corr[bestLag + 1 + Radius];
            double denom = c0 - 2.0 * c1 + c2;
            if (Math.Abs(denom) > 1e-9)
            {
                subLag += Math.Clamp(0.5 * (c0 - c2) / denom, -0.5, 0.5);
            }
        }

        // Update template slowly when well-aligned.
        if (Math.Abs(subLag) < 1.0)
        {
            CaptureOrUpdateMarginTemplate(learningRate: 0.03f);
        }

        double shiftPixels = subLag * 2.0; // 2 pixels per margin bin
        errSamples = shiftPixels * (_samplesPerLine / LineWidth);
        return true;
    }

    // ============================================================================================
    // Stage 6: Page Lifecycle, Sink Notification, & Static DSP Kernel Builders
    // ============================================================================================

    private void ResetForNewPage(bool resetPhasingFlag)
    {
        _currentY = 0;
        _pageLinesEmitted = 0;
        _hasPrevCleanLine = false;
        _hasPrevCorrProfile = false;
        _hasMarginTemplate = false;
        _manualMarginChecked = false;
        _pendingMarginTrimSamples = 0.0;
        _timingLine = 0.0;
        if (resetPhasingFlag)
        {
            _phasedThisPage = false;
            _hasAnchorMargin = false;
        }
    }

    private void EndCurrentPageToSearch(long nextSegmentStartSample)
    {
        _state = DecoderState.Searching;
        _pulseCount = 0;
        _pendingHeaderlessHits = 0;
        _aptStartRecentWindowCount = 0;
        _aptStopStreakBlocks = 0;
        _activeSegmentStartSample = nextSegmentStartSample;
        _readCursor = Math.Max(_readCursor, nextSegmentStartSample);
        ResetForNewPage(resetPhasingFlag: true);
    }

    private void ReportDetect(Mode mode, double confidence)
    {
        if (mode == Mode.Auto)
        {
            return;
        }
        double clamped = Math.Clamp(confidence, 0.0, 1.0);
        if (mode != _lastReportedMode || Math.Abs(clamped - _lastReportedConfidence) >= 0.04)
        {
            _lastReportedMode = mode;
            _lastReportedConfidence = clamped;
            _sink.Detect(mode, clamped);
        }
    }

    private long EarliestAvailableSample()
    {
        return Math.Max(0L, _demodCount - LumRingCapacity + 64);
    }

    private static double GetNominalSamplesPerLine(Mode mode) => mode switch
    {
        Mode.Fax60 => 12000.0,
        Mode.Fax90 => 8000.0,
        Mode.Fax120 => 6000.0,
        Mode.Fax240 => 3000.0,
        _ => 6000.0
    };

    private static float Median3(float a, float b, float c)
    {
        if (a > b)
        {
            (a, b) = (b, a);
        }
        if (b > c)
        {
            b = c;
        }
        return a > b ? a : b;
    }

    private static float CatmullRom(float p0, float p1, float p2, float p3, float t)
    {
        float a0 = -0.5f * p0 + 1.5f * p1 - 1.5f * p2 + 0.5f * p3;
        float a1 = p0 - 2.5f * p1 + 2.0f * p2 - 0.5f * p3;
        float a2 = -0.5f * p0 + 0.5f * p2;
        return ((a0 * t + a1) * t + a2) * t + p1;
    }

    private static float[] BuildOscillator(bool cosine)
    {
        // Exact period-120 quadrature table for 1900 Hz at 12000 Hz (19 cycles per 120 samples).
        float[] table = new float[120];
        for (int i = 0; i < 120; i++)
        {
            double angle = 2.0 * Math.PI * 19.0 * i / 120.0;
            table[i] = (float)(cosine ? Math.Cos(angle) : Math.Sin(angle));
        }
        return table;
    }

    private static float[] BuildLowPassFir(int taps, double cutoffHz, bool blackmanHarris)
    {
        float[] kernel = new float[taps];
        int mid = (taps - 1) / 2;
        double normCutoff = cutoffHz / SampleRate;
        double sum = 0.0;

        for (int i = 0; i < taps; i++)
        {
            int n = i - mid;
            double sinc = n == 0
                ? 2.0 * normCutoff
                : Math.Sin(2.0 * Math.PI * normCutoff * n) / (Math.PI * n);

            double phase = 2.0 * Math.PI * i / (taps - 1);
            double win = blackmanHarris
                ? 0.35875 - 0.48829 * Math.Cos(phase) + 0.14128 * Math.Cos(2.0 * phase) - 0.01168 * Math.Cos(3.0 * phase)
                : 0.42 - 0.50 * Math.Cos(phase) + 0.08 * Math.Cos(2.0 * phase);

            double val = sinc * win;
            kernel[i] = (float)val;
            sum += val;
        }

        float invSum = (float)(1.0 / sum);
        for (int i = 0; i < taps; i++)
        {
            kernel[i] *= invSum;
        }
        return kernel;
    }

    private static float[] BuildHannWindow(int length)
    {
        float[] win = new float[length];
        for (int i = 0; i < length; i++)
        {
            win[i] = (float)(0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / length)));
        }
        return win;
    }

    private static float[] BuildWindowedTone(int length, int bin, bool hann, bool cosine)
    {
        float[] table = new float[length];
        for (int i = 0; i < length; i++)
        {
            double win = hann ? 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / length)) : 1.0;
            double angle = 2.0 * Math.PI * bin * i / length;
            table[i] = (float)(win * (cosine ? Math.Cos(angle) : Math.Sin(angle)));
        }
        return table;
    }
}
