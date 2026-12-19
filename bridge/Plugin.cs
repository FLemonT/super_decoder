using SDRSharp.Common;
using SDRSharp.Radio;

namespace SuperDecoder;

// Thin SDR# plug-in: lazily creates the bridge panel and exposes filtered audio plus on-demand wideband RawIQ.
public sealed class SuperDecoderConnectorPlugin : ISharpPlugin, ICanLazyLoadGui
{
    private ISharpControl? host;
    private BridgeServer? bridge;
    private BridgeServer? tvBridge;
    private BridgePanel? panel;
    private AudioTap? tap;
    private IqTap? tvTap;
    private bool registered;
    private bool tvRegistered;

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
            control.RegisterStreamHook(tap, Enum.Parse<ProcessorType>("FilteredAudioOutput"));
            registered = true;

            TryRegisterTvHook(control);

            panel = new BridgePanel(
                server,
                ReadTuning,
                tvBridge,
                ReadCenterFrequency,
                () => tvTap?.RateUnsupported == true);

            // First lazy load opens the app unless a client is already attached.
            if (!server.Connected && tvBridge?.Connected != true)
                panel.LaunchApp();
        }
        catch
        {
            Close();
            throw;
        }
    }

    private void TryRegisterTvHook(ISharpControl control)
    {
        BridgeServer? wideband = null;
        try
        {
            ProcessorType rawIqType = Enum.Parse<ProcessorType>("RawIQ");
            wideband = new BridgeServer(widebandTv: true);
            wideband.SetTuning(ReadCenterFrequency(), BridgeProtocol.TvDetector);
            var iqHook = new IqTap(wideband);
            control.RegisterStreamHook(iqHook, rawIqType);
            tvBridge = wideband;
            tvTap = iqHook;
            tvRegistered = true;
        }
        catch
        {
            // Host may not expose RawIQ; keep normal audio bridge operational.
            try { wideband?.Dispose(); } catch { }
            tvBridge = null;
            tvTap = null;
            tvRegistered = false;
        }
    }

    private (long Frequency, string Detector) ReadTuning()
    {
        var control = host;
        if (control == null) return (0, string.Empty);
        long frequency = control.Frequency < 0 ? 0 : control.Frequency;
        return (frequency, control.DetectorType.ToString());
    }

    private long ReadCenterFrequency()
    {
        var control = host;
        if (control == null) return 0;
        try
        {
            long center = control.CenterFrequency;
            return center < 0 ? 0 : center;
        }
        catch
        {
            return 0;
        }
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
        var tvHook = tvTap;
        var gui = panel;
        var server = bridge;
        var wideband = tvBridge;
        bool wasRegistered = registered;
        bool wasTvRegistered = tvRegistered;
        host = null;
        bridge = null;
        tvBridge = null;
        panel = null;
        tap = null;
        tvTap = null;
        registered = false;
        tvRegistered = false;

        if (hook != null)
        {
            hook.Enabled = false;
            if (wasRegistered && control != null)
            {
                try { control.UnregisterStreamHook(hook); } catch { }
            }
        }
        if (tvHook != null)
        {
            tvHook.Enabled = false;
            if (wasTvRegistered && control != null)
            {
                try { control.UnregisterStreamHook(tvHook); } catch { }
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
        if (wideband != null)
        {
            try { wideband.Dispose(); } catch { }
        }
    }
}

internal sealed class AudioTap(BridgeServer server) : IRealProcessor
{
    private volatile int rate;
    private volatile bool enabled = true;

    public double SampleRate
    {
        set => rate = double.IsFinite(value) && value is >= BridgeProtocol.MinRate and <= BridgeProtocol.MaxRate
            ? (int)Math.Round(value)
            : 0;
    }

    public bool Enabled { get => enabled; set => enabled = value; }

    public unsafe void Process(float* buffer, int length)
    {
        if (!enabled || buffer == null || length < 2 || !server.Accepting) return;
        int currentRate = rate;
        if (currentRate == 0) return;

        int samples = length;
        if (samples > BridgeServer.AudioMaxCallbackSamples)
        {
            samples = BridgeServer.AudioMaxCallbackSamples;
            server.RecordDrop();
        }
        server.Offer(new ReadOnlySpan<float>(buffer, samples & ~1), currentRate);
    }
}

internal sealed class IqTap(BridgeServer server) : IIQProcessor
{
    private volatile int rate;
    private double rawRate;
    private volatile bool enabled = true;

    public double SampleRate
    {
        set
        {
            Volatile.Write(ref rawRate, double.IsFinite(value) && value > 0 ? value : 0);
            rate = double.IsFinite(value) && value is >= BridgeProtocol.TvMinRate and <= BridgeProtocol.TvMaxRate
                ? (int)Math.Round(value)
                : 0;
        }
    }

    public bool Enabled { get => enabled; set => enabled = value; }

    internal bool RateUnsupported => Volatile.Read(ref rawRate) > 0 && rate == 0;

    public unsafe void Process(Complex* buffer, int length)
    {
        if (!enabled || buffer == null || length <= 0 || !server.Accepting) return;
        int currentRate = rate;
        if (currentRate == 0) return;

        int frames = length;
        if (frames > BridgeServer.TvMaxCallbackFrames)
        {
            frames = BridgeServer.TvMaxCallbackFrames;
            server.RecordDrop();
        }
        server.Offer(new ReadOnlySpan<float>((float*)buffer, frames * 2), currentRate);
    }
}
