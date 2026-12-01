using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AcerToolkit.Lib;
using AcerToolkit.WPF.Windows;

namespace AcerToolkit.WPF.Services;

/// <summary>
/// <c>AcerToolkit.exe --selftest [folder]</c>: opens every page, logs any error, optionally saves a screenshot of each
/// page to the folder, then exits. Exit code 0 when every page loaded.
/// </summary>
public static class SelfTest
{
    private static readonly string[] Pages = ["dashboard", "fans", "keyboard", "battery", "actions", "settings", "about"];

    public static async Task RunAsync(string? folder)
    {
        var failures = 0;
        void OnError(object? sender, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e) => failures++;
        Application.Current.DispatcherUnhandledException += OnError;
        Log.Write("Self-test started");
        AppServices.ShowMainWindow(); // also when set to start in the tray
        await Task.Delay(1500);
        foreach (var page in Pages)
        {
            var before = failures;
            MainWindow.Navigate(page);
            await Task.Delay(1200);
            if (folder is not null && Application.Current.MainWindow is { } window)
            {
                Capture(window, Path.Combine(folder, $"{page}.png"));
                // Long pages: the bottom too.
                if (FindScrollViewer(window) is { ScrollableHeight: > 40 } scroller)
                {
                    scroller.ScrollToEnd();
                    await Task.Delay(400);
                    Capture(window, Path.Combine(folder, $"{page}-end.png"));
                    scroller.ScrollToHome();
                }
            }
            Log.Write($"Self-test: {page} {(failures == before ? "OK" : "FAILED")}");
        }
        {
            // The "About your device" window. Shown modeless so the test can carry on; the serial stays masked.
            var before = failures;
            try
            {
                // The owner is taken first: with no main window yet, a new window becomes it, and can't own itself.
                var owner = Application.Current.MainWindow;
                var device = new DeviceInfoWindow();
                if (owner is { IsVisible: true } && owner != device)
                    device.Owner = owner;
                device.Show();
                await device.LoadAsync();
                await Task.Delay(800);
                if (folder is not null)
                    Capture(device, Path.Combine(folder, "device.png"));
                device.Close();
            }
            catch (Exception ex)
            {
                Log.Write("Self-test: device window", ex);
                failures++;
            }
            Log.Write($"Self-test: device {(failures == before ? "OK" : "FAILED")}");
        }
        {
            // The update prompt, for a made-up release; nothing is downloaded.
            var before = failures;
            try
            {
                var release = new AcerToolkit.Lib.Updates.UpdateInfo(new AcerToolkit.Lib.Updates.AppVersion(9, 9, 9, ""), "v9.9.9",
                    AcerToolkit.Lib.Updates.Updater.ReleasesPage, null, null);
                var prompt = UpdateWindow.Prompt(release);
                await Task.Delay(800);
                var gap = prompt.GapBelowFooter;
                var above = prompt.Owner == Application.Current.MainWindow;
                Log.Write($"Self-test: update window {prompt.ActualWidth:0}x{prompt.ActualHeight:0}, {gap:0.#} px below the buttons, " +
                    $"{(above ? "kept above" : "NOT kept above")} the main window");
                if (gap > 1 || !above)
                    failures++;
                if (folder is not null)
                    Capture(prompt, Path.Combine(folder, "update.png"));
                prompt.Close();
            }
            catch (Exception ex)
            {
                Log.Write("Self-test: update window", ex);
                failures++;
            }
            Log.Write($"Self-test: update window {(failures == before ? "OK" : "FAILED")}");
        }
        // ACERTOOLKIT_SELFTEST_UPDATES=check also asks GitHub for a newer release; =install then installs it (on a test copy).
        if (Environment.GetEnvironmentVariable("ACERTOOLKIT_SELFTEST_UPDATES") is "check" or "install")
        {
            var updates = AppServices.Updates;
            await updates.CheckAsync(prompt: false);
            var available = updates.Available;
            Log.Write($"Self-test: update check {(updates.Error is null ? "OK" : "FAILED")}: {updates.Flavor} {updates.Current}, " +
                $"available {available?.Version.ToString() ?? "none"}, download {available?.Asset?.Name ?? "none"}, " +
                $"checksum {(available?.Asset is null ? "-" : available.Asset.Sha256 is null ? "from SHA256SUMS.txt" : "from GitHub")}");
            if (updates.Error is not null)
                failures++;
            if (Environment.GetEnvironmentVariable("ACERTOOLKIT_SELFTEST_UPDATES") == "install" && available?.Asset is not null)
            {
                if (await updates.InstallAsync())
                {
                    Log.Write("Self-test: update installed, restarting");
                    return;
                }
                Log.Write($"Self-test: update install FAILED: {updates.Error}");
                failures++;
            }
        }
        Log.Write($"Self-test finished: {(failures == 0 ? "all pages OK" : $"{failures} error(s)")}");
        Application.Current.DispatcherUnhandledException -= OnError;
        App.Current.Quit(failures == 0 ? 0 : 1);
    }

    /// <summary>The scroller of the page in the frame (the deepest vertical one with room to scroll).</summary>
    private static System.Windows.Controls.ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        System.Windows.Controls.ScrollViewer? found = null;
        void Walk(DependencyObject node)
        {
            if (node is System.Windows.Controls.ScrollViewer { ScrollableHeight: > 0 } s)
                found = s;
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                Walk(VisualTreeHelper.GetChild(node, i));
        }
        Walk(root);
        return found;
    }

    private static void Capture(Window window, string path)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var dpi = VisualTreeHelper.GetDpi(window);
            var width = (int)(window.ActualWidth * dpi.DpiScaleX);
            var height = (int)(window.ActualHeight * dpi.DpiScaleY);
            var bitmap = new RenderTargetBitmap(width, height, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
            // Mica isn't part of the visual tree: paint the theme background under the content.
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                dc.DrawRectangle(new SolidColorBrush(ThemeService.IsDark ? Color.FromRgb(0x20, 0x20, 0x20) : Color.FromRgb(0xF3, 0xF3, 0xF3)), null,
                    new Rect(0, 0, window.ActualWidth, window.ActualHeight));
                dc.DrawRectangle(new VisualBrush((Visual)window.Content), null, new Rect(0, 0, window.ActualWidth, window.ActualHeight));
            }
            bitmap.Render(visual);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var file = File.Create(path);
            encoder.Save(file);
        }
        catch (Exception ex)
        {
            Log.Write("Self-test screenshot failed", ex);
        }
    }
}
