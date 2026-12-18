using System.Diagnostics;
using System.Drawing.Imaging;
using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;

namespace SuperDecoder;

/// <summary>
/// Browsable archive of saved reception cards with in-app image/text previews,
/// WAV playback (winmm PlaySound), open in shell and one-click re-decode of saved audio
/// with the current advanced settings.
/// </summary>
internal static class ReceptionLibrary
{
    internal sealed record Entry(
        string Path,
        bool IsDirectory,
        string Title,
        DateTime Modified,
        bool HasAudio,
        bool HasHtml,
        string? AudioPath,
        string? DirectoryPath);

    internal sealed record Preview(Bitmap? Image, string Text);

    public static void Show(IWin32Window owner, IReceiver receiver, UiLanguage lang)
    {
        ArgumentNullException.ThrowIfNull(receiver);
        using var form = new LibraryForm(receiver, receiver.CardDirectory, lang);
        form.ShowDialog(owner);
    }

    internal static List<Entry> LoadEntries(string directory)
    {
        var entries = new List<Entry>();
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return entries;
        }

        try
        {
            foreach (string dir in Directory.EnumerateDirectories(directory))
            {
                string html = Path.Combine(dir, "index.html");
                string audio = Path.Combine(dir, "audio.wav");
                bool hasHtml = File.Exists(html);
                bool hasAudio = File.Exists(audio);
                if (!hasHtml && !hasAudio)
                {
                    continue;
                }

                string name = Path.GetFileName(dir);
                entries.Add(new Entry(
                    hasHtml ? html : dir,
                    true,
                    name,
                    Directory.GetLastWriteTime(dir),
                    hasAudio,
                    hasHtml,
                    hasAudio ? audio : null,
                    dir));
            }

            foreach (string file in Directory.EnumerateFiles(directory))
            {
                string ext = Path.GetExtension(file);
                if (!ext.Equals(".html", StringComparison.OrdinalIgnoreCase) &&
                    !ext.Equals(".htm", StringComparison.OrdinalIgnoreCase) &&
                    !ext.Equals(".png", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                entries.Add(new Entry(
                    file,
                    false,
                    Path.GetFileName(file),
                    File.GetLastWriteTime(file),
                    false,
                    true,
                    null,
                    null));
            }
        }
        catch
        {
            // Ignore transient file-system errors and show whatever was readable.
        }

        entries.Sort((a, b) => b.Modified.CompareTo(a.Modified));
        return entries;
    }

    internal static Preview ReadPreview(Entry entry)
    {
        Bitmap? image = null;
        string text = string.Empty;
        try
        {
            string ext = Path.GetExtension(entry.Path);
            if (!entry.IsDirectory && ext.Equals(".png", StringComparison.OrdinalIgnoreCase))
            {
                image = LoadBitmapCopy(entry.Path);
            }
            else if (entry.HasHtml && File.Exists(entry.Path))
            {
                var info = new FileInfo(entry.Path);
                int readLimit = (int)Math.Min(info.Length, 16L * 1024 * 1024);
                byte[] bytes = new byte[readLimit];
                using (var stream = new FileStream(entry.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    int offset = 0;
                    while (offset < readLimit)
                    {
                        int n = stream.Read(bytes, offset, readLimit - offset);
                        if (n <= 0) break;
                        offset += n;
                    }

                    if (offset < readLimit) Array.Resize(ref bytes, offset);
                }

                string html = Encoding.UTF8.GetString(bytes);
                image = ExtractEmbeddedPng(html);
                string decoded = ExtractElementText(html, "<pre class=\"decoded-text\">", "</pre>");
                string notes = ExtractElementText(html, "<div class=\"notes-body\">", "</div>");
                var sb = new StringBuilder();
                if (decoded.Length > 0) sb.Append(decoded);
                if (notes.Length > 0)
                {
                    if (sb.Length > 0) sb.AppendLine().AppendLine();
                    sb.Append(UiStrings.Pick(UiLanguage.En, "Notes: ", "备注：")).Append(notes);
                }

                text = sb.ToString();
            }
        }
        catch
        {
            image?.Dispose();
            image = null;
        }

        return new Preview(image, text);
    }

    private static Bitmap? LoadBitmapCopy(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var source = new Bitmap(stream);
            return new Bitmap(source);
        }
        catch
        {
            return null;
        }
    }

    private static Bitmap? ExtractEmbeddedPng(string html)
    {
        const string marker = "data:image/png;base64,";
        int start = html.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0) return null;
        start += marker.Length;
        int end = html.IndexOf('"', start);
        if (end <= start) return null;
        try
        {
            byte[] data = Convert.FromBase64String(html.Substring(start, end - start));
            using var stream = new MemoryStream(data);
            using var source = new Bitmap(stream);
            return new Bitmap(source);
        }
        catch
        {
            return null;
        }
    }

    private static string ExtractElementText(string html, string opening, string closing)
    {
        int start = html.IndexOf(opening, StringComparison.Ordinal);
        if (start < 0) return string.Empty;
        start += opening.Length;
        int end = html.IndexOf(closing, start, StringComparison.Ordinal);
        if (end <= start) return string.Empty;
        string raw = html.Substring(start, end - start).Trim();
        return WebUtility.HtmlDecode(raw);
    }

    private sealed class LibraryForm : Form
    {
        [DllImport("winmm.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool PlaySound(string? pszSound, IntPtr hmod, uint fdwSound);

        private const uint SndAsync = 0x0001;
        private const uint SndNoDefault = 0x0002;
        private const uint SndFilename = 0x00020000;

        private readonly IReceiver _receiver;
        private readonly string _directory;
        private readonly UiLanguage _lang;
        private readonly ListBox _list = new();
        private readonly Label _details = new();
        private readonly PictureBox _previewImage = new();
        private readonly TextBox _previewText = new();
        private readonly Label _status = new();
        private readonly Button _openButton = new();
        private readonly Button _playButton = new();
        private readonly Button _decodeButton = new();
        private readonly Button _folderButton = new();
        private readonly Button _refreshButton = new();
        private readonly Button _closeButton = new();
        private List<Entry> _entries = [];
        private Bitmap? _previewBitmap;
        private string? _playingPath;

        public LibraryForm(IReceiver receiver, string directory, UiLanguage lang)
        {
            _receiver = receiver;
            _directory = directory ?? string.Empty;
            _lang = lang;
            Text = UiStrings.Pick(lang, "Super Decoder — Reception Archive", "超级解码器 — 接收档案库");
            StartPosition = FormStartPosition.CenterParent;
            MinimumSize = new Size(680, 460);
            Size = new Size(900, 620);
            ShowInTaskbar = false;
            MinimizeBox = false;
            MaximizeBox = false;
            Font = new Font("Segoe UI", 9.5f);

            _list.Dock = DockStyle.Fill;
            _list.IntegralHeight = false;
            _list.SelectedIndexChanged += (_, _) => OnSelectionChanged();
            _list.DoubleClick += (_, _) => OpenSelected();

            _details.Dock = DockStyle.Bottom;
            _details.Height = 88;
            _details.Padding = new Padding(8, 4, 8, 4);
            _details.TextAlign = ContentAlignment.TopLeft;
            _details.UseMnemonic = false;
            _details.Text = T("Select a saved reception.", "请选择一条已保存的接收记录。");

            _previewImage.Dock = DockStyle.Fill;
            _previewImage.BackColor = Color.FromArgb(11, 16, 24);
            _previewImage.BorderStyle = BorderStyle.FixedSingle;
            _previewImage.SizeMode = PictureBoxSizeMode.Zoom;

            _previewText.Dock = DockStyle.Fill;
            _previewText.Multiline = true;
            _previewText.ReadOnly = true;
            _previewText.ScrollBars = ScrollBars.Vertical;
            _previewText.BorderStyle = BorderStyle.FixedSingle;
            _previewText.Font = new Font("Consolas", 9.5f);
            _previewText.BackColor = Color.FromArgb(20, 26, 36);
            _previewText.ForeColor = Color.WhiteSmoke;

            var previewStack = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 2,
                Margin = new Padding(0),
                Padding = new Padding(0)
            };
            previewStack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            previewStack.RowStyles.Add(new RowStyle(SizeType.Absolute, 170f));
            previewStack.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            previewStack.Controls.Add(_previewImage, 0, 0);
            previewStack.Controls.Add(_previewText, 0, 1);

            var content = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 1,
                Padding = new Padding(10, 10, 10, 6)
            };
            content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 46f));
            content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 54f));
            content.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

            var listPanel = new Panel { Dock = DockStyle.Fill, Padding = new Padding(0, 0, 8, 0) };
            listPanel.Controls.Add(_list);
            listPanel.Controls.Add(_details);
            content.Controls.Add(listPanel, 0, 0);
            content.Controls.Add(previewStack, 1, 0);

            _status.Dock = DockStyle.Bottom;
            _status.Height = 24;
            _status.TextAlign = ContentAlignment.MiddleLeft;
            _status.Padding = new Padding(12, 0, 12, 0);
            _status.UseMnemonic = false;

            _openButton.Text = T("Open", "打开");
            _playButton.Text = T("Play Audio", "播放音频");
            _decodeButton.Text = T("Decode Again", "重新解码");
            _folderButton.Text = T("Open Folder", "打开目录");
            _refreshButton.Text = T("Refresh", "刷新");
            _closeButton.Text = T("Close", "关闭");
            _openButton.Enabled = false;
            _playButton.Enabled = false;
            _decodeButton.Enabled = false;

            _openButton.Click += (_, _) => OpenSelected();
            _playButton.Click += (_, _) => TogglePlayback();
            _decodeButton.Click += (_, _) => DecodeSelectedAgain();
            _folderButton.Click += (_, _) => OpenFolder();
            _refreshButton.Click += (_, _) => Reload();
            _closeButton.Click += (_, _) => Close();

            var buttons = new FlowLayoutPanel
            {
                Dock = DockStyle.Bottom,
                Height = 46,
                FlowDirection = FlowDirection.RightToLeft,
                Padding = new Padding(10, 8, 10, 8),
                WrapContents = false
            };
            foreach (Button button in new[]
                     {
                         _closeButton, _refreshButton, _folderButton, _decodeButton, _playButton, _openButton
                     })
            {
                button.Width = 104;
                button.Height = 29;
                buttons.Controls.Add(button);
            }

            Controls.Add(content);
            Controls.Add(_status);
            Controls.Add(buttons);
            AcceptButton = _openButton;
            CancelButton = _closeButton;
            FormClosing += (_, _) => StopPlayback();

            Reload();
        }

        private string T(string en, string zh) => UiStrings.Pick(_lang, en, zh);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                StopPlayback();
                _previewBitmap?.Dispose();
                _previewBitmap = null;
            }

            base.Dispose(disposing);
        }

        private void Reload()
        {
            StopPlayback();
            _entries = LoadEntries(_directory);
            _list.BeginUpdate();
            _list.Items.Clear();
            foreach (Entry entry in _entries)
            {
                string kind = entry.IsDirectory
                    ? (entry.HasAudio ? "HTML + WAV" : "HTML")
                    : System.IO.Path.GetExtension(entry.Path).TrimStart('.').ToUpperInvariant();
                _list.Items.Add(string.Create(
                    CultureInfo.InvariantCulture,
                    $"{entry.Modified.ToLocalTime():yyyy-MM-dd HH:mm}  [{kind}]  {entry.Title}"));
            }

            if (_entries.Count == 0)
            {
                _list.Items.Add(T("(No saved cards yet)", "（暂无已保存的记录）"));
            }

            _list.EndUpdate();
            _status.Text = T(
                $"{_entries.Count} saved card(s)",
                $"共 {_entries.Count} 张已保存卡片");
            OnSelectionChanged();
        }

        private Entry? Selected =>
            _list.SelectedIndex >= 0 && _list.SelectedIndex < _entries.Count
                ? _entries[_list.SelectedIndex]
                : null;

        private void OnSelectionChanged()
        {
            StopPlayback();
            Entry? entry = Selected;
            _openButton.Enabled = entry is not null;
            _playButton.Enabled = entry?.AudioPath is not null;
            _decodeButton.Enabled = entry?.AudioPath is not null;
            _playButton.Text = T("Play Audio", "播放音频");

            _previewText.Text = string.Empty;
            _previewImage.Image = null;
            _previewBitmap?.Dispose();
            _previewBitmap = null;

            if (entry is null)
            {
                _details.Text = T("Select a saved reception.", "请选择一条已保存的接收记录。");
                return;
            }

            var sb = new StringBuilder();
            sb.AppendLine(entry.Title);
            sb.AppendLine(entry.Modified.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
            if (entry.HasAudio) sb.AppendLine(T("Audio available", "包含可播放音频"));
            _details.Text = sb.ToString();

            Preview preview = ReadPreview(entry);
            _previewBitmap = preview.Image;
            _previewImage.Image = preview.Image;
            _previewText.Text = preview.Text;
        }

        private void OpenSelected()
        {
            Entry? entry = Selected;
            if (entry is not null)
            {
                ShellExecute(entry.Path);
            }
        }

        private void OpenFolder()
        {
            if (!string.IsNullOrWhiteSpace(_directory))
            {
                Directory.CreateDirectory(_directory);
                ShellExecute(_directory);
            }
        }

        private void TogglePlayback()
        {
            Entry? entry = Selected;
            if (entry?.AudioPath is null || !File.Exists(entry.AudioPath))
            {
                return;
            }

            if (string.Equals(_playingPath, entry.AudioPath, StringComparison.OrdinalIgnoreCase))
            {
                StopPlayback();
                return;
            }

            StopPlayback();
            try
            {
                if (PlaySound(entry.AudioPath, IntPtr.Zero, SndFilename | SndAsync | SndNoDefault))
                {
                    _playingPath = entry.AudioPath;
                    _playButton.Text = T("Stop", "停止");
                    _status.Text = T("Playing saved audio...", "正在播放保存的音频...");
                }
                else
                {
                    _status.Text = T("Unable to play this WAV file.", "无法播放此 WAV 文件。");
                }
            }
            catch
            {
                _status.Text = T("Unable to play this WAV file.", "无法播放此 WAV 文件。");
            }
        }

        private void StopPlayback()
        {
            if (_playingPath is null)
            {
                return;
            }

            try
            {
                PlaySound(null, IntPtr.Zero, 0);
            }
            catch
            {
                // Ignore playback stop errors when winmm is unavailable.
            }

            _playingPath = null;
            _playButton.Text = T("Play Audio", "播放音频");
        }

        private void DecodeSelectedAgain()
        {
            Entry? entry = Selected;
            if (entry?.AudioPath is null || !File.Exists(entry.AudioPath))
            {
                return;
            }

            try
            {
                _receiver.Import(entry.AudioPath, InputKind.Wav, 0);
                _status.Text = T("Sent to decoder; close this window to view the result.", "已送入解码器；关闭本窗口即可查看结果。");
            }
            catch (Exception ex)
            {
                _status.Text = T("Import failed: ", "导入失败：") + ex.Message;
            }
        }

        private static void ShellExecute(string path)
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = path,
                    UseShellExecute = true
                });
            }
            catch
            {
                // Shell failures are non-fatal for the archive dialog.
            }
        }
    }
}
