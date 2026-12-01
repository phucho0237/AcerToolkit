using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using AcerToolkit.Lib;
using AcerToolkit.Lib.Hardware;
using AcerToolkit.Lib.Platform;
using AcerToolkit.Lib.Power;
using AcerToolkit.Lib.Settings;
using AcerToolkit.Lib.Updates;
using AcerToolkit.WPF.Controls;
using AcerToolkit.WPF.Services;
using AcerToolkit.WPF.Windows;
using Wpf.Ui.Controls;
using CheckBox = System.Windows.Controls.CheckBox;
using ComboBox = System.Windows.Controls.ComboBox;
using TextBlock = System.Windows.Controls.TextBlock;

namespace AcerToolkit.WPF.Pages;

public partial class SettingsPage : UiPage
{
    private readonly ToolkitClient _controller = AppServices.Controller;
    private bool _loading = true;

    public SettingsPage()
    {
        InitializeComponent();
        _theme.Items.Add(new ComboBoxItem { Content = "Use Windows setting", Tag = AppTheme.System });
        _theme.Items.Add(new ComboBoxItem { Content = "Light", Tag = AppTheme.Light });
        _theme.Items.Add(new ComboBoxItem { Content = "Dark", Tag = AppTheme.Dark });
        _unit.Items.Add(new ComboBoxItem { Content = "Celsius (°C)", Tag = TemperatureUnit.Celsius });
        _unit.Items.Add(new ComboBoxItem { Content = "Fahrenheit (°F)", Tag = TemperatureUnit.Fahrenheit });

        var caps = _controller.Capabilities;
        _modeKeyCard.Visibility = caps.OperatingModes.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        _bootAnimationCard.Visibility = caps.BootAnimation ? Visibility.Visible : Visibility.Collapsed;
        _bootLogoCard.Visibility = _controller.BootLogoSupported ? Visibility.Visible : Visibility.Collapsed;
        GroupVisibility.Update(_root);

        Unloaded += (_, _) => AppServices.Updates.Changed -= ShowUpdate;
        Loaded += async (_, _) =>
        {
            // Here, not in the constructor: the page is loaded again each time it is shown, after Unloaded let go.
            AppServices.Updates.Changed -= ShowUpdate;
            AppServices.Updates.Changed += ShowUpdate;
            Load();
            ShowUpdate();
            if (caps.BootAnimation)
            {
                _loading = true;
                _bootAnimation.IsChecked = await _controller.GetBootAnimationAsync() == true;
                _loading = false;
            }
            var autostart = await Task.Run(Autostart.IsEnabled);
            _autostart.IsChecked = autostart;
        };
    }

    private static AppSettings Settings => AppServices.Settings;

    /// <summary>The service's settings (keys, power, sensors).</summary>
    private static MachineSettings Machine => AppServices.Controller.Settings;

    private void Load()
    {
        _loading = true;
        var s = Settings;
        _theme.SelectedItem = _theme.Items.OfType<ComboBoxItem>().First(i => (AppTheme)i.Tag == s.Theme);
        _windowsAccent.IsChecked = s.UseWindowsAccent;
        _unit.SelectedItem = _unit.Items.OfType<ComboBoxItem>().First(i => (TemperatureUnit)i.Tag == s.TemperatureUnit);
        _osd.IsChecked = s.ShowOsd;
        _startMinimized.IsChecked = s.StartMinimized;
        _minimizeToTray.IsChecked = s.MinimizeToTrayOnClose;
        _nitroKey.IsChecked = s.NitroSenseKeyOpensApp;
        _modeKey.IsChecked = Machine.ModeKeyCyclesPowerMode;
        _syncWindows.IsChecked = Machine.SyncWindowsPowerMode;
        _nvidia.IsChecked = Machine.UseNvidiaSensors;
        _checkUpdates.IsChecked = s.CheckForUpdates;
        _betaUpdates.IsChecked = s.IncludeBetaUpdates;
        ShowPawnIO();

        BuildModeCycle();
        BuildPlans();
        _loading = false;
    }

    /// <summary>The PawnIO switch works once PawnIO is installed; until then the card offers the download.</summary>
    private void ShowPawnIO()
    {
        var installed = _controller.Sensors.PawnIOInstalled;
        _pawn.IsEnabled = installed;
        _pawn.IsChecked = installed && Machine.UsePawnIO;
        _pawnGet.Visibility = installed ? Visibility.Collapsed : Visibility.Visible;
        _pawnHeader.Warning = installed ? "" : "PawnIO isn't installed. Download and install it, then click Check again.";
    }

    private void BuildModeCycle()
    {
        _modeCycle.Children.Clear();
        foreach (var mode in _controller.Capabilities.OperatingModes)
        {
            var box = new CheckBox { Content = ToolkitEngine.Name(mode), IsChecked = Machine.ModeKeyCycle.Contains(mode), Margin = new Thickness(0, 4, 0, 4) };
            box.Click += (_, _) =>
            {
                var modes = Machine.ModeKeyCycle.Where(m => m != mode).ToList();
                if (box.IsChecked == true)
                    modes.Add(mode);
                if (modes.Count < 2)
                {
                    box.IsChecked = !box.IsChecked;
                    MainWindow.Toast("Mode key", "Keep at least two power modes in the cycle.", error: true);
                    return;
                }
                // Keep the firmware order so the key steps predictably.
                Machine.ModeKeyCycle = [.. _controller.Capabilities.OperatingModes.Where(modes.Contains)];
                _ = _controller.SaveSettingsAsync();
            };
            _modeCycle.Children.Add(box);
        }
    }

    private void BuildPlans()
    {
        _plans.Children.Clear();
        var plans = PowerPlans.List();
        var modes = _controller.Capabilities.OperatingModes.Count > 0
            ? _controller.Capabilities.OperatingModes
            : [OperatingMode.Quiet, OperatingMode.Balanced, OperatingMode.Performance];
        foreach (var mode in modes)
        {
            var row = new Grid { Margin = new Thickness(0, 4, 0, 4) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.Children.Add(new TextBlock
            {
                Text = ToolkitEngine.Name(mode),
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = (System.Windows.Media.Brush)FindResource("TextFillColorPrimaryBrush"),
            });
            var combo = new ComboBox { MinWidth = 240, HorizontalAlignment = HorizontalAlignment.Left };
            combo.Items.Add(new ComboBoxItem { Content = "Don't change", Tag = Guid.Empty });
            foreach (var plan in plans)
                combo.Items.Add(new ComboBoxItem { Content = plan.Name, Tag = plan.Id });
            var current = Machine.PowerPlanForMode.GetValueOrDefault(mode);
            combo.SelectedItem = combo.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (Guid)i.Tag == current) ?? combo.Items[0];
            combo.SelectionChanged += (_, _) =>
            {
                if (combo.SelectedItem is not ComboBoxItem { Tag: Guid id })
                    return;
                if (id == Guid.Empty)
                    Machine.PowerPlanForMode.Remove(mode);
                else
                    Machine.PowerPlanForMode[mode] = id;
                _ = _controller.SaveSettingsAsync();
            };
            Grid.SetColumn(combo, 1);
            row.Children.Add(combo);
            _plans.Children.Add(row);
        }
    }

    private void Theme_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _theme.SelectedItem is not ComboBoxItem { Tag: AppTheme theme })
            return;
        AppServices.Store.Update(s => s.Theme = theme);
        ThemeService.Apply(Settings);
    }

    private void Accent_Click(object sender, RoutedEventArgs e)
    {
        if (_loading)
            return;
        AppServices.Store.Update(s => s.UseWindowsAccent = _windowsAccent.IsChecked == true);
        ThemeService.Apply(Settings);
    }

    private void Unit_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _unit.SelectedItem is not ComboBoxItem { Tag: TemperatureUnit unit })
            return;
        AppServices.Store.Update(s => s.TemperatureUnit = unit);
    }

    private void Toggle_Click(object sender, RoutedEventArgs e)
    {
        if (_loading)
            return;
        var sensorsChanged = sender == _pawn || sender == _nvidia;
        AppServices.Store.Update(s =>
        {
            s.ShowOsd = _osd.IsChecked == true;
            s.StartMinimized = _startMinimized.IsChecked == true;
            s.MinimizeToTrayOnClose = _minimizeToTray.IsChecked == true;
            s.NitroSenseKeyOpensApp = _nitroKey.IsChecked == true;
            s.CheckForUpdates = _checkUpdates.IsChecked == true;
            s.IncludeBetaUpdates = _betaUpdates.IsChecked == true;
        });
        if (sender == _modeKey || sender == _syncWindows || sensorsChanged)
        {
            _ = _controller.UpdateSettings(m =>
            {
                m.ModeKeyCyclesPowerMode = _modeKey.IsChecked == true;
                m.SyncWindowsPowerMode = _syncWindows.IsChecked == true;
                m.UsePawnIO = _pawn.IsChecked == true;
                m.UseNvidiaSensors = _nvidia.IsChecked == true;
            });
        }
        if (sensorsChanged)
            MainWindow.Toast("Sensors", "Takes effect within a few seconds.");
    }

    private void ShowUpdate()
    {
        var updates = AppServices.Updates;
        var available = updates.Available;
        _updateHeader.Title = $"Acer Toolkit {updates.Current}";
        _updateHeader.Subtitle = updates.Progress is { } p ? $"Downloading {available?.Version}: {p:0%}"
            : updates.Busy ? "Checking for updates…"
            : available is { Asset: null } ? $"Version {available.Version} is out, but has no {Updater.AssetName(updates.Flavor, available.Version)}. Download it from GitHub."
            : updates.AvailableSkipped ? $"Version {available!.Version} is available. You skipped it, so Acer Toolkit doesn't ask about it; Update still installs it."
            : available is not null ? $"Version {available.Version} is available. {(updates.Flavor == Lib.Updates.AppFlavor.Installed ? "Its installer runs on its own" : "Its files replace these")}, then Acer Toolkit starts again."
            : updates.LastChecked is { } at ? $"This is the newest version. Checked at {at:t}."
            : "Not checked yet.";
        _updateHeader.Warning = updates.Error ?? "";
        _whatsNew.Visibility = available is not null ? Visibility.Visible : Visibility.Collapsed;
        _install.Visibility = available is { Asset: not null } ? Visibility.Visible : Visibility.Collapsed;
        _install.IsEnabled = _checkNow.IsEnabled = !updates.Busy;
    }

    private void WhatsNew_Click(object sender, RoutedEventArgs e)
    {
        var page = AppServices.Updates.Available?.Page ?? Updater.ReleasesPage;
        Process.Start(new ProcessStartInfo(page.AbsoluteUri) { UseShellExecute = true });
    }

    private async void Install_Click(object sender, RoutedEventArgs e) => await AppServices.Updates.InstallAsync();

    private async void CheckNow_Click(object sender, RoutedEventArgs e) => await AppServices.Updates.CheckAsync(prompt: false);

    private async void Autostart_Click(object sender, RoutedEventArgs e)
    {
        var on = _autostart.IsChecked == true;
        var exe = Environment.ProcessPath;
        var ok = await Task.Run(() => on ? exe is not null && Autostart.Enable(exe) : Autostart.Disable());
        if (!ok)
        {
            MainWindow.Toast("Start with Windows", "Windows' list of programs that start at sign-in couldn't be changed.", error: true);
            _autostart.IsChecked = await Task.Run(Autostart.IsEnabled);
            return;
        }
        AppServices.Store.Update(s => s.Autostart = on);
    }

    private async void BootAnimation_Click(object sender, RoutedEventArgs e)
    {
        if (_loading)
            return;
        if (!await _controller.SetBootAnimationAsync(_bootAnimation.IsChecked == true))
        {
            MainWindow.Toast("Boot animation", "The firmware refused the change.", error: true);
            _bootAnimation.IsChecked = await _controller.GetBootAnimationAsync() == true;
        }
    }

    /// <summary>PawnIO's official installer (signed, from its author's GitHub).</summary>
    private const string PawnIODownload = "https://github.com/namazso/PawnIO.Setup/releases/latest";

    private void PawnIO_Click(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo(PawnIODownload) { UseShellExecute = true });

    private void PawnIOCheck_Click(object sender, RoutedEventArgs e)
    {
        _loading = true;
        ShowPawnIO();
        _loading = false;
        MainWindow.Toast("PawnIO", _controller.Sensors.PawnIOInstalled
            ? "PawnIO is installed. Turn the switch on to use it."
            : "PawnIO still isn't installed.", error: !_controller.Sensors.PawnIOInstalled);
    }

    private void CopyDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        var m = _controller.Machine;
        var caps = _controller.Capabilities;
        var s = _controller.Sensors.Latest;
        var text = new StringBuilder()
            .AppendLine($"Acer Toolkit {AppServices.Version}")
            .AppendLine($"Machine: {m.Manufacturer} {m.Model}")
            .AppendLine($"BIOS: {m.BiosVersion}")
            .AppendLine($"CPU: {m.Cpu}")
            .AppendLine($"GPU: {m.Gpu}")
            .AppendLine($"OS: {m.OsVersion}")
            .AppendLine()
            .AppendLine($"Firmware present: {caps.FirmwarePresent}, access denied: {caps.AccessDenied}")
            .AppendLine($"Sensors: {string.Join(", ", caps.Sensors)}")
            .AppendLine($"Power modes: {string.Join(", ", caps.OperatingModes)}")
            .AppendLine($"Fan control: {caps.FanControl}, CoolBoost: {caps.CoolBoost}, GPU switch: {caps.GpuSwitch}")
            .AppendLine($"RGB keyboard: {caps.RgbKeyboard}, auto-off: {caps.BacklightAutoOff}, Win key lock: {caps.WindowsKeyLock}")
            .AppendLine($"LCD overdrive: {caps.LcdOverdrive}, boot animation: {caps.BootAnimation}")
            .AppendLine($"Charge limit: {caps.BatteryChargeLimit}, calibration: {caps.BatteryCalibration}, USB charging: {caps.UsbCharging}")
            .AppendLine($"PawnIO installed: {_controller.Sensors.PawnIOInstalled}")
            .AppendLine()
            .AppendLine($"CPU {s.CpuTemperature:0.#} °C ({s.CpuTemperatureSource}), fan {s.CpuFanRpm} RPM; GPU {s.EffectiveGpuTemperature:0.#} °C, fan {s.GpuFanRpm} RPM; system {s.SystemTemperature:0.#} °C")
            .AppendLine()
            .AppendLine(caps.Diagnostics)
            .ToString();
        try
        {
            Clipboard.SetText(text);
            MainWindow.Toast("Diagnostics", "Copied to the clipboard.");
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            MainWindow.Toast("Diagnostics", "The clipboard is busy. Try again.", error: true);
        }
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        System.IO.Directory.CreateDirectory(Log.Directory);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{Log.Directory}\"") { UseShellExecute = true });
    }

    /// <summary>ProgramData\AcerToolkit: the service's log and settings, which users may read.</summary>
    private void OpenServiceFolder_Click(object sender, RoutedEventArgs e)
    {
        var folder = Lib.Settings.SettingsPaths.MachineDirectory;
        if (!System.IO.Directory.Exists(folder))
        {
            MainWindow.Toast("Service", "The service hasn't written anything yet.", error: true);
            return;
        }
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        var box = new Wpf.Ui.Controls.MessageBox
        {
            Title = "Reset settings?",
            Content = new TextBlock
            {
                Text = "Every setting, keyboard preset, fan curve and automatic action goes back to its default. This can't be undone.",
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 8, 0, 0),
            },
            ButtonLeftName = "Reset",
            ButtonRightName = "Cancel",
            Width = 420,
            SizeToContent = SizeToContent.Height,
        };
        box.ButtonLeftClick += async (_, _) =>
        {
            box.Close();
            AppServices.Store.Reset();
            ThemeService.Apply(Settings);
            await _controller.ResetSettingsAsync();
            Load();
            MainWindow.Toast("Settings", "Back to the defaults.");
        };
        box.ButtonRightClick += (_, _) => box.Close();
        box.ShowDialog();
    }
}
