using System.Text.Json;

namespace SuperDecoder;

/// <summary>
/// Persists advanced reception tuning under LocalApplicationData/SuperDecoder.
/// Reads silently on startup; writes only when the operator applies settings.
/// </summary>
internal static class StudioSettingsStore
{
    private const string FolderName = "SuperDecoder";
    private const string FileName = "studio-settings.json";

    internal static string SettingsDirectory
    {
        get
        {
            string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return string.IsNullOrWhiteSpace(root) ? string.Empty : Path.Combine(root, FolderName);
        }
    }

    internal static string SettingsPath
    {
        get
        {
            string dir = SettingsDirectory;
            return string.IsNullOrEmpty(dir) ? string.Empty : Path.Combine(dir, FileName);
        }
    }

    public static Tuning LoadOrDefault()
    {
        try
        {
            string path = SettingsPath;
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                return new Tuning();
            }

            using JsonDocument doc = JsonDocument.Parse(File.ReadAllBytes(path));
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new Tuning();
            }

            var defaults = new Tuning();
            AlignmentMode alignment = defaults.Alignment;
            if (root.TryGetProperty("alignment", out JsonElement alignmentEl) &&
                alignmentEl.ValueKind == JsonValueKind.String &&
                Enum.TryParse(alignmentEl.GetString(), ignoreCase: true, out AlignmentMode parsedAlignment) &&
                Enum.IsDefined(parsedAlignment))
            {
                alignment = parsedAlignment;
            }

            var loaded = new Tuning
            {
                Alignment = alignment,
                ClockPpm = ReadDouble(root, "clockPpm", defaults.ClockPpm),
                PhaseMs = ReadDouble(root, "phaseMs", defaults.PhaseMs),
                LoopGain = ReadDouble(root, "loopGain", defaults.LoopGain),
                HoldoverLines = ReadInt(root, "holdoverLines", defaults.HoldoverLines),
                Headerless = ReadBool(root, "headerless", defaults.Headerless),
                AntiTear = ReadBool(root, "antiTear", defaults.AntiTear),
                QuickCrop = ReadBool(root, "quickCrop", defaults.QuickCrop),
                ImmediateImage = ReadBool(root, "immediateImage", defaults.ImmediateImage),
                TvFm = ReadBool(root, "tvFm", defaults.TvFm),
                TvInvert = ReadBool(root, "tvInvert", defaults.TvInvert),
                CwPitchHz = ReadInt(root, "cwPitchHz", defaults.CwPitchHz),
                CwWpm = ReadInt(root, "cwWpm", defaults.CwWpm),
                CwSnrDb = ReadDouble(root, "cwSnrDb", defaults.CwSnrDb),
                GateDb = ReadDouble(root, "gateDb", defaults.GateDb),
                MinConfidence = ReadDouble(root, "minConfidence", defaults.MinConfidence),
                AudioHistorySeconds = ReadInt(root, "audioHistorySeconds", defaults.AudioHistorySeconds)
            };

            return Sanitize(loaded);
        }
        catch
        {
            return new Tuning();
        }
    }

    public static bool Save(Tuning tuning)
    {
        try
        {
            string path = SettingsPath;
            if (string.IsNullOrEmpty(path))
            {
                return false;
            }

            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            Tuning t = Sanitize(tuning);
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
            {
                writer.WriteStartObject();
                writer.WriteString("alignment", t.Alignment.ToString());
                writer.WriteNumber("clockPpm", t.ClockPpm);
                writer.WriteNumber("phaseMs", t.PhaseMs);
                writer.WriteNumber("loopGain", t.LoopGain);
                writer.WriteNumber("holdoverLines", t.HoldoverLines);
                writer.WriteBoolean("headerless", t.Headerless);
                writer.WriteBoolean("antiTear", t.AntiTear);
                writer.WriteBoolean("quickCrop", t.QuickCrop);
                writer.WriteBoolean("immediateImage", t.ImmediateImage);
                writer.WriteBoolean("tvFm", t.TvFm);
                writer.WriteBoolean("tvInvert", t.TvInvert);
                writer.WriteNumber("cwPitchHz", t.CwPitchHz);
                writer.WriteNumber("cwWpm", t.CwWpm);
                writer.WriteNumber("cwSnrDb", t.CwSnrDb);
                writer.WriteNumber("gateDb", t.GateDb);
                writer.WriteNumber("minConfidence", t.MinConfidence);
                writer.WriteNumber("audioHistorySeconds", t.AudioHistorySeconds);
                writer.WriteEndObject();
            }

            string tempPath = path + ".tmp";
            File.WriteAllBytes(tempPath, stream.ToArray());
            File.Move(tempPath, path, overwrite: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Clamps every field to its documented range and repairs invalid CW auto values.
    /// </summary>
    public static Tuning Sanitize(Tuning t)
    {
        int holdover = Math.Clamp(t.HoldoverLines, 1, 40);
        int cwPitch = t.CwPitchHz <= 0 ? 0 : Math.Clamp(t.CwPitchHz, 250, 1400);
        int cwWpm = t.CwWpm <= 0 ? 0 : Math.Clamp(t.CwWpm, 5, 50);

        return t with
        {
            Alignment = Enum.IsDefined(t.Alignment) ? t.Alignment : AlignmentMode.Adaptive,
            ClockPpm = ClampFinite(t.ClockPpm, -6000.0, 6000.0, 0.0),
            PhaseMs = ClampFinite(t.PhaseMs, -100.0, 100.0, 0.0),
            LoopGain = ClampFinite(t.LoopGain, 0.1, 2.0, 1.0),
            HoldoverLines = holdover,
            CwPitchHz = cwPitch,
            CwWpm = cwWpm,
            CwSnrDb = ClampFinite(t.CwSnrDb, 3.0, 24.0, 7.0),
            GateDb = ClampFinite(t.GateDb, -120.0, -20.0, -85.0),
            MinConfidence = ClampFinite(t.MinConfidence, 0.35, 0.95, 0.55),
            AudioHistorySeconds = Math.Clamp(t.AudioHistorySeconds, AudioHistory.MinSeconds, AudioHistory.MaxAllowedSeconds)
        };
    }

    private static double ClampFinite(double value, double min, double max, double fallback)
    {
        if (!double.IsFinite(value))
        {
            return fallback;
        }

        return Math.Clamp(value, min, max);
    }

    private static double ReadDouble(JsonElement root, string name, double fallback)
    {
        if (root.TryGetProperty(name, out JsonElement el) &&
            el.ValueKind == JsonValueKind.Number &&
            el.TryGetDouble(out double value) &&
            double.IsFinite(value))
        {
            return value;
        }

        return fallback;
    }

    private static int ReadInt(JsonElement root, string name, int fallback)
    {
        if (root.TryGetProperty(name, out JsonElement el) &&
            el.ValueKind == JsonValueKind.Number &&
            el.TryGetInt32(out int value))
        {
            return value;
        }

        return fallback;
    }

    private static bool ReadBool(JsonElement root, string name, bool fallback)
    {
        if (root.TryGetProperty(name, out JsonElement el) &&
            el.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return el.GetBoolean();
        }

        return fallback;
    }
}
