using System.Globalization;

namespace SuperDecoder;

/// <summary>
/// Cleans abandoned temporary artifacts created by this app (interrupted card saves,
/// settings temp files and app-prefixed scratch files) so unsaved work cannot grow
/// without bound. Never deletes recursively and never walks reparse-point directories.
/// </summary>
internal static class StorageMaintenance
{
    private const string CardStagePrefix = ".card-";
    private const string TempSuffix = ".tmp";
    private const string AppTempPrefix = "superdecoder-";

    internal static string AppRoot
    {
        get
        {
            string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return string.IsNullOrWhiteSpace(root) ? string.Empty : Path.Combine(root, "SuperDecoder");
        }
    }

    internal static string DefaultCardDirectory =>
        string.IsNullOrEmpty(AppRoot) ? string.Empty : Path.Combine(AppRoot, "Cards");

    internal static string TempDirectory =>
        string.IsNullOrEmpty(AppRoot) ? string.Empty : Path.Combine(AppRoot, "Temp");

    internal static int CleanupTemporaryFiles(
        string? cardDirectory = null,
        string? tempDirectory = null,
        string? settingsDirectory = null,
        TimeSpan? maxAge = null,
        DateTime? nowUtc = null)
    {
        TimeSpan ageLimit = maxAge ?? TimeSpan.FromHours(1);
        DateTime now = nowUtc ?? DateTime.UtcNow;
        int removed = 0;

        string cards = string.IsNullOrWhiteSpace(cardDirectory) ? DefaultCardDirectory : cardDirectory;
        string temp = string.IsNullOrWhiteSpace(tempDirectory) ? TempDirectory : tempDirectory;
        string settings = string.IsNullOrWhiteSpace(settingsDirectory) ? AppRoot : settingsDirectory;

        removed += CleanDirectory(
            cards,
            (name, _) => IsCardStageName(name),
            ageLimit,
            now,
            allowCardStageDirectories: true);
        removed += CleanDirectory(
            settings,
            IsSettingsTempFile,
            ageLimit,
            now,
            allowCardStageDirectories: false);
        removed += CleanDirectory(
            temp,
            IsAppTempFile,
            ageLimit,
            now,
            allowCardStageDirectories: false);

        return removed;
    }

    private static int CleanDirectory(
        string directory,
        Func<string, bool, bool> match,
        TimeSpan maxAge,
        DateTime nowUtc,
        bool allowCardStageDirectories)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return 0;
        }

        int removed = 0;
        try
        {
            if (IsReparsePoint(directory))
            {
                return 0;
            }

            foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
            {
                try
                {
                    FileAttributes attributes = File.GetAttributes(entry);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        continue;
                    }

                    bool isDirectory = (attributes & FileAttributes.Directory) != 0;
                    string name = Path.GetFileName(entry);
                    if (!match(name, isDirectory))
                    {
                        continue;
                    }

                    DateTime modified = isDirectory ? Directory.GetLastWriteTimeUtc(entry) : File.GetLastWriteTimeUtc(entry);
                    if (nowUtc - modified < maxAge)
                    {
                        continue;
                    }

                    if (isDirectory)
                    {
                        if (!allowCardStageDirectories || !TryDeleteStagedCardDirectory(entry))
                        {
                            continue;
                        }
                    }
                    else
                    {
                        File.Delete(entry);
                    }

                    removed++;
                }
                catch
                {
                    // Best-effort maintenance: leave entries we cannot inspect or remove.
                }
            }
        }
        catch
        {
            // Directory disappeared or is inaccessible; nothing else to clean.
        }

        return removed;
    }

    private static bool TryDeleteStagedCardDirectory(string stageDirectory)
    {
        if (IsReparsePoint(stageDirectory))
        {
            return false;
        }

        var filesToDelete = new List<string>(2);
        foreach (string child in Directory.EnumerateFileSystemEntries(stageDirectory))
        {
            FileAttributes childAttributes = File.GetAttributes(child);
            if ((childAttributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            {
                return false;
            }

            string childName = Path.GetFileName(child);
            if (!string.Equals(childName, "index.html", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(childName, "audio.wav", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            filesToDelete.Add(child);
        }

        foreach (string file in filesToDelete)
        {
            File.Delete(file);
        }

        Directory.Delete(stageDirectory, recursive: false);
        return true;
    }

    /// <summary>
    /// Matches Cards.Save staging names: .card-yyyyMMdd-HHmmssfffZ-&lt;Mode&gt;[-&lt;Hz&gt;Hz]-&lt;8hex&gt;.tmp
    /// </summary>
    private static bool IsCardStageName(ReadOnlySpan<char> name)
    {
        if (name.Length <= CardStagePrefix.Length + TempSuffix.Length ||
            !name.StartsWith(CardStagePrefix, StringComparison.OrdinalIgnoreCase) ||
            !name.EndsWith(TempSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        ReadOnlySpan<char> body = name[CardStagePrefix.Length..^TempSuffix.Length];
        // Minimum: yyyyMMdd-HHmmssfffZ- + 1-char mode + - + 8-char hex = 30
        if (body.Length < 30 ||
            !IsAllAsciiDigits(body[..8]) ||
            body[8] != '-' ||
            !IsAllAsciiDigits(body[9..18]) ||
            body[18] is not ('Z' or 'z') ||
            body[19] != '-')
        {
            return false;
        }

        ReadOnlySpan<char> rest = body[20..];
        if (rest.Length < 10 || rest[^9] != '-' || !IsAllAsciiHex(rest[^8..]))
        {
            return false;
        }

        ReadOnlySpan<char> middle = rest[..^9];
        int dash = middle.IndexOf('-');
        ReadOnlySpan<char> modeSpan;
        if (dash < 0)
        {
            modeSpan = middle;
        }
        else
        {
            modeSpan = middle[..dash];
            ReadOnlySpan<char> freqSpan = middle[(dash + 1)..];
            if (freqSpan.Length < 3 ||
                !freqSpan.EndsWith("Hz", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            ReadOnlySpan<char> digits = freqSpan[..^2];
            if (!IsAllAsciiDigits(digits) ||
                !long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out long hz) ||
                hz <= 0)
            {
                return false;
            }
        }

        return modeSpan.Length > 0 &&
               char.IsAsciiLetter(modeSpan[0]) &&
               Enum.TryParse<Mode>(modeSpan, ignoreCase: true, out Mode mode) &&
               Enum.IsDefined(mode) &&
               mode is not (Mode.Auto or Mode.LiveDigitalTv);
    }

    private static bool IsSettingsTempFile(string name, bool isDirectory) =>
        !isDirectory &&
        (string.Equals(name, "studio-settings.json.tmp", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(name, "ui-settings.json.tmp", StringComparison.OrdinalIgnoreCase));

    private static bool IsAppTempFile(string name, bool isDirectory) =>
        !isDirectory &&
        name.Length > AppTempPrefix.Length + TempSuffix.Length &&
        name.StartsWith(AppTempPrefix, StringComparison.OrdinalIgnoreCase) &&
        name.EndsWith(TempSuffix, StringComparison.OrdinalIgnoreCase);

    private static bool IsReparsePoint(string path) =>
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private static bool IsAllAsciiDigits(ReadOnlySpan<char> value)
    {
        if (value.IsEmpty)
        {
            return false;
        }

        foreach (char ch in value)
        {
            if (!char.IsAsciiDigit(ch))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsAllAsciiHex(ReadOnlySpan<char> value)
    {
        if (value.IsEmpty)
        {
            return false;
        }

        foreach (char ch in value)
        {
            if (!char.IsAsciiHexDigit(ch))
            {
                return false;
            }
        }

        return true;
    }

    internal static string EnsureTempDirectory()
    {
        string dir = TempDirectory;
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        return dir;
    }
}
