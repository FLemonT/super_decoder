using System.Globalization;

namespace SuperDecoder;

internal sealed record LaunchOptions(bool SelfTest, int? SourcePid, string? WavePath);

internal static class LaunchOptionsParser
{
    public static bool TryParse(
        string[] args,
        UiLanguage lang,
        out LaunchOptions? options,
        out string? error)
    {
        options = null;
        error = null;

        bool selfTest = false;
        int? sourcePid = null;
        string? wavePath = null;

        for (int i = 0; i < args.Length; i++)
        {
            string raw = args[i];
            if (string.IsNullOrWhiteSpace(raw))
            {
                error = UiStrings.Pick(
                    lang,
                    "Empty command-line argument.",
                    "命令行包含空参数。");
                return false;
            }

            string arg = raw.Trim();

            if (string.Equals(arg, "--self-test", StringComparison.OrdinalIgnoreCase))
            {
                if (args.Length > 1)
                {
                    error = UiStrings.Pick(
                        lang,
                        "--self-test cannot be combined with other arguments.",
                        "--self-test 不能与其他参数同时使用。");
                    return false;
                }

                selfTest = true;
                continue;
            }

            if (string.Equals(arg, "--source", StringComparison.OrdinalIgnoreCase))
            {
                if (sourcePid.HasValue)
                {
                    error = UiStrings.Pick(
                        lang,
                        "Duplicate --source argument.",
                        "重复指定了 --source 参数。");
                    return false;
                }

                if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
                {
                    error = UiStrings.Pick(
                        lang,
                        "Missing process ID after --source.",
                        "--source 缺少进程 ID。");
                    return false;
                }

                if (!TryParsePid(args[++i].Trim(), out int pid))
                {
                    error = UiStrings.Pick(
                        lang,
                        "Invalid --source process ID. Expected a positive integer.",
                        "--source 进程 ID 无效，应为正整数。");
                    return false;
                }

                sourcePid = pid;
                continue;
            }

            if (arg.StartsWith("--source=", StringComparison.OrdinalIgnoreCase))
            {
                if (sourcePid.HasValue)
                {
                    error = UiStrings.Pick(
                        lang,
                        "Duplicate --source argument.",
                        "重复指定了 --source 参数。");
                    return false;
                }

                string value = arg["--source=".Length..].Trim();
                if (value.Length == 0)
                {
                    error = UiStrings.Pick(
                        lang,
                        "Missing process ID after --source=.",
                        "--source= 缺少进程 ID。");
                    return false;
                }

                if (!TryParsePid(value, out int pid))
                {
                    error = UiStrings.Pick(
                        lang,
                        "Invalid --source process ID. Expected a positive integer.",
                        "--source 进程 ID 无效，应为正整数。");
                    return false;
                }

                sourcePid = pid;
                continue;
            }

            if (arg.StartsWith("-", StringComparison.Ordinal))
            {
                error = UiStrings.Pick(
                    lang,
                    $"Unknown command-line argument: {arg}",
                    $"未知的命令行参数：{arg}");
                return false;
            }

            if (wavePath is not null)
            {
                error = UiStrings.Pick(
                    lang,
                    "Only one local .wav file can be opened from the command line.",
                    "命令行一次只能打开一个本地 .wav 文件。");
                return false;
            }

            if (!TryValidateWavePath(arg, lang, out string? fullPath, out error))
            {
                return false;
            }

            wavePath = fullPath;
        }

        if (sourcePid.HasValue && wavePath is not null)
        {
            error = UiStrings.Pick(
                lang,
                "Cannot combine --source with a .wav file.",
                "不能同时指定 --source 和 .wav 文件。");
            return false;
        }

        options = new LaunchOptions(selfTest, sourcePid, wavePath);
        return true;
    }

    public static bool IsSelfTestInvocation(string[] args) =>
        args.Length == 1 &&
        string.Equals(args[0]?.Trim(), "--self-test", StringComparison.OrdinalIgnoreCase);

    private static bool TryParsePid(string value, out int pid) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out pid) && pid > 0;

    private static bool TryValidateWavePath(
        string inputPath,
        UiLanguage lang,
        out string? fullPath,
        out string? error)
    {
        fullPath = null;
        error = null;

        string candidate;
        try
        {
            candidate = Path.GetFullPath(inputPath);
        }
        catch (Exception)
        {
            error = UiStrings.Pick(
                lang,
                $"Invalid file path: {inputPath}",
                $"无效的文件路径：{inputPath}");
            return false;
        }

        if (!string.Equals(Path.GetExtension(candidate), ".wav", StringComparison.OrdinalIgnoreCase))
        {
            error = UiStrings.Pick(
                lang,
                $"Unsupported file type. Only local .wav files are supported: {candidate}",
                $"不支持的文件类型，仅支持本地 .wav 文件：{candidate}");
            return false;
        }

        if (!File.Exists(candidate))
        {
            error = UiStrings.Pick(
                lang,
                $"WAV file not found: {candidate}",
                $"找不到 WAV 文件：{candidate}");
            return false;
        }

        fullPath = candidate;
        return true;
    }
}
