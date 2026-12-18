namespace SuperDecoder;

/// <summary>
/// Streaming anti-alias / anti-imaging audio sample-rate converter delivering mono 12,000 Hz
/// float samples to an <see cref="IDecoder"/> across arbitrary input block boundaries.
/// </summary>
/// <remarks>
/// <para><b>Audio Resampling Conventions:</b></para>
/// <list type="bullet">
///   <item><description>Output contract: mono 12,000 Hz (<see cref="TargetSampleRate"/>), nominally normalized to [-1.0, +1.0].</description></item>
///   <item><description>Supported input rates: optimized for 8,000 Hz to 384,000 Hz audio and up to 2.4+ MS/s demodulated streams (accepts <see cref="MinSampleRate"/>..<see cref="MaxSampleRate"/> Hz).</description></item>
///   <item><description>High rates (&gt;= 44 kHz) cascade through linear-phase 2:1 half-band FIR decimation stages (&gt;100 dB alias rejection into the 6 kHz passband) before a Kaiser-windowed polyphase sinc stage (&gt;85 dB stopband attenuation at min(F_in, 12,000) / 2).</description></item>
///   <item><description>Standard audio/SDR rates use drift-free exact rational integer-phase stepping; non-standard rates use 512-phase linearly interpolated polyphase kernels.</description></item>
///   <item><description>Non-finite input values (NaN, +Infinity, -Infinity) are sanitized to 0.0f so downstream decoders are never poisoned.</description></item>
///   <item><description><see cref="Flush"/> drains all internal causal FIR delay lines (preserving final symbols/lines at end-of-stream), resets converter state, and invokes <see cref="IDecoder.Flush"/>.</description></item>
/// </list>
/// </remarks>
internal sealed class AudioConverter(int sampleRate, IDecoder target)
{
    public const int TargetSampleRate = ResamplerPlan.TargetRate;
    public const int MinSampleRate = 500;
    public const int MaxSampleRate = 20_000_000;

    private readonly IDecoder _target = target ?? throw new ArgumentNullException(nameof(target));
    private readonly ResamplerPipeline _pipeline = new(ResamplerPlan.ForRate(ValidateSampleRate(sampleRate)));
    private readonly float[] _outBuf = sampleRate == TargetSampleRate ? [0f] : new float[ResamplerPipeline.OutputBufferRequired];
    private float[]? _sanitizeBuf;

    /// <summary>
    /// Converts an arbitrarily sized block of mono samples at the configured input sample rate
    /// and pushes resulting 12,000 Hz mono blocks to the target decoder.
    /// </summary>
    public void Push(ReadOnlySpan<float> mono)
    {
        if (mono.IsEmpty)
        {
            return;
        }

        if (_pipeline.IsPassthrough)
        {
            PushPassthrough(mono);
            return;
        }

        int maxChunk = _pipeline.MaxInputChunk;
        int offset = 0;
        while (offset < mono.Length)
        {
            int take = Math.Min(maxChunk, mono.Length - offset);
            int produced = _pipeline.ProcessChunk(mono.Slice(offset, take), _outBuf);
            if (produced > 0)
            {
                _target.Push(_outBuf.AsSpan(0, produced));
            }

            offset += take;
        }
    }

    /// <summary>
    /// Flushes remaining filter group-delay samples to the target decoder, resets internal filter state,
    /// and calls <see cref="IDecoder.Flush"/>.
    /// </summary>
    public void Flush()
    {
        if (!_pipeline.IsPassthrough)
        {
            int produced = _pipeline.Flush(_outBuf);
            if (produced > 0)
            {
                _target.Push(_outBuf.AsSpan(0, produced));
            }
        }

        _target.Flush();
    }

    private void PushPassthrough(ReadOnlySpan<float> mono)
    {
        if (DspMath.AllFinite(mono))
        {
            _target.Push(mono);
            return;
        }

        float[] scratch = _sanitizeBuf ??= new float[ResamplerPipeline.OutputBufferRequired];
        int offset = 0;
        while (offset < mono.Length)
        {
            int take = Math.Min(scratch.Length, mono.Length - offset);
            Span<float> dst = scratch.AsSpan(0, take);
            DspMath.SanitizeCopy(mono.Slice(offset, take), dst);
            _target.Push(dst);
            offset += take;
        }
    }

    private static int ValidateSampleRate(int sampleRate)
    {
        if (sampleRate < MinSampleRate || sampleRate > MaxSampleRate)
        {
            throw new ArgumentOutOfRangeException(
                nameof(sampleRate),
                sampleRate,
                $"Sample rate must be between {MinSampleRate} and {MaxSampleRate} Hz.");
        }

        return sampleRate;
    }
}
