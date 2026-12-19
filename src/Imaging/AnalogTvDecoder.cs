using System.Runtime.CompilerServices;

namespace SuperDecoder;

/// <summary>
/// High-performance streaming monochrome composite analog TV receiver supporting
/// conventional PAL 625/50 (Tv625) and NTSC 525/59.94 (Tv525) timings, adaptive
/// automatic standard discrimination, bounded horizontal PLL tracking, vertical
/// sync recovery, bob deinterlacing, auto levels with attack/release, and
/// continuous free-running raster output even without sync.
/// </summary>
internal sealed class AnalogTvDecoder
{
    // Conventional PAL 625/50 and NTSC 525/59.94 line and field timings (microseconds / lines).
    private const double PalLineUs = 64.0;
    private const double PalActiveStartUs = 10.5;
    private const double PalActiveWidthUs = 52.0;
    private const double PalPorchStartUs = 5.6;
    private const double PalPorchEndUs = 9.4;
    private const int PalFieldLines = 288;
    private const int PalLinesPerFieldBase = 312;
    private const int PalFirstActiveLine = 20;

    private const double NtscLineUs = 1_000_000.0 / (4_500_000.0 / 286.0); // 63.555555... us
    private const double NtscActiveStartUs = 9.4;
    private const double NtscActiveWidthUs = 52.65;
    private const double NtscPorchStartUs = 5.4;
    private const double NtscPorchEndUs = 8.6;
    private const int NtscFieldLines = 240;
    private const int NtscLinesPerFieldBase = 262;
    private const int NtscFirstActiveLine = 18;

    private const int MaxOutWidth = 768;
    private const int MaxFieldLines = PalFieldLines;
    private const int WaveLength = 256;

    // Sync pulse width windows (microseconds).
    private const double MinHSyncWidthUs = 3.0;
    private const double MaxHSyncWidthUs = 7.8;
    private const double MinVSyncBroadUs = 14.5;
    private const double MaxVSyncBroadUs = 260.0;

    // Bounded horizontal PLL tracking limits (+-1.2% of nominal line period).
    private const double MaxPeriodDeviation = 0.012;
    private const double PllKp = 0.22;
    private const double PllKi = 0.015;

    private readonly Mode _requestedMode;
    private readonly bool _autoStandard;
    private readonly int _rate;
    private readonly double _usPerSample;
    private readonly double _samplesPerUs;
    private readonly Quality _quality;
    private readonly bool _tvFm;
    private readonly bool _tvInvert;
    private readonly long _publishIntervalSamples;

    // Preallocated per-line and per-field working buffers (zero allocations per sample).
    private readonly float[] _lineAccum = new float[MaxOutWidth];
    private readonly int[] _lineCount = new int[MaxOutWidth];
    private readonly byte[] _fieldLuma = new byte[MaxOutWidth * MaxFieldLines];
    private readonly float[] _waveRing = new float[WaveLength];
    private int _waveWrite;
    private int _waveDecimStep;
    private int _waveDecimCount;

    // Filter coefficients computed from sample rate.
    private readonly float _syncLpfAlpha;
    private readonly float _videoLpfAlpha;
    private readonly bool _useVideoLpf;
    private readonly float _levelAttackAlpha;
    private readonly float _levelReleaseAlpha;
    private readonly float _rmsAlpha;

    // Active standard & raster geometry.
    private Mode _activeStandard;
    private double _nomLineSamples;
    private double _activeStartSamples;
    private double _activeEndSamples;
    private double _invActiveToPixel;
    private double _porchStartSamples;
    private double _porchEndSamples;
    private int _fieldLines;
    private int _linesPerFieldBase;
    private int _firstActiveLine;
    private int _outWidth;
    private int _outHeight;

    // IQ demodulator state.
    private bool _hasPrevIq;
    private float _prevI;
    private float _prevQ;
    private float _lastDphi;

    // Video & auto-level state (normalized sync tip low, white high).
    private bool _levelsInitialized;
    private float _syncLpf;
    private float _prevSyncLpf;
    private float _videoLpf;
    private float _levelMin;
    private float _levelMax;
    private float _syncTipLevel;
    private float _blackLevel;
    private bool _hasBlackLevel;
    private float _rmsPower;
    private double _currentLevel;

    // Sync separator state.
    private bool _inSyncPulse;
    private double _syncPulseStart;
    private double _prevRawHSyncEdge = -1e9;
    private double _prevRawHSyncIntervalUs;
    private int _consecutiveValidHSyncs;

    // Adaptive 625/525 auto-discrimination state.
    private double _stdScore; // > 0 favors Tv625, < 0 favors Tv525

    // Bounded horizontal PLL state.
    private double _linePeriodSamples;
    private double _linePhase;
    private bool _hLocked;
    private bool _hSawSyncThisLine;
    private int _hLockCount;
    private int _hMissedLines;

    // Vertical sync & field parity state.
    private int _fieldLine;
    private int _fieldParity; // 0 = even field, 1 = odd field
    private bool _vLocked;
    private int _vMissedFields;
    private int _vBroadCount;
    private double _vLastBroadSample = -1e9;
    private double _vFirstBroadPhase;
    private int _linesSinceVSync = 1000;
    private bool _vSyncTriggeredBurst;

    // Per-line back-porch clamping accumulators.
    private float _porchSum;
    private int _porchCount;

    // Sample-time publication tracking & thread-safe immutable snapshot.
    private long _totalSamples;
    private long _lastPublishSample;
    private long _imageRevision;
    private bool _hasPublishedFrame;
    private Snapshot _published;

    public AnalogTvDecoder(Mode mode, int rate, Quality quality, Tuning tuning)
    {
        if (rate <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(rate), "采样率必须大于 0 / Sample rate must be positive.");
        }

        Tuning effectiveTuning = tuning ?? new Tuning();
        _requestedMode = mode;
        _autoStandard = mode is not (Mode.Tv625 or Mode.Tv525);
        _rate = rate;
        _usPerSample = 1_000_000.0 / rate;
        _samplesPerUs = rate / 1_000_000.0;
        _quality = quality;
        _tvFm = effectiveTuning.TvFm;
        _tvInvert = effectiveTuning.TvInvert;

        // Quality-scaled frame publication cap (~8 fps Eco, ~12 fps Balanced/Detail) using sample time.
        int targetFps = quality == Quality.Eco ? 8 : 12;
        _publishIntervalSamples = Math.Max(1L, rate / targetFps);

        // 1-pole sync LPF (~650 kHz) rejects chroma subcarrier and wideband noise while preserving 4.7 us H-sync.
        _syncLpfAlpha = ComputeIirAlpha(650_000.0, rate, 0.04f, 0.85f);

        // Optional video LPF in Detail mode for high sample rates (> 8 MS/s) to suppress chroma dot crawl.
        _useVideoLpf = quality == Quality.Detail && rate > 8_000_000;
        _videoLpfAlpha = ComputeIirAlpha(3_800_000.0, rate, 0.15f, 0.92f);

        // Auto-level attack (~90 us) and release (~45 ms) constants.
        _levelAttackAlpha = ComputeTauAlpha(90e-6, rate, 1e-4f, 0.5f);
        _levelReleaseAlpha = ComputeTauAlpha(45e-3, rate, 1e-7f, 0.05f);
        _rmsAlpha = ComputeTauAlpha(5e-3, rate, 1e-6f, 0.05f);

        // Decimate scope waveform so 256 points span ~4 horizontal scanlines.
        _waveDecimStep = Math.Max(1, (int)Math.Round(rate * 64e-6 / 64.0));

        Mode initialStandard = mode == Mode.Tv525 ? Mode.Tv525 : Mode.Tv625;
        ConfigureStandard(initialStandard, resetRaster: true);

        _published = CreateSnapshot(argb: null, width: 0, height: 0, revision: 0);
    }

    /// <summary>
    /// Feeds interleaved center-tuned wideband I/Q samples (I0, Q0, I1, Q1, ...) at the configured rate.
    /// </summary>
    public void PushIq(ReadOnlySpan<float> interleaved)
    {
        int pairs = interleaved.Length >> 1;
        if (pairs <= 0)
        {
            return;
        }

        if (_tvFm)
        {
            ProcessIqFm(interleaved, pairs);
        }
        else
        {
            ProcessIqAm(interleaved, pairs);
        }
    }

    /// <summary>
    /// Feeds normalized mono composite video samples (sync tip low, peak white high) at the configured rate.
    /// </summary>
    public void PushVideo(ReadOnlySpan<float> mono)
    {
        if (mono.IsEmpty)
        {
            return;
        }

        bool invert = _tvInvert;
        float rmsAlpha = _rmsAlpha;
        for (int i = 0; i < mono.Length; i++)
        {
            float s = mono[i];
            if (!float.IsFinite(s))
            {
                s = 0f;
            }

            _rmsPower += rmsAlpha * (s * s - _rmsPower);
            ProcessVideoSample(invert ? -s : s);
        }

        _currentLevel = Math.Sqrt(Math.Max(0.0, _rmsPower));
    }

    /// <summary>
    /// Publishes the current raster immediately if samples have been processed since the last frame.
    /// </summary>
    public void Flush()
    {
        if (_totalSamples > 0 && (!_hasPublishedFrame || _totalSamples > _lastPublishSample))
        {
            PublishFrame();
        }
    }

    /// <summary>
    /// Returns the latest thread-safe immutable frame snapshot.
    /// </summary>
    public Snapshot Read() => Volatile.Read(ref _published);

    private void ProcessIqAm(ReadOnlySpan<float> iq, int pairs)
    {
        bool invert = _tvInvert;
        float rmsAlpha = _rmsAlpha;

        for (int n = 0; n < pairs; n++)
        {
            int idx = n << 1;
            float re = iq[idx];
            float im = iq[idx + 1];
            if (!float.IsFinite(re)) re = 0f;
            if (!float.IsFinite(im)) im = 0f;

            float magSq = re * re + im * im;
            float env = MathF.Sqrt(magSq);
            _rmsPower += rmsAlpha * (magSq - _rmsPower);

            // Standard negative AM TV modulation: sync tip = max carrier amplitude -> low video.
            float video = invert ? env : -env;
            ProcessVideoSample(video);
        }

        _currentLevel = Math.Sqrt(Math.Max(0.0, _rmsPower));
    }

    private void ProcessIqFm(ReadOnlySpan<float> iq, int pairs)
    {
        bool invert = _tvInvert;
        float rmsAlpha = _rmsAlpha;

        for (int n = 0; n < pairs; n++)
        {
            int idx = n << 1;
            float re = iq[idx];
            float im = iq[idx + 1];
            if (!float.IsFinite(re)) re = 0f;
            if (!float.IsFinite(im)) im = 0f;

            float magSq = re * re + im * im;
            _rmsPower += rmsAlpha * (magSq - _rmsPower);

            float dphi;
            if (!_hasPrevIq)
            {
                _hasPrevIq = true;
                dphi = 0f;
            }
            else if (magSq > 1e-12f)
            {
                float dot = re * _prevI + im * _prevQ;
                float cross = im * _prevI - re * _prevQ;
                dphi = MathF.Atan2(cross, dot);
                _lastDphi = dphi;
            }
            else
            {
                dphi = _lastDphi;
            }

            _prevI = re;
            _prevQ = im;

            // Standard FM TV modulation: sync tip = lowest frequency deviation -> low video.
            float video = invert ? -dphi : dphi;
            ProcessVideoSample(video);
        }

        _currentLevel = Math.Sqrt(Math.Max(0.0, _rmsPower));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ProcessVideoSample(float rawVideo)
    {
        long sampleIdx = _totalSamples++;

        if (!_levelsInitialized)
        {
            _levelsInitialized = true;
            _syncLpf = rawVideo;
            _prevSyncLpf = rawVideo;
            _videoLpf = rawVideo;
            _levelMin = rawVideo;
            _levelMax = rawVideo;
            _syncTipLevel = rawVideo;
            _blackLevel = rawVideo;
        }

        // Sync-path LPF and optional Detail video-path LPF.
        _prevSyncLpf = _syncLpf;
        _syncLpf += _syncLpfAlpha * (rawVideo - _syncLpf);

        float vid;
        if (_useVideoLpf)
        {
            _videoLpf += _videoLpfAlpha * (rawVideo - _videoLpf);
            vid = _videoLpf;
        }
        else
        {
            vid = rawVideo;
        }

        // Auto levels with fast attack and slow release on filtered sync/video envelope.
        float sf = _syncLpf;
        if (sf < _levelMin)
        {
            _levelMin += _levelAttackAlpha * (sf - _levelMin);
        }
        else
        {
            _levelMin += _levelReleaseAlpha * (sf - _levelMin);
        }

        if (vid > _levelMax)
        {
            _levelMax += _levelAttackAlpha * (vid - _levelMax);
        }
        else
        {
            _levelMax += _levelReleaseAlpha * (vid - _levelMax);
        }

        float span = _levelMax - _levelMin;
        if (span < 1e-5f)
        {
            span = 1e-5f;
        }

        // Update decimated waveform scope ring (normalized to [-1, 1]).
        if (++_waveDecimCount >= _waveDecimStep)
        {
            _waveDecimCount = 0;
            float norm = ((sf - _levelMin) / span) * 2f - 1f;
            _waveRing[_waveWrite] = Math.Clamp(norm, -1f, 1f);
            _waveWrite = (_waveWrite + 1) & (WaveLength - 1);
        }

        // Keep sync-tip floor coupled to the releasing minimum envelope after gain drops.
        if (!_inSyncPulse && _syncTipLevel < _levelMin)
        {
            _syncTipLevel = _levelMin;
        }

        // Sync slicer with hysteresis.
        float slice;
        if (_hLocked && _hasBlackLevel && _blackLevel > _syncTipLevel + span * 0.06f)
        {
            slice = 0.5f * (_syncTipLevel + _blackLevel);
        }
        else
        {
            slice = _levelMin + 0.16f * span;
        }

        float hyst = 0.025f * span;
        if (!_inSyncPulse)
        {
            if (sf < slice - hyst)
            {
                float denom = _prevSyncLpf - sf;
                double frac = denom > 1e-6f ? Math.Clamp((_prevSyncLpf - (slice - hyst)) / denom, 0.0, 1.0) : 0.5;
                _syncPulseStart = (sampleIdx - 1) + frac;
                _inSyncPulse = true;
            }
        }
        else
        {
            // Track sync tip floor while inside a sync pulse.
            if (sf < _syncTipLevel)
            {
                _syncTipLevel += 0.15f * (sf - _syncTipLevel);
            }
            else
            {
                _syncTipLevel += 0.002f * (sf - _syncTipLevel);
            }

            if (sf > slice + hyst)
            {
                float denom = sf - _prevSyncLpf;
                double frac = denom > 1e-6f ? Math.Clamp(((slice + hyst) - _prevSyncLpf) / denom, 0.0, 1.0) : 0.5;
                double pulseEnd = (sampleIdx - 1) + frac;
                _inSyncPulse = false;
                OnSyncPulse(_syncPulseStart, pulseEnd, sampleIdx);
            }
            else if ((sampleIdx - _syncPulseStart) * _usPerSample > MaxVSyncBroadUs)
            {
                // Guard against stuck comparator on DC step.
                _inSyncPulse = false;
            }
        }

        // Accumulate back-porch clamp and active video pixel buckets.
        double phase = _linePhase;
        if (phase >= _activeStartSamples && phase < _activeEndSamples)
        {
            int px = (int)((phase - _activeStartSamples) * _invActiveToPixel);
            if ((uint)px < (uint)_outWidth)
            {
                _lineAccum[px] += vid;
                _lineCount[px]++;
            }
        }
        else if (phase >= _porchStartSamples && phase < _porchEndSamples)
        {
            _porchSum += sf;
            _porchCount++;
        }

        // Advance continuous free-running horizontal line oscillator.
        _linePhase += 1.0;
        if (_linePhase >= _linePeriodSamples)
        {
            _linePhase -= _linePeriodSamples;
            FinishScanline();
        }
    }

    private void OnSyncPulse(double startSample, double endSample, long currentSample)
    {
        double widthUs = (endSample - startSample) * _usPerSample;
        if (widthUs < MinHSyncWidthUs)
        {
            // Narrow noise spike or half-line equalizing pulse.
            return;
        }

        double age = currentSample - startSample;
        double phaseAtEdge = _linePhase - age;
        while (phaseAtEdge < 0.0) phaseAtEdge += _linePeriodSamples;
        while (phaseAtEdge >= _linePeriodSamples) phaseAtEdge -= _linePeriodSamples;

        if (widthUs <= MaxHSyncWidthUs)
        {
            OnHorizontalSync(startSample, phaseAtEdge, age);
        }
        else if (widthUs >= MinVSyncBroadUs && widthUs <= MaxVSyncBroadUs)
        {
            OnVerticalBroadPulse(startSample, widthUs, phaseAtEdge);
        }
    }

    private void OnHorizontalSync(double edgeSample, double phaseAtEdge, double edgeAge)
    {
        double dtUs = (edgeSample - _prevRawHSyncEdge) * _usPerSample;
        _prevRawHSyncEdge = edgeSample;

        // Classify 1x (or 2x across a single missed line) recurring H-sync intervals.
        double singleLineUs = 0.0;
        if (dtUs >= 61.5 && dtUs <= 66.5)
        {
            singleLineUs = dtUs;
        }
        else if (dtUs >= 123.0 && dtUs <= 133.0)
        {
            singleLineUs = dtUs * 0.5;
        }

        if (singleLineUs > 0.0)
        {
            // Adaptive 625 vs 525 discrimination from recurring H-sync intervals.
            if (_autoStandard)
            {
                double err625 = Math.Abs(singleLineUs - PalLineUs);
                double err525 = Math.Abs(singleLineUs - NtscLineUs);
                if (Math.Min(err625, err525) < 0.90)
                {
                    _stdScore = Math.Clamp(_stdScore + (err525 - err625), -12.0, 12.0);
                    if (_activeStandard == Mode.Tv625 && _stdScore < -2.4)
                    {
                        ConfigureStandard(Mode.Tv525, resetRaster: false);
                    }
                    else if (_activeStandard == Mode.Tv525 && _stdScore > 2.4)
                    {
                        ConfigureStandard(Mode.Tv625, resetRaster: false);
                    }
                }
            }

            // Check interval consistency against active nominal line period for acquisition.
            double nomUs = _activeStandard == Mode.Tv525 ? NtscLineUs : PalLineUs;
            if (Math.Abs(singleLineUs - nomUs) <= nomUs * 0.015 &&
                (_prevRawHSyncIntervalUs == 0.0 || Math.Abs(singleLineUs - _prevRawHSyncIntervalUs) <= 1.2))
            {
                _consecutiveValidHSyncs = Math.Min(_consecutiveValidHSyncs + 1, 32);
            }
            else
            {
                _consecutiveValidHSyncs = 1;
            }

            _prevRawHSyncIntervalUs = singleLineUs;
        }
        else
        {
            _consecutiveValidHSyncs = 0;
            _prevRawHSyncIntervalUs = 0.0;
        }

        // Phase error wrapped to [-T/2, +T/2]: positive => local oscillator ahead of incoming sync.
        double err = phaseAtEdge;
        if (err > _linePeriodSamples * 0.5)
        {
            err -= _linePeriodSamples;
        }

        if (!_hLocked)
        {
            if (_consecutiveValidHSyncs >= 3)
            {
                // Snap phase cleanly on initial acquisition.
                _linePhase = edgeAge % _linePeriodSamples;
                _hLocked = true;
                _hSawSyncThisLine = true;
                _hLockCount = 3;
                _hMissedLines = 0;
            }
            return;
        }

        // Flywheel acceptance gate when locked.
        double gate = _linePeriodSamples * (_hLockCount >= 12 ? 0.10 : 0.22);
        if (Math.Abs(err) <= gate)
        {
            _hSawSyncThisLine = true;
            _hMissedLines = 0;
            if (_hLockCount < 64)
            {
                _hLockCount++;
            }

            _linePhase -= PllKp * err;
            if (_linePhase < 0.0) _linePhase += _linePeriodSamples;
            else if (_linePhase >= _linePeriodSamples) _linePhase -= _linePeriodSamples;

            double minPeriod = _nomLineSamples * (1.0 - MaxPeriodDeviation);
            double maxPeriod = _nomLineSamples * (1.0 + MaxPeriodDeviation);
            _linePeriodSamples = Math.Clamp(_linePeriodSamples + PllKi * err, minPeriod, maxPeriod);
        }
        else if (_consecutiveValidHSyncs >= 6)
        {
            // Re-lock cleanly after a genuine source switch or phase jump.
            _linePhase = edgeAge % _linePeriodSamples;
            _hSawSyncThisLine = true;
            _hMissedLines = 0;
            _hLockCount = 4;
        }
    }

    private void OnVerticalBroadPulse(double startSample, double widthUs, double phaseAtEdge)
    {
        double gapUs = (startSample - _vLastBroadSample) * _usPerSample;
        _vLastBroadSample = startSample;

        if (gapUs > 0.0 && gapUs <= 260.0)
        {
            _vBroadCount++;
        }
        else
        {
            _vBroadCount = 1;
            _vFirstBroadPhase = phaseAtEdge;
            _vSyncTriggeredBurst = false;
        }

        // Trigger V-sync on 2nd broad pulse in a serration burst, or a single merged wide pulse (>= 50 us).
        bool trigger = !_vSyncTriggeredBurst && (_vBroadCount >= 2 || widthUs >= 50.0);
        int minFieldLines = (_linesPerFieldBase * 3) / 4;
        if (!trigger || _linesSinceVSync < minFieldLines)
        {
            return;
        }

        _vSyncTriggeredBurst = true;

        // Corroborate 625 vs 525 using measured lines between consecutive V-syncs.
        if (_autoStandard && _vLocked)
        {
            if (_linesSinceVSync is >= 298 and <= 326)
            {
                _stdScore = Math.Clamp(_stdScore + 3.5, -12.0, 12.0);
                if (_activeStandard == Mode.Tv525 && _stdScore > 2.4)
                {
                    ConfigureStandard(Mode.Tv625, resetRaster: false);
                }
            }
            else if (_linesSinceVSync is >= 248 and <= 276)
            {
                _stdScore = Math.Clamp(_stdScore - 3.5, -12.0, 12.0);
                if (_activeStandard == Mode.Tv625 && _stdScore < -2.4)
                {
                    ConfigureStandard(Mode.Tv525, resetRaster: false);
                }
            }
        }

        // Publish completed field before resetting vertical counter (avoid burning initial publish on an empty pre-lock stub).
        if (_fieldLine >= _firstActiveLine + (_fieldLines >> 1))
        {
            OnFieldBoundary(fromVSync: true);
        }

        // Determine interlaced field parity from horizontal phase of first broad pulse.
        double normPhase = _vFirstBroadPhase / _linePeriodSamples;
        int measuredParity = Math.Abs(normPhase - 0.5) < 0.25 ? 1 : 0;
        _fieldParity = _hLocked ? measuredParity : (_fieldParity ^ 1);

        _fieldLine = 0;
        _linesSinceVSync = 0;
        _vLocked = true;
        _vMissedFields = 0;
    }

    private void FinishScanline()
    {
        // Update H-sync lock supervision.
        if (_hLocked)
        {
            if (!_hSawSyncThisLine)
            {
                _hMissedLines++;
                if (_hMissedLines > 24)
                {
                    _hLocked = false;
                    _hLockCount = 0;
                    _hasBlackLevel = false;
                }
            }
        }
        else
        {
            // Gently relax free-running line period back to nominal when unlocked.
            _linePeriodSamples += 0.05 * (_nomLineSamples - _linePeriodSamples);
        }
        _hSawSyncThisLine = false;

        // Update back-porch black level clamp when H-locked.
        if (_porchCount > 0)
        {
            float porchMean = _porchSum / _porchCount;
            if (_hLocked && _fieldLine >= _firstActiveLine && _fieldLine < _firstActiveLine + _fieldLines)
            {
                if (!_hasBlackLevel)
                {
                    _blackLevel = porchMean;
                    _hasBlackLevel = true;
                }
                else
                {
                    _blackLevel += 0.08f * (porchMean - _blackLevel);
                }
            }

            _porchSum = 0f;
            _porchCount = 0;
        }

        // Rasterize active scanline into current field luma buffer.
        int activeY = _fieldLine - _firstActiveLine;
        if ((uint)activeY < (uint)_fieldLines)
        {
            RasterizeActiveLine(activeY);
        }
        else
        {
            Array.Clear(_lineAccum, 0, _outWidth);
            Array.Clear(_lineCount, 0, _outWidth);
        }

        _fieldLine++;
        _linesSinceVSync++;

        // Continuous free-running vertical wrap even when no V-sync is present.
        int maxLines = _linesPerFieldBase + (_fieldParity & 1);
        if (_fieldLine >= maxLines)
        {
            OnFieldBoundary(fromVSync: false);
            _fieldLine = 0;
            _fieldParity ^= 1;
            if (++_vMissedFields > 3)
            {
                _vLocked = false;
            }
        }
    }

    private void RasterizeActiveLine(int activeY)
    {
        int w = _outWidth;
        float span = MathF.Max(1e-5f, _levelMax - _levelMin);

        float black;
        float white;
        if (_hLocked && _hasBlackLevel && _blackLevel > _syncTipLevel + span * 0.05f)
        {
            black = _blackLevel;
            float syncAmp = MathF.Max(1e-5f, black - _syncTipLevel);
            // Standard active video is ~70 IRE vs 40 IRE sync; prevent noise blow-up on all-black frames.
            white = MathF.Max(_levelMax, black + syncAmp * 1.75f);
        }
        else
        {
            black = _levelMin + (_hLocked ? 0.28f : 0.05f) * span;
            white = _levelMax;
        }

        float invRange = 255.0f / MathF.Max(1e-5f, white - black);

        // Convert populated buckets to average values and interpolate any gaps (needed at low sample rates like 1 MS/s).
        int firstValid = -1;
        int prevValid = -1;
        float prevVal = black;

        for (int x = 0; x < w; x++)
        {
            int c = _lineCount[x];
            if (c > 0)
            {
                float val = _lineAccum[x] / c;
                _lineAccum[x] = val;
                if (firstValid < 0)
                {
                    firstValid = x;
                    for (int k = 0; k < x; k++)
                    {
                        _lineAccum[k] = val;
                    }
                }
                else if (x - prevValid > 1)
                {
                    float step = (val - prevVal) / (x - prevValid);
                    for (int k = prevValid + 1; k < x; k++)
                    {
                        _lineAccum[k] = prevVal + step * (k - prevValid);
                    }
                }

                prevValid = x;
                prevVal = val;
            }
        }

        if (firstValid < 0)
        {
            Array.Fill(_lineAccum, black, 0, w);
        }
        else if (prevValid < w - 1)
        {
            for (int k = prevValid + 1; k < w; k++)
            {
                _lineAccum[k] = prevVal;
            }
        }

        int rowBase = activeY * w;
        for (int x = 0; x < w; x++)
        {
            float g = (_lineAccum[x] - black) * invRange;
            int gi = (int)(g + 0.5f);
            if (gi < 0) gi = 0;
            else if (gi > 255) gi = 255;
            _fieldLuma[rowBase + x] = (byte)gi;
            _lineAccum[x] = 0f;
            _lineCount[x] = 0;
        }
    }

    private void OnFieldBoundary(bool fromVSync)
    {
        // Publish at bounded sample-time rate (~8-12 fps), or immediately on first completed field.
        if (!_hasPublishedFrame || _totalSamples - _lastPublishSample >= _publishIntervalSamples)
        {
            PublishFrame();
        }
    }

    private void PublishFrame()
    {
        int w = _outWidth;
        int h = _outHeight;
        int fLines = _fieldLines;
        int[] argb = GC.AllocateUninitializedArray<int>(w * h);

        if (h == fLines)
        {
            // Eco mode: 1x field height with vertical half-line interpolation on odd fields to prevent jitter.
            if ((_fieldParity & 1) == 0)
            {
                for (int y = 0; y < fLines; y++)
                {
                    int src = y * w;
                    int dst = y * w;
                    for (int x = 0; x < w; x++)
                    {
                        uint g = _fieldLuma[src + x];
                        argb[dst + x] = unchecked((int)(0xFF000000u | (g * 0x00010101u)));
                    }
                }
            }
            else
            {
                for (int y = 0; y < fLines; y++)
                {
                    int src0 = y * w;
                    int src1 = Math.Min(y + 1, fLines - 1) * w;
                    int dst = y * w;
                    for (int x = 0; x < w; x++)
                    {
                        uint g = (uint)((_fieldLuma[src0 + x] + _fieldLuma[src1 + x] + 1) >> 1);
                        argb[dst + x] = unchecked((int)(0xFF000000u | (g * 0x00010101u)));
                    }
                }
            }
        }
        else
        {
            // Balanced / Detail mode: full-height bob deinterlace (2 * fLines) with odd/even vertical registration.
            bool odd = (_fieldParity & 1) != 0;
            if (!odd)
            {
                for (int y = 0; y < fLines; y++)
                {
                    int src0 = y * w;
                    int src1 = Math.Min(y + 1, fLines - 1) * w;
                    int dstEven = (y * 2) * w;
                    int dstOdd = dstEven + w;
                    for (int x = 0; x < w; x++)
                    {
                        uint g0 = _fieldLuma[src0 + x];
                        uint g1 = (uint)((g0 + _fieldLuma[src1 + x] + 1) >> 1);
                        argb[dstEven + x] = unchecked((int)(0xFF000000u | (g0 * 0x00010101u)));
                        argb[dstOdd + x] = unchecked((int)(0xFF000000u | (g1 * 0x00010101u)));
                    }
                }
            }
            else
            {
                for (int y = 0; y < fLines; y++)
                {
                    int srcPrev = Math.Max(y - 1, 0) * w;
                    int srcCur = y * w;
                    int dstEven = (y * 2) * w;
                    int dstOdd = dstEven + w;
                    for (int x = 0; x < w; x++)
                    {
                        uint gCur = _fieldLuma[srcCur + x];
                        uint gAvg = (uint)((_fieldLuma[srcPrev + x] + gCur + 1) >> 1);
                        argb[dstEven + x] = unchecked((int)(0xFF000000u | (gAvg * 0x00010101u)));
                        argb[dstOdd + x] = unchecked((int)(0xFF000000u | (gCur * 0x00010101u)));
                    }
                }
            }
        }

        _currentLevel = Math.Sqrt(Math.Max(0.0, _rmsPower));
        _hasPublishedFrame = true;
        _lastPublishSample = _totalSamples;
        long rev = ++_imageRevision;
        Snapshot next = CreateSnapshot(argb, w, h, rev);
        Volatile.Write(ref _published, next);
    }

    private Snapshot CreateSnapshot(int[]? argb, int width, int height, long revision)
    {
        float[] wave = new float[WaveLength];
        int head = _waveWrite;
        int tailLen = WaveLength - head;
        _waveRing.AsSpan(head, tailLen).CopyTo(wave);
        _waveRing.AsSpan(0, head).CopyTo(wave.AsSpan(tailLen));

        bool synced = _hLocked && _vLocked;
        double confidence = synced
            ? Math.Clamp(0.65 + 0.30 * (_hLockCount / 64.0), 0.65, 0.96)
            : (_hLocked ? 0.45 : 0.0);

        return new Snapshot(
            Frequency: 0,
            Detector: string.Empty,
            Source: string.Empty,
            Mode: _activeStandard,
            Confidence: confidence,
            Text: string.Empty,
            Argb: argb,
            Width: width,
            Height: height,
            Drops: 0,
            Level: double.IsFinite(_currentLevel) ? _currentLevel : 0.0,
            Progress: 0.0,
            Error: null,
            Importing: false,
            Running: false,
            Wave: wave)
        {
            ImageRevision = revision,
            Provisional = !synced
        };
    }

    private void ConfigureStandard(Mode standard, bool resetRaster)
    {
        bool is525 = standard == Mode.Tv525;
        _activeStandard = is525 ? Mode.Tv525 : Mode.Tv625;

        double lineUs = is525 ? NtscLineUs : PalLineUs;
        double activeStartUs = is525 ? NtscActiveStartUs : PalActiveStartUs;
        double activeWidthUs = is525 ? NtscActiveWidthUs : PalActiveWidthUs;
        double porchStartUs = is525 ? NtscPorchStartUs : PalPorchStartUs;
        double porchEndUs = is525 ? NtscPorchEndUs : PalPorchEndUs;

        _nomLineSamples = lineUs * _samplesPerUs;
        _linePeriodSamples = _nomLineSamples;
        _activeStartSamples = activeStartUs * _samplesPerUs;
        _activeEndSamples = (activeStartUs + activeWidthUs) * _samplesPerUs;
        _porchStartSamples = porchStartUs * _samplesPerUs;
        _porchEndSamples = porchEndUs * _samplesPerUs;

        int prevWidth = _outWidth;
        int prevFieldLines = _fieldLines;

        _fieldLines = is525 ? NtscFieldLines : PalFieldLines;
        _linesPerFieldBase = is525 ? NtscLinesPerFieldBase : PalLinesPerFieldBase;
        _firstActiveLine = is525 ? NtscFirstActiveLine : PalFirstActiveLine;

        (_outWidth, _outHeight) = (_quality, is525) switch
        {
            (Quality.Eco, false) => (384, PalFieldLines),
            (Quality.Eco, true) => (320, NtscFieldLines),
            (Quality.Detail, false) => (768, PalFieldLines * 2),
            (Quality.Detail, true) => (640, NtscFieldLines * 2),
            (_, false) => (720, PalFieldLines * 2),
            (_, true) => (640, NtscFieldLines * 2)
        };

        _invActiveToPixel = _outWidth / (_activeEndSamples - _activeStartSamples);

        if (resetRaster || prevWidth != _outWidth || prevFieldLines != _fieldLines)
        {
            if (resetRaster)
            {
                _linePhase = 0.0;
                _fieldLine = 0;
                _fieldParity = 0;
            }
            else
            {
                _linePhase = Math.Min(_linePhase, _linePeriodSamples - 1.0);
                _fieldLine = Math.Min(_fieldLine, _linesPerFieldBase - 1);
            }

            Array.Clear(_fieldLuma);
            Array.Clear(_lineAccum);
            Array.Clear(_lineCount);
        }
        else
        {
            _linePhase = Math.Min(_linePhase, _linePeriodSamples - 1.0);
            _fieldLine = Math.Min(_fieldLine, _linesPerFieldBase - 1);
            Array.Clear(_lineAccum, 0, _outWidth);
            Array.Clear(_lineCount, 0, _outWidth);
        }
    }

    private static float ComputeIirAlpha(double cutoffHz, int rate, float min, float max)
    {
        double a = 1.0 - Math.Exp(-2.0 * Math.PI * cutoffHz / rate);
        return Math.Clamp((float)a, min, max);
    }

    private static float ComputeTauAlpha(double tauSeconds, int rate, float min, float max)
    {
        double a = 1.0 - Math.Exp(-1.0 / (tauSeconds * rate));
        return Math.Clamp((float)a, min, max);
    }
}
