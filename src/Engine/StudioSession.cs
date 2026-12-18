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
        string pipeName = BridgeProtocol.PipeName(pid);
        CancellationTokenSource? previous;
        lock (gate)
        {
            if (disposed) throw new ObjectDisposedException(nameof(StudioSession));
            generation++;
            long token = generation;
            previous = connectionCancel;
            var next = new CancellationTokenSource();
            connectionCancel = next;
            sourcePid = pid;
            connected = false;
            connectionError = null;
            receiver.SetLiveSource(token, resetLive: true);
            connectionTask = Task.Run(() => RunAsync(pipeName, token, next));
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

    public void SetOptions(Mode mode, Quality quality) => receiver.SetOptions(mode, quality);
    public void Start() => receiver.Start();
    public void Pause() => receiver.Pause();
    public void Reset() => receiver.Reset();
    public void Import(string path, InputKind kind, int sampleRate) => receiver.Import(path, kind, sampleRate);
    public void CancelImport() => receiver.CancelImport();
    public Snapshot Read() => receiver.Read();
    public string Save(Snapshot snapshot, string notes, CardFormat format, CardTemplate template) =>
        receiver.Save(snapshot, notes, format, template);
    public string CardDirectory => receiver.CardDirectory;

    private async Task RunAsync(string pipeName, long token, CancellationTokenSource own)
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
                try
                {
                    pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.In,
                        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await pipe.ConnectAsync(1800,ct).ConfigureAwait(false);
                    if (!MarkConnected(token)) break;
                    retryDelay = InitialRetryDelayMs;

                    while (!ct.IsCancellationRequested)
                    {
                        await pipe.ReadExactlyAsync(header,ct).ConfigureAwait(false);
                        // Validate the full 48-byte header before touching the payload.
                        BridgeProtocol.FrameInfo info = BridgeProtocol.Read(header);
                        int bytes = checked(info.Frames * 2 * sizeof(float));
                        await pipe.ReadExactlyAsync(payload.AsMemory(0, bytes),ct).ConfigureAwait(false);

                        if (ct.IsCancellationRequested || !IsCurrent(token)) break;
                        var meta = new LiveMetadata(info.Rate, info.Frequency, info.Detector,
                            info.Sequence, info.Drops, token);
                        receiver.OfferLive(MemoryMarshal.Cast<byte,float>(payload.AsSpan(0,bytes)), meta);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    if (ct.IsCancellationRequested) break;
                    MarkFault(token, ex);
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

    private void MarkFault(long token, Exception ex)
    {
        lock (gate)
        {
            if (disposed || token != generation) return;
            connected = false;
            connectionError = string.IsNullOrWhiteSpace(ex.Message) ? ex.GetType().Name : ex.Message;
        }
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
