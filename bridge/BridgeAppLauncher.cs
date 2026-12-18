using System.Diagnostics;
using System.Globalization;

namespace SuperDecoder;

internal enum LaunchResult
{
    Started,
    Debounced,
    Missing,
    Failed
}

internal static class BridgeAppLauncher
{
    private const long LaunchDebounceMs = 500;

    private static readonly object Gate = new();
    private static bool hasLaunched;
    private static long lastLaunchTick;

    internal static string AppPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SuperDecoder",
        "App",
        "SuperDecoder.exe");

    // Launches the desktop app with this SDR# process ID; Program.cs deduplicates and focuses by --source.
    internal static LaunchResult Launch()
    {
        lock (Gate)
        {
            try
            {
                string path = AppPath;
                if (!File.Exists(path))
                    return LaunchResult.Missing;

                long now = Environment.TickCount64;
                if (hasLaunched && now - lastLaunchTick < LaunchDebounceMs)
                    return LaunchResult.Debounced;

                var info = new ProcessStartInfo
                {
                    FileName = path,
                    UseShellExecute = false,
                    WorkingDirectory = Path.GetDirectoryName(path) ?? string.Empty,
                };
                info.ArgumentList.Add("--source");
                info.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));

                using Process? process = Process.Start(info);
                if (process == null)
                    return LaunchResult.Failed;

                hasLaunched = true;
                lastLaunchTick = Environment.TickCount64;
                return LaunchResult.Started;
            }
            catch
            {
                return LaunchResult.Failed;
            }
        }
    }
}
