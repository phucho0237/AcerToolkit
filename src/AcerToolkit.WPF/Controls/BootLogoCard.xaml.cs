using System.Windows;
using System.Windows.Controls;
using AcerToolkit.Lib;
using AcerToolkit.Lib.Hardware.Boot;
using AcerToolkit.WPF.Services;
using AcerToolkit.WPF.Windows;
using Microsoft.Win32;

namespace AcerToolkit.WPF.Controls;

/// <summary>
/// OpenSense's "Change logo": the picture the firmware shows at power-on, kept as \EFI\OEM\AcerLogo.jpg (or .gif) on the
/// EFI system partition. Restoring deletes it, and Acer's logo comes back.
/// </summary>
public partial class BootLogoCard : UserControl
{
    private readonly AcerController _controller = AppServices.Controller;
    private PixelSize? _screen;
    private bool _busy;

    public BootLogoCard()
    {
        InitializeComponent();
        _previewText.Text = "Acer logo";
        _previewText.FontSize = 13;
        _expander.IsExpanded = AcerToolkit.Lib.Hardware.DeviceCapabilities.PreviewRequested;
        Loaded += async (_, _) => await RefreshAsync();
    }

    private async Task RefreshAsync()
    {
        SetBusy(true);
        try
        {
            var state = await _controller.GetBootLogoAsync();
            _screen = state.Screen;
            var max = BootLogoRules.MaxSize(state.Screen ?? new PixelSize(1920, 1080));
            _rules.Text = $"A GIF or JPEG of at most {max.Width} × {max.Height} pixels (40% of the screen), shown centred on black. "
                + "Other pictures, such as PNGs or large photos, are converted to fit. It shows from the next power-on.";
            _status.Text = state.Custom ? "Your picture" : "Acer logo";
            _restore.IsEnabled = state.Custom;
            ShowPreview(state.Custom ? state.Image : null);
        }
        finally
        {
            SetBusy(false);
        }
    }

    /// <summary>The picture at its real size relative to a 1920-wide screen drawn 256 wide.</summary>
    private void ShowPreview(byte[]? data)
    {
        var image = BootLogoPicture.Preview(data);
        _preview.Source = image;
        _previewText.Visibility = image is null ? Visibility.Visible : Visibility.Collapsed;
        if (image is not null)
        {
            var scale = 256.0 / (_screen?.Width ?? 1920);
            _preview.Width = Math.Max(4, image.PixelWidth * scale);
            _preview.Height = Math.Max(4, image.PixelHeight * scale);
        }
    }

    private async void Choose_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Choose a boot logo",
            Filter = "Pictures|*.jpg;*.jpeg;*.gif;*.png;*.bmp;*.tif;*.tiff;*.webp|All files|*.*",
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
            return;

        SetBusy(true);
        try
        {
            BootLogoPicture.Prepared picture;
            try
            {
                var screen = _screen;
                picture = await Task.Run(() => BootLogoPicture.Prepare(dialog.FileName, screen));
            }
            catch (Exception ex) when (ex is NotSupportedException or System.IO.IOException or UnauthorizedAccessException)
            {
                MainWindow.Toast("Boot logo", ex.Message, error: true);
                return;
            }

            var result = await _controller.SetBootLogoAsync(picture.Data);
            if (result == BootLogoResult.Done)
            {
                _note.Text = picture.Converted ? picture.Note + " Restart to see it." : "Saved. Restart to see it.";
                _note.Visibility = Visibility.Visible;
                MainWindow.Toast("Boot logo", "Your picture shows from the next power-on.");
            }
            else
            {
                MainWindow.Toast("Boot logo", Explain(result), error: true);
            }
        }
        finally
        {
            SetBusy(false);
        }
        await RefreshAsync();
    }

    private async void Restore_Click(object sender, RoutedEventArgs e)
    {
        SetBusy(true);
        bool ok;
        try
        {
            ok = await _controller.RestoreBootLogoAsync();
        }
        finally
        {
            SetBusy(false);
        }
        _note.Visibility = Visibility.Collapsed;
        MainWindow.Toast("Boot logo", ok ? "Acer's logo shows again from the next power-on." : "The picture couldn't be removed. See the log.", error: !ok);
        await RefreshAsync();
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        _choose.IsEnabled = !busy;
        if (busy)
            _restore.IsEnabled = false;
    }

    private static string Explain(BootLogoResult result) => result switch
    {
        BootLogoResult.Unsupported => "The EFI system partition wasn't found, so there's nowhere to put the picture.",
        BootLogoResult.NotGifOrJpeg => "The firmware only shows GIF and JPEG pictures.",
        BootLogoResult.FileTooLarge => "The picture file is too large.",
        BootLogoResult.TooManyPixels => "The picture is larger than 40% of the screen.",
        BootLogoResult.ColorDepth => "The picture uses too many colours (CMYK or deep colour).",
        BootLogoResult.NotBaseline => "The firmware can't decode this kind of JPEG.",
        BootLogoResult.ScreenUnknown => "The built-in screen's resolution couldn't be read. Open the lid and try again.",
        BootLogoResult.NoSpace => "The EFI system partition is full.",
        _ => "The picture couldn't be written to the EFI system partition. See the log.",
    };
}
