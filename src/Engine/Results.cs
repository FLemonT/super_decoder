namespace SuperDecoder;

/// <summary>
/// Thread-safe per-reception sink and snapshot aggregator.
/// Arbitrates Auto-mode candidate decoders by protocol priority and output-backed confidence,
/// maintains a rolling 32 Ki-char text buffer, handles repeated image frames and WEFAX row trimming,
/// and caches immutable text and pixel buffers to minimize allocations and lock hold times.
/// </summary>
internal sealed class Results : ISink
{
    private const int MaxTextChars = 32 * 1024;
    private const int InitialTextCapacity = 256;
    private const int InitialFaxRowCapacity = 64;
    private const int OpaqueBlack = unchecked((int)0xFF000000);

    // Auto-mode confidence thresholds (0..1).
    private const double MinAutoLockConfidence = 0.55;
    private const double StrongAutoSwitchConfidence = 0.60;
    private const double SameTierSwitchMargin = 0.12;
    private const double RetainedPeakFactor = 0.85;
    private const double FadedIncumbentConfidence = 0.45;
    private const double LowerTierRecoveryConfidence = 0.75;
    private const double LowerTierRecoveryMargin = 0.20;

    private const long SamplesPerSecond = 12000;
    private const long OutputHoldSamples = 2 * SamplesPerSecond;
    private const long OutputStaleSamples = 6 * SamplesPerSecond;
    private const double OutputHalfLifeSamples = 8.0 * SamplesPerSecond;
    private const double DetectionHalfLifeSamples = 20.0 * SamplesPerSecond;

    private static readonly int ModeCount = ComputeModeCount();

    private readonly object _gate = new();
    private int _requested;
    private Mode _activeMode;

    // Flat per-mode candidate storage indexed by (int)Mode to avoid extra types and allocations.
    private readonly double[] _confidence = new double[ModeCount];
    private readonly double[] _detection = new double[ModeCount];
    private readonly long[] _detectTime = new long[ModeCount];
    private readonly bool[] _hasDetection = new bool[ModeCount];
    private readonly double[] _peakOutputConfidence = new double[ModeCount];
    private readonly long[] _peakTime = new long[ModeCount];
    private readonly long[] _lastOutput = new long[ModeCount];
    private readonly int[] _meaningfulTextCount = new int[ModeCount];
    private long _sampleTime;
    private Telemetry? _telemetry;
    private double _minAutoConfidence = MinAutoLockConfidence;

    // Sample time also works for recordings played far faster than real time.
    internal void Advance(int count) => _sampleTime += count;

    // Called only by the decoder worker, after all candidates processed the block.
    internal bool ResultIdle => _activeMode != Mode.Auto &&
        HasOutputLocked((int)_activeMode) && _sampleTime - _lastOutput[(int)_activeMode] >= 2 * AudioHistory.Rate;

    private readonly char[][] _textRing = new char[ModeCount][];
    private readonly int[] _textStart = new int[ModeCount];
    private readonly int[] _textLength = new int[ModeCount];
    private readonly bool[] _hasMeaningfulText = new bool[ModeCount];
    private readonly bool[] _textDirty = new bool[ModeCount];
    private readonly string[] _cachedText = new string[ModeCount];

    private readonly int[][] _pixels = new int[ModeCount][];
    private readonly int[] _imageWidth = new int[ModeCount];
    private readonly int[] _imageFullHeight = new int[ModeCount];
    private readonly int[] _imageRowCapacity = new int[ModeCount];
    private readonly int[] _imageMaxY = new int[ModeCount];
    private readonly int[] _rowsReceived = new int[ModeCount];
    private readonly bool[] _imageHasPositiveY = new bool[ModeCount];
    private readonly bool[] _hasImage = new bool[ModeCount];
    private readonly bool[] _imageDirty = new bool[ModeCount];
    private readonly int[][] _cachedArgb = new int[ModeCount][];
    private readonly int[] _cachedWidth = new int[ModeCount];
    private readonly int[] _cachedHeight = new int[ModeCount];
    private readonly int[] _rowOffset = new int[ModeCount];
    private readonly int[] _faxQuickAlignShift = new int[ModeCount];
    private readonly long[] _imageRevision = new long[ModeCount];
    private static long s_imageRevisionCounter;

    public Results(Mode requested)
    {
        if (!Enum.IsDefined(requested))
        {
            throw new ArgumentOutOfRangeException(nameof(requested));
        }

        Mode normalized = ModeRules.ForResults(requested);
        _requested = (int)normalized;
        _activeMode = normalized;

        Array.Fill(_textRing, Array.Empty<char>());
        Array.Fill(_cachedText, string.Empty);
        Array.Fill(_pixels, Array.Empty<int>());
        Array.Fill(_cachedArgb, Array.Empty<int>());
        Array.Fill(_imageMaxY, -1);
    }

    internal void Configure(Tuning? tuning, Telemetry? metrics)
    {
        lock (_gate)
        {
            _telemetry = metrics;
            _minAutoConfidence = tuning is not null && double.IsFinite(tuning.MinConfidence)
                ? Math.Clamp(tuning.MinConfidence, 0.0, 1.0)
                : MinAutoLockConfidence;
        }
    }

    internal bool LockTo(Mode target)
    {
        if (!Enum.IsDefined(target) ||
            target == Mode.Auto ||
            target == Mode.LiveDigitalTv ||
            ModeRules.IsFamily(target) ||
            ModeRules.IsTv(target))
        {
            return false;
        }

        lock (_gate)
        {
            Mode requested = (Mode)_requested;
            if (requested == target)
            {
                return true;
            }

            if (requested != Mode.Auto || _activeMode != target)
            {
                return false;
            }

            Volatile.Write(ref _requested, (int)target);
            _activeMode = target;
            return true;
        }
    }

    public void Detect(Mode mode, double confidence)
    {
        if (!AcceptsCallback(mode))
        {
            return;
        }

        double clamped = double.IsNaN(confidence) ? 0.0 : Math.Clamp(confidence, 0.0, 1.0);
        int idx = (int)mode;

        lock (_gate)
        {
            _detection[idx] = clamped;
            _hasDetection[idx] = true;
            _detectTime[idx] = _sampleTime;
            double effective = ConfidenceLocked(idx);
            if (HasOutputLocked(idx))
            {
                UpdatePeakLocked(idx, effective);
            }

            if ((Mode)_requested == Mode.Auto)
            {
                EvaluateAutoOnDetectLocked(mode);
            }
        }
    }

    public void Line(Mode mode, int y, int height, ReadOnlySpan<int> argb)
    {
        if (!AcceptsCallback(mode))
        {
            return;
        }

        if (y < 0 || height <= 0 || y >= height || argb.IsEmpty)
        {
            return;
        }

        int width = argb.Length;
        if ((long)width * height > Array.MaxLength)
        {
            return;
        }

        int idx = (int)mode;
        bool isFax = IsFax(mode);

        lock (_gate)
        {
            if (!WriteLineLocked(idx, isFax, y, width, height, argb, out int writtenY))
            {
                return;
            }

            _rowsReceived[idx] = Math.Max(_rowsReceived[idx], writtenY + 1);
            _hasImage[idx] = true;
            _lastOutput[idx] = _sampleTime;
            _imageDirty[idx] = true;
            _cachedArgb[idx] = [];

            double effective = ConfidenceLocked(idx);
            UpdatePeakLocked(idx, effective);

            if ((Mode)_requested == Mode.Auto && ShouldSwitchLocked(_activeMode, mode))
            {
                SetActiveLocked(mode);
            }
        }
    }

    internal bool HasImageFor(Mode requestedMode)
    {
        lock (_gate)
        {
            Mode active = _activeMode;
            if (!MatchesImageMode(requestedMode, active) || (uint)active >= (uint)ModeCount)
            {
                return false;
            }

            int idx = (int)active;
            if (!_hasImage[idx])
            {
                return false;
            }

            return _imageWidth[idx] > 0 && ImageHeightLocked(idx, IsFax(active)) > 0;
        }
    }

    /// <summary>
    /// Removes all decoded image rows above <paramref name="topRow"/> and shifts the remaining
    /// image up. Future rows continue directly below the cropped image until a new page/frame starts.
    /// Returns the number of removed rows, 0 for a no-op, or -1 when no image is available.
    /// </summary>
    internal int QuickCrop(int topRow)
    {
        lock (_gate)
        {
            Mode mode = _activeMode;
            if (mode == Mode.Auto || (uint)mode >= (uint)ModeCount)
            {
                return -1;
            }

            int idx = (int)mode;
            if (!_hasImage[idx])
            {
                return -1;
            }

            bool isFax = IsFax(mode);
            int width = _imageWidth[idx];
            int height = ImageHeightLocked(idx, isFax);
            if (width <= 0 || height <= 0)
            {
                return -1;
            }

            if (topRow <= 0)
            {
                return 0;
            }

            int cut = Math.Min(topRow, height);
            int[] pixels = _pixels[idx];

            if (isFax)
            {
                int fullHeight = _imageFullHeight[idx];
                int remaining = height - cut;
                int newOffset = _rowOffset[idx] + cut;
                if (remaining > 0)
                {
                    int maxRemainingHeight = Math.Max(1, fullHeight - newOffset);
                    int rowCap = NextFaxRowCapacity(InitialFaxRowCapacity, remaining - 1, maxRemainingHeight);
                    int[] compacted = GC.AllocateUninitializedArray<int>(width * rowCap);
                    pixels.AsSpan(cut * width, remaining * width).CopyTo(compacted);
                    _pixels[idx] = compacted;
                    _imageRowCapacity[idx] = rowCap;
                }
                else
                {
                    _pixels[idx] = [];
                    _imageRowCapacity[idx] = 0;
                    _imageHasPositiveY[idx] = false;
                }

                _imageMaxY[idx] = remaining - 1;
                _rowOffset[idx] = newOffset;
                _hasImage[idx] = remaining > 0;
                _rowsReceived[idx] = remaining;
                _imageDirty[idx] = true;
                _cachedArgb[idx] = [];
                _imageRevision[idx] = Interlocked.Increment(ref s_imageRevisionCounter);
                return cut;
            }

            int full = _imageFullHeight[idx];
            int oldOffset = _rowOffset[idx];
            int effectiveHeight = Math.Max(0, full - oldOffset);
            cut = Math.Min(topRow, effectiveHeight);
            int remain = effectiveHeight - cut;
            if (remain > 0)
            {
                int[] nextPixels = GC.AllocateUninitializedArray<int>(width * remain);
                pixels.AsSpan(cut * width, remain * width).CopyTo(nextPixels);
                _pixels[idx] = nextPixels;
                _imageRowCapacity[idx] = remain;
                _imageMaxY[idx] = remain - 1;
            }
            else
            {
                _pixels[idx] = [];
                _imageRowCapacity[idx] = 0;
                _imageMaxY[idx] = -1;
                _imageHasPositiveY[idx] = false;
            }

            _rowOffset[idx] = oldOffset + cut;
            _hasImage[idx] = remain > 0;
            _rowsReceived[idx] = Math.Max(0, _rowsReceived[idx] - cut);
            _imageDirty[idx] = true;
            _cachedArgb[idx] = [];
            _imageRevision[idx] = Interlocked.Increment(ref s_imageRevisionCounter);
            return cut;
        }
    }

    /// <summary>
    /// RadioFax quick align: locates the stationary black margin strip in the current image,
    /// rotates existing scanlines so the strip starts at the left edge, and stores the same
    /// circular shift for all following scanlines until the next image start (new page).
    /// Returns the horizontal shift in pixels (0 if already aligned), or -1 if unavailable.
    /// </summary>
    internal int QuickAlignFax()
    {
        lock (_gate)
        {
            Mode mode = _activeMode;
            if (!IsFax(mode) || (uint)mode >= (uint)ModeCount)
            {
                return -1;
            }

            int idx = (int)mode;
            if (!_hasImage[idx])
            {
                return -1;
            }

            int width = _imageWidth[idx];
            int height = _imageMaxY[idx] + 1;
            if (width <= 0 || height <= 0)
            {
                return -1;
            }

            int[] pixels = _pixels[idx];
            if (!FaxImageAnalyzer.TryFindBlackBarStart(pixels, width, height, out int barStart))
            {
                return -1;
            }

            int shift = ((barStart % width) + width) % width;
            if (shift == 0)
            {
                return 0;
            }

            int maxRemainingHeight = Math.Max(1, _imageFullHeight[idx] - _rowOffset[idx]);
            int rowCap = NextFaxRowCapacity(InitialFaxRowCapacity, height - 1, maxRemainingHeight);
            int[] rotated = GC.AllocateUninitializedArray<int>(width * rowCap);
            for (int row = 0; row < height; row++)
            {
                ReadOnlySpan<int> source = pixels.AsSpan(row * width, width);
                Span<int> destination = rotated.AsSpan(row * width, width);
                RotateLineLeft(source, destination, shift);
            }

            _pixels[idx] = rotated;
            _imageRowCapacity[idx] = rowCap;
            _faxQuickAlignShift[idx] = (_faxQuickAlignShift[idx] + shift) % width;
            _imageDirty[idx] = true;
            _cachedArgb[idx] = [];
            _imageRevision[idx] = Interlocked.Increment(ref s_imageRevisionCounter);
            return shift;
        }
    }

    public void Text(Mode mode, string text)
    {
        if (string.IsNullOrEmpty(text) || !AcceptsCallback(mode))
        {
            return;
        }

        int idx = (int)mode;

        lock (_gate)
        {
            AppendTextLocked(idx, text.AsSpan());
            _lastOutput[idx] = _sampleTime;
            _textDirty[idx] = true;
            _cachedText[idx] = string.Empty;

            if (HasOutputLocked(idx))
            {
                double effective = ConfidenceLocked(idx);
                UpdatePeakLocked(idx, effective);

                if ((Mode)Volatile.Read(ref _requested) == Mode.Auto && ShouldSwitchLocked(_activeMode, mode))
                {
                    SetActiveLocked(mode);
                }
            }
        }
    }

    public Snapshot Read(
        long frequency,
        string detector,
        string source,
        long drops,
        double level,
        double progress,
        string? error,
        bool importing,
        bool running,
        float[] wave)
    {
        Mode activeMode;
        double confidence;
        string text;
        int[]? argb;
        int width;
        int height;
        long imageRevision = 0;

        int[]? preallocated = null;
        int attempts = 0;

        while (true)
        {
            int requiredPixels;

            lock (_gate)
            {
                activeMode = _activeMode;
                if (activeMode == Mode.Auto)
                {
                    confidence = 0.0;
                    text = string.Empty;
                    argb = null;
                    width = 0;
                    height = 0;
                    imageRevision = 0;
                    break;
                }

                int idx = (int)activeMode;
                confidence = ConfidenceLocked(idx);
                if (source == "SDR#" && _imageFullHeight[idx] > 0)
                    progress = _rowsReceived[idx] / (double)_imageFullHeight[idx];
                text = GetOrCreateTextLocked(idx);

                if (!_hasImage[idx])
                {
                    argb = null;
                    width = 0;
                    height = 0;
                    imageRevision = 0;
                    break;
                }

                imageRevision = _imageRevision[idx];
                if (!_imageDirty[idx] && _cachedArgb[idx].Length > 0)
                {
                    argb = _cachedArgb[idx];
                    width = _cachedWidth[idx];
                    height = _cachedHeight[idx];
                    break;
                }

                width = _imageWidth[idx];
                height = ImageHeightLocked(idx, IsFax(activeMode));
                if (width <= 0 || height <= 0)
                {
                    argb = null;
                    width = 0;
                    height = 0;
                    imageRevision = 0;
                    break;
                }

                // WEFAX only appends rows. Publish the immutable prefix and keep the unused
                // capacity private to the writer. Avoid copying a multi-megabyte page per line.
                if (IsFax(activeMode))
                {
                    argb = _pixels[idx];
                    break;
                }
                requiredPixels = width * height;

                if (preallocated != null && preallocated.Length == requiredPixels)
                {
                    _pixels[idx].AsSpan(0, requiredPixels).CopyTo(preallocated);
                    _cachedArgb[idx] = preallocated;
                    _cachedWidth[idx] = width;
                    _cachedHeight[idx] = height;
                    _imageDirty[idx] = false;
                    argb = preallocated;
                    break;
                }

                // Fallback under extreme concurrent line writes so Read always completes in bounded steps.
                if (attempts >= 2)
                {
                    int[] copy = GC.AllocateUninitializedArray<int>(requiredPixels);
                    _pixels[idx].AsSpan(0, requiredPixels).CopyTo(copy);
                    _cachedArgb[idx] = copy;
                    _cachedWidth[idx] = width;
                    _cachedHeight[idx] = height;
                    _imageDirty[idx] = false;
                    argb = copy;
                    break;
                }
            }

            // Preallocate potentially large (e.g. 14.8 MB Fax) snapshot buffers outside the lock
            // so LOH allocations never stall the real-time decoder thread.
            preallocated = GC.AllocateUninitializedArray<int>(requiredPixels);
            attempts++;
        }

        return new Snapshot(
            frequency,
            detector ?? string.Empty,
            source ?? string.Empty,
            activeMode,
            confidence,
            text,
            argb,
            width,
            height,
            drops,
            level,
            progress,
            error,
            importing,
            running,
            wave ?? [])
        {
            ImageRevision = imageRevision
        };
    }

    private bool AcceptsCallback(Mode mode)
    {
        if (mode == Mode.Auto || (uint)mode >= (uint)ModeCount)
        {
            return false;
        }

        Mode requested = (Mode)Volatile.Read(ref _requested);
        return requested == Mode.Auto || mode == requested;
    }

    private bool HasOutputLocked(int idx) => _hasImage[idx] || _hasMeaningfulText[idx];

    private void EvaluateAutoOnDetectLocked(Mode updatedMode)
    {
        if (updatedMode != _activeMode)
        {
            if (ShouldSwitchLocked(_activeMode, updatedMode))
            {
                SetActiveLocked(updatedMode);
            }
            return;
        }

        // Active mode confidence changed (potentially dropped); check if a stronger candidate now qualifies.
        Mode best = _activeMode;
        int bestTier = -1;
        double bestConf = -1.0;

        for (int i = 1; i < ModeCount; i++)
        {
            Mode candidate = (Mode)i;
            if (candidate == _activeMode || !ShouldSwitchLocked(_activeMode, candidate))
            {
                continue;
            }

            int tier = GetPriorityTier(candidate);
            double conf = ConfidenceLocked(i);
            if (tier > bestTier || (tier == bestTier && conf > bestConf))
            {
                best = candidate;
                bestTier = tier;
                bestConf = conf;
            }
        }

        SetActiveLocked(best);
    }

    private bool ShouldSwitchLocked(Mode current, Mode challenger)
    {
        if (challenger == current || challenger == Mode.Auto || (uint)challenger >= (uint)ModeCount)
        {
            return false;
        }

        int cIdx = (int)challenger;
        if (!HasOutputLocked(cIdx))
        {
            return false;
        }

        if (_sampleTime - _lastOutput[cIdx] > OutputStaleSamples)
        {
            return false;
        }

        double minConf = _minAutoConfidence;
        double cConf = ConfidenceLocked(cIdx);
        if (cConf < minConf)
        {
            return false;
        }

        if (current == Mode.Auto)
        {
            return true;
        }

        int curIdx = (int)current;
        double strongConf = Math.Max(StrongAutoSwitchConfidence, minConf);
        double curConf = ConfidenceLocked(curIdx);
        double curPeak = PeakLocked(curIdx);

        if (_sampleTime - _lastOutput[curIdx] > OutputStaleSamples)
        {
            // An old lock with no recent output must not permanently block a fresh decode.
            return cConf >= strongConf;
        }

        int cTier = GetPriorityTier(challenger);
        int curTier = GetPriorityTier(current);

        if (cTier > curTier)
        {
            // Favor higher-priority protocols (CRC packet > SSTV > RTTY/BPSK/Fax > CW)
            // when backed by actual output and strong confidence.
            return cConf >= strongConf ||
                   (cConf >= minConf && curPeak < strongConf && cConf >= curPeak);
        }

        if (cTier == curTier)
        {
            double incumbentStrength = Math.Max(curConf, curPeak * RetainedPeakFactor);
            return cConf >= strongConf && cConf >= incumbentStrength + SameTierSwitchMargin;
        }

        // Never allow a lower-tier decoder to overwrite an established good higher-tier decode;
        // only recover if the higher-tier lock was marginal and has faded away.
        double lowerRecovery = Math.Max(LowerTierRecoveryConfidence, minConf);
        return curPeak < strongConf &&
               curConf < FadedIncumbentConfidence &&
               cConf >= lowerRecovery &&
               cConf >= curPeak + LowerTierRecoveryMargin;
    }

    private void SetActiveLocked(Mode mode)
    {
        if (mode == _activeMode)
        {
            return;
        }

        int oldIdx = (int)_activeMode;
        if ((uint)oldIdx < (uint)ModeCount)
        {
            // Release the old lock's retained evidence so it cannot keep blocking later candidates.
            _peakOutputConfidence[oldIdx] = 0.0;
            _peakTime[oldIdx] = 0;
        }

        _activeMode = mode;
    }

    private double ConfidenceLocked(int idx)
    {
        double raw = 0.0;
        if (_hasDetection[idx])
        {
            long age = _sampleTime - _detectTime[idx];
            if (age < 0)
            {
                age = 0;
            }

            double factor = age <= OutputHoldSamples
                ? 1.0
                : Math.Pow(0.5, (age - OutputHoldSamples) / DetectionHalfLifeSamples);
            raw = _detection[idx] * factor;
        }

        double adjusted = raw;
        if (raw > 0.0)
        {
            adjusted = Math.Clamp(raw + SpectralAdjustmentLocked((Mode)idx, raw), 0.0, 1.0);
        }

        double output = OutputEvidenceLocked(idx);
        if (adjusted <= 0.0 && output <= 0.0)
        {
            _confidence[idx] = 0.0;
            return 0.0;
        }

        double prior = FamilyPrior((Mode)idx);
        double fused = 0.80 * adjusted + 0.15 * output + 0.05 * prior;
        if (fused > adjusted)
        {
            // Fuse output evidence into marginal detections; keep established high-confidence estimates stable.
            double ceiling = Math.Max(0.80, _minAutoConfidence + 0.20);
            double weight;
            if (adjusted >= ceiling)
            {
                weight = 0.0;
            }
            else if (adjusted <= ceiling - 0.20)
            {
                weight = 1.0;
            }
            else
            {
                weight = (ceiling - adjusted) / 0.20;
            }

            fused = adjusted + (fused - adjusted) * weight;
        }
        else
        {
            // Output evidence must not weaken an existing detection estimate.
            fused = adjusted;
        }

        fused = Math.Clamp(fused, 0.0, 1.0);
        _confidence[idx] = fused;
        return fused;
    }

    private double SpectralAdjustmentLocked(Mode mode, double rawDetection)
    {
        Telemetry? telemetry = _telemetry;
        if (telemetry is null || rawDetection <= 0.0)
        {
            return 0.0;
        }

        int family = GetFamilyIndex(mode);
        if (family < 0 || !telemetry.TryGetFamilyScore(family, out double score))
        {
            return 0.0;
        }

        // Full influence for marginal detections; taper off for already-strong estimates.
        double ceiling = Math.Max(0.85, _minAutoConfidence + 0.15);
        double weight;
        if (rawDetection >= ceiling)
        {
            weight = 0.0;
        }
        else if (rawDetection <= ceiling - 0.20)
        {
            weight = 1.0;
        }
        else
        {
            weight = (ceiling - rawDetection) / 0.20;
        }

        double delta = Math.Clamp((score - 0.5) * 0.25, -0.12, 0.12);
        return delta * weight;
    }

    private double OutputEvidenceLocked(int idx)
    {
        bool hasText = _hasMeaningfulText[idx];
        bool hasImage = _hasImage[idx];
        if (!hasText && !hasImage)
        {
            return 0.0;
        }

        double content = 0.0;
        if (hasText)
        {
            int chars = _meaningfulTextCount[idx];
            content = Math.Min(1.0, 0.5 + chars / 64.0);
        }

        if (hasImage)
        {
            double coverage = 1.0;
            int height = _imageFullHeight[idx];
            if (height > 0)
            {
                int rows = Math.Max(_rowsReceived[idx], _imageMaxY[idx] + 1);
                coverage = Math.Clamp(rows / (double)height, 0.0, 1.0);
            }

            double imageContent = 0.55 + 0.45 * coverage;
            if (imageContent > content)
            {
                content = imageContent;
            }
        }

        long age = _sampleTime - _lastOutput[idx];
        if (age < 0)
        {
            age = 0;
        }

        double freshness = age <= OutputHoldSamples
            ? 1.0
            : Math.Pow(0.5, (age - OutputHoldSamples) / OutputHalfLifeSamples);
        return content * freshness;
    }

    private void UpdatePeakLocked(int idx, double effectiveConfidence)
    {
        double retained = PeakLocked(idx);
        if (effectiveConfidence > retained)
        {
            _peakOutputConfidence[idx] = effectiveConfidence;
            _peakTime[idx] = _sampleTime;
        }
    }

    private double PeakLocked(int idx)
    {
        double peak = _peakOutputConfidence[idx];
        if (peak <= 0.0)
        {
            return 0.0;
        }

        long age = _sampleTime - _peakTime[idx];
        if (age < 0)
        {
            age = 0;
        }

        double factor = age <= OutputHoldSamples
            ? 1.0
            : Math.Pow(0.5, (age - OutputHoldSamples) / OutputHalfLifeSamples);
        return peak * factor;
    }

    private bool WriteLineLocked(
        int idx,
        bool isFax,
        int y,
        int width,
        int height,
        ReadOnlySpan<int> argb,
        out int writtenY)
    {
        writtenY = 0;
        int[] pixels = _pixels[idx];
        bool dimensionsChanged = _imageWidth[idx] != width || _imageFullHeight[idx] != height;
        bool pageStart = y == 0 && (_imageHasPositiveY[idx] || _rowOffset[idx] > 0 || _faxQuickAlignShift[idx] != 0);

        if (isFax)
        {
            if (dimensionsChanged || pageStart)
            {
                int rowCap = NextFaxRowCapacity(InitialFaxRowCapacity, dimensionsChanged ? y : 0, height);
                pixels = GC.AllocateUninitializedArray<int>(width * rowCap);
                _pixels[idx] = pixels;
                _imageWidth[idx] = width;
                _imageFullHeight[idx] = height;
                _imageRowCapacity[idx] = rowCap;
                _imageMaxY[idx] = -1;
                _imageHasPositiveY[idx] = false;
                _rowOffset[idx] = 0;
                _faxQuickAlignShift[idx] = 0;
                _rowsReceived[idx] = 0;
                _imageRevision[idx] = Interlocked.Increment(ref s_imageRevisionCounter);
            }

            int mappedY = y - _rowOffset[idx];
            int maxRemainingHeight = height - _rowOffset[idx];
            if (mappedY < 0 || mappedY >= maxRemainingHeight)
            {
                return false;
            }

            // A correction to an existing row must not mutate any published snapshot.
            if (mappedY <= _imageMaxY[idx])
            {
                _pixels[idx] = pixels = (int[])pixels.Clone();
                _imageRevision[idx] = Interlocked.Increment(ref s_imageRevisionCounter);
            }

            if (mappedY >= _imageRowCapacity[idx])
            {
                int rowCap = NextFaxRowCapacity(_imageRowCapacity[idx], mappedY, maxRemainingHeight);
                int[] grown = GC.AllocateUninitializedArray<int>(width * rowCap);
                int validPixels = (_imageMaxY[idx] + 1) * width;
                if (validPixels > 0)
                {
                    pixels.AsSpan(0, validPixels).CopyTo(grown);
                }

                pixels = grown;
                _pixels[idx] = pixels;
                _imageRowCapacity[idx] = rowCap;
            }

            int prevMaxY = _imageMaxY[idx];
            if (mappedY > prevMaxY)
            {
                if (mappedY > prevMaxY + 1)
                {
                    pixels.AsSpan((prevMaxY + 1) * width, (mappedY - prevMaxY - 1) * width).Fill(OpaqueBlack);
                }

                _imageMaxY[idx] = mappedY;
            }

            int shift = _faxQuickAlignShift[idx];
            if (shift == 0)
            {
                argb.CopyTo(pixels.AsSpan(mappedY * width, width));
            }
            else
            {
                RotateLineLeft(argb, pixels.AsSpan(mappedY * width, width), shift);
            }

            if (mappedY > 0)
            {
                _imageHasPositiveY[idx] = true;
            }

            writtenY = mappedY;
            return true;
        }

        if (dimensionsChanged)
        {
            pixels = GC.AllocateUninitializedArray<int>(width * height);
            pixels.AsSpan().Fill(OpaqueBlack);
            _pixels[idx] = pixels;
            _imageWidth[idx] = width;
            _imageFullHeight[idx] = height;
            _imageRowCapacity[idx] = height;
            _imageMaxY[idx] = height - 1;
            _imageHasPositiveY[idx] = false;
            _rowOffset[idx] = 0;
            _rowsReceived[idx] = 0;
            _imageRevision[idx] = Interlocked.Increment(ref s_imageRevisionCounter);
        }
        else if (pageStart)
        {
            if (pixels.Length != width * height)
            {
                pixels = GC.AllocateUninitializedArray<int>(width * height);
                _pixels[idx] = pixels;
            }

            // Repeated fixed-height frame: clear trailing rows from the prior frame.
            if (height > 1)
            {
                pixels.AsSpan(width, (height - 1) * width).Fill(OpaqueBlack);
            }

            _imageRowCapacity[idx] = height;
            _imageMaxY[idx] = height - 1;
            _imageHasPositiveY[idx] = false;
            _rowOffset[idx] = 0;
            _rowsReceived[idx] = 0;
            _imageRevision[idx] = Interlocked.Increment(ref s_imageRevisionCounter);
        }

        int mapped = y - _rowOffset[idx];
        int effectiveHeight = height - _rowOffset[idx];
        if (mapped < 0 || mapped >= effectiveHeight || pixels.Length < effectiveHeight * width)
        {
            return false;
        }

        argb.CopyTo(pixels.AsSpan(mapped * width, width));
        if (mapped > 0)
        {
            _imageHasPositiveY[idx] = true;
        }

        writtenY = mapped;
        return true;
    }

    private int ImageHeightLocked(int idx, bool isFax) =>
        isFax
            ? Math.Max(0, _imageMaxY[idx] + 1)
            : Math.Max(0, _imageFullHeight[idx] - _rowOffset[idx]);

    private static void RotateLineLeft(ReadOnlySpan<int> source, Span<int> destination, int shift)
    {
        int width = source.Length;
        shift %= width;
        if (shift < 0)
        {
            shift += width;
        }

        if (shift == 0)
        {
            source.CopyTo(destination);
            return;
        }

        source.Slice(shift).CopyTo(destination);
        source.Slice(0, shift).CopyTo(destination.Slice(width - shift));
    }

    private void AppendTextLocked(int idx, ReadOnlySpan<char> incoming)
    {
        int meaningfulIncoming = 0;
        for (int i = 0; i < incoming.Length; i++)
        {
            if (!char.IsWhiteSpace(incoming[i]))
            {
                meaningfulIncoming++;
            }
        }

        if (meaningfulIncoming > 0)
        {
            _hasMeaningfulText[idx] = true;
            int total = _meaningfulTextCount[idx] + Math.Min(meaningfulIncoming, MaxTextChars);
            _meaningfulTextCount[idx] = total > MaxTextChars ? MaxTextChars : total;
        }

        char[] buf = _textRing[idx];

        if (incoming.Length >= MaxTextChars)
        {
            ReadOnlySpan<char> tail = incoming.Slice(incoming.Length - MaxTextChars, MaxTextChars);
            if (char.IsLowSurrogate(tail[0]))
            {
                tail = tail.Slice(1);
            }

            if (buf.Length < MaxTextChars)
            {
                buf = new char[MaxTextChars];
                _textRing[idx] = buf;
            }

            tail.CopyTo(buf);
            _textStart[idx] = 0;
            _textLength[idx] = tail.Length;
            return;
        }

        int currentLen = _textLength[idx];
        int neededCap = Math.Min(MaxTextChars, currentLen + incoming.Length);

        if (buf.Length < neededCap)
        {
            int cap = buf.Length == 0 ? InitialTextCapacity : buf.Length;
            while (cap < neededCap)
            {
                cap *= 2;
            }

            if (cap > MaxTextChars)
            {
                cap = MaxTextChars;
            }

            char[] grown = new char[cap];
            if (currentLen > 0)
            {
                CopyRingToLinear(buf, _textStart[idx], currentLen, grown);
            }

            buf = grown;
            _textRing[idx] = buf;
            _textStart[idx] = 0;
        }

        int start = _textStart[idx];
        int drop = (currentLen + incoming.Length) - MaxTextChars;
        if (drop > 0)
        {
            start = (start + drop) % buf.Length;
            currentLen -= drop;
        }

        int writePos = (start + currentLen) % buf.Length;
        int firstPart = Math.Min(incoming.Length, buf.Length - writePos);
        incoming.Slice(0, firstPart).CopyTo(buf.AsSpan(writePos, firstPart));

        int secondPart = incoming.Length - firstPart;
        if (secondPart > 0)
        {
            incoming.Slice(firstPart, secondPart).CopyTo(buf.AsSpan(0, secondPart));
        }

        currentLen += incoming.Length;

        if (drop > 0 && currentLen > 0 && char.IsLowSurrogate(buf[start]))
        {
            start = (start + 1) % buf.Length;
            currentLen--;
        }

        _textStart[idx] = start;
        _textLength[idx] = currentLen;
    }

    private string GetOrCreateTextLocked(int idx)
    {
        if (!_textDirty[idx])
        {
            return _cachedText[idx];
        }

        int len = _textLength[idx];
        if (len == 0)
        {
            _cachedText[idx] = string.Empty;
            _textDirty[idx] = false;
            return string.Empty;
        }

        char[] buf = _textRing[idx];
        int start = _textStart[idx];
        string materialized;

        if (start + len <= buf.Length)
        {
            materialized = new string(buf, start, len);
        }
        else
        {
            int firstLen = buf.Length - start;
            materialized = string.Create(len, (buf, start, firstLen), static (dst, state) =>
            {
                state.buf.AsSpan(state.start, state.firstLen).CopyTo(dst);
                state.buf.AsSpan(0, dst.Length - state.firstLen).CopyTo(dst.Slice(state.firstLen));
            });
        }

        _cachedText[idx] = materialized;
        _textDirty[idx] = false;
        return materialized;
    }

    private static void CopyRingToLinear(char[] ring, int start, int length, Span<char> destination)
    {
        int firstLen = Math.Min(length, ring.Length - start);
        ring.AsSpan(start, firstLen).CopyTo(destination);
        int secondLen = length - firstLen;
        if (secondLen > 0)
        {
            ring.AsSpan(0, secondLen).CopyTo(destination.Slice(firstLen));
        }
    }

    private static int NextFaxRowCapacity(int currentCap, int y, int maxHeight)
    {
        int cap = Math.Max(currentCap, InitialFaxRowCapacity);
        while (cap <= y && cap < maxHeight)
        {
            cap = cap > maxHeight / 2 ? maxHeight : cap * 2;
        }

        return Math.Min(cap, maxHeight);
    }

    private static bool IsFax(Mode mode) =>
        mode is Mode.Fax60 or Mode.Fax90 or Mode.Fax120 or Mode.Fax240;

    private static bool MatchesImageMode(Mode requestedMode, Mode activeMode)
    {
        if (activeMode == Mode.Auto)
        {
            return false;
        }

        return requestedMode switch
        {
            Mode.Auto => true,
            Mode.FaxAuto => IsFax(activeMode),
            Mode.SstvAuto => activeMode is >= Mode.Martin1 and <= Mode.PD290,
            _ => activeMode == requestedMode
        };
    }

    // Priority hierarchy: CRC packet (4) > SSTV / NAVTEX (3) > RTTY / BPSK / Fax (2) > CW (1).
    private static int GetPriorityTier(Mode mode) => mode switch
    {
        Mode.Ax25 => 4,

        Mode.Martin1 or Mode.Martin2 or
        Mode.Scottie1 or Mode.Scottie2 or Mode.ScottieDx or
        Mode.Robot36 or Mode.Robot72 or
        Mode.PD50 or Mode.PD90 or Mode.PD120 or Mode.PD160 or
        Mode.PD180 or Mode.PD240 or Mode.PD290 or
        Mode.Navtex => 3,

        Mode.Rtty45 or Mode.Rtty50 or Mode.Rtty75 or
        Mode.Bpsk31 or Mode.Bpsk63 or Mode.Bpsk125 or Mode.Bpsk250 or
        Mode.Fax60 or Mode.Fax90 or Mode.Fax120 or Mode.Fax240 or
        Mode.Dtmf or Mode.LiveDigitalTv => 2,

        Mode.CW => 1,
        _ => 0
    };

    // Matches the classifier family order: SSTV, WEFAX, CW, RTTY, BPSK, AX25, DTMF.
    // NAVTEX shares the RTTY 170 Hz FSK spectral family hint; BPSK125/250 share BPSK.
    private static int GetFamilyIndex(Mode mode)
    {
        if (mode is >= Mode.Martin1 and <= Mode.PD290) return 0;
        if (mode is >= Mode.Fax60 and <= Mode.Fax240) return 1;
        if (mode == Mode.CW) return 2;
        if (mode is >= Mode.Rtty45 and <= Mode.Rtty75 || mode == Mode.Navtex) return 3;
        if (mode is >= Mode.Bpsk31 and <= Mode.Bpsk250) return 4;
        if (mode == Mode.Ax25) return 5;
        if (mode == Mode.Dtmf) return 6;
        return -1;
    }

    private static double FamilyPrior(Mode mode) => GetFamilyIndex(mode) switch
    {
        0 => 0.55,
        1 => 0.50,
        2 => 0.45,
        3 => 0.55,
        4 => 0.55,
        5 => 0.65,
        6 => 0.50,
        _ => 0.50
    };

    private static int ComputeModeCount()
    {
        int max = 0;
        foreach (Mode m in Enum.GetValues<Mode>())
        {
            if ((int)m > max)
            {
                max = (int)m;
            }
        }

        return max + 1;
    }
}
