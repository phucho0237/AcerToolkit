using System.Windows;
using System.Windows.Controls;
using AcerToolkit.Lib;
using AcerToolkit.Lib.Hardware;
using AcerToolkit.Lib.Platform;
using AcerToolkit.Lib.Power;
using AcerToolkit.Lib.Settings;
using AcerToolkit.WPF.Controls;
using AcerToolkit.WPF.Services;
using AcerToolkit.WPF.Windows;
using Wpf.Ui.Controls;

namespace AcerToolkit.WPF.Pages;

public partial class DashboardPage : UiPage
{
    private readonly AcerController _controller = AppServices.Controller;
    private readonly System.Windows.Threading.DispatcherTimer _gpuTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private bool _loading;

    public DashboardPage()
    {
        InitializeComponent();
        SizeChanged += (_, e) => Layout(e.NewSize.Width);
        Loaded += async (_, _) =>
        {
            GroupVisibility.Update(_leftPanel, _rightPanel);
            _controller.StateChanged += OnStateChanged;
            _gpuTimer.Start();
            await RefreshAsync();
        };
        Unloaded += (_, _) =>
        {
            _controller.StateChanged -= OnStateChanged;
            _gpuTimer.Stop();
        };
        _gpuTimer.Tick += (_, _) => RefreshGpuStatus();
        SetupStatic();
    }

    private void OnStateChanged() => Dispatcher.BeginInvoke(async () => await RefreshAsync());

    /// <summary>One column below 980 px, two above (as Legion Toolkit's dashboard does).</summary>
    private void Layout(double width)
    {
        var narrow = width < 980;
        Grid.SetRow(_rightPanel, narrow ? 1 : 0);
        Grid.SetColumn(_rightPanel, narrow ? 0 : 2);
        Grid.SetColumnSpan(_leftPanel, narrow ? 3 : 1);
        Grid.SetColumnSpan(_rightPanel, narrow ? 3 : 1);
    }

    private static ComboBoxItem Item(string text, object tag) => new() { Content = text, Tag = tag };

    private static void Select(ComboBox box, Func<object?, bool> match)
    {
        box.SelectedItem = box.Items.OfType<ComboBoxItem>().FirstOrDefault(i => match(i.Tag));
    }

    private void SetupStatic()
    {
        var caps = _controller.Capabilities;

        _powerModeCard.Visibility = caps.OperatingModes.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var mode in caps.OperatingModes)
            _powerMode.Items.Add(Item(AcerController.Name(mode), mode));

        _fanModeCard.Visibility = caps.FanControl ? Visibility.Visible : Visibility.Collapsed;
        foreach (var mode in Enum.GetValues<FanMode>())
            _fanMode.Items.Add(Item(mode.ToString(), mode));

        _coolBoostCard.Visibility = caps.CoolBoost ? Visibility.Visible : Visibility.Collapsed;
        _chargeLimitCard.Visibility = caps.BatteryChargeLimit ? Visibility.Visible : Visibility.Collapsed;

        _usbChargingCard.Visibility = caps.UsbCharging ? Visibility.Visible : Visibility.Collapsed;
        _usbCharging.Items.Add(Item("Off", 0));
        foreach (var floor in AcerProtocol.UsbChargingFloors)
            _usbCharging.Items.Add(Item($"Until {floor}%", floor));

        _overdriveCard.Visibility = caps.LcdOverdrive ? Visibility.Visible : Visibility.Collapsed;
        _winKeyCard.Visibility = caps.WindowsKeyLock ? Visibility.Visible : Visibility.Collapsed;
        _autoOffCard.Visibility = caps.BacklightAutoOff ? Visibility.Visible : Visibility.Collapsed;

        _presetCard.Visibility = caps.RgbKeyboard ? Visibility.Visible : Visibility.Collapsed;
        _preset.Items.Add(Item("Off", 0));
        for (var i = 1; i <= AppServices.Settings.Keyboard.Presets.Count; i++)
            _preset.Items.Add(Item($"Preset {i}", i));

        _gpuModeCard.Visibility = caps.GpuSwitch ? Visibility.Visible : Visibility.Collapsed;
        // Only with an NVIDIA GPU, whose driver takes the offsets.
        _overclockCard.Visibility = (caps.FirmwarePresent || DeviceCapabilities.PreviewRequested)
            && _controller.Machine.Gpu.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) ? Visibility.Visible : Visibility.Collapsed;
        _gpuMode.Items.Add(Item("Hybrid (Optimus)", GpuMode.Hybrid));
        _gpuMode.Items.Add(Item("Discrete only", GpuMode.Discrete));

        _dgpuCard.Visibility = GpuPresent() ? Visibility.Visible : Visibility.Collapsed;
    }

    private bool GpuPresent() => _controller.Machine.Gpu.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase);

    private async Task RefreshAsync()
    {
        _loading = true;
        try
        {
            var caps = _controller.Capabilities;
            var settings = AppServices.Settings;

            if (caps.OperatingModes.Count > 0)
            {
                var mode = await _controller.RunAsync(() => _controller.Device.GetOperatingMode()) ?? _controller.PowerMode;
                Select(_powerMode, t => t is OperatingMode m && m == mode);
            }
            Select(_fanMode, t => t is FanMode m && m == settings.Fans.Mode);
            _fanModeHeader.Warning = _controller.Fans.AntiThrottleActive ? "Anti-throttle is running the fans at full speed." : "";

            if (caps.CoolBoost)
                _coolBoost.IsChecked = await _controller.GetCoolBoostAsync() == true;
            if (caps.BatteryChargeLimit)
                _chargeLimit.IsChecked = (await _controller.GetBatteryHealthAsync())?.HealthMode == true;
            if (caps.UsbCharging)
            {
                var usb = await _controller.GetUsbChargingAsync();
                Select(_usbCharging, t => t is int f && (usb is { On: true } u ? f == (u.Floor ?? AcerProtocol.DefaultUsbChargingFloor) : f == 0));
            }
            if (caps.LcdOverdrive || caps.WindowsKeyLock)
            {
                var (winKey, overdrive) = await _controller.GetProfileAsync();
                _winKeyLock.IsChecked = winKey == false;
                _overdrive.IsChecked = overdrive == true;
            }
            if (caps.BacklightAutoOff)
                _autoOff.IsChecked = await _controller.GetBacklightAutoOffAsync() == true;
            Select(_preset, t => t is int p && p == settings.Keyboard.ActivePreset);

            if (caps.GpuSwitch)
            {
                var gpuMode = await _controller.GetGpuModeAsync();
                Select(_gpuMode, t => t is GpuMode m && m == gpuMode);
            }

            var plans = await Task.Run(PowerPlans.List);
            _powerPlan.Items.Clear();
            foreach (var plan in plans)
                _powerPlan.Items.Add(Item(plan.Name, plan.Id));
            Select(_powerPlan, t => t is Guid g && plans.Any(p => p.Active && p.Id == g));
            _powerPlanCard.Visibility = plans.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

            var rates = Display.RefreshRates();
            _refreshRate.Items.Clear();
            foreach (var rate in rates)
                _refreshRate.Items.Add(Item($"{rate} Hz", rate));
            var current = Display.CurrentRefreshRate();
            Select(_refreshRate, t => t is int r && r == current);
            _refreshRateCard.Visibility = rates.Count > 1 ? Visibility.Visible : Visibility.Collapsed;

            RefreshGpuStatus();
        }
        catch (Exception ex)
        {
            Log.Write("Dashboard refresh failed", ex);
        }
        finally
        {
            _loading = false;
        }
    }

    private void RefreshGpuStatus()
    {
        var s = _controller.Sensors.Latest;
        if (s.GpuPoweredOn == false)
        {
            _dgpuHeader.Subtitle = "Sleeping — nothing is using the NVIDIA GPU, which saves power.";
            _dgpuProcesses.IsEnabled = false;
        }
        else
        {
            var details = s.Gpu is { } g
                ? $"Active · {g.PowerWatts:0} W{(g.MemoryUsedMb is { } used && g.MemoryTotalMb is { } total ? $" · VRAM {used} / {total} MB" : "")}"
                : "Active";
            _dgpuHeader.Subtitle = details;
            _dgpuProcesses.IsEnabled = true;
        }
    }

    private async void PowerMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _powerMode.SelectedItem is not ComboBoxItem { Tag: OperatingMode mode })
            return;
        await _controller.SetPowerModeAsync(mode);
    }

    private async void FanMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _fanMode.SelectedItem is not ComboBoxItem { Tag: FanMode mode })
            return;
        await _controller.SetFanModeAsync(mode);
    }

    private async void CoolBoost_Click(object sender, RoutedEventArgs e) => await _controller.SetCoolBoostAsync(_coolBoost.IsChecked == true);

    private async void ChargeLimit_Click(object sender, RoutedEventArgs e)
    {
        if (!await _controller.SetChargeLimitAsync(_chargeLimit.IsChecked == true))
            MainWindow.Toast("Battery charge limit", "The firmware refused the change.", error: true);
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

    private async void RefreshRate_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _refreshRate.SelectedItem is not ComboBoxItem { Tag: int hz })
            return;
        if (!await _controller.SetRefreshRateAsync(hz))
            MainWindow.Toast("Refresh rate", $"{hz} Hz couldn't be set.", error: true);
    }

    private async void Overdrive_Click(object sender, RoutedEventArgs e) => await _controller.SetLcdOverdriveAsync(_overdrive.IsChecked == true);

    private void TurnOffScreens_Click(object sender, RoutedEventArgs e) => Display.TurnOffScreens();

    private async void Preset_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _preset.SelectedItem is not ComboBoxItem { Tag: int preset })
            return;
        await _controller.ApplyKeyboardPresetAsync(preset, notify: false);
    }

    private async void WinKeyLock_Click(object sender, RoutedEventArgs e) => await _controller.SetWindowsKeyEnabledAsync(_winKeyLock.IsChecked != true);

    private async void AutoOff_Click(object sender, RoutedEventArgs e) => await _controller.SetBacklightAutoOffAsync(_autoOff.IsChecked == true);

    private void PowerPlan_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _powerPlan.SelectedItem is not ComboBoxItem { Tag: Guid id })
            return;
        if (!PowerPlans.Activate(id))
            MainWindow.Toast("Power plan", "Windows refused the change.", error: true);
    }

    private async void GpuMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _gpuMode.SelectedItem is not ComboBoxItem { Tag: GpuMode mode })
            return;
        if (await _controller.SetGpuModeAsync(mode))
            MainWindow.Toast("GPU mode", "Restart the laptop to switch.");
        else
            MainWindow.Toast("GPU mode", "The firmware refused the change.", error: true);
    }

    private void DgpuProcesses_Click(object sender, RoutedEventArgs e)
    {
        var processes = _controller.Sensors.GpuProcesses();
        var text = processes.Count == 0
            ? "No process is using the NVIDIA GPU right now."
            : string.Join(Environment.NewLine, processes.Select(p => $"{p.Name}  (PID {p.Pid}{(p.MemoryMb is { } mb ? $", {mb} MB" : "")})"));
        var box = new Wpf.Ui.Controls.MessageBox
        {
            Title = "Processes on the NVIDIA GPU",
            Content = new System.Windows.Controls.TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) },
            ButtonLeftName = "Close",
            ButtonRightName = "Refresh",
            Width = 460,
            SizeToContent = SizeToContent.Height,
        };
        box.ButtonLeftClick += (_, _) => box.Close();
        box.ButtonRightClick += (_, _) =>
        {
            box.Close();
            DgpuProcesses_Click(sender, e);
        };
        box.ShowDialog();
    }
}
