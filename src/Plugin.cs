using SDRSharp.Common;
using SDRSharp.Radio;

namespace SuperDecoder;

public sealed class SuperDecoderPlugin : ISharpPlugin, ICanLazyLoadGui
{
    private ISharpControl? host;
    private DecoderPanel? panel;
    private Receiver? receiver;
    private AudioTap? tap;
    public string DisplayName => "Super Decoder";

    public void Initialize(ISharpControl control) => host = control;

    public void LoadGui()
    {
        if (panel != null) return;
        var control = host!;
        receiver = new Receiver(() => (control.Frequency, control.DetectorType.ToString()));
        tap = new AudioTap(receiver);
        try
        {
            panel = new DecoderPanel(receiver);
            control.RegisterStreamHook(tap, Enum.Parse<ProcessorType>("FilteredAudioOutput"));
        }
        catch
        {
            tap = null;
            Close();
            throw;
        }
    }

    public UserControl Gui { get { LoadGui(); return panel!; } }

    public void Close()
    {
        if (tap != null)
        {
            tap.Enabled = false;
            host!.UnregisterStreamHook(tap);
            tap = null;
        }
        panel?.Dispose();
        receiver?.Dispose();
        panel = null;
        receiver = null;
        host = null;
    }
}

internal sealed class AudioTap(Receiver receiver) : IRealProcessor
{
    private int rate;
    private volatile bool enabled = true;
    public double SampleRate { set => rate = value is >= 8000 and <= 384000 ? (int)Math.Round(value) : 0; }
    public bool Enabled { get => enabled; set => enabled = value; }
    public unsafe void Process(float* buffer, int length)
    {
        if (buffer != null && length >= 2 && rate != 0)
            receiver.Offer(new ReadOnlySpan<float>(buffer, length & ~1), rate);
    }
}
