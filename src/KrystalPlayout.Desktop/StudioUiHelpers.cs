using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using KrystalPlayout.Shared;

namespace KrystalPlayout.Desktop;

/// <summary>
/// Shared UI prompt and audio-file ingestion helpers reused cleanly across modular studio widgets.
/// </summary>
public static class StudioUiHelpers
{
    public static readonly HashSet<string> SupportedAudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".wav", ".mp3", ".flac", ".ogg", ".aac", ".m4a"
    };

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

    public static List<string> ExpandAudioFiles(IEnumerable<string> rawPaths)
    {
        var audioFiles = new List<string>();
        foreach (var path in rawPaths)
        {
            if (Directory.Exists(path))
            {
                try
                {
                    foreach (var file in Directory.EnumerateFiles(path, "*.*", SearchOption.AllDirectories))
                    {
                        if (SupportedAudioExtensions.Contains(Path.GetExtension(file)))
                            audioFiles.Add(file);
                    }
                }
                catch { }
            }
            else if (File.Exists(path) && SupportedAudioExtensions.Contains(Path.GetExtension(path)))
            {
                audioFiles.Add(path);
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
            MediaNumber = $"MED-{Random.Shared.Next(1000, 9999)}",
            Title = title,
            Artist = artist,
            CategoryId = categoryId,
            CategoryName = categoryName,
            FilePath = filePath,
            OriginalFilename = Path.GetFileName(filePath)
        };
    }

    public static T? FindVisualParent<T>(DependencyObject? child) where T : DependencyObject
    {
        while (child != null)
        {
            if (child is T parent) return parent;
            child = VisualTreeHelper.GetParent(child);
        }
        return null;
    }
}
