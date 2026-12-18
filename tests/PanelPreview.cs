using System.Drawing.Imaging;
using System.Reflection;
using SuperDecoder;

internal static class PanelPreview
{
    public static void ReleaseChecks(Action<bool, string> check)
    {
        var current = new Version(2, 0, 0);

        check(
            ReleaseCheck.IsNewer("v2.0.1", current) &&
            ReleaseCheck.IsNewer("V2.1.0", current) &&
            ReleaseCheck.IsNewer("3.0", current) &&
            ReleaseCheck.IsNewer("  v2.0.0.1  ", current) &&
            ReleaseCheck.IsNewer("v2.0.1", new Version(2, 0)),
            "ReleaseCheck.IsNewer detects newer stable versions");

        check(
            !ReleaseCheck.IsNewer("v2.0.0", current) &&
            !ReleaseCheck.IsNewer("v2.0", new Version(2, 0, 0, 0)) &&
            !ReleaseCheck.IsNewer("v2.0.0.0", new Version(2, 0)) &&
            !ReleaseCheck.IsNewer("v1.9.9", current) &&
            !ReleaseCheck.IsNewer("2.0.0", new Version(2, 0, 1)),
            "ReleaseCheck.IsNewer rejects equal or older versions");

        check(
            !ReleaseCheck.IsNewer(string.Empty, current) &&
            !ReleaseCheck.IsNewer("   ", current) &&
            !ReleaseCheck.IsNewer("v", current) &&
            !ReleaseCheck.IsNewer("v2.1.0-beta.1", current) &&
            !ReleaseCheck.IsNewer("v2.1.0+build1", current) &&
            !ReleaseCheck.IsNewer("v2", new Version(1, 0, 0)) &&
            !ReleaseCheck.IsNewer("release-2.1.0", current) &&
            !ReleaseCheck.IsNewer("v2.1.0.0.1", current) &&
            !ReleaseCheck.IsNewer(null!, current) &&
            !ReleaseCheck.IsNewer("v3.0.0", null!),
            "ReleaseCheck.IsNewer rejects invalid, prerelease and null inputs");
    }

    public static void Render(Snapshot reception, float[] samples)
    {
        string? path = Environment.GetEnvironmentVariable("SUPERDECODER_PREVIEW");

        float[] wave = samples.Length >= 256 ? samples[^256..] : samples;
        Snapshot live = reception with
        {
            Running = false,
            Source = "Martin-1.wav",
            Wave = wave,
            Level = ComputeLevel(wave)
        };
        Diagnostics diagnostics = AnalyzeSamples(samples);

        foreach (UiLanguage language in Enum.GetValues<UiLanguage>())
        {
            using var form = new StudioForm(null, language);
            form.ShowInTaskbar = false;
            form.StartPosition = FormStartPosition.Manual;
            form.Location = new Point(-32000, -32000);
            form.Size = new Size(1200, 860);

            EnsureControlsCreated(form);
            form.Show();
            Application.DoEvents();

            DecoderPanel? panel = GetField<DecoderPanel>(form, "_panel");
            LiveViewerControl? viewer = GetField<LiveViewerControl>(form, "_viewer");
            DiagnosticsPanel? diagnosticsPanel = GetField<DiagnosticsPanel>(form, "_diagnosticsPanel");

            StopTimers(form);
            StopTimers(panel);

            InvokeRenderSnapshot(panel, live);
            viewer?.UpdateSnapshot(live);
            diagnosticsPanel?.UpdateDiagnostics(diagnostics, live.Mode);

            form.PerformLayout();
            form.Refresh();
            Application.DoEvents();

            using var view = new Bitmap(form.Width, form.Height);
            form.DrawToBitmap(view, new Rectangle(Point.Empty, form.Size));
            if (!string.IsNullOrWhiteSpace(path))
                view.Save(path + language + ".png", ImageFormat.Png);
            form.Size = new Size(800, 600);
            form.PerformLayout();
            Application.DoEvents();
            using var compact = new Bitmap(form.Width, form.Height);
            form.DrawToBitmap(compact, new Rectangle(Point.Empty, form.Size));
            if (!string.IsNullOrWhiteSpace(path))
                compact.Save(path + language + "-compact.png", ImageFormat.Png);
            form.Hide();
        }
    }

    private static double ComputeLevel(float[] wave)
    {
        if (wave.Length == 0)
        {
            return 0.389;
        }

        double sumSquares = 0;
        for (int i = 0; i < wave.Length; i++)
        {
            double s = wave[i];
            sumSquares += s * s;
        }

        return Math.Clamp(Math.Sqrt(sumSquares / wave.Length), 0.05, 1.0);
    }

    private static Diagnostics AnalyzeSamples(float[] samples)
    {
        if (samples.Length == 0)
        {
            return Diagnostics.Empty;
        }

        var bank = new Bank(Mode.Auto, Quality.Balanced, new Results(Mode.Auto));
        foreach (float[] chunk in samples.Chunk(1024))
        {
            bank.Push(chunk);
        }

        bank.Flush();
        return bank.Metrics.Read();
    }

    private static void EnsureControlsCreated(Control control)
    {
        control.CreateControl();
        foreach (Control child in control.Controls)
        {
            EnsureControlsCreated(child);
        }
    }

    private static void StopTimers(object? target)
    {
        if (target is null)
        {
            return;
        }

        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        foreach (FieldInfo field in target.GetType().GetFields(flags))
        {
            if (field.GetValue(target) is System.Windows.Forms.Timer timer)
            {
                timer.Stop();
            }
        }
    }

    private static T? GetField<T>(object instance, string name) where T : class
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        Type type = instance.GetType();
        if (type.GetField(name, flags)?.GetValue(instance) is T direct)
        {
            return direct;
        }

        foreach (FieldInfo field in type.GetFields(flags))
        {
            if (typeof(T).IsAssignableFrom(field.FieldType) && field.GetValue(instance) is T fallback)
            {
                return fallback;
            }
        }

        return null;
    }

    private static void InvokeRenderSnapshot(DecoderPanel? panel, Snapshot snapshot)
    {
        if (panel is null)
        {
            return;
        }

        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        Type type = panel.GetType();
        MethodInfo? method = type.GetMethod("RenderSnapshot", flags, binder: null, [typeof(Snapshot), typeof(bool)], modifiers: null);
        if (method is not null)
        {
            method.Invoke(panel, [snapshot, true]);
            return;
        }

        type.GetMethod("RenderSnapshot", flags, binder: null, [typeof(Snapshot)], modifiers: null)
            ?.Invoke(panel, [snapshot]);
    }
}
