using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Forms;

namespace SuperDecoder;

/// <summary>
/// User-triggered GitHub release version check. Performs a read-only check against the
/// latest stable release and opens only the constant trusted Releases page on user click.
/// </summary>
internal static class ReleaseCheck
{
    private const string LatestReleaseApiUrl = "https://api.github.com/repos/FLemonT/super_decoder/releases/latest";
    private const string ReleasesPageUrl = "https://github.com/FLemonT/super_decoder/releases/latest";
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(8);
    private static readonly HttpClient Http = CreateHttpClient();
    private static int _checking;

    internal static async Task ShowAsync(IWin32Window owner, UiLanguage lang)
    {
        if (Interlocked.CompareExchange(ref _checking, 1, 0) != 0)
        {
            return;
        }

        try
        {
            Version current = GetCurrentVersion();
            string assetName = GetAssetName();
            CheckResult result = await FetchLatestAsync(current, lang).ConfigureAwait(true);

            if (owner is Control control && (control.IsDisposed || control.Disposing))
            {
                return;
            }

            ShowResultDialog(owner, lang, current, assetName, result);
        }
        finally
        {
            Volatile.Write(ref _checking, 0);
        }
    }

    internal static bool IsNewer(string tag, Version current)
    {
        if (current is null || !TryParseStableTag(tag, out Version latest))
        {
            return false;
        }

        return latest > Normalize(current);
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient
        {
            Timeout = RequestTimeout
        };
        client.DefaultRequestHeaders.UserAgent.Add(
            new ProductInfoHeaderValue("SuperDecoder", FormatVersion(GetCurrentVersion())));
        client.DefaultRequestHeaders.Accept.Add(
            new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
        return client;
    }

    private static async Task<CheckResult> FetchLatestAsync(Version current, UiLanguage lang)
    {
        using var cts = new CancellationTokenSource(RequestTimeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApiUrl);
            using HttpResponseMessage response = await Http.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cts.Token).ConfigureAwait(false);

            if (IsRateLimited(response))
            {
                return CheckResult.Fail(UiStrings.Pick(
                    lang,
                    "GitHub API rate limit reached. Please try again later or open the Releases page directly.",
                    "已达到 GitHub API 请求频率限制。请稍后重试，或直接打开下载页面查看。"));
            }

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return CheckResult.Fail(UiStrings.Pick(
                    lang,
                    "No published release was found yet. You can open the Releases page to check manually.",
                    "暂未找到已发布的正式版本。你可以打开下载页面手动查看。"));
            }

            if (!response.IsSuccessStatusCode)
            {
                int code = (int)response.StatusCode;
                return CheckResult.Fail(UiStrings.Pick(
                    lang,
                    $"GitHub returned HTTP {code}. Please try again later or open the Releases page directly.",
                    $"GitHub 返回 HTTP {code}。请稍后重试，或直接打开下载页面查看。"));
            }

            await using Stream stream = await response.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
            using JsonDocument doc = await JsonDocument.ParseAsync(stream, cancellationToken: cts.Token).ConfigureAwait(false);
            JsonElement root = doc.RootElement;

            if (root.ValueKind != JsonValueKind.Object ||
                GetOptionalBool(root, "draft") ||
                GetOptionalBool(root, "prerelease") ||
                !root.TryGetProperty("tag_name", out JsonElement tagProp) ||
                tagProp.ValueKind != JsonValueKind.String)
            {
                return CheckResult.Fail(UiStrings.Pick(
                    lang,
                    "No valid stable release was returned. You can open the Releases page to check manually.",
                    "未获取到有效的正式版信息。你可以打开下载页面手动查看。"));
            }

            string tag = tagProp.GetString() ?? string.Empty;
            if (!TryParseStableTag(tag, out Version latest))
            {
                return CheckResult.Fail(UiStrings.Pick(
                    lang,
                    "The latest release tag could not be parsed as a stable version. You can open the Releases page to check manually.",
                    "无法解析最新正式版版本号。你可以打开下载页面手动查看。"));
            }

            return CheckResult.Ok(latest, IsNewer(tag, current));
        }
        catch (OperationCanceledException)
        {
            return CheckResult.Fail(UiStrings.Pick(
                lang,
                "The version check timed out. Please check your network connection or open the Releases page directly.",
                "检查更新超时。请检查网络连接，或直接打开下载页面查看。"));
        }
        catch (HttpRequestException)
        {
            return CheckResult.Fail(UiStrings.Pick(
                lang,
                "Unable to reach GitHub. You may be offline or blocked by a proxy/firewall. You can open the Releases page manually when online.",
                "无法连接到 GitHub，当前可能处于离线状态或被代理/防火墙拦截。联网后可手动打开下载页面查看。"));
        }
        catch (JsonException)
        {
            return CheckResult.Fail(UiStrings.Pick(
                lang,
                "Received an unreadable response from GitHub. You can open the Releases page to check manually.",
                "GitHub 返回的数据无法解析。你可以打开下载页面手动查看。"));
        }
        catch (Exception)
        {
            return CheckResult.Fail(UiStrings.Pick(
                lang,
                "Version check failed unexpectedly. You can open the Releases page to check manually.",
                "检查更新时发生意外错误。你可以打开下载页面手动查看。"));
        }
    }

    private static void ShowResultDialog(
        IWin32Window? owner,
        UiLanguage lang,
        Version current,
        string assetName,
        CheckResult result)
    {
        string currentText = "v" + FormatVersion(current);
        string caption = UiStrings.Pick(lang, "Check for Updates", "检查更新");
        string heading;
        string body;
        TaskDialogIcon icon;

        if (!result.Success)
        {
            heading = UiStrings.Pick(lang, "Unable to check for updates", "无法检查更新");
            icon = TaskDialogIcon.Warning;
            body = lang == UiLanguage.ZhHans
                ? $"{result.Error}\n\n当前版本：{currentText}\n本机适用安装包：{assetName}"
                : $"{result.Error}\n\nCurrent version: {currentText}\nPackage for this PC: {assetName}";
        }
        else if (result.UpdateAvailable)
        {
            string latestText = "v" + FormatVersion(result.LatestVersion!);
            heading = UiStrings.Pick(lang, "A newer version is available", "发现新版本");
            icon = TaskDialogIcon.Information;
            body = lang == UiLanguage.ZhHans
                ? $"当前版本：{currentText}\n最新版本：{latestText}\n本机适用安装包：{assetName}\n\n升级步骤：\n1. 打开下载页面获取 {assetName}。\n2. 退出 Super Decoder 应用。\n3. 将新下载的 ZIP 完整解压到新目录。\n4. 运行 Update.cmd 仅升级应用（卡片与设置会保留）；从 2.0.0 升级、启用模拟电视或 Connector 有变更时，请先关闭 SDR# 后运行 Install.cmd。"
                : $"Current version: {currentText}\nLatest version: {latestText}\nPackage for this PC: {assetName}\n\nTo upgrade:\n1. Download {assetName} from the Releases page.\n2. Exit Super Decoder.\n3. Extract the entire fresh ZIP archive.\n4. Run Update.cmd to upgrade the app only (cards and settings preserved). When upgrading from 2.0.0, enabling analog TV, or when Connector changed, close SDR# and run Install.cmd instead.";
        }
        else
        {
            string latestText = "v" + FormatVersion(result.LatestVersion!);
            heading = UiStrings.Pick(lang, "You are up to date", "当前已是最新版本");
            icon = TaskDialogIcon.Information;
            body = lang == UiLanguage.ZhHans
                ? $"当前版本：{currentText}\n最新版本：{latestText}\n本机适用安装包：{assetName}"
                : $"Current version: {currentText}\nLatest version: {latestText}\nPackage for this PC: {assetName}";
        }

        var openButton = new TaskDialogButton(UiStrings.Pick(lang, "Open Releases Page", "打开下载页面"));
        var closeButton = new TaskDialogButton(UiStrings.Pick(lang, "Close", "关闭"));

        var page = new TaskDialogPage
        {
            Caption = caption,
            Heading = heading,
            Text = body,
            Icon = icon,
            AllowCancel = true,
            DefaultButton = result.UpdateAvailable ? openButton : closeButton,
            Buttons = { openButton, closeButton }
        };

        TaskDialogButton clicked = owner is null
            ? TaskDialog.ShowDialog(page)
            : TaskDialog.ShowDialog(owner, page);

        if (clicked == openButton)
        {
            OpenReleasesPage(owner, lang);
        }
    }

    private static void OpenReleasesPage(IWin32Window? owner, UiLanguage lang)
    {
        try
        {
            Process.Start(new ProcessStartInfo(ReleasesPageUrl)
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                owner,
                UiStrings.Pick(lang, "Unable to open browser: ", "无法打开浏览器：") + ex.Message + "\n\n" + ReleasesPageUrl,
                UiStrings.Pick(lang, "Check for Updates", "检查更新"),
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }
    }

    private static bool IsRateLimited(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            return true;
        }

        if (response.StatusCode == HttpStatusCode.Forbidden &&
            response.Headers.TryGetValues("X-RateLimit-Remaining", out IEnumerable<string>? values))
        {
            foreach (string value in values)
            {
                if (string.Equals(value.Trim(), "0", StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool GetOptionalBool(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out JsonElement prop) && prop.ValueKind == JsonValueKind.True;

    private static Version GetCurrentVersion() =>
        typeof(ReleaseCheck).Assembly.GetName().Version ?? new Version(0, 0, 0, 0);

    private static string GetAssetName() => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X86 => "SuperDecoder-Windows-x86.zip",
        Architecture.Arm64 => "SuperDecoder-Windows-arm64.zip",
        _ => "SuperDecoder-Windows-x64.zip"
    };

    private static bool TryParseStableTag(string? tag, out Version version)
    {
        version = new Version(0, 0, 0, 0);
        if (string.IsNullOrWhiteSpace(tag))
        {
            return false;
        }

        ReadOnlySpan<char> span = tag.AsSpan().Trim();
        if (span.Length > 0 && (span[0] == 'v' || span[0] == 'V'))
        {
            span = span[1..];
        }

        if (span.IsEmpty)
        {
            return false;
        }

        foreach (char c in span)
        {
            if ((c < '0' || c > '9') && c != '.')
            {
                return false;
            }
        }

        if (!Version.TryParse(span, out Version? parsed) || parsed is null)
        {
            return false;
        }

        version = Normalize(parsed);
        return true;
    }

    private static Version Normalize(Version v) =>
        new(v.Major, v.Minor, Math.Max(0, v.Build), Math.Max(0, v.Revision));

    private static string FormatVersion(Version version)
    {
        Version v = Normalize(version);
        return v.Revision > 0 ? v.ToString(4) : v.ToString(3);
    }

    private readonly record struct CheckResult(bool Success, Version? LatestVersion, bool UpdateAvailable, string? Error)
    {
        public static CheckResult Ok(Version latest, bool updateAvailable) => new(true, latest, updateAvailable, null);
        public static CheckResult Fail(string error) => new(false, null, false, error);
    }
}
