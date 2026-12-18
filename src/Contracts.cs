namespace SuperDecoder;

public enum Mode
{
    Auto, Martin1, Martin2, Scottie1, Scottie2, ScottieDx, Robot36, Robot72,
    PD50, PD90, PD120, PD160, PD180, PD240, PD290,
    Fax60, Fax90, Fax120, Fax240,
    CW, Rtty45, Rtty50, Rtty75, Bpsk31, Bpsk63, Ax25, LiveDigitalTv, Dtmf
}
public enum Quality { Eco, Balanced, Detail }
public interface ISink
{
    // confidence 0..1, updated when useful evidence changes. Lines are opaque ARGB, copied immediately.
    void Detect(Mode mode, double confidence);
    void Line(Mode mode, int y, int height, ReadOnlySpan<int> argb);
    void Text(Mode mode, string text);
}
public interface IDecoder
{
    // Mono 12000 Hz, arbitrary block boundaries. Instances are owned by one worker and discarded on reset.
    void Push(ReadOnlySpan<float> samples);
    void Flush();
}
