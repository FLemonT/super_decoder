namespace SuperDecoder;
public enum CardFormat { Html, HtmlWithAudio, Png }
public enum CardTemplate { Studio, Midnight, Field, Blueprint, Washi, Copper }
public enum InputKind { Wav, Pcm16, Float32, IQ16Fm, IQFloatFm, IQ8Fm, IQ16Usb, IQ16Lsb }
// Only Argb[0..Width*Height] is part of this snapshot. Treat it as read-only.
public sealed record Snapshot(long Frequency, string Detector, string Source, Mode Mode, double Confidence, string Text, int[]? Argb, int Width, int Height, long Drops, double Level, double Progress, string? Error, bool Importing, bool Running, float[] Wave)
{
    internal AudioClip? Audio { get; init; }
    public long ImageRevision { get; init; }
    public bool Provisional { get; init; }
    public bool CanSave =>
        (ModeRules.IsImageCardMode(Mode) && HasValidImage) ||
        (ModeRules.IsTextCardMode(Mode) && !string.IsNullOrWhiteSpace(Text));

    internal bool HasValidImage =>
        Argb is not null && Width > 0 && Height > 0 && Argb.LongLength >= (long)Width * Height;
}
public interface IReceiver
{
    Snapshot Read();
    void SetOptions(Mode mode, Quality quality);
    bool LockMode(Mode mode) => false;
    void Start();
    void Pause();
    void Reset();
    void Import(string path, InputKind kind, int sampleRate);
    void CancelImport();
    string Save(Snapshot snapshot, string notes, CardFormat format, CardTemplate template);
    string CardDirectory { get; }
    int QuickCrop(int topRow) => 0;
    int QuickAlign() => -1;
}
