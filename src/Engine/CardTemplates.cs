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
        CardTemplate.Blueprint => new("#0B2440", "#E8F3FF", "#9FC1E3", "#63C7FF", "#0F3154", "#2C5D8F", "#06182B"),
        CardTemplate.Washi => new("#F7F1E4", "#27211C", "#6F6254", "#B2392B", "#EFE5D2", "#D7C6AD", "#E9DFCD"),
        CardTemplate.Copper => new("#1A1715", "#F3EADD", "#B3A492", "#E39A5B", "#221E1A", "#4A3C31", "#0E0C0A"),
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
            CardTemplate.Blueprint => """
                body { background-image: linear-gradient(rgba(99,199,255,.055) 1px, transparent 1px),
                    linear-gradient(90deg, rgba(99,199,255,.055) 1px, transparent 1px);
                    background-size: 24px 24px; }
                .card { border-radius:2px; border-color:var(--border);
                    box-shadow: 0 0 0 1px var(--bg-card), 0 0 0 3px var(--border), 0 18px 40px -12px rgba(0,0,0,.65); }
                .card-header { background-color:var(--bg-subtle);
                    background-image: linear-gradient(rgba(99,199,255,.08) 1px, transparent 1px),
                        linear-gradient(90deg, rgba(99,199,255,.08) 1px, transparent 1px);
                    background-size: 22px 22px; border-bottom:1px dashed var(--border); }
                .eyebrow { letter-spacing:.18em }
                .title, .freq-primary, .panel-meta, .mono {font-family:"Cascadia Mono",Consolas,ui-monospace,monospace}
                .title {letter-spacing:.02em;font-weight:600}
                .freq-badge { background:var(--bg-card); border:1px solid var(--accent); border-radius:2px;
                    box-shadow: inset 0 0 0 3px var(--bg-card), inset 0 0 0 4px var(--border); }
                .panel, .meta-item { border-radius:2px; background:var(--bg-subtle); border-color:var(--border); }
                .meta-item { border-left:3px solid var(--border) }
                .panel-header { background:var(--bg-card); border-bottom:1px dashed var(--border) }
                .image-frame, .decoded-text { background:var(--bg-page) }
                .card-footer { border-top:1px dashed var(--border) }
                """,
            CardTemplate.Washi => """
                body { background-image: radial-gradient(circle at 20% 20%, rgba(178,57,43,.05), transparent 45%),
                    repeating-linear-gradient(0deg, rgba(107,88,66,.035) 0 1px, transparent 1px 6px),
                    repeating-linear-gradient(90deg, rgba(107,88,66,.025) 0 1px, transparent 1px 13px); }
                .card { border-radius:3px; border-color:var(--border);
                    box-shadow: 0 14px 30px -14px rgba(74,52,30,.35); }
                .card-header { background:transparent; border-bottom:1px solid var(--border) }
                .title { font-family:Georgia,"Songti SC","SimSun",serif; font-size:1.55rem; letter-spacing:.02em }
                .freq-badge { background:var(--accent); color:#FFF9EF; border:1px solid var(--accent); border-radius:2px }
                .freq-badge .freq-sub { opacity:.9 }
                .panel, .meta-item { border-radius:2px; background:transparent; border-color:var(--border) }
                .meta-item { border:0; border-left:2px solid var(--border); padding-left:12px }
                .panel-header { background:transparent; border-bottom:1px solid var(--border) }
                .image-frame { background:var(--bg-subtle) }
                .decoded-text { background:#2B2621; color:#F6EFE2 }
                .card-footer { background:transparent; border-top:1px solid var(--border) }
                """,
            CardTemplate.Copper => """
                .card { border-radius:6px; border:1px solid var(--border); border-top:4px solid var(--accent);
                    box-shadow: 0 18px 42px -14px rgba(0,0,0,.75); }
                .card-header { background:linear-gradient(135deg, #2A2119 0%, var(--bg-card) 65%);
                    border-bottom:1px solid var(--border); }
                .eyebrow { letter-spacing:.15em }
                .title { font-family:Georgia,"Times New Roman",serif; letter-spacing:.01em; font-weight:600 }
                .freq-badge { background:transparent; border:1px solid var(--accent); border-radius:2px;
                    box-shadow: inset 0 0 0 3px var(--bg-card), inset 0 0 0 4px var(--border); }
                .panel, .meta-item { border-radius:3px; background:#1D1916; border-color:var(--border) }
                .panel-header { background:transparent; border-bottom:1px solid var(--border) }
                .meta-label { color:var(--accent) }
                .image-frame, .decoded-text { background:#0F0D0B }
                .card-footer { border-top:1px solid var(--border) }
                """,
            _ => ".card-header {border-top:6px solid var(--accent)}"
        };
        return $$"""
            :root {
                color-scheme: {{(template is CardTemplate.Midnight or CardTemplate.Blueprint or CardTemplate.Copper ? "dark" : "light")}};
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
        bool blueprint = template == CardTemplate.Blueprint;
        bool washi = template == CardTemplate.Washi;
        bool copper = template == CardTemplate.Copper;

        Color inkColor = ColorTranslator.FromHtml(palette.Ink);
        Color mutedColor = ColorTranslator.FromHtml(palette.Muted);
        Color accentColor = ColorTranslator.FromHtml(palette.Accent);
        Color insetColor = ColorTranslator.FromHtml(palette.Inset);
        Color borderColor = ColorTranslator.FromHtml(palette.Border);
        Color paperColor = ColorTranslator.FromHtml(palette.Paper);

        using var ink = new SolidBrush(inkColor);
        using var muted = new SolidBrush(mutedColor);
        using var accent = new SolidBrush(accentColor);
        using var inset = new SolidBrush(insetColor);
        using var rule = new Pen(borderColor, 2);
        using var headline = new Font(template switch
        {
            CardTemplate.Field or CardTemplate.Washi or CardTemplate.Copper => "Georgia",
            CardTemplate.Midnight or CardTemplate.Blueprint => "Consolas",
            _ => "Segoe UI"
        }, 54, FontStyle.Bold, GraphicsUnit.Pixel);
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
            g.Clear(paperColor);

            if (field)
            {
                g.FillRectangle(accent, 0, 0, 14, height);
                rule.DashStyle = DashStyle.Dash;
                g.DrawLine(rule, margin, top - 16, width - margin, top - 16);
            }
            else if (blueprint)
            {
                using var fineGrid = new Pen(Color.FromArgb(42, borderColor), 1);
                for (int x = 0; x < width; x += 24) g.DrawLine(fineGrid, x, 0, x, height);
                for (int y = 0; y < height; y += 24) g.DrawLine(fineGrid, 0, y, width, y);
                using var majorGrid = new Pen(Color.FromArgb(72, borderColor), 1);
                for (int x = 0; x < width; x += 96) g.DrawLine(majorGrid, x, 0, x, height);
                for (int y = 0; y < height; y += 96) g.DrawLine(majorGrid, 0, y, width, y);

                using var sheetFrame = new Pen(Color.FromArgb(185, borderColor), 1);
                g.DrawRectangle(sheetFrame, 16, 16, width - 33, height - 33);
                using var corner = new Pen(accentColor, 2);
                const int cornerLength = 26;
                g.DrawLine(corner, 16, 16, 16 + cornerLength, 16);
                g.DrawLine(corner, 16, 16, 16, 16 + cornerLength);
                g.DrawLine(corner, width - 17, 16, width - 17 - cornerLength, 16);
                g.DrawLine(corner, width - 17, 16, width - 17, 16 + cornerLength);
                g.DrawLine(corner, 16, height - 17, 16 + cornerLength, height - 17);
                g.DrawLine(corner, 16, height - 17, 16, height - 17 - cornerLength);
                g.DrawLine(corner, width - 17, height - 17, width - 17 - cornerLength, height - 17);
                g.DrawLine(corner, width - 17, height - 17, width - 17, height - 17 - cornerLength);
                using var headerRule = new Pen(Color.FromArgb(170, borderColor), 1) { DashStyle = DashStyle.Dash };
                g.DrawLine(headerRule, margin, top - 16, width - margin, top - 16);
            }
            else if (washi)
            {
                using var fiberH = new Pen(Color.FromArgb(20, borderColor), 1);
                for (int y = 9; y < height; y += 11) g.DrawLine(fiberH, 0, y, width, y);
                using var fiberV = new Pen(Color.FromArgb(12, borderColor), 1);
                for (int x = 19; x < width; x += 37) g.DrawLine(fiberV, x, 0, x, height);
                using var topMark = new Pen(accentColor, 3);
                g.DrawLine(topMark, margin, 1, width - margin, 1);
                using var doubleRule = new Pen(Color.FromArgb(170, borderColor), 1);
                g.DrawLine(doubleRule, margin, top - 16, width - margin, top - 16);
                g.DrawLine(doubleRule, margin, top - 12, width - margin, top - 12);
            }
            else if (copper)
            {
                using var gradient = new LinearGradientBrush(
                    new Rectangle(0, 0, width, Math.Max(2, height)),
                    Color.FromArgb(255, 44, 33, 23),
                    paperColor,
                    LinearGradientMode.Vertical);
                g.FillRectangle(gradient, 0, 0, width, height);
                using var outerFrame = new Pen(Color.FromArgb(120, borderColor), 1);
                g.DrawRectangle(outerFrame, 18, 18, width - 37, height - 37);
                using var innerFrame = new Pen(Color.FromArgb(70, accentColor), 1);
                g.DrawRectangle(innerFrame, 23, 23, width - 47, height - 47);
                using var bracket = new Pen(accentColor, 3);
                const int bracketLength = 28;
                g.DrawLine(bracket, 18, 18, 18 + bracketLength, 18);
                g.DrawLine(bracket, 18, 18, 18, 18 + bracketLength);
                g.DrawLine(bracket, width - 19, 18, width - 19 - bracketLength, 18);
                g.DrawLine(bracket, width - 19, 18, width - 19, 18 + bracketLength);
                g.DrawLine(bracket, 18, height - 19, 18 + bracketLength, height - 19);
                g.DrawLine(bracket, 18, height - 19, 18, height - 19 - bracketLength);
                g.DrawLine(bracket, width - 19, height - 19, width - 19 - bracketLength, height - 19);
                g.DrawLine(bracket, width - 19, height - 19, width - 19, height - 19 - bracketLength);
                using var headerRule = new Pen(Color.FromArgb(185, accentColor), 1);
                g.DrawLine(headerRule, margin, top - 16, width - margin, top - 16);
                using var fineRule = new Pen(Color.FromArgb(90, borderColor), 1);
                g.DrawLine(fineRule, margin, top - 12, width - margin, top - 12);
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
            if (washi)
            {
                g.DrawString(frequency, headline, ink, margin - 5, 24);
                g.DrawString(detector, mono, muted, margin, 101);
                SizeF stampText = g.MeasureString(mode, modeFont);
                float stampW = stampText.Width + 20f;
                float stampH = stampText.Height + 8f;
                float stampX = width - margin - stampW;
                const float stampY = 38f;
                g.FillRectangle(accent, stampX, stampY, stampW, stampH);
                using var stampBorder = new Pen(Color.FromArgb(195, paperColor), 1.5f);
                g.DrawRectangle(stampBorder, stampX + 3f, stampY + 3f, stampW - 6f, stampH - 6f);
                using var stampInk = new SolidBrush(paperColor);
                g.DrawString(mode, modeFont, stampInk, stampX + 10f, stampY + 4f);
                g.DrawString(time, mono, muted, width - margin, 101, right);
            }
            else
            {
                bool accentFrequency = night || blueprint;
                g.DrawString(frequency, headline, accentFrequency ? accent : ink, margin - 5, 24);
                g.DrawString(detector, mono, muted, margin, 101);
                g.DrawString(mode, modeFont, accent, width - margin, 43, right);
                g.DrawString(time, mono, muted, width - margin, 101, right);
            }

            if (imageHeight > 0)
            {
                using var image = DecodedImage(snapshot);
                int w = Math.Min(bodyWidth, image.Width * 3);
                int x = (width - w) / 2;
                if (washi)
                {
                    g.FillRectangle(inset, x - 7, top - 5, w + 14, imageHeight + 10);
                    using var frame = new Pen(Color.FromArgb(170, borderColor), 1);
                    g.DrawRectangle(frame, x - 7, top - 5, w + 14, imageHeight + 10);
                }
                else if (blueprint)
                {
                    using var frame = new Pen(Color.FromArgb(160, accentColor), 1) { DashStyle = DashStyle.Dash };
                    g.DrawRectangle(frame, x - 6, top - 4, w + 12, imageHeight + 8);
                }
                else if (copper)
                {
                    using var frame = new Pen(Color.FromArgb(120, accentColor), 1);
                    g.DrawRectangle(frame, x - 6, top - 4, w + 12, imageHeight + 8);
                    using var outer = new Pen(Color.FromArgb(65, borderColor), 1);
                    g.DrawRectangle(outer, x - 10, top - 8, w + 20, imageHeight + 16);
                }

                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.DrawImage(image, new Rectangle(x, top, w, imageHeight),
                    0, 0, image.Width, image.Height, GraphicsUnit.Pixel);
            }
            if (textHeight > 0)
            {
                int y = top + imageHeight + gap;
                g.FillRectangle(inset, margin, y, bodyWidth, textHeight);
                if (blueprint)
                {
                    using var dashed = new Pen(Color.FromArgb(170, borderColor), 1) { DashStyle = DashStyle.Dash };
                    g.DrawRectangle(dashed, margin, y, bodyWidth - 1, textHeight - 1);
                    g.FillRectangle(accent, margin, y, 5, textHeight);
                }
                else if (washi)
                {
                    using var frame = new Pen(Color.FromArgb(160, borderColor), 1);
                    g.DrawRectangle(frame, margin, y, bodyWidth - 1, textHeight - 1);
                    g.FillRectangle(accent, margin, y, 5, textHeight);
                }
                else if (copper)
                {
                    using var frame = new Pen(Color.FromArgb(90, borderColor), 1);
                    g.DrawRectangle(frame, margin, y, bodyWidth - 1, textHeight - 1);
                    g.FillRectangle(accent, margin, y, bodyWidth, 3);
                }
                else if (!field)
                {
                    g.FillRectangle(accent, margin, y, 5, textHeight);
                }

                g.DrawString(text, textFont, ink, new RectangleF(margin + 28, y + 27, bodyWidth - 56, textHeight - 30), wrap);
            }
            return bitmap;
        }
        catch { bitmap.Dispose(); throw; }
    }

    private static InvalidOperationException TextTooLong() =>
        new("文本过长，改用 HTML 可保留全文。 / Text too long for one PNG. Use HTML to keep all text.");
}
