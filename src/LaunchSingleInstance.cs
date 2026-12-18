using System.Globalization;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace SuperDecoder;

/// <summary>
/// Enforces per-user, per-connection single-instance locking via a named Mutex and
/// brings the existing instance window to the foreground on duplicate launch.
/// </summary>
internal sealed class LaunchSingleInstance : IDisposable
{
    private const int SharedRecordBytes = 16;
    private const int SwShow = 5;
    private const int SwRestore = 9;

    private readonly Mutex _mutex;
    private readonly string _mapName;
    private MemoryMappedFile? _windowMap;
    private bool _ownsMutex;
    private bool _disposed;

    private LaunchSingleInstance(Mutex mutex, string mapName, bool ownsMutex)
    {
        _mutex = mutex;
        _mapName = mapName;
        _ownsMutex = ownsMutex;
    }

    public bool IsPrimary => _ownsMutex;

    public static LaunchSingleInstance Acquire(LaunchOptions options)
    {
        string key = BuildScopeKey(options);
        string mutexName = @"Local\SuperDecoder.v2." + key;
        string mapName = mutexName + ".wnd";

        var mutex = new Mutex(initiallyOwned: true, mutexName, out bool createdNew);
        bool owns = createdNew;

        if (!owns)
        {
            try
            {
                owns = mutex.WaitOne(0);
            }
            catch (AbandonedMutexException)
            {
                owns = true;
            }
        }

        return new LaunchSingleInstance(mutex, mapName, owns);
    }

    public void RegisterWindow(nint handle)
    {
        if (_disposed || !_ownsMutex || handle == 0)
        {
            return;
        }

        try
        {
            _windowMap ??= MemoryMappedFile.CreateOrOpen(_mapName, SharedRecordBytes);
            using MemoryMappedViewAccessor accessor = _windowMap.CreateViewAccessor(0, SharedRecordBytes);
            accessor.Write(0, (long)handle);
            accessor.Write(8, Environment.ProcessId);
        }
        catch
        {
            // Best-effort foreground handoff registration.
        }
    }

    public bool TryActivateExisting()
    {
        if (_disposed || _ownsMutex)
        {
            return false;
        }

        for (int attempt = 0; attempt < 10; attempt++)
        {
            if (TryReadWindow(out nint hwnd, out int pid) && hwnd != 0 && IsWindow(hwnd))
            {
                GetWindowThreadProcessId(hwnd, out uint ownerPid);
                if (pid <= 0 || ownerPid == (uint)pid)
                {
                    if (IsIconic(hwnd))
                    {
                        ShowWindow(hwnd, SwRestore);
                    }
                    else
                    {
                        ShowWindow(hwnd, SwShow);
                    }

                    SetForegroundWindow(hwnd);
                    return true;
                }
            }

            if (attempt < 9)
            {
                Thread.Sleep(50);
            }
        }

        return false;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        try
        {
            if (_windowMap is not null)
            {
                using MemoryMappedViewAccessor accessor = _windowMap.CreateViewAccessor(0, SharedRecordBytes);
                accessor.Write(0, 0L);
                accessor.Write(8, 0);
            }
        }
        catch
        {
            // Ignore cleanup errors on shutdown.
        }

        _windowMap?.Dispose();
        _windowMap = null;

        if (_ownsMutex)
        {
            try
            {
                _mutex.ReleaseMutex();
            }
            catch
            {
                // Ignore if already released or thread-mismatched during teardown.
            }

            _ownsMutex = false;
        }

        _mutex.Dispose();
    }

    private bool TryReadWindow(out nint hwnd, out int pid)
    {
        hwnd = 0;
        pid = 0;
        try
        {
            using MemoryMappedFile map = MemoryMappedFile.OpenExisting(_mapName);
            using MemoryMappedViewAccessor accessor = map.CreateViewAccessor(0, SharedRecordBytes);
            long rawHandle = accessor.ReadInt64(0);
            pid = accessor.ReadInt32(8);
            hwnd = (nint)rawHandle;
            return hwnd != 0;
        }
        catch
        {
            return false;
        }
    }

    private static string BuildScopeKey(LaunchOptions options)
    {
        string userIdentity = $"{Environment.UserDomainName}\\{Environment.UserName}".ToUpperInvariant();
        string userHash = ShortHash(userIdentity);

        if (options.SourcePid is int pid)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{userHash}.source.{pid}");
        }

        if (options.WavePath is string wavePath)
        {
            string canonical = Path.GetFullPath(wavePath)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .ToUpperInvariant();
            return $"{userHash}.wave.{ShortHash(canonical)}";
        }

        return $"{userHash}.standalone";
    }

    private static string ShortHash(string value)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash.AsSpan(0, 12));
    }

    [DllImport("user32.dll")]
    private static extern bool IsWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint processId);
}
