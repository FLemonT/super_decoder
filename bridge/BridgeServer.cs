using System.IO.Pipes;
using System.Runtime.InteropServices;

namespace SuperDecoder;

// Per-process loopback bridge: the host writes interleaved float stereo into a preallocated SPSC ring;
// a background worker streams framed audio to the desktop app over a current-user named pipe.
internal sealed class BridgeServer : IDisposable
{
    private const int SlotCount = 32;
    private const int SlotMask = SlotCount - 1;
    private const int MinRate = 8_000;
    private const int MaxRate = 384_000;

    private static readonly Tuning DefaultTuning = new(0, "NONE");

    private sealed class Slot
    {
        internal readonly float[] Stereo = new float[BridgeProtocol.MaxFrames * 2];
        internal int Frames;
        internal int Rate;
        internal Tuning Tuning = DefaultTuning;
        internal long Drops;
    }

    private sealed class Tuning(long frequency, string detector)
    {
        internal readonly long Frequency = frequency;
        internal readonly string Detector = detector;
    }

    private readonly Slot[] slots;
    private readonly byte[] txBuffer;
    private readonly AutoResetEvent wake = new(false);
    private readonly AutoResetEvent resume = new(false);
    private readonly CancellationTokenSource lifetime = new();
    private readonly object gate = new();
    private readonly string pipeName = BridgeProtocol.PipeName(Environment.ProcessId);

    private Tuning tuning = DefaultTuning;
    private volatile int read;
    private volatile int write;
    private long drops;
    private volatile bool connected;
    private volatile bool active = true;
    private volatile bool disposed;
    private NamedPipeServerStream? currentPipe;
    private CancellationTokenSource? currentConnection;

    public BridgeServer()
    {
        slots = new Slot[SlotCount];
        for (int i = 0; i < slots.Length; i++)
            slots[i] = new Slot();
        txBuffer = new byte[BridgeProtocol.HeaderSize + BridgeProtocol.MaxFrames * 2 * sizeof(float)];

        var worker = new Thread(Work)
        {
            IsBackground = true,
            Name = "Super Decoder Bridge",
        };
        worker.Start();
    }

    public bool Connected => connected;
    public long Drops => Interlocked.Read(ref drops);
    internal bool IsRunning => active;

    // Called on the UI thread; publishes one immutable frequency/detector pair for the producer.
    public void SetTuning(long frequency, string? detector)
    {
        long validFrequency = frequency < 0 ? 0 : frequency;
        string value = SanitizeDetector(detector);
        Tuning current = Volatile.Read(ref tuning);
        if (current.Frequency == validFrequency && string.Equals(current.Detector, value, StringComparison.Ordinal))
            return;
        Volatile.Write(ref tuning, new Tuning(validFrequency, value));
    }

    public void Start()
    {
        lock (gate)
        {
            if (disposed || active) return;
            active = true;
        }
        Signal(resume);
    }

    public void Stop()
    {
        NamedPipeServerStream? pipe;
        CancellationTokenSource? connection;
        lock (gate)
        {
            if (disposed || !active) return;
            active = false;
            connected = false;
            pipe = currentPipe;
            connection = currentConnection;
            currentPipe = null;
            currentConnection = null;
        }
        try { connection?.Cancel(); } catch (ObjectDisposedException) { }
        try { pipe?.Dispose(); } catch (ObjectDisposedException) { }
        Signal(wake);
        Signal(resume);
    }

    // Host audio callback entry point. Single producer; never waits, allocates, or calls the host.
    public void Offer(ReadOnlySpan<float> stereo, int rate)
    {
        if (!active || disposed || !connected || rate is < MinRate or > MaxRate) return;
        Tuning snapshot = Volatile.Read(ref tuning);
        bool enqueued = false;
        while (stereo.Length >= 2)
        {
            int w = write;
            int next = (w + 1) & SlotMask;
            if (next == read)
            {
                Interlocked.Increment(ref drops);
                break;
            }

            Slot slot = slots[w];
            int frames = Math.Min(stereo.Length / 2, BridgeProtocol.MaxFrames);
            int samples = frames * 2;
            stereo[..samples].CopyTo(slot.Stereo);
            slot.Frames = frames;
            slot.Rate = rate;
            slot.Tuning = snapshot;
            slot.Drops = Interlocked.Read(ref drops);
            write = next;
            stereo = stereo[samples..];
            enqueued = true;
        }
        if (enqueued)
            Signal(wake);
    }

    public void Dispose()
    {
        NamedPipeServerStream? pipe;
        CancellationTokenSource? connection;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            active = false;
            connected = false;
            pipe = currentPipe;
            connection = currentConnection;
            currentPipe = null;
            currentConnection = null;
        }
        try { lifetime.Cancel(); } catch (ObjectDisposedException) { }
        try { connection?.Cancel(); } catch (ObjectDisposedException) { }
        try { pipe?.Dispose(); } catch (ObjectDisposedException) { }
        Signal(wake);
        Signal(resume);
    }

    private static string SanitizeDetector(string? detector)
    {
        if (string.IsNullOrWhiteSpace(detector)) return "NONE";
        Span<char> chars = stackalloc char[8];
        int count = 0;
        foreach (char c in detector)
        {
            if (c is < (char)0x20 or > (char)0x7E) continue;
            chars[count++] = c;
            if (count == chars.Length) break;
        }
        return count == 0 ? "NONE" : new string(chars[..count]);
    }

    private static void Signal(AutoResetEvent handle)
    {
        try { handle.Set(); } catch (ObjectDisposedException) { }
    }

    private void Work()
    {
        try
        {
            while (!disposed)
            {
                if (!active)
                {
                    try { resume.WaitOne(100); } catch (ObjectDisposedException) { break; }
                    continue;
                }

                NamedPipeServerStream? pipe = null;
                CancellationTokenSource? connection = null;
                bool retryLater = false;
                bool wasConnected = false;
                try
                {
                    connection = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                    pipe = new NamedPipeServerStream(
                        pipeName,
                        PipeDirection.Out,
                        1,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                    bool stale;
                    lock (gate)
                    {
                        stale = disposed || !active;
                        if (!stale)
                        {
                            currentPipe = pipe;
                            currentConnection = connection;
                        }
                    }
                    if (stale) continue;

                    pipe.WaitForConnectionAsync(connection.Token).GetAwaiter().GetResult();

                    // Only live audio captured after the accept should reach the new client.
                    DiscardQueued();
                    lock (gate)
                    {
                        if (disposed || !active || !ReferenceEquals(currentPipe, pipe) || connection.Token.IsCancellationRequested)
                            continue;
                        connected = true;
                    }
                    wasConnected = true;
                    Pump(pipe, connection.Token);
                }
                catch (OperationCanceledException) { }
                catch (ObjectDisposedException) { retryLater = !wasConnected; }
                catch (IOException) { retryLater = !wasConnected; }
                catch (UnauthorizedAccessException) { retryLater = true; }
                catch (Exception) { retryLater = true; }
                finally
                {
                    connected = false;
                    lock (gate)
                    {
                        if (ReferenceEquals(currentPipe, pipe)) currentPipe = null;
                        if (ReferenceEquals(currentConnection, connection)) currentConnection = null;
                    }
                    DiscardQueued();
                    if (connection != null)
                    {
                        try { connection.Cancel(); } catch (ObjectDisposedException) { }
                        connection.Dispose();
                    }
                    if (pipe != null)
                    {
                        try { pipe.Dispose(); } catch (ObjectDisposedException) { }
                    }
                }

                if (retryLater && !disposed && active)
                {
                    try { resume.WaitOne(50); } catch (ObjectDisposedException) { break; }
                }
            }
        }
        finally
        {
            connected = false;
            wake.Dispose();
            resume.Dispose();
            lifetime.Dispose();
        }
    }

    private void Pump(NamedPipeServerStream pipe, CancellationToken token)
    {
        long sequence = 0;
        while (!disposed && active && !token.IsCancellationRequested)
        {
            if (read == write)
            {
                if (!pipe.IsConnected) return;
                try { wake.WaitOne(100); } catch (ObjectDisposedException) { return; }
                continue;
            }

            int index = read;
            Slot slot = slots[index];
            int frames = slot.Frames;
            int rate = slot.Rate;
            Tuning slotTuning = slot.Tuning;
            long slotDrops = Math.Clamp(slot.Drops, 0, int.MaxValue);
            try
            {
                if (frames is >= 1 and <= BridgeProtocol.MaxFrames && rate is >= MinRate and <= MaxRate)
                {
                    long seq = sequence;
                    BridgeProtocol.Write(
                        txBuffer.AsSpan(0, BridgeProtocol.HeaderSize),
                        new BridgeProtocol.FrameInfo(rate, frames, slotTuning.Frequency, slotTuning.Detector, seq, slotDrops));

                    // Windows is little-endian; MemoryMarshal exposes the interleaved floats as LE bytes.
                    MemoryMarshal.AsBytes(slot.Stereo.AsSpan(0, frames * 2))
                        .CopyTo(txBuffer.AsSpan(BridgeProtocol.HeaderSize));
                    int total = BridgeProtocol.HeaderSize + frames * 2 * sizeof(float);
                    pipe.WriteAsync(txBuffer.AsMemory(0, total), token).AsTask().GetAwaiter().GetResult();
                    sequence = seq >= int.MaxValue ? 0 : seq + 1;
                }
            }
            finally
            {
                read = (index + 1) & SlotMask;
            }
        }
    }

    private void DiscardQueued()
    {
        read = write;
        while (wake.WaitOne(0)) { }
    }
}
