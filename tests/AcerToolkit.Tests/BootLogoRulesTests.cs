using System.Buffers.Binary;
using AcerToolkit.Lib.Hardware.Boot;

namespace AcerToolkit.Tests;

public sealed class BootLogoRulesTests
{
    private static readonly PixelSize Screen = new(1920, 1080); // logos up to 768 × 432

    private static byte[] Gif(int width, int height, int length = 13)
    {
        var data = new byte[length];
        "GIF89a"u8.CopyTo(data);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(6), (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(8), (ushort)height);
        return data;
    }

    /// <summary>A small JPEG as the firmware wants one: baseline, 8-bit, 3 components, one scan.</summary>
    private static byte[] Jpeg(int width, int height, byte frame = 0xC0, byte precision = 8, byte[]? after = null)
    {
        var bytes = new List<byte> { 0xFF, 0xD8 };
        void Segment(byte marker, byte[] body)
        {
            bytes.AddRange([0xFF, marker, (byte)((body.Length + 2) >> 8), (byte)(body.Length + 2)]);
            bytes.AddRange(body);
        }

        Segment(0xDB, [0x00, .. Enumerable.Repeat((byte)1, 64)]);
        Segment(frame, [precision, (byte)(height >> 8), (byte)height, (byte)(width >> 8), (byte)width, 3, 1, 0x11, 0, 2, 0x11, 0, 3, 0x11, 0]);
        Segment(0xC4, [0x00, 1, .. new byte[15], 0x00]);
        Segment(0xDA, [3, 1, 0x00, 2, 0x00, 3, 0x00, 0, 63, 0]);
        bytes.AddRange([0x12, 0x34, 0xFF, 0x00, 0x56, 0xFF, 0xD9]);
        if (after is not null)
            bytes.AddRange(after);
        return [.. bytes];
    }

    [Fact]
    public void MaxSize_is_40_percent_of_the_screen() => Assert.Equal(new PixelSize(768, 432), BootLogoRules.MaxSize(Screen));

    [Fact]
    public void A_gif_that_fits_passes()
    {
        Assert.Equal(BootLogoProblem.None, BootLogoRules.Check(Gif(768, 432), Screen, out var image));
        Assert.Equal(new BootLogoImage(BootLogoFormat.Gif, 768, 432, 8), image);
    }

    [Fact]
    public void A_picture_wider_or_taller_than_the_limit_is_refused()
    {
        Assert.Equal(BootLogoProblem.TooManyPixels, BootLogoRules.Check(Gif(769, 10), Screen, out _));
        Assert.Equal(BootLogoProblem.TooManyPixels, BootLogoRules.Check(Gif(10, 433), Screen, out _));
    }

    [Fact]
    public void The_size_is_not_checked_when_the_screen_is_unknown() =>
        Assert.Equal(BootLogoProblem.None, BootLogoRules.Check(Gif(4000, 4000), null, out _));

    [Fact]
    public void Other_files_are_refused()
    {
        Assert.Equal(BootLogoProblem.NotGifOrJpeg, BootLogoRules.Check("\x89PNG\r\n\x1a\n...."u8, Screen, out var image));
        Assert.Null(image);
        Assert.Equal(BootLogoProblem.NotGifOrJpeg, BootLogoRules.Check([], Screen, out _));
    }

    [Fact]
    public void A_file_over_MaxBytes_is_refused() =>
        Assert.Equal(BootLogoProblem.FileTooLarge, BootLogoRules.Check(Gif(100, 100, (int)BootLogoRules.MaxBytes + 1), Screen, out _));

    [Fact]
    public void A_baseline_jpeg_passes()
    {
        Assert.Equal(BootLogoProblem.None, BootLogoRules.Check(Jpeg(640, 360), Screen, out var image));
        Assert.Equal(new BootLogoImage(BootLogoFormat.Jpeg, 640, 360, 24), image);
    }

    [Fact]
    public void A_progressive_jpeg_is_refused() =>
        Assert.Equal(BootLogoProblem.NotBaseline, BootLogoRules.Check(Jpeg(640, 360, frame: 0xC2), Screen, out _));

    [Fact]
    public void A_jpeg_with_a_picture_after_its_end_is_refused() =>
        Assert.Equal(BootLogoProblem.NotBaseline, BootLogoRules.Check(Jpeg(640, 360, after: Jpeg(32, 32)), Screen, out _));

    [Fact]
    public void A_12_bit_jpeg_has_too_many_bits_per_pixel() =>
        Assert.Equal(BootLogoProblem.ColorDepth, BootLogoRules.Check(Jpeg(640, 360, precision: 12), Screen, out _));
}
