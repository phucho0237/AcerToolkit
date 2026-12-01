using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using AcerToolkit.Lib.Platform;
using AcerToolkit.WPF.Services;
using Wpf.Ui.Controls;
using TextBlock = System.Windows.Controls.TextBlock;

namespace AcerToolkit.WPF.Pages;

public partial class AboutPage : UiPage
{
    public AboutPage()
    {
        InitializeComponent();
        _version.Text = $"Version {AppServices.Version}";

        var m = AppServices.Controller.Machine;
        (string, string)[] rows =
        [
            ("Model", $"{m.Manufacturer} {m.Model}".Trim()),
            ("BIOS", m.BiosVersion),
            ("Processor", m.Cpu),
            ("Graphics", m.Gpu),
            ("Windows", m.OsVersion),
            ("Supported", m.IsUntestedModel ? "Yes, newly added: please report anything that doesn't work"
                : m.IsSupportedModel ? "Yes"
                : $"No — Acer Toolkit is made for the Nitro 5 {MachineInfo.SupportedModelList} only"),
        ];
        for (var i = 0; i < rows.Length; i++)
        {
            _machine.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var label = new TextBlock { Text = rows[i].Item1, Margin = new Thickness(0, 4, 12, 4), Foreground = (System.Windows.Media.Brush)FindResource("TextFillColorSecondaryBrush") };
            var value = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(rows[i].Item2) ? "-" : rows[i].Item2,
                Margin = new Thickness(0, 4, 0, 4),
                TextWrapping = TextWrapping.Wrap,
                Foreground = (System.Windows.Media.Brush)FindResource("TextFillColorPrimaryBrush"),
            };
            Grid.SetRow(label, i);
            Grid.SetRow(value, i);
            Grid.SetColumn(value, 1);
            _machine.Children.Add(label);
            _machine.Children.Add(value);
        }
    }

    private void DeviceInfo_Click(object sender, RoutedEventArgs e) => Windows.DeviceInfoWindow.ShowFor(Window.GetWindow(this));

    private void Link_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string url })
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    }
}
