using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using KrystalPlayout.Shared;

namespace KrystalPlayout.Desktop;

/// <summary>
/// Out-of-shell multi-resolution screenshot verification runner (--capture-* CLI arguments)
/// extracted from MainWindow so production window lifecycle remains lean.
/// </summary>
public static class StudioScreenshotHarness
{
    public static async Task<bool> TryRunIfRequestedAsync(
        Window window,
        StudioStateStore store,
        string[] args,
        Func<string, Task> activateModuleForCaptureAsync)
    {
        string? flag = null;
        string? outDir = null;

        string[] flags =
        {
            "--capture-screenshots",
            "--capture-layout",
            "--capture-playlist-widget",
            "--capture-library-widget",
            "--capture-cartwall-widget",
            "--capture-audio-editor",
            "--capture-voice-tracker",
            "--smoke-suite"
        };

        foreach (var candidate in flags)
        {
            int idx = Array.FindIndex(args, a => string.Equals(a, candidate, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0 && idx + 1 < args.Length)
            {
                flag = candidate;
                outDir = args[idx + 1];
                break;
            }
        }

        if (flag == null || outDir == null)
            return false;

        if (string.Equals(flag, "--smoke-suite", StringComparison.OrdinalIgnoreCase))
        {
            await activateModuleForCaptureAsync($"--smoke-suite:{outDir}");
            Application.Current.Shutdown();
            return true;
        }

        await activateModuleForCaptureAsync(flag);
        bool drivePlayback = string.Equals(flag, "--capture-screenshots", StringComparison.OrdinalIgnoreCase);
        await CaptureTargetResolutionScreenshotsAsync(window, store, outDir, drivePlayback);
        Application.Current.Shutdown();
        return true;
    }

    public static async Task CaptureSingleViewPngAsync(Window window, string outputPath, int width = 1600, int height = 900)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
        window.WindowState = WindowState.Normal;
        window.Width = width;
        window.Height = height;
        window.Measure(new Size(width, height));
        window.Arrange(new Rect(0, 0, width, height));
        window.UpdateLayout();
        await Task.Delay(250);

        Visual target = window.Content as Visual ?? window;
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(6, 10, 17)), null, new Rect(0, 0, width, height));
            var vb = new VisualBrush(target)
            {
                Stretch = Stretch.Fill,
                AlignmentX = AlignmentX.Left,
                AlignmentY = AlignmentY.Top
            };
            dc.DrawRectangle(vb, null, new Rect(0, 0, width, height));
        }

        var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        await using var fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write);
        encoder.Save(fs);
    }

    public static async Task CaptureTargetResolutionScreenshotsAsync(
        Window window,
        StudioStateStore store,
        string outputDir,
        bool drivePlayback = true)
    {
        Directory.CreateDirectory(outputDir);
        window.WindowState = WindowState.Normal;

        if (drivePlayback)
        {
            try
            {
                await store.Client.SetLiveInputAsync(false);
                await store.Client.SetModeAsync(OperatingMode.Automated);
                await store.Client.LoadPlaylistToQueueAsync("PL-MAIN-ROTATION", replace: false);
                await store.Client.PlayAsync();
                var mediaList = await store.Client.GetMediaAsync();
                if (mediaList.Count > 1)
                {
                    await store.Client.StartPrelistenAsync(mediaList[1].Id);
                    await store.Client.TogglePausePrelistenAsync();
                }
                await Task.Delay(900);
                await store.RefreshAllAsync();
            }
            catch { }
        }

        var resolutions = new (int W, int H, string Name)[]
        {
            (1366, 768, "KrystalPlayout_Studio_1366x768.png"),
            (1600, 900, "KrystalPlayout_Studio_1600x900.png"),
            (1920, 1080, "KrystalPlayout_Studio_1920x1080.png")
        };

        foreach (var (w, h, fileName) in resolutions)
        {
            window.Width = w;
            window.Height = h;
            window.Measure(new Size(w, h));
            window.Arrange(new Rect(0, 0, w, h));
            window.UpdateLayout();
            await Task.Delay(350);

            var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(window);

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(rtb));
            string fullPath = Path.Combine(outputDir, fileName);
            await using var fs = new FileStream(fullPath, FileMode.Create, FileAccess.Write);
            encoder.Save(fs);
        }

        if (drivePlayback)
        {
            try { await store.Client.StopAsync(0); } catch { }
        }
    }
}
