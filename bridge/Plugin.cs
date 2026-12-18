using SDRSharp.Common;
using SDRSharp.Radio;

namespace SuperDecoder;

// Thin SDR# plug-in: lazily creates the bridge panel and exposes filtered audio to the local app.
public sealed class SuperDecoderConnectorPlugin : ISharpPlugin, ICanLazyLoadGui
{
    private ISharpControl? host;
    private BridgeServer? bridge;
    private BridgePanel? panel;
    private AudioTap? tap;
    private bool registered;

    public string DisplayName => "Super Decoder Connector";

    public void Initialize(ISharpControl control) => host = control;

    public void LoadGui()
    {
        if (panel != null) return;
        var control = host ?? throw new InvalidOperationException("Super Decoder Connector is not initialized.");
        try
        {
            var server = new BridgeServer();
            bridge = server;
            var (frequency, detector) = ReadTuning();
            server.SetTuning(frequency, detector);
            tap = new AudioTap(server);
            panel = new BridgePanel(server, ReadTuning);
            control.RegisterStreamHook(tap, Enum.Parse<ProcessorType>("FilteredAudioOutput"));
            registered = true;

            // First lazy load opens the app unless a client is already attached.
            if (!server.Connected)
                panel.LaunchApp();
        }
        catch
        {
            Close();
            throw;
        }
    }

    private (long Frequency, string Detector) ReadTuning()
    {
        var control = host;
        if (control == null) return (0, string.Empty);
        long frequency = control.Frequency < 0 ? 0 : control.Frequency;
        return (frequency, control.DetectorType.ToString());
    }

    public UserControl Gui
    {
        get
        {
            LoadGui();
            return panel!;
        }
    }

    public void Close()
    {
        var control = host;
        var hook = tap;
        var gui = panel;
        var server = bridge;
        bool wasRegistered = registered;
        host = null;
        bridge = null;
        panel = null;
        tap = null;
        registered = false;

        if (hook != null)
        {
            hook.Enabled = false;
            if (wasRegistered && control != null)
            {
                try { control.UnregisterStreamHook(hook); } catch { }
            }
        }
        if (gui != null)
        {
            try { gui.Dispose(); } catch { }
        }
        if (server != null)
        {
            try { server.Dispose(); } catch { }
        }
    }
}

internal sealed class AudioTap(BridgeServer server) : IRealProcessor
{
    private volatile int rate;
    private volatile bool enabled = true;

    public double SampleRate
    {
        set => rate = double.IsFinite(value) && value is >= 8000 and <= 384000 ? (int)Math.Round(value) : 0;
    }

    public bool Enabled { get => enabled; set => enabled = value; }

    public unsafe void Process(float* buffer, int length)
    {
        int currentRate = rate;
        if (enabled && buffer != null && length >= 2 && currentRate != 0)
            server.Offer(new ReadOnlySpan<float>(buffer, length & ~1), currentRate);
    }
}
