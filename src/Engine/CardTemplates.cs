using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;

namespace SuperDecoder;

internal static partial class Cards
{
    private readonly record struct Palette(string Paper, string Ink, string Muted, string Accent,
        string Inset, string Border, string Page);

    private static Palette Colors(CardTemplate template) => template switch
    {
        CardTemplate.Studio => new("#FFFFFF", "#14294B", "#455A77", "#1755C6", "#F0F5FF", "#CEDDF2", "#E8EFF9"),
        CardTemplate.Midnight => new("#0B1B24", "#F1FBFF", "#A4C9CE", "#5BE7BA", "#102C33", "#215058", "#071218"),
        CardTemplate.Field => new("#FFF8E9", "#332B23", "#675139", "#A4391F", "#F7ECD5", "#DBC7A5", "#EFE4D2"),
        _ => throw new ArgumentOutOfRangeException(nameof(template))
    };

    private static string TemplateCss(CardTemplate template)
    {
        var c = Colors(template);
        string variant = template switch
        {
            CardTemplate.Midnight => """
                .card-header { background: repeating-linear-gradient(90deg, transparent 0 31px, #21505855 31px 32px),
                    repeating-linear-gradient(transparent 0 31px, #21505855 31px 32px) }
                .card, .panel, .freq-badge, .meta-item {border-radius:4px}
                .title, .freq-primary {font-family:Consolas,monospace;color:var(--accent)}
                """,
            CardTemplate.Field => """
                .card { border-left:10px solid var(--accent) }
                .card,.panel,.meta-item,.freq-badge {border-radius:0}
                .card-header {border-bottom:2px dashed var(--border)}
                .title {font-family:Georgia,serif;font-size:1.7rem}
                .freq-badge {border:3px double var(--accent)}
                """,
            _ => ".card-header {border-top:6px solid var(--accent)}"
        };
        return $$"""
            :root {
                color-scheme: {{(template == CardTemplate.Midnight ? "dark" : "light")}};
                --bg-page:{{c.Page}}; --bg-card:{{c.Paper}}; --bg-subtle:{{c.Inset}};
                --bg-terminal:{{c.Inset}}; --fg-terminal:{{c.Ink}}; --bg-frame:{{c.Inset}};
                --fg-primary:{{c.Ink}}; --fg-secondary:{{c.Muted}}; --fg-muted:{{c.Muted}};
                --accent:{{c.Accent}}; --accent-soft:{{c.Inset}}; --accent-text:{{c.Accent}};
                --border:{{c.Border}}; --border-subtle:{{c.Border}};
            }
            a { color:var(--accent) }
            {{variant}}
            """;
    }

    // PNG cards use a deliberately smaller set of fields than the HTML log.
    // Measure actual glyphs (including CJK fallback) and wrap before allocating the bitmap.
    internal static Bitmap RenderPng(Snapshot snapshot, DateTimeOffset utc, CardTemplate template)
    {
        var palette = Colors(template);
        bool night = template == CardTemplate.Midnight;
        bool field = template == CardTemplate.Field;
        using var ink = new SolidBrush(ColorTranslator.FromHtml(palette.Ink));
        using var muted = new SolidBrush(ColorTranslator.FromHtml(palette.Muted));
        using var accent = new SolidBrush(ColorTranslator.FromHtml(palette.Accent));
        using var inset = new SolidBrush(ColorTranslator.FromHtml(palette.Inset));
        using var rule = new Pen(ColorTranslator.FromHtml(palette.Border), 2);
        using var headline = new Font(field ? "Georgia" : night ? "Consolas" : "Segoe UI",
            54, FontStyle.Bold, GraphicsUnit.Pixel);
        using var mono = new Font("Consolas", 25, FontStyle.Regular, GraphicsUnit.Pixel);
        using var modeFont = new Font("Segoe UI", 29, FontStyle.Bold, GraphicsUnit.Pixel);
        using var textFont = new Font("Consolas", 32, FontStyle.Regular, GraphicsUnit.Pixel);
        using var right = new StringFormat { Alignment = StringAlignment.Far, FormatFlags = StringFormatFlags.NoWrap };
        using var wrap = new StringFormat(StringFormat.GenericTypographic)
        {
            FormatFlags = StringFormatFlags.MeasureTrailingSpaces,
            Trimming = StringTrimming.None
        };
        const int margin = 48, top = 166;
        int width = Math.Max(1024, snapshot.Width + 2 * margin);
        int bodyWidth = width - 2 * margin;
        int imageHeight = snapshot.Argb == null ? 0 :
            (int)Math.Round(snapshot.Height * Math.Min(3d, (double)bodyWidth / snapshot.Width));
        string text = snapshot.Text.ReplaceLineEndings("\n").Replace('\0', ' ');
        int textHeight = 0;
        if (text.Length > 0)
        {
            using var probe = new Bitmap(1, 1);
            using var measure = Graphics.FromImage(probe);
            measure.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            SizeF bounds = measure.MeasureString(text, textFont, new SizeF(bodyWidth - 56, 30000),
                wrap, out int chars, out _);
            if (chars < text.Length) throw TextTooLong();
            textHeight = Math.Max(104, (int)Math.Ceiling(bounds.Height) + 64);
        }
        int gap = imageHeight > 0 && textHeight > 0 ? 20 : 0;
        int height = top + imageHeight + gap + textHeight + margin;
        if (height > 30000 || (long)width * height > 16_000_000) throw TextTooLong();

        var bitmap = new Bitmap(width, height, PixelFormat.Format24bppRgb);
        try
        {
            using var g = Graphics.FromImage(bitmap);
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(ColorTranslator.FromHtml(palette.Paper));
            if (field)
            {
                g.FillRectangle(accent, 0, 0, 14, height);
                rule.DashStyle = DashStyle.Dash;
                g.DrawLine(rule, margin, top - 16, width - margin, top - 16);
            }
            else if (night)
            {
                using var grid = new Pen(Color.FromArgb(85, rule.Color));
                for (int x=0; x<width; x+=32) g.DrawLine(grid, x, 0, x, height);
                for (int y=0; y<height; y+=32) g.DrawLine(grid, 0, y, width, y);
                for (int x=margin; x<=width-margin; x+=16)
                    g.FillRectangle(accent, x, top - 21, 2, (x-margin)%80==0 ? 12 : 5);
            }
            else
            {
                g.FillRectangle(accent, 0, 0, width, 10);
                g.DrawLine(rule, margin, top - 16, width - margin, top - 16);
            }

            string frequency = snapshot.Frequency > 0 ? FormatFrequency(snapshot.Frequency).Primary : "— Hz";
            string detector = string.IsNullOrWhiteSpace(snapshot.Detector) ? "—" : snapshot.Detector;
            string mode = DescribeMode(snapshot.Mode).DisplayName;
            string time = utc.UtcDateTime.ToString("yyyy-MM-dd   HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
            g.DrawString(frequency, headline, night ? accent : ink, margin - 5, 24);
            g.DrawString(detector, mono, muted, margin, 101);
            g.DrawString(mode, modeFont, accent, width - margin, 43, right);
            g.DrawString(time, mono, muted, width - margin, 101, right);

            if (imageHeight > 0)
            {
                using var image = DecodedImage(snapshot);
                int w = Math.Min(bodyWidth, image.Width * 3);
                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.DrawImage(image, new Rectangle((width - w) / 2, top, w, imageHeight),
                    0, 0, image.Width, image.Height, GraphicsUnit.Pixel);
            }
            if (textHeight > 0)
            {
                int y = top + imageHeight + gap;
                g.FillRectangle(inset, margin, y, bodyWidth, textHeight);
                if (!field) g.FillRectangle(accent, margin, y, 5, textHeight);
                g.DrawString(text, textFont, ink, new RectangleF(margin + 28, y + 27, bodyWidth - 56, textHeight - 30), wrap);
            }
            return bitmap;
        }
        catch { bitmap.Dispose(); throw; }
    }

    private static InvalidOperationException TextTooLong() =>
        new("文本过长，改用 HTML 可保留全文。 / Text too long for one PNG. Use HTML to keep all text.");
}
