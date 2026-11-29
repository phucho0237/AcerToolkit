using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AcerToolkit.Lib.Hardware.Boot;

namespace AcerToolkit.WPF.Services;

/// <summary>
/// Turns any picture into one the firmware shows: a GIF or baseline JPEG that passes <see cref="BootLogoRules"/> is kept
/// as it is; anything else (PNG, BMP, a progressive JPEG or a photo that's too large) is scaled down to fit and saved as
/// a baseline JPEG on black, the colour around the logo at power-on.
/// </summary>
public static class BootLogoPicture
{
    /// <summary>Used when the built-in screen's resolution can't be read (the lid is closed): the AN515-57's 1920 × 1080.</summary>
    private static readonly PixelSize DefaultScreen = new(1920, 1080);

    /// <param name="Data">The file to write to \EFI\OEM.</param>
    /// <param name="Converted">The picture was changed to fit; <paramref name="Note"/> says how.</param>
    public sealed record Prepared(byte[] Data, BootLogoImage Image, bool Converted, string Note);

    /// <exception cref="NotSupportedException">The file isn't a picture Windows can read.</exception>
    public static Prepared Prepare(string path, PixelSize? screen)
    {
        var original = File.ReadAllBytes(path);
        var problem = BootLogoRules.Check(original, screen, out var parsed);
        if (problem == BootLogoProblem.None && parsed is not null)
            return new Prepared(original, parsed, false, "");

        BitmapSource source;
        try
        {
            using var stream = new MemoryStream(original);
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            source = decoder.Frames[0];
        }
        catch (Exception e) when (e is NotSupportedException or FileFormatException or ArgumentException or InvalidOperationException)
        {
            throw new NotSupportedException("Windows can't read this picture.", e);
        }

        var max = BootLogoRules.MaxSize(screen ?? DefaultScreen);
        var scale = Math.Min(1.0, Math.Min((double)max.Width / source.PixelWidth, (double)max.Height / source.PixelHeight));
        var width = Math.Max(1, (int)Math.Floor(source.PixelWidth * scale));
        var height = Math.Max(1, (int)Math.Floor(source.PixelHeight * scale));

        // Draw on black (transparent parts become the boot screen's black), at 96 DPI so pixels map one to one.
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(Brushes.Black, null, new Rect(0, 0, width, height));
            RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.HighQuality);
            dc.DrawImage(source, new Rect(0, 0, width, height));
        }
        var target = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        target.Render(visual);
        var rgb = new FormatConvertedBitmap(target, PixelFormats.Bgr24, null, 0);

        var encoder = new JpegBitmapEncoder { QualityLevel = 92 };
        encoder.Frames.Add(BitmapFrame.Create(rgb));
        using var output = new MemoryStream();
        encoder.Save(output);
        var data = output.ToArray();

        if (BootLogoRules.Check(data, screen, out var converted) != BootLogoProblem.None || converted is null)
            throw new NotSupportedException("The converted picture still doesn't suit the firmware.");
        var why = problem switch
        {
            BootLogoProblem.TooManyPixels => $"It was larger than {max.Width} × {max.Height}, so it was scaled down to {width} × {height}.",
            BootLogoProblem.NotBaseline => "The firmware can't decode this kind of JPEG, so it was saved again as a plain JPEG.",
            BootLogoProblem.ColorDepth => "It used CMYK or deep colour, so it was saved again as an ordinary JPEG.",
            BootLogoProblem.FileTooLarge => "The file was too large, so it was saved again as a smaller JPEG.",
            _ => scale < 1 ? $"It was converted to JPEG and scaled down to {width} × {height}." : "It was converted to JPEG.",
        };
        return new Prepared(data, converted, true, why);
    }

    /// <summary>A preview of the picture now on the EFI partition, or null.</summary>
    public static BitmapSource? Preview(byte[]? data)
    {
        if (data is null || data.Length == 0)
            return null;
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = new MemoryStream(data);
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception e) when (e is NotSupportedException or FileFormatException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }
}
