using System.Windows.Forms;

namespace SuperDecoder;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (LaunchOptionsParser.IsSelfTestInvocation(args))
        {
            return LaunchSelfTest.Run();
        }

        ApplicationConfiguration.Initialize();
        UiLanguage lang = DetectUiLanguage();

        if (!LaunchOptionsParser.TryParse(args, lang, out LaunchOptions? options, out string? parseError) || options is null)
        {
            ShowError(
                lang,
                parseError ?? UiStrings.Pick(lang, "Invalid command-line arguments.", "命令行参数无效。"));
            return 2;
        }

        try
        {
            using var instance = LaunchSingleInstance.Acquire(options);
            if (!instance.IsPrimary)
            {
                instance.TryActivateExisting();
                return 0;
            }

            using var form = new StudioForm(options.SourcePid);
            if (form.IsHandleCreated)
            {
                instance.RegisterWindow(form.Handle);
            }

            form.HandleCreated += (_, _) => instance.RegisterWindow(form.Handle);
            form.Shown += (_, _) =>
            {
                instance.RegisterWindow(form.Handle);
                if (options.WavePath is string wavePath)
                {
                    try
                    {
                        form.OpenWave(wavePath);
                    }
                    catch (Exception ex) when (IsRecoverable(ex))
                    {
                        ShowRecoverableError(lang, ex, form);
                    }
                }
            };

            Application.Run(form);
            return 0;
        }
        catch (Exception ex) when (IsRecoverable(ex))
        {
            ShowRecoverableError(lang, ex);
            return 1;
        }
    }

    private static UiLanguage DetectUiLanguage()
    {
        try
        {
            return UiSettings.LoadOrDefault().PreferredLanguage ?? UiStrings.DetectDefaultLanguage();
        }
        catch
        {
            return UiStrings.DetectDefaultLanguage();
        }
    }

    private static bool IsRecoverable(Exception ex) =>
        ex is not OutOfMemoryException
            and not StackOverflowException
            and not AccessViolationException;

    private static void ShowRecoverableError(UiLanguage lang, Exception ex, IWin32Window? owner = null)
    {
        string message = ex switch
        {
            DllNotFoundException or BadImageFormatException or EntryPointNotFoundException =>
                UiStrings.Pick(
                    lang,
                    $"Failed to load the native DSP component (SuperDecoder.Dsp.dll).\n\n{ex.Message}",
                    $"无法加载原生 DSP 组件（SuperDecoder.Dsp.dll）。\n\n{ex.Message}"),
            _ =>
                UiStrings.Pick(
                    lang,
                    $"Super Decoder could not start properly.\n\n{ex.Message}",
                    $"超级解码器启动失败。\n\n{ex.Message}")
        };

        ShowError(lang, message, owner);
    }

    private static void ShowError(UiLanguage lang, string message, IWin32Window? owner = null)
    {
        string title = UiStrings.Pick(lang, "Super Decoder", "超级解码器");
        if (owner is not null)
        {
            MessageBox.Show(owner, message, title, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        else
        {
            MessageBox.Show(message, title, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}
