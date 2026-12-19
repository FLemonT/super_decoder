namespace SuperDecoder;

// Manages a separate provisional image decoder for immediate visual feedback in FaxAuto,
// SstvAuto, and fixed SSTV modes. Keeps unconfirmed fallback lines isolated from the primary
// Results so primary sync/buffer replay stays clean, and retires the fallback only once
// the primary Results confirms an available image for the requested mode.
internal sealed class ImageAcquisition
{
    private readonly Results _primaryResults;
    private readonly ISink _primarySink;
    private volatile Results? _fallbackResults;
    private IDecoder? _fallbackDecoder;
    private volatile bool _hasFallbackLine;
    private volatile bool _retired;

    public ImageAcquisition(Mode requestedMode, Quality quality, Results primaryResults, Tuning tuning)
    {
        ArgumentNullException.ThrowIfNull(primaryResults);
        ArgumentNullException.ThrowIfNull(tuning);

        Mode fallbackMode = requestedMode switch
        {
            Mode.FaxAuto => Mode.Fax120,
            Mode.SstvAuto => Mode.Martin1,
            >= Mode.Martin1 and <= Mode.PD290 => requestedMode,
            _ => throw new ArgumentOutOfRangeException(nameof(requestedMode))
        };

        _primaryResults = primaryResults;
        _primarySink = new PrimaryLineProxy(this, requestedMode, primaryResults);

        var fallbackResults = new Results(fallbackMode);
        fallbackResults.Configure(tuning, null);
        _fallbackResults = fallbackResults;

        var fallbackSink = new FallbackLineProxy(this, fallbackMode, fallbackResults);
        _fallbackDecoder = requestedMode == Mode.FaxAuto
            ? new FaxDecoder(Mode.Fax120, quality, fallbackSink, tuning, null)
            : new SstvDecoder(fallbackMode, quality, fallbackSink, tuning, null, freeRun: true);
    }

    internal static bool Supports(Mode mode) =>
        mode is Mode.FaxAuto or Mode.SstvAuto or (>= Mode.Martin1 and <= Mode.PD290);

    public ISink PrimarySink => _primarySink;

    public bool IsProvisional => !_retired && _hasFallbackLine;

    public Results DisplayResults
    {
        get
        {
            if (!_retired && _hasFallbackLine)
            {
                Results? fallback = _fallbackResults;
                if (fallback is not null && !_retired)
                {
                    return fallback;
                }
            }

            return _primaryResults;
        }
    }

    public void PushFallback(ReadOnlySpan<float> samples)
    {
        if (_retired || samples.IsEmpty)
        {
            return;
        }

        IDecoder? decoder = _fallbackDecoder;
        Results? fallback = _fallbackResults;
        if (decoder is null || fallback is null)
        {
            return;
        }

        fallback.Advance(samples.Length);
        decoder.Push(samples);
    }

    public void FlushFallback()
    {
        if (_retired)
        {
            return;
        }

        _fallbackDecoder?.Flush();
    }

    internal void Retire()
    {
        if (_retired)
        {
            return;
        }

        _retired = true;
        _fallbackDecoder = null;
        _fallbackResults = null;
    }

    private sealed class PrimaryLineProxy(ImageAcquisition owner, Mode requestedMode, Results target) : ISink
    {
        public void Detect(Mode mode, double confidence)
        {
            target.Detect(mode, confidence);
            TryRetire();
        }

        public void Line(Mode mode, int y, int height, ReadOnlySpan<int> argb)
        {
            target.Line(mode, y, height, argb);
            TryRetire();
        }

        public void Text(Mode mode, string text) => target.Text(mode, text);

        private void TryRetire()
        {
            if (!owner._retired && target.HasImageFor(requestedMode))
            {
                owner.Retire();
            }
        }
    }

    private sealed class FallbackLineProxy(ImageAcquisition owner, Mode expectedMode, Results target) : ISink
    {
        public void Detect(Mode mode, double confidence)
        {
            if (!owner._retired)
            {
                target.Detect(mode, confidence);
            }
        }

        public void Line(Mode mode, int y, int height, ReadOnlySpan<int> argb)
        {
            if (owner._retired)
            {
                return;
            }

            target.Line(mode, y, height, argb);
            if (!owner._hasFallbackLine && target.HasImageFor(expectedMode))
            {
                owner._hasFallbackLine = true;
            }
        }

        public void Text(Mode mode, string text)
        {
            if (!owner._retired)
            {
                target.Text(mode, text);
            }
        }
    }
}
