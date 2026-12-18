using System.Buffers;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace SuperDecoder;

/// <summary>
/// Generates self-contained, offline, bilingual (zh-CN / en) HTML radio reception cards.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class Cards
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly record struct ModeDescriptor(string DisplayName, string CategoryZh, string CategoryEn);

    private const string CardStylesheet = """
        :root {
            color-scheme: light dark;
            --bg-page: #eef2f6;
            --bg-card: #ffffff;
            --bg-subtle: #f6f8fb;
            --bg-terminal: #0f172a;
            --bg-frame: #0b1120;
            --fg-primary: #0f172a;
            --fg-secondary: #475569;
            --fg-muted: #64748b;
            --fg-terminal: #e2e8f0;
            --accent: #0369a1;
            --accent-soft: #e0f2fe;
            --accent-text: #075985;
            --border: #cbd5e1;
            --border-subtle: #e2e8f0;
            --shadow: 0 12px 32px -8px rgba(15, 23, 42, 0.12);
        }
        @media (prefers-color-scheme: dark) {
            :root {
                --bg-page: #090d16;
                --bg-card: #111827;
                --bg-subtle: #182234;
                --bg-terminal: #070b14;
                --bg-frame: #050811;
                --fg-primary: #f1f5f9;
                --fg-secondary: #cbd5e1;
                --fg-muted: #94a3b8;
                --fg-terminal: #e2e8f0;
                --accent: #38bdf8;
                --accent-soft: rgba(56, 189, 248, 0.14);
                --accent-text: #7dd3fc;
                --border: #283548;
                --border-subtle: #1e293b;
                --shadow: 0 16px 40px -8px rgba(0, 0, 0, 0.55);
            }
        }
        *, *::before, *::after {
            box-sizing: border-box;
        }
        body {
            margin: 0;
            padding: 28px 16px;
            background: var(--bg-page);
            color: var(--fg-primary);
            font-family: "Segoe UI", "PingFang SC", "Microsoft YaHei UI", "Microsoft YaHei", system-ui, -apple-system, sans-serif;
            line-height: 1.55;
            -webkit-font-smoothing: antialiased;
        }
        .card {
            max-width: 880px;
            margin: 0 auto;
            background: var(--bg-card);
            border: 1px solid var(--border);
            border-radius: 16px;
            box-shadow: var(--shadow);
            overflow: hidden;
        }
        .card-header {
            padding: 24px 28px;
            background: linear-gradient(135deg, var(--bg-subtle) 0%, var(--bg-card) 100%);
            border-bottom: 1px solid var(--border);
            display: flex;
            flex-wrap: wrap;
            align-items: flex-start;
            justify-content: space-between;
            gap: 16px;
        }
        .eyebrow {
            margin: 0 0 6px 0;
            font-size: 0.76rem;
            font-weight: 700;
            letter-spacing: 0.08em;
            text-transform: uppercase;
            color: var(--accent);
        }
        .title {
            margin: 0;
            font-size: 1.45rem;
            font-weight: 700;
            line-height: 1.25;
        }
        .subtitle {
            margin: 4px 0 0 0;
            font-size: 0.88rem;
            color: var(--fg-secondary);
        }
        .freq-badge {
            text-align: right;
            background: var(--accent-soft);
            color: var(--accent-text);
            border: 1px solid var(--border);
            border-radius: 12px;
            padding: 10px 16px;
            min-width: 190px;
        }
        .freq-primary {
            display: block;
            font-family: "Cascadia Mono", "Consolas", ui-monospace, monospace;
            font-size: 1.25rem;
            font-weight: 700;
            letter-spacing: 0.01em;
        }
        .freq-sub {
            display: block;
            font-family: "Cascadia Mono", "Consolas", ui-monospace, monospace;
            font-size: 0.76rem;
            opacity: 0.88;
            margin-top: 2px;
        }
        .card-body {
            padding: 24px 28px;
            display: flex;
            flex-direction: column;
            gap: 22px;
        }
        .meta-grid {
            margin: 0;
            display: grid;
            grid-template-columns: repeat(auto-fit, minmax(240px, 1fr));
            gap: 12px;
        }
        .meta-item {
            margin: 0;
            padding: 12px 14px;
            background: var(--bg-subtle);
            border: 1px solid var(--border-subtle);
            border-radius: 10px;
        }
        .meta-label {
            margin: 0 0 4px 0;
            font-size: 0.76rem;
            font-weight: 600;
            color: var(--fg-muted);
            display: flex;
            justify-content: space-between;
            gap: 8px;
        }
        .meta-value {
            margin: 0;
            font-size: 0.96rem;
            font-weight: 600;
            color: var(--fg-primary);
            overflow-wrap: anywhere;
        }
        .meta-detail {
            display: block;
            margin-top: 2px;
            font-size: 0.78rem;
            font-weight: 400;
            color: var(--fg-secondary);
        }
        .mono {
            font-family: "Cascadia Mono", "Consolas", ui-monospace, monospace;
        }
        .panel {
            border: 1px solid var(--border);
            border-radius: 12px;
            overflow: hidden;
            background: var(--bg-card);
        }
        .panel-header {
            padding: 10px 16px;
            background: var(--bg-subtle);
            border-bottom: 1px solid var(--border-subtle);
            display: flex;
            flex-wrap: wrap;
            align-items: center;
            justify-content: space-between;
            gap: 8px;
        }
        .panel-title {
            margin: 0;
            font-size: 0.86rem;
            font-weight: 700;
            color: var(--fg-primary);
        }
        .panel-meta {
            font-size: 0.76rem;
            color: var(--fg-muted);
            font-family: "Cascadia Mono", "Consolas", ui-monospace, monospace;
        }
        .image-frame {
            margin: 0;
            padding: 18px;
            background: var(--bg-frame);
            display: flex;
            justify-content: center;
            align-items: center;
        }
        .image-frame img {
            display: block;
            max-width: 100%;
            height: auto;
            border: 1px solid rgba(255, 255, 255, 0.14);
            border-radius: 4px;
        }
        .decoded-text {
            margin: 0;
            padding: 16px 18px;
            background: var(--bg-terminal);
            color: var(--fg-terminal);
            font-family: "Cascadia Mono", "Consolas", ui-monospace, monospace;
            font-size: 0.9rem;
            line-height: 1.6;
            white-space: pre-wrap;
            overflow-wrap: anywhere;
            word-break: break-word;
            max-height: 520px;
            overflow-y: auto;
        }
        .notes-body {
            margin: 0;
            padding: 14px 16px;
            font-size: 0.93rem;
            color: var(--fg-primary);
            white-space: pre-wrap;
            overflow-wrap: anywhere;
        }
        .notes-empty {
            margin: 0;
            padding: 14px 16px;
            font-size: 0.88rem;
            font-style: italic;
            color: var(--fg-muted);
        }
        .card-footer {
            padding: 14px 28px;
            background: var(--bg-subtle);
            border-top: 1px solid var(--border-subtle);
            display: flex;
            flex-wrap: wrap;
            justify-content: space-between;
            gap: 8px;
            font-size: 0.76rem;
            color: var(--fg-muted);
        }
        @media (max-width: 600px) {
            body { padding: 12px 8px; }
            .card-header, .card-body, .card-footer { padding-left: 16px; padding-right: 16px; }
            .freq-badge { width: 100%; text-align: left; }
        }
        @media print {
            body { background: #ffffff; padding: 0; color: #000000; }
            .card { box-shadow: none; border: 1px solid #94a3b8; max-width: 100%; }
            .decoded-text { max-height: none; overflow: visible; }
            .panel, .meta-item { break-inside: avoid; }
        }
        """;

    /// <summary>
    /// Saves a reception snapshot and operator notes as a self-contained bilingual HTML card without overwriting existing files.
    /// </summary>
    /// <param name="directory">Target directory where the card file will be created.</param>
    /// <param name="snapshot">Decoded receiver snapshot to serialize.</param>
    /// <param name="notes">Optional user notes to include on the card.</param>
    /// <returns>The absolute path of the newly written HTML reception card.</returns>
    public static string Save(string directory, Snapshot snapshot, string notes)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new ArgumentException("Card output directory cannot be null or whitespace.", nameof(directory));
        }

        ArgumentNullException.ThrowIfNull(snapshot);

        if (snapshot.Mode is Mode.Auto or Mode.LiveDigitalTv || !Enum.IsDefined(snapshot.Mode))
        {
            throw new InvalidOperationException($"Mode '{snapshot.Mode}' cannot be exported as a reception card.");
        }

        bool hasText = !string.IsNullOrEmpty(snapshot.Text);
        bool hasImage = snapshot.Argb is not null;
        if (!hasText && !hasImage)
        {
            throw new InvalidOperationException("Cannot save an empty reception card without decoded text or image data.");
        }

        if (hasImage && (snapshot.Width <= 0 || snapshot.Height <= 0 || snapshot.Argb!.LongLength < (long)snapshot.Width * snapshot.Height))
        {
            throw new InvalidOperationException("Snapshot image dimensions or ARGB pixel buffer length are invalid.");
        }

        string fullDirectory = Path.GetFullPath(directory);
        Directory.CreateDirectory(fullDirectory);

        DateTimeOffset utcNow = DateTimeOffset.UtcNow;
        string? pngBase64 = hasImage
            ? EncodePngBase64(snapshot.Argb!, snapshot.Width, snapshot.Height)
            : null;

        string html = BuildHtml(snapshot, notes ?? string.Empty, utcNow, pngBase64);
        return WriteAtomicallyNoOverwrite(fullDirectory, snapshot, utcNow, html);
    }

    /// <summary>
    /// Encodes a row-major ARGB buffer into a Base64 PNG string using <see cref="Bitmap.LockBits(Rectangle, ImageLockMode, PixelFormat)"/>.
    /// </summary>
    private static string EncodePngBase64(int[] argb, int width, int height)
    {
        using var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        var rect = new Rectangle(0, 0, width, height);
        BitmapData bitmapData = bitmap.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        int[] rowBuffer = ArrayPool<int>.Shared.Rent(width);
        try
        {
            nint scan0 = bitmapData.Scan0;
            int stride = bitmapData.Stride;

            for (int y = 0; y < height; y++)
            {
                ReadOnlySpan<int> sourceRow = argb.AsSpan(y * width, width);
                for (int x = 0; x < width; x++)
                {
                    // Ensure full opacity as specified by ISink opaque ARGB line semantics.
                    rowBuffer[x] = sourceRow[x] | unchecked((int)0xFF000000);
                }

                Marshal.Copy(rowBuffer, 0, scan0 + (nint)y * stride, width);
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(rowBuffer);
            bitmap.UnlockBits(bitmapData);
        }

        using var pngStream = new MemoryStream();
        bitmap.Save(pngStream, ImageFormat.Png);

        return pngStream.TryGetBuffer(out ArraySegment<byte> buffer)
            ? Convert.ToBase64String(buffer.AsSpan())
            : Convert.ToBase64String(pngStream.ToArray());
    }

    /// <summary>
    /// Stages the card to a unique temporary file in the destination directory and atomically renames without overwriting.
    /// </summary>
    private static string WriteAtomicallyNoOverwrite(string fullDirectory, Snapshot snapshot, DateTimeOffset utcNow, string html)
    {
        string timestamp = utcNow.ToString("yyyyMMdd-HHmmssfff'Z'", CultureInfo.InvariantCulture);
        string freqToken = snapshot.Frequency > 0
            ? $"-{snapshot.Frequency.ToString(CultureInfo.InvariantCulture)}Hz"
            : string.Empty;
        string baseStem = $"card-{timestamp}-{snapshot.Mode}{freqToken}";

        string tempPath = Path.Combine(fullDirectory, $".{baseStem}-{Guid.NewGuid():N}.tmp");
        bool published = false;
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 32768))
            {
                using (var writer = new StreamWriter(stream, Utf8NoBom, bufferSize: 32768, leaveOpen: true))
                {
                    writer.Write(html);
                    writer.Flush();
                }

                stream.Flush(flushToDisk: true);
            }

            for (int attempt = 0; attempt < 10_000; attempt++)
            {
                string suffix = attempt switch
                {
                    0 => string.Empty,
                    < 64 => $"-{(attempt + 1).ToString(CultureInfo.InvariantCulture)}",
                    _ => $"-{Guid.NewGuid().ToString("N")[..8]}"
                };

                string targetPath = Path.Combine(fullDirectory, $"{baseStem}{suffix}.html");
                if (File.Exists(targetPath))
                {
                    continue;
                }

                try
                {
                    File.Move(tempPath, targetPath, overwrite: false);
                    published = true;
                    return Path.GetFullPath(targetPath);
                }
                catch (IOException) when (File.Exists(targetPath))
                {
                    // Another writer claimed this filename concurrently; retry with the next candidate.
                }
            }

            throw new IOException("Unable to create a unique reception card filename without overwriting existing files.");
        }
        finally
        {
            if (!published)
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch
                {
                    // Suppress cleanup errors so the primary failure exception is not masked.
                }
            }
        }
    }

    private static string BuildHtml(Snapshot snapshot, string notes, DateTimeOffset utcNow, string? pngBase64)
    {
        ModeDescriptor modeInfo = DescribeMode(snapshot.Mode);
        string modeCode = snapshot.Mode.ToString();
        (string freqPrimary, string freqSecondary) = FormatFrequency(snapshot.Frequency);
        string detector = string.IsNullOrWhiteSpace(snapshot.Detector) ? "未指定 / Unspecified" : snapshot.Detector.Trim();
        string safeSource = SanitizeSource(snapshot.Source);
        string utcIso = utcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        string utcDisplay = utcNow.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
        string confidenceDisplay = FormatConfidence(snapshot.Confidence);

        int estimatedCapacity = 12_288 + (pngBase64?.Length ?? 0) + (snapshot.Text?.Length ?? 0) + notes.Length;
        var sb = new StringBuilder(estimatedCapacity);

        sb.AppendLine("<!DOCTYPE html>");
        sb.AppendLine("<html lang=\"zh-CN\">");
        sb.AppendLine("<head>");
        sb.AppendLine("  <meta charset=\"utf-8\">");
        sb.AppendLine("  <meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; script-src 'none'; style-src 'unsafe-inline'; img-src data:; font-src 'none'; connect-src 'none'; object-src 'none'; media-src 'none'; base-uri 'none'; form-action 'none'\">");
        sb.AppendLine("  <meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">");
        sb.Append("  <title>无线电接收卡片 / Radio Reception Card — ");
        AppendHtmlEscaped(sb, modeInfo.DisplayName);
        sb.Append(" · ");
        AppendHtmlEscaped(sb, freqPrimary);
        sb.AppendLine("</title>");
        sb.AppendLine("  <style>");
        sb.AppendLine(CardStylesheet);
        sb.AppendLine("  </style>");
        sb.AppendLine("</head>");
        sb.AppendLine("<body>");
        sb.AppendLine("  <main class=\"card\">");

        // Header
        sb.AppendLine("    <header class=\"card-header\">");
        sb.AppendLine("      <div>");
        sb.AppendLine("        <p class=\"eyebrow\">SuperDecoder · 无线电接收记录卡 / Radio Reception Card</p>");
        sb.Append("        <h1 class=\"title\">");
        AppendHtmlEscaped(sb, modeInfo.DisplayName);
        sb.Append(" (");
        AppendHtmlEscaped(sb, modeCode);
        sb.AppendLine(")</h1>");
        sb.Append("        <p class=\"subtitle\">");
        AppendHtmlEscaped(sb, modeInfo.CategoryZh);
        sb.Append(" · ");
        AppendHtmlEscaped(sb, modeInfo.CategoryEn);
        sb.AppendLine("</p>");
        sb.AppendLine("      </div>");
        sb.AppendLine("      <div class=\"freq-badge\">");
        sb.Append("        <span class=\"freq-primary\">");
        AppendHtmlEscaped(sb, freqPrimary);
        sb.AppendLine("</span>");
        sb.Append("        <span class=\"freq-sub\">");
        AppendHtmlEscaped(sb, freqSecondary);
        sb.AppendLine("</span>");
        sb.AppendLine("      </div>");
        sb.AppendLine("    </header>");

        sb.AppendLine("    <div class=\"card-body\">");

        // Metadata Grid
        sb.AppendLine("      <section aria-label=\"接收参数 / Reception Parameters\">");
        sb.AppendLine("        <dl class=\"meta-grid\">");

        AppendMetaItem(sb, "频率", "Frequency", freqPrimary, freqSecondary, monoValue: true);
        AppendMetaItem(sb, "接收检波器", "Reception Detector", detector, $"置信度 / Confidence: {confidenceDisplay}", monoValue: false);
        AppendMetaItem(sb, "解码模式", "Decoded Mode", $"{modeInfo.DisplayName} ({modeCode})", $"{modeInfo.CategoryZh} / {modeInfo.CategoryEn}", monoValue: false);

        sb.AppendLine("          <div class=\"meta-item\">");
        sb.AppendLine("            <dt class=\"meta-label\"><span>协调世界时</span><span>Date (UTC)</span></dt>");
        sb.Append("            <dd class=\"meta-value mono\"><time datetime=\"");
        AppendHtmlEscaped(sb, utcIso);
        sb.Append("\">");
        AppendHtmlEscaped(sb, utcDisplay);
        sb.AppendLine("</time></dd>");
        sb.AppendLine("          </div>");

        string? sourceDetail = snapshot.Drops > 0
            ? $"丢帧 / Drops: {snapshot.Drops.ToString(CultureInfo.InvariantCulture)}"
            : null;
        AppendMetaItem(sb, "信号源", "Source", safeSource, sourceDetail, monoValue: false);

        sb.AppendLine("        </dl>");
        sb.AppendLine("      </section>");

        // Optional Embedded PNG Image Section
        if (pngBase64 is not null)
        {
            string dimensions = $"{snapshot.Width.ToString(CultureInfo.InvariantCulture)} × {snapshot.Height.ToString(CultureInfo.InvariantCulture)} px · PNG";
            sb.AppendLine("      <section class=\"panel\" aria-label=\"解码图像 / Decoded Image\">");
            sb.AppendLine("        <div class=\"panel-header\">");
            sb.AppendLine("          <h2 class=\"panel-title\">解码图像 / Decoded Image</h2>");
            sb.Append("          <span class=\"panel-meta\">");
            AppendHtmlEscaped(sb, dimensions);
            sb.AppendLine("</span>");
            sb.AppendLine("        </div>");
            sb.AppendLine("        <figure class=\"image-frame\">");
            sb.Append("          <img src=\"data:image/png;base64,");
            sb.Append(pngBase64);
            sb.Append("\" width=\"");
            sb.Append(snapshot.Width.ToString(CultureInfo.InvariantCulture));
            sb.Append("\" height=\"");
            sb.Append(snapshot.Height.ToString(CultureInfo.InvariantCulture));
            sb.Append("\" alt=\"解码图像 / Decoded Image (");
            AppendHtmlEscaped(sb, modeCode);
            sb.AppendLine(")\">");
            sb.AppendLine("        </figure>");
            sb.AppendLine("      </section>");
        }

        // Optional Decoded Text Section
        if (!string.IsNullOrEmpty(snapshot.Text))
        {
            string charSummary = $"{snapshot.Text.Length.ToString(CultureInfo.InvariantCulture)} 字符 / chars";
            sb.AppendLine("      <section class=\"panel\" aria-label=\"解码文本 / Decoded Text\">");
            sb.AppendLine("        <div class=\"panel-header\">");
            sb.AppendLine("          <h2 class=\"panel-title\">解码文本 / Decoded Text</h2>");
            sb.Append("          <span class=\"panel-meta\">");
            AppendHtmlEscaped(sb, charSummary);
            sb.AppendLine("</span>");
            sb.AppendLine("        </div>");
            sb.Append("        <pre class=\"decoded-text\">");
            AppendHtmlEscaped(sb, snapshot.Text);
            sb.AppendLine("</pre>");
            sb.AppendLine("      </section>");
        }

        // Operator Notes Section
        sb.AppendLine("      <section class=\"panel\" aria-label=\"备注 / Notes\">");
        sb.AppendLine("        <div class=\"panel-header\">");
        sb.AppendLine("          <h2 class=\"panel-title\">备注 / Notes</h2>");
        sb.AppendLine("          <span class=\"panel-meta\">日志记录 / Operator Log</span>");
        sb.AppendLine("        </div>");
        if (string.IsNullOrWhiteSpace(notes))
        {
            sb.AppendLine("        <p class=\"notes-empty\">无附加备注 / No notes recorded.</p>");
        }
        else
        {
            sb.Append("        <div class=\"notes-body\">");
            AppendHtmlEscaped(sb, notes);
            sb.AppendLine("</div>");
        }

        sb.AppendLine("      </section>");
        sb.AppendLine("    </div>");

        // Footer
        sb.AppendLine("    <footer class=\"card-footer\">");
        sb.AppendLine("      <span>离线自包含接收卡片 · Self-Contained Offline Reception Card</span>");
        sb.Append("      <span class=\"mono\">");
        AppendHtmlEscaped(sb, utcDisplay);
        sb.AppendLine("</span>");
        sb.AppendLine("    </footer>");

        sb.AppendLine("  </main>");
        sb.AppendLine("</body>");
        sb.AppendLine("</html>");

        return sb.ToString();
    }

    private static void AppendMetaItem(StringBuilder sb, string labelZh, string labelEn, string value, string? detail, bool monoValue)
    {
        sb.AppendLine("          <div class=\"meta-item\">");
        sb.Append("            <dt class=\"meta-label\"><span>");
        AppendHtmlEscaped(sb, labelZh);
        sb.Append("</span><span>");
        AppendHtmlEscaped(sb, labelEn);
        sb.AppendLine("</span></dt>");
        sb.Append(monoValue ? "            <dd class=\"meta-value mono\">" : "            <dd class=\"meta-value\">");
        AppendHtmlEscaped(sb, value);
        if (!string.IsNullOrEmpty(detail))
        {
            sb.Append("<span class=\"meta-detail\">");
            AppendHtmlEscaped(sb, detail);
            sb.Append("</span>");
        }

        sb.AppendLine("</dd>");
        sb.AppendLine("          </div>");
    }

    private static (string Primary, string Secondary) FormatFrequency(long frequencyHz)
    {
        if (frequencyHz <= 0)
        {
            return ("未知 / Unknown", "无调谐信息 / No tuning metadata");
        }

        string exactHz = $"{frequencyHz.ToString(CultureInfo.InvariantCulture)} Hz";
        decimal hz = frequencyHz;

        if (frequencyHz >= 1_000_000_000L)
        {
            string ghz = (hz / 1_000_000_000m).ToString("0.000######", CultureInfo.InvariantCulture) + " GHz";
            return (ghz, exactHz);
        }

        if (frequencyHz >= 1_000_000L)
        {
            string mhz = (hz / 1_000_000m).ToString("0.000###", CultureInfo.InvariantCulture) + " MHz";
            return (mhz, exactHz);
        }

        if (frequencyHz >= 1_000L)
        {
            string khz = (hz / 1_000m).ToString("0.0##", CultureInfo.InvariantCulture) + " kHz";
            return (khz, exactHz);
        }

        return (exactHz, "音频 / Audio Frequency");
    }

    private static string FormatConfidence(double confidence)
    {
        if (!double.IsFinite(confidence))
        {
            return "—";
        }

        double clamped = Math.Clamp(confidence, 0.0, 1.0) * 100.0;
        return clamped.ToString("0.0", CultureInfo.InvariantCulture) + "%";
    }

    /// <summary>
    /// Strips directory prefixes, drive letters, UNC server/share roots, and URI credentials so full paths are never exposed.
    /// </summary>
    private static string SanitizeSource(string? source)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            return "未指定 / Unspecified";
        }

        string trimmed = source.Trim().Trim('"').Trim();
        if (trimmed.Length == 0)
        {
            return "未指定 / Unspecified";
        }

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri))
        {
            if (uri.IsFile)
            {
                string fileLeaf = ExtractSafeLeaf(uri.LocalPath);
                return fileLeaf.Length > 0 ? fileLeaf : "本地文件 / Local File";
            }

            if (!string.IsNullOrEmpty(uri.Host))
            {
                return uri.IsDefaultPort ? $"{uri.Scheme}://{uri.Host}" : $"{uri.Scheme}://{uri.Host}:{uri.Port}";
            }
        }

        if (ContainsPathStructure(trimmed))
        {
            string leaf = ExtractSafeLeaf(trimmed);
            return leaf.Length > 0 ? leaf : "本地信号源 / Local Source";
        }

        return trimmed;
    }

    private static bool ContainsPathStructure(string value)
    {
        if (value.Contains('\\'))
        {
            return true;
        }

        if (value.Length >= 2 && char.IsAsciiLetter(value[0]) && value[1] == ':')
        {
            return true;
        }

        if (value is "." or ".." or "~" ||
            value.StartsWith('/') ||
            value.StartsWith("./", StringComparison.Ordinal) ||
            value.StartsWith("../", StringComparison.Ordinal) ||
            value.StartsWith("~/", StringComparison.Ordinal))
        {
            return true;
        }

        // Check for forward-slash directory separators while preserving standalone "I/Q" radio notation.
        for (int i = 0; i < value.Length; i++)
        {
            if (value[i] != '/')
            {
                continue;
            }

            bool isStandaloneIq =
                i > 0 &&
                i + 1 < value.Length &&
                value[i - 1] is 'I' or 'i' &&
                value[i + 1] is 'Q' or 'q' &&
                (i - 1 == 0 || !char.IsLetterOrDigit(value[i - 2])) &&
                (i + 2 == value.Length || (!char.IsLetterOrDigit(value[i + 2]) && value[i + 2] != '.'));

            if (!isStandaloneIq)
            {
                return true;
            }
        }

        return false;
    }

    private static string ExtractSafeLeaf(string pathLike)
    {
        string cleaned = pathLike.Trim().TrimEnd('\\', '/').Trim();
        if (cleaned.Length == 0)
        {
            return string.Empty;
        }

        // Do not expose bare UNC server or share names when no file leaf is present.
        if (cleaned.StartsWith(@"\\", StringComparison.Ordinal) || cleaned.StartsWith("//", StringComparison.Ordinal))
        {
            string[] uncParts = cleaned.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
            if (uncParts.Length <= 2)
            {
                return string.Empty;
            }
        }

        int lastSeparator = cleaned.LastIndexOfAny(['\\', '/']);
        if (lastSeparator >= 0)
        {
            cleaned = cleaned[(lastSeparator + 1)..].Trim();
        }

        if (cleaned.Length >= 2 && char.IsAsciiLetter(cleaned[0]) && cleaned[1] == ':')
        {
            cleaned = cleaned[2..].Trim();
        }

        return cleaned is "" or "." or ".." or "~" ? string.Empty : cleaned;
    }

    private static ModeDescriptor DescribeMode(Mode mode) => mode switch
    {
        Mode.Martin1 => new("Martin 1", "慢扫描电视", "Slow-Scan Television (SSTV)"),
        Mode.Martin2 => new("Martin 2", "慢扫描电视", "Slow-Scan Television (SSTV)"),
        Mode.Scottie1 => new("Scottie 1", "慢扫描电视", "Slow-Scan Television (SSTV)"),
        Mode.Scottie2 => new("Scottie 2", "慢扫描电视", "Slow-Scan Television (SSTV)"),
        Mode.ScottieDx => new("Scottie DX", "慢扫描电视", "Slow-Scan Television (SSTV)"),
        Mode.Robot36 => new("Robot 36", "慢扫描电视", "Slow-Scan Television (SSTV)"),
        Mode.Robot72 => new("Robot 72", "慢扫描电视", "Slow-Scan Television (SSTV)"),
        Mode.PD50 => new("PD 50", "慢扫描电视", "Slow-Scan Television (SSTV)"),
        Mode.PD90 => new("PD 90", "慢扫描电视", "Slow-Scan Television (SSTV)"),
        Mode.PD120 => new("PD 120", "慢扫描电视", "Slow-Scan Television (SSTV)"),
        Mode.PD160 => new("PD 160", "慢扫描电视", "Slow-Scan Television (SSTV)"),
        Mode.PD180 => new("PD 180", "慢扫描电视", "Slow-Scan Television (SSTV)"),
        Mode.PD240 => new("PD 240", "慢扫描电视", "Slow-Scan Television (SSTV)"),
        Mode.PD290 => new("PD 290", "慢扫描电视", "Slow-Scan Television (SSTV)"),
        Mode.Fax60 => new("HF Fax 60 LPM", "短波无线电传真", "Radio Facsimile (WEFAX)"),
        Mode.Fax90 => new("HF Fax 90 LPM", "短波无线电传真", "Radio Facsimile (WEFAX)"),
        Mode.Fax120 => new("HF Fax 120 LPM", "短波无线电传真", "Radio Facsimile (WEFAX)"),
        Mode.Fax240 => new("HF Fax 240 LPM", "短波无线电传真", "Radio Facsimile (WEFAX)"),
        Mode.CW => new("CW Morse", "等幅报摩尔斯电码", "Continuous Wave Telegraphy"),
        Mode.Rtty45 => new("RTTY 45.45 Bd", "无线电传打字", "Radio Teletype (Baudot)"),
        Mode.Rtty50 => new("RTTY 50 Bd", "无线电传打字", "Radio Teletype (Baudot)"),
        Mode.Rtty75 => new("RTTY 75 Bd", "无线电传打字", "Radio Teletype (Baudot)"),
        Mode.Bpsk31 => new("BPSK31", "二进制相移键控", "Binary Phase-Shift Keying"),
        Mode.Bpsk63 => new("BPSK63", "二进制相移键控", "Binary Phase-Shift Keying"),
        Mode.Ax25 => new("AX.25 Packet", "分组无线电数据", "AX.25 Packet Radio"),
        Mode.Dtmf => new("DTMF", "双音多频", "Dual-tone multi-frequency"),
        _ => new(mode.ToString(), "数字无线电模式", "Digital Radio Mode")
    };

    /// <summary>
    /// Escapes untrusted strings for safe HTML insertion, normalizing newlines and dropping binary control noise.
    /// </summary>
    private static void AppendHtmlEscaped(StringBuilder sb, string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return;
        }

        for (int i = 0; i < value.Length; i++)
        {
            char ch = value[i];
            switch (ch)
            {
                case '&':
                    sb.Append("&amp;");
                    break;
                case '<':
                    sb.Append("&lt;");
                    break;
                case '>':
                    sb.Append("&gt;");
                    break;
                case '"':
                    sb.Append("&quot;");
                    break;
                case '\'':
                    sb.Append("&#39;");
                    break;
                case '\r':
                    if (i + 1 < value.Length && value[i + 1] == '\n')
                    {
                        i++;
                    }

                    sb.Append('\n');
                    break;
                default:
                    if (char.IsSurrogate(ch))
                    {
                        if (char.IsHighSurrogate(ch) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                        {
                            sb.Append(ch);
                            sb.Append(value[++i]);
                        }
                        else
                        {
                            sb.Append('\uFFFD');
                        }
                    }
                    else if (ch < ' ' && ch is not ('\n' or '\t'))
                    {
                        // Strip non-printable C0 control bytes produced by noisy bitstreams.
                    }
                    else
                    {
                        sb.Append(ch);
                    }

                    break;
            }
        }
    }
}
