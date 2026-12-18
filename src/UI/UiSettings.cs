using System.Text;
using System.Text.Json;

namespace SuperDecoder;

/// <summary>
/// Lightweight UI preference storage under LocalApplicationData/SuperDecoder.
/// Reads silently if an existing file is present; writes strictly upon explicit user edits.
/// </summary>
internal sealed class UiSettings
{
    public UiLanguage? PreferredLanguage { get; set; }
    public InputKind InputKind { get; set; } = InputKind.Wav;
    public int SampleRate { get; set; } = 48000;
    public string? LastImportDirectory { get; set; }
    public CardFormat Format { get; set; }
    public CardTemplate Template { get; set; }

    private static string GetSettingsFilePath()
    {
        string baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(baseDir))
        {
            return string.Empty;
        }

        return Path.Combine(baseDir, "SuperDecoder", "ui-settings.json");
    }

    public static UiSettings LoadOrDefault()
    {
        var settings = new UiSettings();
        try
        {
            string path = GetSettingsFilePath();
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                return settings;
            }

            byte[] bytes = File.ReadAllBytes(path);
            using JsonDocument doc = JsonDocument.Parse(bytes);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return settings;
            }

            if (root.TryGetProperty("cardFormat", out var format) && format.ValueKind == JsonValueKind.String &&
                Enum.TryParse<CardFormat>(format.GetString(), out var f) && Enum.IsDefined(f))
                settings.Format = f;
            if (root.TryGetProperty("cardTemplate", out var template) && template.ValueKind == JsonValueKind.String &&
                Enum.TryParse<CardTemplate>(template.GetString(), out var t) && Enum.IsDefined(t))
                settings.Template = t;

            if (root.TryGetProperty("language", out JsonElement langEl) && langEl.ValueKind == JsonValueKind.String)
            {
                string? code = langEl.GetString();
                if (string.Equals(code, "zh", StringComparison.OrdinalIgnoreCase))
                {
                    settings.PreferredLanguage = UiLanguage.ZhHans;
                }
                else if (string.Equals(code, "en", StringComparison.OrdinalIgnoreCase))
                {
                    settings.PreferredLanguage = UiLanguage.En;
                }
            }

            if (root.TryGetProperty("inputKind", out JsonElement kindEl) &&
                kindEl.ValueKind == JsonValueKind.String &&
                Enum.TryParse(kindEl.GetString(), ignoreCase: true, out InputKind parsedKind) &&
                Enum.IsDefined(parsedKind))
            {
                settings.InputKind = parsedKind;
            }

            if (root.TryGetProperty("sampleRate", out JsonElement rateEl) &&
                rateEl.ValueKind == JsonValueKind.Number &&
                rateEl.TryGetInt32(out int rate) &&
                rate is >= 1000 and <= 50_000_000)
            {
                settings.SampleRate = rate;
            }

            if (root.TryGetProperty("lastImportDirectory", out JsonElement dirEl) &&
                dirEl.ValueKind == JsonValueKind.String)
            {
                string? dir = dirEl.GetString();
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    settings.LastImportDirectory = dir;
                }
            }
        }
        catch
        {
            // Ignore malformed or inaccessible settings and use safe defaults.
        }

        return settings;
    }

    /// <summary>
    /// Persists settings to LocalApplicationData/SuperDecoder. Must only be invoked on user edits.
    /// </summary>
    public void SaveOnUserEdit()
    {
        try
        {
            string path = GetSettingsFilePath();
            if (string.IsNullOrEmpty(path))
            {
                return;
            }

            string? dir = Path.GetDirectoryName(path);
            if (string.IsNullOrEmpty(dir))
            {
                return;
            }

            Directory.CreateDirectory(dir);

            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
            {
                writer.WriteStartObject();
                if (PreferredLanguage.HasValue)
                {
                    writer.WriteString("language", PreferredLanguage.Value == UiLanguage.ZhHans ? "zh" : "en");
                }

                writer.WriteString("inputKind", InputKind.ToString());
                writer.WriteString("cardFormat", Format.ToString());
                writer.WriteString("cardTemplate", Template.ToString());
                writer.WriteNumber("sampleRate", SampleRate);

                if (!string.IsNullOrWhiteSpace(LastImportDirectory))
                {
                    writer.WriteString("lastImportDirectory", LastImportDirectory);
                }

                writer.WriteEndObject();
            }

            string tempPath = path + ".tmp";
            File.WriteAllBytes(tempPath, stream.ToArray());
            File.Move(tempPath, path, overwrite: true);
        }
        catch
        {
            // Non-fatal: UI continues normally if local app data is restricted.
        }
    }
}
