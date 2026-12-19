using System.IO.Pipes;
using System.Runtime.InteropServices;

namespace SuperDecoder;

// App-facing receiver session: local decoding plus an async named-pipe client for the bridge process.
internal sealed class StudioSession : IReceiver, IDisposable
{
    private const int InitialRetryDelayMs = 100;
    private const int MaxRetryDelayMs = 1000;

    private readonly Receiver receiver;
    private readonly object gate = new();
    private CancellationTokenSource? connectionCancel;
    private Task? connectionTask;
    private long generation;
    private int sourcePid;
    private Mode currentMode = Mode.Auto;
    private bool useTvPipe;
    private bool connected;
    private string? connectionError;
    private bool disposed;

    internal StudioSession()
    {
        receiver = new Receiver(static () => (0, string.Empty), new Tuning(), watchTuning: false);
    }

    public Tuning Settings => receiver.Settings;

    public bool Connected
    {
        get { lock (gate) return connected; }
    }

    public int SourcePid
    {
        get { lock (gate) return sourcePid; }
    }

    public string? ConnectionError
    {
        get { lock (gate) return connectionError; }
    }

    public void Connect(int pid)
    {
        if (pid <= 0)
            throw new ArgumentOutOfRangeException(nameof(pid), pid, "Process ID must be positive.");

        CancellationTokenSource? previous;
        lock (gate)
        {
            if (disposed) throw new ObjectDisposedException(nameof(StudioSession));
            bool tv = ModeRules.IsTv(currentMode);
            string pipeName = tv ? BridgeProtocol.TvPipeName(pid) : BridgeProtocol.PipeName(pid);
            generation++;
            long token = generation;
            previous = connectionCancel;
            var next = new CancellationTokenSource();
            connectionCancel = next;
            sourcePid = pid;
            useTvPipe = tv;
            connected = false;
            connectionError = null;
            receiver.SetLiveSource(token, resetLive: true);
            connectionTask = Task.Run(() => RunAsync(pipeName, tv, token, next));
        }
        Cancel(previous);
    }

    public void Disconnect()
    {
        CancellationTokenSource? previous;
        lock (gate)
        {
            if (disposed) return;
            generation++;
            previous = connectionCancel;
            connectionCancel = null;
            connectionTask = null;
            sourcePid = 0;
            connected = false;
            connectionError = null;
            receiver.SetLiveSource(0, resetLive: false);
        }
        Cancel(previous);
    }

    // A superseded reader may have already completed and disposed its token.
    private static void Cancel(CancellationTokenSource? source)
    {
        try { source?.Cancel(); } catch (ObjectDisposedException) { }
    }

    public void Apply(Tuning value)
    {
        ArgumentNullException.ThrowIfNull(value);
        receiver.ApplySettings(value);
    }

    public Diagnostics Inspect() => receiver.Inspect();

    public void SetOptions(Mode mode, Quality quality)
    {
        CancellationTokenSource? previous = null;
        bool updateReceiverAfter = true;
        lock (gate)
        {
            currentMode = mode;
            bool nextTv = ModeRules.IsTv(mode);
            if (!disposed && sourcePid > 0 && nextTv != useTvPipe)
            {
                int pid = sourcePid;
                string pipeName = nextTv ? BridgeProtocol.TvPipeName(pid) : BridgeProtocol.PipeName(pid);
                // Advance generation and reset live source before switching receiver mode so
                // in-flight frames from the superseded pipe cannot be misrouted.
                generation++;
                long token = generation;
                previous = connectionCancel;
                var next = new CancellationTokenSource();
                connectionCancel = next;
                useTvPipe = nextTv;
                connected = false;
                connectionError = null;
                receiver.SetLiveSource(token, resetLive: true);
                receiver.SetOptions(mode, quality);
                updateReceiverAfter = false;
                connectionTask = Task.Run(() => RunAsync(pipeName, nextTv, token, next));
            }
            else
            {
                useTvPipe = nextTv;
            }
        }
        Cancel(previous);
        if (updateReceiverAfter)
            receiver.SetOptions(mode, quality);
    }
    public bool LockMode(Mode mode)
    {
        lock (gate)
        {
            if (disposed) return false;
            if (!receiver.LockMode(mode)) return false;
            currentMode = mode;
            useTvPipe = ModeRules.IsTv(mode);
            return true;
        }
    }
    public void Start() => receiver.Start();
    public void Pause() => receiver.Pause();
    public void Reset() => receiver.Reset();
    public void Import(string path, InputKind kind, int sampleRate) => receiver.Import(path, kind, sampleRate);
    public void CancelImport() => receiver.CancelImport();
    public Snapshot Read() => receiver.Read();
    public string Save(Snapshot snapshot, string notes, CardFormat format, CardTemplate template) =>
        receiver.Save(snapshot, notes, format, template);
    public int QuickCrop(int topRow) => receiver.QuickCrop(topRow);
    public int QuickAlign() => receiver.QuickAlign();
    public string CardDirectory => receiver.CardDirectory;

    private async Task RunAsync(string pipeName, bool expectTv, long token, CancellationTokenSource own)
    {
        CancellationToken ct = own.Token;
        byte[] header = new byte[BridgeProtocol.HeaderSize];
        byte[] payload = new byte[BridgeProtocol.MaxFrames * 2 * sizeof(float)];
        int retryDelay = InitialRetryDelayMs;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (!IsCurrent(token)) break;
                NamedPipeClientStream? pipe = null;
                bool streamConnected = false;
                try
                {
                    pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.In,
                        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await pipe.ConnectAsync(1800, ct).ConfigureAwait(false);
                    if (!MarkConnected(token)) break;
                    streamConnected = true;
                    retryDelay = InitialRetryDelayMs;

                    while (!ct.IsCancellationRequested)
                    {
                        await pipe.ReadExactlyAsync(header, ct).ConfigureAwait(false);
                        // Validate the full 48-byte header before touching the payload.
                        BridgeProtocol.FrameInfo info = BridgeProtocol.Read(header);
                        ValidateStreamContract(info, expectTv);
                        int bytes = checked(info.Frames * 2 * sizeof(float));
                        await pipe.ReadExactlyAsync(payload.AsMemory(0, bytes), ct).ConfigureAwait(false);

                        if (ct.IsCancellationRequested || !IsCurrent(token)) break;
                        var meta = new LiveMetadata(info.Rate, info.Frequency, info.Detector,
                            info.Sequence, info.Drops, token);
                        receiver.OfferLive(MemoryMarshal.Cast<byte, float>(payload.AsSpan(0, bytes)), meta);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    if (ct.IsCancellationRequested) break;
                    MarkFault(token, ex, expectTv, streamConnected);
                }
                finally
                {
                    try { pipe?.Dispose(); } catch { }
                }

                if (ct.IsCancellationRequested || !IsCurrent(token)) break;
                try { await Task.Delay(retryDelay, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                retryDelay = Math.Min(MaxRetryDelayMs, retryDelay * 2);
            }
        }
        finally
        {
            lock (gate)
            {
                if (token == generation)
                {
                    connected = false;
                    if (ReferenceEquals(connectionCancel, own)) connectionCancel = null;
                }
            }
            own.Dispose();
        }
    }

    private static void ValidateStreamContract(in BridgeProtocol.FrameInfo info, bool expectTv)
    {
        bool isTvDetector = BridgeProtocol.IsTvDetector(info.Detector);
        if (expectTv)
        {
            if (!isTvDetector)
                throw new InvalidDataException(
                    "Analog TV requires the wideband ATV stream; audio input is rejected. / 模拟电视需要宽带 ATV 流，已拒绝音频输入。");
            if (info.Rate is < BridgeProtocol.TvMinRate or > BridgeProtocol.TvMaxRate)
                throw new InvalidDataException(
                    "Unsupported analog TV sample rate (requires 1–12 MS/s). / 模拟电视采样率不受支持（需要 1–12 MS/s）。");
        }
        else if (isTvDetector)
        {
            throw new InvalidDataException(
                "Unexpected wideband ATV stream on audio pipe. / 音频管道收到意外的宽带 ATV 流。");
        }
    }

    private bool IsCurrent(long token)
    {
        lock (gate) return !disposed && token == generation;
    }

    private bool MarkConnected(long token)
    {
        lock (gate)
        {
            if (disposed || token != generation) return false;
            connected = true;
            connectionError = null;
            // Every new pipe connection starts a fresh live discontinuity.
            receiver.SetLiveSource(token, resetLive: true);
            return true;
        }
    }

    private void MarkFault(long token, Exception ex, bool expectTv, bool streamConnected)
    {
        lock (gate)
        {
            if (disposed || token != generation) return;
            connected = false;
            connectionError = FormatFault(ex, expectTv, streamConnected);
        }
    }

    private static string FormatFault(Exception ex, bool expectTv, bool streamConnected)
    {
        if (expectTv)
        {
            if (!streamConnected && ex is TimeoutException or FileNotFoundException or IOException)
                return "Analog TV wideband connector not found. Update SDR# Connector and verify RawIQ support. / 未找到模拟电视宽带连接器，请更新 SDR# 连接器并确认支持 RawIQ。";
            if (ex is InvalidDataException)
            {
                if (ex.Message.Contains(" / ", StringComparison.Ordinal))
                    return ex.Message;
                if (ex.Message.Contains("rate", StringComparison.OrdinalIgnoreCase))
                    return "Unsupported analog TV sample rate (requires 1–12 MS/s). / 模拟电视采样率不受支持（需要 1–12 MS/s）。";
                return $"Invalid analog TV stream header: {ex.Message} / 模拟电视流头部无效: {ex.Message}";
            }
        }
        return string.IsNullOrWhiteSpace(ex.Message) ? ex.GetType().Name : ex.Message;
    }

    public void Dispose()
    {
        CancellationTokenSource? toCancel;
        Task? task;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            generation++;
            toCancel = connectionCancel;
            connectionCancel = null;
            task = connectionTask;
            connectionTask = null;
            sourcePid = 0;
            connected = false;
            connectionError = null;
            receiver.SetLiveSource(0, resetLive: false);
        }
        Cancel(toCancel);
        try { task?.Wait(500); } catch (AggregateException) { } catch (ObjectDisposedException) { }
        receiver.Dispose();
    }
}
