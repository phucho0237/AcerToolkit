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
        if (folder is not null)
        {
            // Every keyboard effect at a few moments, one row each, to check the preview's animation frame by frame.
            var before = failures;
            try
            {
                CaptureKeyboardEffects(Path.Combine(folder, "keyboard-effects.png"));
            }
            catch (Exception ex)
            {
                Log.Write("Self-test: keyboard effects", ex);
                failures++;
            }
            Log.Write($"Self-test: keyboard effects {(failures == before ? "OK" : "FAILED")}");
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

    private static void CaptureKeyboardEffects(string path)
    {
        const double width = 360, height = 110, label = 130, pad = 6;
        double[] times = [0, 0.6, 1.2, 1.8, 2.4];
        var rows = AcerToolkit.Lib.Hardware.KeyboardProtocol.Effects
            .SelectMany(e => AcerToolkit.Lib.Hardware.KeyboardProtocol.UsesDirection(e)
                ? new[] { (e, AcerToolkit.Lib.Hardware.KeyboardDirection.Right), (e, AcerToolkit.Lib.Hardware.KeyboardDirection.Left) }
                : [(e, AcerToolkit.Lib.Hardware.KeyboardDirection.Right)])
            .ToList();
        var visual = new DrawingVisual();
        var total = new Size(label + times.Length * (width + pad), rows.Count * (height + pad));
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x20, 0x20, 0x20)), null, new Rect(total));
            for (var r = 0; r < rows.Count; r++)
            {
                var (effect, direction) = rows[r];
                var name = AcerToolkit.Lib.Hardware.KeyboardProtocol.UsesDirection(effect)
                    ? $"{effect} {(direction == AcerToolkit.Lib.Hardware.KeyboardDirection.Left ? "←" : "→")}" : effect.ToString();
                dc.DrawText(new FormattedText(name, System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                    new Typeface("Segoe UI"), 14, Brushes.White, 1.0), new Point(8, r * (height + pad) + height / 2 - 10));
                for (var c = 0; c < times.Length; c++)
                {
                    // The same blocks as the Keyboard page's XAML.
                    var zones = new System.Windows.Controls.Grid();
                    double[] widths = [4, 3, 3, 2.2];
                    CornerRadius[] corners = [new(6, 2, 2, 6), new(2), new(2), new(2, 6, 6, 2)];
                    var blocks = new System.Windows.Controls.Border[widths.Length];
                    for (var z = 0; z < widths.Length; z++)
                    {
                        zones.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = new GridLength(widths[z], GridUnitType.Star) });
                        blocks[z] = new System.Windows.Controls.Border { Margin = new Thickness(2), CornerRadius = corners[z] };
                        System.Windows.Controls.Grid.SetColumn(blocks[z], z);
                        zones.Children.Add(blocks[z]);
                    }
                    var outline = new System.Windows.Controls.Border
                    {
                        Padding = new Thickness(8), Background = new SolidColorBrush(Color.FromRgb(0x14, 0x15, 0x18)),
                        BorderBrush = new SolidColorBrush(Color.FromRgb(0x2B, 0x2D, 0x33)), BorderThickness = new Thickness(2),
                        CornerRadius = new CornerRadius(10), Child = zones,
                    };
                    var preview = new Controls.KeyboardPreview(zones, blocks) { Time = times[c] };
                    preview.Show(new AcerToolkit.Lib.Settings.KeyboardLighting
                    {
                        Effect = effect, Direction = direction, Speed = 5, Brightness = 100, Color = "#FF2D55",
                        ZoneColors = ["#FF2D55", "#FFB000", "#00D0FF", "#7A5CFF"],
                    }, off: false);
                    outline.Measure(new Size(width, height));
                    outline.Arrange(new Rect(0, 0, width, height));
                    var frame = new RenderTargetBitmap((int)width, (int)height, 96, 96, PixelFormats.Pbgra32);
                    frame.Render(outline);
                    dc.DrawImage(frame, new Rect(label + c * (width + pad), r * (height + pad), width, height));
                }
            }
        }
        var bitmap = new RenderTargetBitmap((int)total.Width, (int)total.Height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var file = File.Create(path);
        encoder.Save(file);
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
