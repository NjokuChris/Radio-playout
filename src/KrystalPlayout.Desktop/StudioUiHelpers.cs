using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using KrystalPlayout.Shared;

namespace KrystalPlayout.Desktop;

/// <summary>
/// Shared UI prompt and audio-file ingestion helpers reused cleanly across modular studio widgets.
/// </summary>
public static class StudioUiHelpers
{
    public static readonly HashSet<string> SupportedAudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".wav", ".mp3", ".flac", ".ogg", ".aac", ".m4a", ".wma"
    };

    public static string AudioFileDialogFilter =>
        "Supported Audio (*.wav;*.mp3;*.flac;*.ogg;*.aac;*.m4a;*.wma)|*.wav;*.mp3;*.flac;*.ogg;*.aac;*.m4a;*.wma|All Files (*.*)|*.*";

    public static string ImageFileDialogFilter =>
        "Image Files (*.png;*.jpg;*.jpeg;*.bmp;*.ico;*.gif)|*.png;*.jpg;*.jpeg;*.bmp;*.ico;*.gif|All Files (*.*)|*.*";

    public static BitmapImage? GetDefaultStationLogoImage()
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.UriSource = new Uri("pack://application:,,,/KrystalPlayout.Desktop;component/Assets/krystal_logo.png", UriKind.Absolute);
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    public static BitmapImage? TryDecodeBase64Bitmap(string? base64)
    {
        if (string.IsNullOrWhiteSpace(base64)) return null;
        try
        {
            byte[] bytes = Convert.FromBase64String(base64.Trim());
            return TryDecodeBitmap(bytes, 0, bytes.Length);
        }
        catch
        {
            return null;
        }
    }

    public static bool TryEncodeStationLogoToBase64(string filePath, out string base64, out string error)
    {
        base64 = string.Empty;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            error = "Selected logo file could not be found.";
            return false;
        }

        try
        {
            var info = new FileInfo(filePath);
            if (info.Length > 10 * 1024 * 1024)
            {
                error = "Logo file exceeds the 10 MB maximum size limit.";
                return false;
            }

            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var decoder = BitmapDecoder.Create(fs, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count == 0)
            {
                error = "Selected file does not contain a readable image.";
                return false;
            }

            BitmapSource frame = decoder.Frames[0];
            double maxDim = Math.Max(frame.PixelWidth, frame.PixelHeight);
            if (maxDim > 256.0 && maxDim > 0)
            {
                double scale = 256.0 / maxDim;
                frame = new TransformedBitmap(frame, new ScaleTransform(scale, scale));
            }

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(frame));
            using var outMs = new MemoryStream();
            encoder.Save(outMs);
            base64 = Convert.ToBase64String(outMs.ToArray());
            return true;
        }
        catch (Exception ex)
        {
            error = $"Invalid image file: {ex.Message}";
            return false;
        }
    }

    public static string? PromptTextDialog(Window? owner, string title, string prompt, string defaultValue)
    {
        var win = new Window
        {
            Title = title,
            Width = 390,
            Height = 165,
            WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            Owner = owner,
            ResizeMode = ResizeMode.NoResize,
            Background = new SolidColorBrush(Color.FromRgb(14, 21, 34)),
            Foreground = Brushes.White
        };

        var sp = new StackPanel { Margin = new Thickness(14) };
        sp.Children.Add(new TextBlock { Text = prompt, Foreground = Brushes.LightGray, Margin = new Thickness(0, 0, 0, 6) });
        var tb = new TextBox
        {
            Text = defaultValue,
            Background = new SolidColorBrush(Color.FromRgb(8, 12, 18)),
            Foreground = Brushes.White,
            Padding = new Thickness(6, 4, 6, 4),
            Margin = new Thickness(0, 0, 0, 12)
        };
        tb.SelectAll();
        sp.Children.Add(tb);

        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var okBtn = new Button { Content = "OK", Padding = new Thickness(14, 4, 14, 4), Margin = new Thickness(0, 0, 8, 0), IsDefault = true, Background = new SolidColorBrush(Color.FromRgb(30, 136, 229)), Foreground = Brushes.White };
        var cancelBtn = new Button { Content = "Cancel", Padding = new Thickness(12, 4, 12, 4), IsCancel = true, Background = new SolidColorBrush(Color.FromRgb(30, 41, 59)), Foreground = Brushes.White };
        okBtn.Click += (_, _) => { win.DialogResult = true; win.Close(); };
        btns.Children.Add(okBtn);
        btns.Children.Add(cancelBtn);
        sp.Children.Add(btns);

        win.Content = sp;
        tb.Focus();
        return win.ShowDialog() == true ? tb.Text : null;
    }

    public static void SetTabButtonSelected(Button selected, Button other)
    {
        selected.Background = new SolidColorBrush(Color.FromRgb(30, 136, 229));
        selected.Foreground = Brushes.White;
        other.Background = new SolidColorBrush(Color.FromRgb(22, 32, 48));
        other.Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184));
    }

    public static List<string> ExpandAudioFiles(IEnumerable<string> rawPaths) =>
        ScanAudioPaths(rawPaths, out _);

    public static List<string> ScanAudioPaths(IEnumerable<string> rawPaths, out List<string> skippedOrFailed)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var audioFiles = new List<string>();
        skippedOrFailed = new List<string>();

        foreach (var raw in rawPaths)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string path;
            try { path = Path.GetFullPath(raw); }
            catch (Exception ex)
            {
                skippedOrFailed.Add($"{raw} ({ex.Message})");
                continue;
            }

            if (Directory.Exists(path))
            {
                try
                {
                    foreach (var file in Directory.EnumerateFiles(path, "*.*", SearchOption.AllDirectories))
                    {
                        if (SupportedAudioExtensions.Contains(Path.GetExtension(file)) && seen.Add(file))
                            audioFiles.Add(file);
                    }
                }
                catch (Exception ex)
                {
                    skippedOrFailed.Add($"{path} ({ex.Message})");
                }
            }
            else if (File.Exists(path))
            {
                if (SupportedAudioExtensions.Contains(Path.GetExtension(path)))
                {
                    if (seen.Add(path))
                        audioFiles.Add(path);
                }
                else
                {
                    skippedOrFailed.Add($"{Path.GetFileName(path)} (unsupported format '{Path.GetExtension(path)}')");
                }
            }
            else
            {
                skippedOrFailed.Add($"{path} (file or folder not found)");
            }
        }
        return audioFiles;
    }

    public static MediaItemDto BuildMediaDtoFromFilePath(string filePath, int categoryId, string categoryName)
    {
        string rawName = Path.GetFileNameWithoutExtension(filePath);
        string artist = "Station Library";
        string title = rawName;

        int dashIdx = rawName.IndexOf(" - ", StringComparison.Ordinal);
        if (dashIdx > 0 && dashIdx + 3 < rawName.Length)
        {
            artist = rawName[..dashIdx].Trim();
            title = rawName[(dashIdx + 3)..].Trim();
        }

        return new MediaItemDto
        {
            Id = Guid.NewGuid().ToString("N"),
            MediaNumber = string.Empty, // Issued atomically on server (MED-#####)
            Title = title,
            Artist = artist,
            CategoryId = categoryId,
            CategoryName = categoryName,
            FilePath = filePath,
            OriginalFilename = Path.GetFileName(filePath)
        };
    }

    public static string FormatBatchImportSummary(BatchMediaImportResultDto? batch, IReadOnlyList<string>? scanErrors = null)
    {
        int extraErrors = scanErrors?.Count ?? 0;
        if (batch == null)
            return extraErrors > 0 ? $"⚠ Import failed ({extraErrors} path error(s))." : "⚠ Media import failed.";

        var parts = new List<string>();
        if (batch.ImportedCount > 0) parts.Add($"{batch.ImportedCount} imported");
        if (batch.ReusedCount > 0) parts.Add($"{batch.ReusedCount} reused");
        int totalFailed = batch.FailedCount + extraErrors;
        if (totalFailed > 0) parts.Add($"{totalFailed} failed");

        string prefix = totalFailed > 0 ? "⚠" : "✔";
        string summary = parts.Count > 0 ? $"{prefix} Media import: {string.Join(", ", parts)}." : "No files processed.";

        var firstFailure = batch.Results.FirstOrDefault(r => !r.Ok && !string.IsNullOrWhiteSpace(r.Message))?.Message
            ?? scanErrors?.FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(firstFailure))
            summary += $" First issue: {firstFailure}";

        return summary;
    }

    public static void ApplyWorkspaceDensityResources(WorkspaceDensity density)
    {
        var res = Application.Current?.Resources;
        if (res == null) return;
        bool compact = density == WorkspaceDensity.Compact;

        void SetDensityKey(string key, object val)
        {
            res[key] = val;
            foreach (var merged in res.MergedDictionaries)
            {
                if (merged.Contains(key))
                    merged[key] = val;
            }
        }

        SetDensityKey("StudioAirLogRowHeight", compact ? 25.0 : 31.0);
        SetDensityKey("StudioStackRowHeight", compact ? 48.0 : 56.0);
        SetDensityKey("StudioStackPlaySize", compact ? 28.0 : 34.0);
        SetDensityKey("StudioStackActionSize", compact ? 22.0 : 26.0);
        SetDensityKey("StudioStackTitleSize", compact ? 11.5 : 12.0);
        SetDensityKey("StudioStackCardPadding", compact ? new Thickness(8, 2, 8, 2) : new Thickness(9, 4, 9, 4));
        SetDensityKey("StudioStackRowMargin", compact ? new Thickness(4, 1, 4, 1) : new Thickness(4, 1.5, 4, 1.5));
    }

    public static ImageSource? TryLoadEmbeddedArtwork(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || filePath.StartsWith("rotator://", StringComparison.OrdinalIgnoreCase) || !File.Exists(filePath))
            return null;
        try
        {
            // 1. Embedded artwork (ID3v2 APIC, FLAC METADATA_BLOCK_PICTURE, MP4/M4A covr)
            using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                if (fs.Length > 32)
                {
                    byte[] magic = new byte[8];
                    int magicRead = fs.Read(magic, 0, magic.Length);
                    fs.Position = 0;

                    if (magicRead >= 3 && magic[0] == (byte)'I' && magic[1] == (byte)'D' && magic[2] == (byte)'3')
                    {
                        var bmp = TryExtractId3v2Artwork(fs);
                        if (bmp != null) return bmp;
                    }
                    else if (magicRead >= 4 && magic[0] == (byte)'f' && magic[1] == (byte)'L' && magic[2] == (byte)'a' && magic[3] == (byte)'C')
                    {
                        var bmp = TryExtractFlacArtwork(fs);
                        if (bmp != null) return bmp;
                    }
                    else if (magicRead >= 8 && magic[4] == (byte)'f' && magic[5] == (byte)'t' && magic[6] == (byte)'y' && magic[7] == (byte)'p')
                    {
                        var bmp = TryExtractMp4Artwork(fs);
                        if (bmp != null) return bmp;
                    }
                }
            }

            // 2. Sidecar artwork next to track (track-specific filename first, then folder artwork)
            string? dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                string stem = Path.GetFileNameWithoutExtension(filePath);
                if (!string.IsNullOrWhiteSpace(stem))
                {
                    foreach (var ext in new[] { ".jpg", ".png", ".jpeg", ".webp" })
                    {
                        var bmp = TryLoadArtworkFromFile(Path.Combine(dir, stem + ext));
                        if (bmp != null) return bmp;
                    }
                }

                foreach (var cover in new[] { "cover.jpg", "cover.png", "artwork.jpg", "artwork.png", "folder.jpg", "folder.png", "album.jpg" })
                {
                    var bmp = TryLoadArtworkFromFile(Path.Combine(dir, cover));
                    if (bmp != null) return bmp;
                }
            }
        }
        catch { }
        return null;
    }

    private static BitmapImage? TryLoadArtworkFromFile(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.UriSource = new Uri(path);
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 144;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private static BitmapImage? TryDecodeBitmap(byte[] buffer, int offset, int count)
    {
        if (count <= 32 || offset < 0 || offset + count > buffer.Length) return null;
        try
        {
            using var ms = new MemoryStream(buffer, offset, count);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 144;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private static int ReadBeInt32(byte[] buf, int offset) =>
        (buf[offset] << 24) | (buf[offset + 1] << 16) | (buf[offset + 2] << 8) | buf[offset + 3];

    private static BitmapImage? TryExtractId3v2Artwork(Stream fs)
    {
        byte[] hdr = new byte[10];
        if (fs.Read(hdr, 0, 10) != 10) return null;
        byte verMajor = hdr[3];
        int tagSize = ((hdr[6] & 0x7F) << 21) | ((hdr[7] & 0x7F) << 14) | ((hdr[8] & 0x7F) << 7) | (hdr[9] & 0x7F);
        int limit = Math.Min(tagSize, 2 * 1024 * 1024);
        byte[] buf = new byte[limit];
        int read = fs.Read(buf, 0, limit);
        int pos = 0;
        while (pos + 10 < read && buf[pos] != 0)
        {
            string frameId = System.Text.Encoding.ASCII.GetString(buf, pos, 4);
            int frameSize = verMajor >= 4
                ? ((buf[pos + 4] & 0x7F) << 21) | ((buf[pos + 5] & 0x7F) << 14) | ((buf[pos + 6] & 0x7F) << 7) | (buf[pos + 7] & 0x7F)
                : ReadBeInt32(buf, pos + 4);
            pos += 10;
            if (frameSize <= 0 || pos + frameSize > read) break;

            if (frameId == "APIC")
            {
                int p = pos;
                byte encoding = buf[p++];
                while (p < pos + frameSize && buf[p] != 0) p++; // MIME
                p++;
                if (p < pos + frameSize) p++; // picture type
                if (encoding is 1 or 2)
                {
                    while (p + 1 < pos + frameSize && !(buf[p] == 0 && buf[p + 1] == 0)) p += 2;
                    p += 2;
                }
                else
                {
                    while (p < pos + frameSize && buf[p] != 0) p++;
                    p++;
                }

                var bmp = TryDecodeBitmap(buf, p, pos + frameSize - p);
                if (bmp != null) return bmp;
            }
            pos += frameSize;
        }
        return null;
    }

    private static BitmapImage? TryExtractFlacArtwork(Stream fs)
    {
        fs.Position = 4; // skip 'fLaC'
        byte[] blockHdr = new byte[4];
        while (fs.Read(blockHdr, 0, 4) == 4)
        {
            bool isLast = (blockHdr[0] & 0x80) != 0;
            int blockType = blockHdr[0] & 0x7F;
            int blockLen = (blockHdr[1] << 16) | (blockHdr[2] << 8) | blockHdr[3];
            if (blockLen <= 0 || blockLen > 8 * 1024 * 1024) break;

            if (blockType == 6 && blockLen > 32)
            {
                byte[] block = new byte[blockLen];
                if (fs.Read(block, 0, blockLen) != blockLen) return null;
                int p = 4; // picture type
                if (p + 4 > blockLen) return null;
                int mimeLen = ReadBeInt32(block, p); p += 4 + Math.Max(0, mimeLen);
                if (p + 4 > blockLen) return null;
                int descLen = ReadBeInt32(block, p); p += 4 + Math.Max(0, descLen);
                p += 16; // width, height, depth, indexed colors
                if (p + 4 > blockLen) return null;
                int dataLen = ReadBeInt32(block, p); p += 4;
                if (dataLen > 32 && p + dataLen <= blockLen)
                {
                    var bmp = TryDecodeBitmap(block, p, dataLen);
                    if (bmp != null) return bmp;
                }
            }
            else
            {
                fs.Position += blockLen;
            }

            if (isLast) break;
        }
        return null;
    }

    private static BitmapImage? TryExtractMp4Artwork(Stream fs)
    {
        long end = Math.Min(fs.Length, 4 * 1024 * 1024);
        long? covrEnd = null;
        if (FindMp4Box(fs, 0, end, "moov", out long moovStart, out long moovEnd) &&
            FindMp4Box(fs, moovStart, moovEnd, "udta", out long udtaStart, out long udtaEnd) &&
            FindMp4Box(fs, udtaStart, udtaEnd, "meta", out long metaStart, out long metaEnd) &&
            FindMp4Box(fs, metaStart + 4, metaEnd, "ilst", out long ilstStart, out long ilstEnd) &&
            FindMp4Box(fs, ilstStart, ilstEnd, "covr", out long covrStart, out long ce))
        {
            covrEnd = ce;
            if (FindMp4Box(fs, covrStart, covrEnd.Value, "data", out long dataStart, out long dataEnd))
            {
                long payloadStart = dataStart + 8; // version/flags + reserved
                int len = (int)Math.Min(dataEnd - payloadStart, 4 * 1024 * 1024);
                if (len > 32)
                {
                    fs.Position = payloadStart;
                    byte[] imgBuf = new byte[len];
                    if (fs.Read(imgBuf, 0, len) == len)
                        return TryDecodeBitmap(imgBuf, 0, len);
                }
            }
        }
        return null;
    }

    private static bool FindMp4Box(Stream fs, long rangeStart, long rangeEnd, string fourCc, out long payloadStart, out long boxEnd)
    {
        payloadStart = 0;
        boxEnd = 0;
        byte[] hdr = new byte[8];
        long cursor = rangeStart;
        while (cursor + 8 <= rangeEnd)
        {
            fs.Position = cursor;
            if (fs.Read(hdr, 0, 8) != 8) return false;
            uint size = (uint)ReadBeInt32(hdr, 0);
            if (size < 8) return false;
            long currentEnd = cursor + size;
            if (currentEnd > rangeEnd) currentEnd = rangeEnd;
            string name = System.Text.Encoding.ASCII.GetString(hdr, 4, 4);
            if (name == fourCc)
            {
                payloadStart = cursor + 8;
                boxEnd = currentEnd;
                return true;
            }
            cursor = currentEnd;
        }
        return false;
    }

    public static T? FindVisualParent<T>(DependencyObject? child) where T : DependencyObject
    {
        DependencyObject? current = child;
        while (current != null)
        {
            if (current is T parent)
                return parent;

            DependencyObject? next = current is Visual || current is System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
            if (next == null && (current is Visual || current is System.Windows.Media.Media3D.Visual3D))
                next = LogicalTreeHelper.GetParent(current);
            current = next;
        }
        return null;
    }
}
