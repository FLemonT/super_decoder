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

    private static readonly int ModeCount = ComputeModeCount();

    private readonly object _gate = new();
    private readonly Mode _requested;
    private Mode _activeMode;

    // Flat per-mode candidate storage indexed by (int)Mode to avoid extra types and allocations.
    private readonly double[] _confidence = new double[ModeCount];
    private readonly double[] _peakOutputConfidence = new double[ModeCount];
    private readonly long[] _lastOutput = new long[ModeCount];
    private long _sampleTime;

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

    public Results(Mode requested)
    {
        if (!Enum.IsDefined(requested))
        {
            throw new ArgumentOutOfRangeException(nameof(requested));
        }

        _requested = requested;
        _activeMode = requested;

        Array.Fill(_textRing, Array.Empty<char>());
        Array.Fill(_cachedText, string.Empty);
        Array.Fill(_pixels, Array.Empty<int>());
        Array.Fill(_cachedArgb, Array.Empty<int>());
        Array.Fill(_imageMaxY, -1);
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
            _confidence[idx] = clamped;
            if (HasOutputLocked(idx) && clamped > _peakOutputConfidence[idx])
            {
                _peakOutputConfidence[idx] = clamped;
            }

            if (_requested == Mode.Auto)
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
            WriteLineLocked(idx, isFax, y, width, height, argb);
            _rowsReceived[idx] = y + 1;
            _hasImage[idx] = true;
            _lastOutput[idx] = _sampleTime;
            _imageDirty[idx] = true;
            _cachedArgb[idx] = [];

            if (_confidence[idx] > _peakOutputConfidence[idx])
            {
                _peakOutputConfidence[idx] = _confidence[idx];
            }

            if (_requested == Mode.Auto && ShouldSwitchLocked(_activeMode, mode))
            {
                _activeMode = mode;
            }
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
                if (_confidence[idx] > _peakOutputConfidence[idx])
                {
                    _peakOutputConfidence[idx] = _confidence[idx];
                }

                if (_requested == Mode.Auto && ShouldSwitchLocked(_activeMode, mode))
                {
                    _activeMode = mode;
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
                    break;
                }

                int idx = (int)activeMode;
                confidence = _confidence[idx];
                if (source == "SDR#" && _imageFullHeight[idx] > 0)
                    progress = _rowsReceived[idx] / (double)_imageFullHeight[idx];
                text = GetOrCreateTextLocked(idx);

                if (!_hasImage[idx])
                {
                    argb = null;
                    width = 0;
                    height = 0;
                    break;
                }

                if (!_imageDirty[idx] && _cachedArgb[idx].Length > 0)
                {
                    argb = _cachedArgb[idx];
                    width = _cachedWidth[idx];
                    height = _cachedHeight[idx];
                    break;
                }

                width = _imageWidth[idx];
                height = _imageMaxY[idx] + 1;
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
            wave ?? []);
    }

    private bool AcceptsCallback(Mode mode)
    {
        if (mode == Mode.Auto || (uint)mode >= (uint)ModeCount)
        {
            return false;
        }

        return _requested == Mode.Auto || mode == _requested;
    }

    private bool HasOutputLocked(int idx) => _hasImage[idx] || _hasMeaningfulText[idx];

    private void EvaluateAutoOnDetectLocked(Mode updatedMode)
    {
        if (updatedMode != _activeMode)
        {
            if (ShouldSwitchLocked(_activeMode, updatedMode))
            {
                _activeMode = updatedMode;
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
            double conf = _confidence[i];
            if (tier > bestTier || (tier == bestTier && conf > bestConf))
            {
                best = candidate;
                bestTier = tier;
                bestConf = conf;
            }
        }

        _activeMode = best;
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

        double cConf = _confidence[cIdx];
        if (current == Mode.Auto)
        {
            return cConf >= MinAutoLockConfidence;
        }

        int curIdx = (int)current;
        if (_sampleTime - _lastOutput[cIdx] > 6 * 12000) return false;
        if (_sampleTime - _lastOutput[curIdx] > 6 * 12000 && _lastOutput[cIdx] == _sampleTime)
            return cConf >= StrongAutoSwitchConfidence;
        double curConf = _confidence[curIdx];
        double curPeak = _peakOutputConfidence[curIdx];
        int cTier = GetPriorityTier(challenger);
        int curTier = GetPriorityTier(current);

        if (cTier > curTier)
        {
            // Favor higher-priority protocols (CRC packet > SSTV > RTTY/BPSK/Fax > CW)
            // when backed by actual output and strong confidence.
            return cConf >= StrongAutoSwitchConfidence ||
                   (cConf >= MinAutoLockConfidence && curPeak < StrongAutoSwitchConfidence && cConf >= curPeak);
        }

        if (cTier == curTier)
        {
            double incumbentStrength = Math.Max(curConf, curPeak * RetainedPeakFactor);
            return cConf >= StrongAutoSwitchConfidence && cConf >= incumbentStrength + SameTierSwitchMargin;
        }

        // Never allow a lower-tier decoder to overwrite an established good higher-tier decode;
        // only recover if the higher-tier lock was marginal and has faded away.
        return curPeak < StrongAutoSwitchConfidence &&
               curConf < FadedIncumbentConfidence &&
               cConf >= LowerTierRecoveryConfidence &&
               cConf >= curPeak + LowerTierRecoveryMargin;
    }

    private void WriteLineLocked(int idx, bool isFax, int y, int width, int height, ReadOnlySpan<int> argb)
    {
        int[] pixels = _pixels[idx];
        bool dimensionsChanged = pixels.Length == 0 || _imageWidth[idx] != width || _imageFullHeight[idx] != height;

        if (isFax)
        {
            if (dimensionsChanged || (y == 0 && _imageHasPositiveY[idx]))
            {
                int rowCap = NextFaxRowCapacity(InitialFaxRowCapacity, y, height);
                pixels = new int[width * rowCap];
                _pixels[idx] = pixels;
                _imageWidth[idx] = width;
                _imageFullHeight[idx] = height;
                _imageRowCapacity[idx] = rowCap;
                _imageMaxY[idx] = -1;
                _imageHasPositiveY[idx] = false;
            }
            else
            {
                // A correction to an existing row must not mutate any published snapshot.
                if (y <= _imageMaxY[idx])
                {
                    _pixels[idx] = pixels = (int[])pixels.Clone();
                }

                if (y >= _imageRowCapacity[idx])
                {
                    int rowCap = NextFaxRowCapacity(_imageRowCapacity[idx], y, height);
                    int[] grown = new int[width * rowCap];
                    int validPixels = (_imageMaxY[idx] + 1) * width;
                    if (validPixels > 0)
                    {
                        pixels.AsSpan(0, validPixels).CopyTo(grown);
                    }

                    pixels = grown;
                    _pixels[idx] = pixels;
                    _imageRowCapacity[idx] = rowCap;
                }
            }

            int prevMaxY = _imageMaxY[idx];
            if (y > prevMaxY)
            {
                if (y > prevMaxY + 1)
                {
                    pixels.AsSpan((prevMaxY + 1) * width, (y - prevMaxY - 1) * width).Fill(OpaqueBlack);
                }

                _imageMaxY[idx] = y;
            }
        }
        else
        {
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
            }
            else if (y == 0 && _imageHasPositiveY[idx])
            {
                // Repeated fixed-height frame: clear trailing rows from the prior frame.
                if (height > 1)
                {
                    pixels.AsSpan(width, (height - 1) * width).Fill(OpaqueBlack);
                }

                _imageHasPositiveY[idx] = false;
            }
        }

        argb.CopyTo(pixels.AsSpan(y * width, width));
        if (y > 0)
        {
            _imageHasPositiveY[idx] = true;
        }
    }

    private void AppendTextLocked(int idx, ReadOnlySpan<char> incoming)
    {
        if (!_hasMeaningfulText[idx])
        {
            for (int i = 0; i < incoming.Length; i++)
            {
                if (!char.IsWhiteSpace(incoming[i]))
                {
                    _hasMeaningfulText[idx] = true;
                    break;
                }
            }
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
            cap *= 2;
        }

        return Math.Min(cap, maxHeight);
    }

    private static bool IsFax(Mode mode) =>
        mode is Mode.Fax60 or Mode.Fax90 or Mode.Fax120 or Mode.Fax240;

    // Priority hierarchy: CRC packet (4) > SSTV (3) > RTTY / BPSK / Fax (2) > CW (1).
    private static int GetPriorityTier(Mode mode) => mode switch
    {
        Mode.Ax25 => 4,

        Mode.Martin1 or Mode.Martin2 or
        Mode.Scottie1 or Mode.Scottie2 or Mode.ScottieDx or
        Mode.Robot36 or Mode.Robot72 or
        Mode.PD50 or Mode.PD90 or Mode.PD120 or Mode.PD160 or
        Mode.PD180 or Mode.PD240 or Mode.PD290 => 3,

        Mode.Rtty45 or Mode.Rtty50 or Mode.Rtty75 or
        Mode.Bpsk31 or Mode.Bpsk63 or
        Mode.Fax60 or Mode.Fax90 or Mode.Fax120 or Mode.Fax240 or
        Mode.Dtmf or Mode.LiveDigitalTv => 2,

        Mode.CW => 1,
        _ => 0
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
