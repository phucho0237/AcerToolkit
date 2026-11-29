using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using AcerToolkit.Lib;
using AcerToolkit.Lib.Battery;
using AcerToolkit.Lib.Hardware;
using AcerToolkit.Lib.Power;
using AcerToolkit.WPF.Controls;
using AcerToolkit.WPF.Services;
using AcerToolkit.WPF.Windows;
using Wpf.Ui.Common;
using Wpf.Ui.Controls;
using TextBlock = System.Windows.Controls.TextBlock;

namespace AcerToolkit.WPF.Pages;

public partial class BatteryPage : UiPage
{
    private readonly AcerController _controller = AppServices.Controller;
    private readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly Dictionary<string, TextBlock> _values = [];
    private bool _loading = true;

    private static readonly string[] DetailNames =
    [
        "Power", "Voltage", "Remaining", "Full charge", "Design capacity", "Health", "Cycles", "Chemistry", "Battery",
    ];

    public BatteryPage()
    {
        InitializeComponent();
        var caps = _controller.Capabilities;
        _chargeLimitCard.Visibility = caps.BatteryChargeLimit ? Visibility.Visible : Visibility.Collapsed;
        _calibrationCard.Visibility = caps.BatteryCalibration ? Visibility.Visible : Visibility.Collapsed;
        _usbChargingCard.Visibility = caps.UsbCharging ? Visibility.Visible : Visibility.Collapsed;
        _usbCharging.Items.Add(new ComboBoxItem { Content = "Off", Tag = 0 });
        foreach (var floor in AcerProtocol.UsbChargingFloors)
            _usbCharging.Items.Add(new ComboBoxItem { Content = $"Until {floor}%", Tag = floor });
        _batteryIcon.Foreground = new System.Windows.Media.SolidColorBrush(ThemeService.AcerRed);

        for (var i = 0; i < DetailNames.Length; i++)
        {
            if (i % 3 == 0)
                _details.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var cell = new StackPanel { Margin = new Thickness(0, 6, 12, 6) };
            cell.Children.Add(new TextBlock { Text = DetailNames[i], Style = (Style)FindResource("SensorLabel") });
            var value = new TextBlock
            {
                Text = "-",
                Style = (Style)FindResource("SensorValue"),
                HorizontalAlignment = HorizontalAlignment.Left,
                FontSize = 15,
                Margin = new Thickness(0, 2, 0, 0),
                Foreground = (System.Windows.Media.Brush)FindResource("TextFillColorPrimaryBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            cell.Children.Add(value);
            Grid.SetRow(cell, i / 3);
            Grid.SetColumn(cell, i % 3);
            _details.Children.Add(cell);
            _values[DetailNames[i]] = value;
        }

        _refresh.Tick += async (_, _) => await RefreshInfoAsync();
        Loaded += async (_, _) =>
        {
            await RefreshInfoAsync();
            await LoadControlsAsync();
            _refresh.Start();
        };
        Unloaded += (_, _) => _refresh.Stop();
    }

    private async Task LoadControlsAsync()
    {
        _loading = true;
        var caps = _controller.Capabilities;
        if (caps.BatteryChargeLimit || caps.BatteryCalibration)
        {
            var health = await _controller.GetBatteryHealthAsync();
            _chargeLimit.IsChecked = health?.HealthMode == true;
            _calibration.IsChecked = health?.Calibrating == true;
            _calibrationHeader.Warning = health?.Calibrating == true ? "Calibration is running. Leave the adapter plugged in." : "";
        }
        if (caps.UsbCharging)
        {
            var usb = await _controller.GetUsbChargingAsync();
            var wanted = usb is { On: true } u ? u.Floor ?? AcerProtocol.DefaultUsbChargingFloor : 0;
            _usbCharging.SelectedItem = _usbCharging.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (int)i.Tag == wanted);
        }
        _loading = false;
    }

    private async Task RefreshInfoAsync()
    {
        var info = await Task.Run(BatteryInfo.Read);
        _percent.Text = info.Percent is { } p ? $"{p}%" : "-";
        _percentBar.Value = info.Percent ?? 0;
        _status.Text = info.Charging ? "Charging"
            : info.OnAc == true ? (info.Percent >= 99 ? "Fully charged" : "Plugged in, not charging")
            : info.Discharging ? "On battery" : "";
        _batteryIcon.Symbol = info.Charging ? SymbolRegular.BatteryCharge24 : info.Percent switch
        {
            null => SymbolRegular.Battery1024,
            < 15 => SymbolRegular.Battery124,
            < 40 => SymbolRegular.Battery324,
            < 70 => SymbolRegular.Battery524,
            < 95 => SymbolRegular.Battery824,
            _ => SymbolRegular.Battery1024,
        };
        _time.Text = info.Charging && info.TimeToFull is { } full ? $"{Format(full)} until full"
            : info.Discharging && info.LifeSeconds is > 0 and var s ? $"{Format(TimeSpan.FromSeconds(s))} left"
            : "";

        Set("Power", info.RateWatts is { } w ? $"{(info.Charging ? "+" : info.Discharging ? "−" : "")}{Math.Abs(w):0.0} W" : null);
        Set("Voltage", info.VoltageVolts is { } v ? $"{v:0.00} V" : null);
        Set("Remaining", Wh(info.RemainingMWh));
        Set("Full charge", Wh(info.FullChargeMWh));
        Set("Design capacity", Wh(info.DesignMWh));
        Set("Health", info.Health is { } h ? $"{h:0}%" : null);
        Set("Cycles", info.CycleCount?.ToString());
        Set("Chemistry", info.Chemistry);
        Set("Battery", string.Join(" ", new[] { info.Manufacturer, info.DeviceName }.Where(x => !string.IsNullOrWhiteSpace(x))));

        void Set(string name, string? value) => _values[name].Text = string.IsNullOrWhiteSpace(value) ? "-" : value;
        static string? Wh(int? mwh) => mwh is { } m ? $"{m / 1000.0:0.0} Wh" : null;
        static string Format(TimeSpan t) => t.TotalHours >= 1 ? $"{(int)t.TotalHours} h {t.Minutes} min" : $"{t.Minutes} min";
    }

    private async void ChargeLimit_Click(object sender, RoutedEventArgs e)
    {
        if (!await _controller.SetChargeLimitAsync(_chargeLimit.IsChecked == true))
            MainWindow.Toast("Battery charge limit", "The firmware refused the change.", error: true);
        await LoadControlsAsync();
    }

    private async void Calibration_Click(object sender, RoutedEventArgs e)
    {
        var on = _calibration.IsChecked == true;
        if (on && PowerSource.IsOnAc() == false)
        {
            _calibration.IsChecked = false;
            MainWindow.Toast("Battery calibration", "Plug in the adapter first.", error: true);
            return;
        }
        if (!await _controller.SetCalibrationAsync(on))
            MainWindow.Toast("Battery calibration", "The firmware refused the change.", error: true);
        await LoadControlsAsync();
    }

    private async void UsbCharging_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _usbCharging.SelectedItem is not ComboBoxItem { Tag: int floor })
            return;
        var ok = floor == 0
            ? await _controller.SetUsbChargingAsync(false, AcerProtocol.DefaultUsbChargingFloor)
            : await _controller.SetUsbChargingAsync(true, floor);
        if (!ok)
            MainWindow.Toast("USB charging", "The firmware refused the change.", error: true);
    }

    private void OpenWindowsSettings_Click(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo("ms-settings:batterysaver") { UseShellExecute = true });
}
