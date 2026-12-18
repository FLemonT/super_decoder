using System.Drawing;
using System.Drawing.Drawing2D;

namespace SuperDecoder;

/// <summary>
/// Adaptive color palette derived dynamically from the host container's BackColor and ForeColor,
/// ensuring high contrast and cohesive styling across dark, light, and custom SDR# themes.
/// </summary>
internal sealed class UiTheme
{
    public bool IsDark { get; }
    public Color BaseBack { get; }
    public Color CardBack { get; }
    public Color CardBorder { get; }
    public Color ScopeBack { get; }
    public Color ScopeGrid { get; }
    public Color ScopeCenterLine { get; }
    public Color InputBack { get; }
    public Color InputBorder { get; }
    public Color TextPrimary { get; }
    public Color TextMuted { get; }
    public Color Accent { get; }
    public Color AccentHover { get; }
    public Color AccentSoft { get; }
    public Color AccentText { get; }
    public Color LiveGreen { get; }
    public Color LiveGreenSoft { get; }
    public Color WarningAmber { get; }
    public Color WarningSoft { get; }
    public Color DangerRed { get; }
    public Color DangerHover { get; }
    public Color DangerSoft { get; }
    public Color ButtonBack { get; }
    public Color ButtonHover { get; }
    public Color ButtonPressed { get; }
    public Color ButtonBorder { get; }
    public Color ButtonDisabledBack { get; }
    public Color ButtonDisabledText { get; }

    private UiTheme(
        bool isDark,
        Color baseBack,
        Color cardBack,
        Color cardBorder,
        Color scopeBack,
        Color scopeGrid,
        Color scopeCenterLine,
        Color inputBack,
        Color inputBorder,
        Color textPrimary,
        Color textMuted,
        Color accent,
        Color accentHover,
        Color accentSoft,
        Color accentText,
        Color liveGreen,
        Color liveGreenSoft,
        Color warningAmber,
        Color warningSoft,
        Color dangerRed,
        Color dangerHover,
        Color dangerSoft,
        Color buttonBack,
        Color buttonHover,
        Color buttonPressed,
        Color buttonBorder,
        Color buttonDisabledBack,
        Color buttonDisabledText)
    {
        IsDark = isDark;
        BaseBack = baseBack;
        CardBack = cardBack;
        CardBorder = cardBorder;
        ScopeBack = scopeBack;
        ScopeGrid = scopeGrid;
        ScopeCenterLine = scopeCenterLine;
        InputBack = inputBack;
        InputBorder = inputBorder;
        TextPrimary = textPrimary;
        TextMuted = textMuted;
        Accent = accent;
        AccentHover = accentHover;
        AccentSoft = accentSoft;
        AccentText = accentText;
        LiveGreen = liveGreen;
        LiveGreenSoft = liveGreenSoft;
        WarningAmber = warningAmber;
        WarningSoft = warningSoft;
        DangerRed = dangerRed;
        DangerHover = dangerHover;
        DangerSoft = dangerSoft;
        ButtonBack = buttonBack;
        ButtonHover = buttonHover;
        ButtonPressed = buttonPressed;
        ButtonBorder = buttonBorder;
        ButtonDisabledBack = buttonDisabledBack;
        ButtonDisabledText = buttonDisabledText;
    }

    public static UiTheme FromHost(Color hostBack, Color hostFore)
    {
        Color baseBack = hostBack.A < 255
            ? Color.FromArgb(255, hostBack.R, hostBack.G, hostBack.B)
            : hostBack;

        double backLum = RelativeLuminance(baseBack);
        bool isDark = backLum < 0.46;

        Color candidateFore = hostFore.A < 255
            ? Color.FromArgb(255, hostFore.R, hostFore.G, hostFore.B)
            : hostFore;
        double foreLum = RelativeLuminance(candidateFore);

        // Protect legibility if the host changed BackColor without updating ForeColor.
        Color textPrimary = Math.Abs(foreLum - backLum) >= 0.36
            ? candidateFore
            : (isDark ? Color.FromArgb(238, 242, 247) : Color.FromArgb(24, 29, 36));

        if (isDark)
        {
            Color cardBack = backLum < 0.04
                ? Blend(baseBack, Color.FromArgb(255, 255, 255), 0.07)
                : Blend(baseBack, Color.FromArgb(255, 255, 255), 0.055);
            Color cardBorder = Blend(cardBack, Color.FromArgb(255, 255, 255), 0.11);
            Color scopeBack = Blend(baseBack, Color.FromArgb(6, 10, 15), 0.62);
            Color scopeGrid = Blend(scopeBack, Color.FromArgb(140, 175, 210), 0.12);
            Color scopeCenter = Blend(scopeBack, Color.FromArgb(140, 185, 225), 0.24);
            Color inputBack = Blend(baseBack, Color.FromArgb(8, 11, 16), 0.42);
            Color inputBorder = Blend(cardBack, Color.FromArgb(255, 255, 255), 0.16);
            Color textMuted = Blend(textPrimary, cardBack, 0.40);

            Color accent = Color.FromArgb(46, 168, 242);
            Color accentHover = Color.FromArgb(74, 184, 248);
            Color accentSoft = Blend(cardBack, accent, 0.20);
            Color accentText = Color.FromArgb(250, 253, 255);

            Color liveGreen = Color.FromArgb(46, 204, 135);
            Color liveGreenSoft = Blend(cardBack, liveGreen, 0.18);

            Color warningAmber = Color.FromArgb(245, 176, 65);
            Color warningSoft = Blend(cardBack, warningAmber, 0.18);

            Color dangerRed = Color.FromArgb(238, 92, 92);
            Color dangerHover = Color.FromArgb(246, 114, 114);
            Color dangerSoft = Blend(cardBack, dangerRed, 0.22);

            Color btnBack = Blend(cardBack, Color.FromArgb(255, 255, 255), 0.07);
            Color btnHover = Blend(cardBack, Color.FromArgb(255, 255, 255), 0.14);
            Color btnPressed = Blend(cardBack, Color.FromArgb(0, 0, 0), 0.18);
            Color btnBorder = Blend(cardBack, Color.FromArgb(255, 255, 255), 0.15);
            Color btnDisabledBack = Blend(cardBack, baseBack, 0.45);
            Color btnDisabledText = Blend(textPrimary, cardBack, 0.65);

            return new UiTheme(
                true, baseBack, cardBack, cardBorder, scopeBack, scopeGrid, scopeCenter,
                inputBack, inputBorder, textPrimary, textMuted,
                accent, accentHover, accentSoft, accentText,
                liveGreen, liveGreenSoft, warningAmber, warningSoft,
                dangerRed, dangerHover, dangerSoft,
                btnBack, btnHover, btnPressed, btnBorder, btnDisabledBack, btnDisabledText);
        }
        else
        {
            Color cardBack = backLum > 0.94
                ? Blend(baseBack, Color.FromArgb(226, 233, 242), 0.45)
                : Blend(baseBack, Color.White, 0.72);
            Color cardBorder = Blend(cardBack, Color.FromArgb(25, 35, 50), 0.16);
            Color scopeBack = Blend(cardBack, Color.FromArgb(220, 230, 242), 0.48);
            Color scopeGrid = Blend(scopeBack, Color.FromArgb(30, 55, 85), 0.11);
            Color scopeCenter = Blend(scopeBack, Color.FromArgb(25, 60, 95), 0.22);
            Color inputBack = Color.White;
            Color inputBorder = Blend(cardBack, Color.FromArgb(20, 30, 45), 0.22);
            Color textMuted = Blend(textPrimary, cardBack, 0.42);

            Color accent = Color.FromArgb(11, 114, 212);
            Color accentHover = Color.FromArgb(9, 96, 184);
            Color accentSoft = Blend(cardBack, accent, 0.14);
            Color accentText = Color.White;

            Color liveGreen = Color.FromArgb(22, 148, 88);
            Color liveGreenSoft = Blend(cardBack, liveGreen, 0.14);

            Color warningAmber = Color.FromArgb(192, 118, 8);
            Color warningSoft = Blend(cardBack, warningAmber, 0.15);

            Color dangerRed = Color.FromArgb(208, 48, 56);
            Color dangerHover = Color.FromArgb(182, 36, 44);
            Color dangerSoft = Blend(cardBack, dangerRed, 0.13);

            Color btnBack = Blend(cardBack, Color.FromArgb(215, 224, 235), 0.42);
            Color btnHover = Blend(cardBack, Color.FromArgb(190, 206, 225), 0.58);
            Color btnPressed = Blend(cardBack, Color.FromArgb(165, 184, 206), 0.68);
            Color btnBorder = Blend(cardBack, Color.FromArgb(20, 35, 55), 0.20);
            Color btnDisabledBack = Blend(cardBack, baseBack, 0.45);
            Color btnDisabledText = Blend(textPrimary, cardBack, 0.64);

            return new UiTheme(
                false, baseBack, cardBack, cardBorder, scopeBack, scopeGrid, scopeCenter,
                inputBack, inputBorder, textPrimary, textMuted,
                accent, accentHover, accentSoft, accentText,
                liveGreen, liveGreenSoft, warningAmber, warningSoft,
                dangerRed, dangerHover, dangerSoft,
                btnBack, btnHover, btnPressed, btnBorder, btnDisabledBack, btnDisabledText);
        }
    }

    public static Color Blend(Color a, Color b, double amount)
    {
        double t = Math.Clamp(amount, 0.0, 1.0);
        int r = (int)Math.Round(a.R + (b.R - a.R) * t);
        int g = (int)Math.Round(a.G + (b.G - a.G) * t);
        int bl = (int)Math.Round(a.B + (b.B - a.B) * t);
        return Color.FromArgb(255, Math.Clamp(r, 0, 255), Math.Clamp(g, 0, 255), Math.Clamp(bl, 0, 255));
    }

    public static double RelativeLuminance(Color c)
    {
        static double Channel(int v)
        {
            double s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
    }

    public static GraphicsPath CreateRoundedRect(RectangleF rect, float radius)
    {
        var path = new GraphicsPath();
        if (radius <= 0.5f || rect.Width <= 1f || rect.Height <= 1f)
        {
            path.AddRectangle(rect);
            return path;
        }

        float d = Math.Min(radius * 2f, Math.Min(rect.Width, rect.Height));
        path.AddArc(rect.X, rect.Y, d, d, 180f, 90f);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270f, 90f);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0f, 90f);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90f, 90f);
        path.CloseFigure();
        return path;
    }
}

/// <summary>
/// Disposable font set scaled cleanly with WinForms point sizes (GDI+ scales point fonts by DeviceDpi).
/// Uses Segoe UI (with Windows CJK fallback to Microsoft YaHei UI) and Consolas for tabular metrics.
/// </summary>
internal sealed class UiFontSet : IDisposable
{
    public Font Title { get; }
    public Font SectionHeader { get; }
    public Font Body { get; }
    public Font BodyBold { get; }
    public Font Small { get; }
    public Font SmallBold { get; }
    public Font Mono { get; }
    public Font MonoSmall { get; }
    public Font Frequency { get; }

    public UiFontSet(Font? hostFont = null)
    {
        string uiFamily = string.IsNullOrWhiteSpace(hostFont?.FontFamily.Name)
            ? "Segoe UI"
            : hostFont.FontFamily.Name;
        const string monoFamily = "Consolas";

        Title = CreateSafe(uiFamily, 9.5f, FontStyle.Bold);
        SectionHeader = CreateSafe(uiFamily, 8.0f, FontStyle.Bold);
        Body = CreateSafe(uiFamily, 8.75f, FontStyle.Regular);
        BodyBold = CreateSafe(uiFamily, 8.75f, FontStyle.Bold);
        Small = CreateSafe(uiFamily, 7.75f, FontStyle.Regular);
        SmallBold = CreateSafe(uiFamily, 7.75f, FontStyle.Bold);
        Mono = CreateSafe(monoFamily, 8.75f, FontStyle.Regular);
        MonoSmall = CreateSafe(monoFamily, 7.75f, FontStyle.Regular);
        Frequency = CreateSafe(monoFamily, 9.25f, FontStyle.Bold);
    }

    private static Font CreateSafe(string family, float sizePt, FontStyle style)
    {
        try
        {
            return new Font(family, sizePt, style, GraphicsUnit.Point);
        }
        catch
        {
            return new Font(SystemFonts.MessageBoxFont?.FontFamily ?? FontFamily.GenericSansSerif, sizePt, style, GraphicsUnit.Point);
        }
    }

    public void Dispose()
    {
        Title.Dispose();
        SectionHeader.Dispose();
        Body.Dispose();
        BodyBold.Dispose();
        Small.Dispose();
        SmallBold.Dispose();
        Mono.Dispose();
        MonoSmall.Dispose();
        Frequency.Dispose();
    }
}
