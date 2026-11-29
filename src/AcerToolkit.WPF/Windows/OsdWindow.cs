using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Wpf.Ui.Common;
using Wpf.Ui.Controls;

namespace AcerToolkit.WPF.Windows;

/// <summary>A borderless, click-through notice near the bottom of the screen that fades out on its own.</summary>
public sealed class OsdWindow : Window
{
    private readonly SymbolIcon _icon = new() { FontSize = 28, Margin = new Thickness(0, 0, 14, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly System.Windows.Controls.TextBlock _title = new() { FontSize = 16, FontWeight = FontWeights.SemiBold };
    private readonly System.Windows.Controls.TextBlock _message = new() { FontSize = 12, Opacity = 0.75, Margin = new Thickness(0, 2, 0, 0) };
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };

    public OsdWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        Focusable = false;

        _icon.SetResourceReference(ForegroundProperty, "SystemAccentColorSecondaryBrush");
        _title.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
        _message.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(_title);
        text.Children.Add(_message);
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(_icon);
        row.Children.Add(text);

        var border = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(20, 14, 28, 14),
            BorderThickness = new Thickness(1),
            MinWidth = 220,
            Child = row,
        };
        border.SetResourceReference(Border.BackgroundProperty, "SolidBackgroundFillColorBaseBrush");
        border.SetResourceReference(Border.BorderBrushProperty, "ControlStrokeColorDefaultBrush");
        border.Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 16, ShadowDepth = 2, Opacity = 0.35 };
        Content = new Border { Padding = new Thickness(16), Child = border };

        _timer.Tick += (_, _) =>
        {
            _timer.Stop();
            var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(250));
            fade.Completed += (_, _) => { if (!_timer.IsEnabled) Hide(); };
            BeginAnimation(OpacityProperty, fade);
        };
        SourceInitialized += (_, _) =>
        {
            // Click-through and out of Alt+Tab.
            var hwnd = new WindowInteropHelper(this).Handle;
            var style = GetWindowLong(hwnd, -20);
            SetWindowLong(hwnd, -20, style | 0x20 | 0x80 | 0x08000000); // WS_EX_TRANSPARENT | TOOLWINDOW | NOACTIVATE
        };
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetWindowLong(nint hwnd, int index);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int SetWindowLong(nint hwnd, int index, int value);

    public void Show(SymbolRegular icon, string title, string? message)
    {
        _icon.Symbol = icon;
        _title.Text = title;
        _message.Text = message ?? "";
        _message.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;

        BeginAnimation(OpacityProperty, null);
        Opacity = 1;
        if (!IsVisible)
            Show();
        UpdateLayout();
        var area = SystemParameters.WorkArea;
        Left = area.Left + (area.Width - ActualWidth) / 2;
        Top = area.Bottom - ActualHeight - 48;
        _timer.Stop();
        _timer.Start();
    }
}
