namespace SuperDecoder;

public enum Mode
{
    Auto, Martin1, Martin2, Scottie1, Scottie2, ScottieDx, Robot36, Robot72,
    PD50, PD90, PD120, PD160, PD180, PD240, PD290,
    Fax60, Fax90, Fax120, Fax240,
    CW, Rtty45, Rtty50, Rtty75, Bpsk31, Bpsk63, Bpsk125, Bpsk250, Navtex, Ax25, LiveDigitalTv, Dtmf,
    SstvAuto, FaxAuto, RttyAuto, BpskAuto, Ft8, Ft4, AnalogTv, Tv625, Tv525
}
public static class ModeRules
{
    public static bool IsTv(Mode mode) => mode is Mode.AnalogTv or Mode.Tv625 or Mode.Tv525;

    public static bool IsFamily(Mode mode) => mode is Mode.SstvAuto or Mode.FaxAuto or Mode.RttyAuto or Mode.BpskAuto;

    public static bool IsCardMode(Mode mode) => IsImageCardMode(mode) || IsTextCardMode(mode);

    public static Mode ForResults(Mode mode) => IsFamily(mode) ? Mode.Auto : mode;

    internal static bool IsImageCardMode(Mode mode) => mode is
        Mode.Martin1 or Mode.Martin2 or Mode.Scottie1 or Mode.Scottie2 or Mode.ScottieDx or
        Mode.Robot36 or Mode.Robot72 or
        Mode.PD50 or Mode.PD90 or Mode.PD120 or Mode.PD160 or Mode.PD180 or Mode.PD240 or Mode.PD290 or
        Mode.Fax60 or Mode.Fax90 or Mode.Fax120 or Mode.Fax240;

    internal static bool IsTextCardMode(Mode mode) => mode is
        Mode.CW or Mode.Rtty45 or Mode.Rtty50 or Mode.Rtty75 or
        Mode.Bpsk31 or Mode.Bpsk63 or Mode.Bpsk125 or Mode.Bpsk250 or
        Mode.Navtex or Mode.Ax25 or Mode.Dtmf;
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
