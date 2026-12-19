using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Windows.Forms;

namespace SuperDecoder;

/// <summary>
/// Shared drawing, formatting and palette helpers for the desktop studio.
/// </summary>
internal static class StudioUi
{
    public static readonly Color DarkBaseBack = Color.FromArgb(12, 16, 23);
    public static readonly Color DarkFore = Color.FromArgb(234, 240, 247);

    public static UiTheme CreateDarkTheme() => UiTheme.FromHost(DarkBaseBack, DarkFore);

    public static Color TopBarBack(UiTheme theme) =>
        theme.IsDark
            ? UiTheme.Blend(theme.BaseBack, Color.FromArgb(24, 32, 46), 0.72)
            : theme.CardBack;

    public static Color ElevatedBorder(UiTheme theme) =>
        theme.IsDark
            ? UiTheme.Blend(theme.CardBorder, Color.FromArgb(130, 175, 220), 0.14)
            : theme.CardBorder;

    public static int S(float logicalPixels, float scale) =>
        (int)Math.Round(logicalPixels * scale);

    public static int MeasureButtonWidth(string text, Font font, float scale, int minLogical = 56, int padLogical = 20)
    {
        Size measured = TextRenderer.MeasureText(
            text ?? string.Empty,
            font,
            new Size(1000, 100),
            TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
        return Math.Max(S(minLogical, scale), measured.Width + S(padLogical, scale));
    }

    public static void FillPill(Graphics g, RectangleF rect, Color fill, Color border)
    {
        float radius = Math.Max(2f, rect.Height * 0.5f);
        using GraphicsPath path = UiTheme.CreateRoundedRect(rect, radius);
        using (var fillBrush = new SolidBrush(fill))
        {
            g.FillPath(fillBrush, path);
        }

        using var borderPen = new Pen(border, 1f);
        g.DrawPath(borderPen, path);
    }

    public static Font CreateFont(string family, float sizePt, FontStyle style)
    {
        try
        {
            return new Font(family, sizePt, style, GraphicsUnit.Point);
        }
        catch
        {
            return new Font(
                SystemFonts.MessageBoxFont?.FontFamily ?? FontFamily.GenericSansSerif,
                sizePt,
                style,
                GraphicsUnit.Point);
        }
    }

    public static void FillRoundedCard(Graphics g, RectangleF rect, Color fill, Color border, float radius)
    {
        using GraphicsPath path = UiTheme.CreateRoundedRect(rect, radius);
        using var fillBrush = new SolidBrush(fill);
        g.FillPath(fillBrush, path);
        using var borderPen = new Pen(border, 1f);
        g.DrawPath(borderPen, path);
    }

    public static string FormatSigned(double value, string format)
    {
        if (!double.IsFinite(value))
        {
            return "—";
        }

        return value.ToString("+" + format + ";-" + format + ";0", CultureInfo.InvariantCulture);
    }

    public static string FormatWithUnit(double value, string format, string unit)
    {
        if (!double.IsFinite(value))
        {
            return "—";
        }

        return value.ToString(format, CultureInfo.InvariantCulture) + " " + unit;
    }

    public static string FormatSignedWithUnit(double value, string format, string unit)
    {
        if (!double.IsFinite(value))
        {
            return "—";
        }

        return FormatSigned(value, format) + " " + unit;
    }

    public static string FormatPercent(double ratio)
    {
        if (!double.IsFinite(ratio))
        {
            return "—";
        }

        return string.Create(CultureInfo.InvariantCulture, $"{Math.Clamp(ratio, 0.0, 1.0) * 100.0:0}%");
    }
}
