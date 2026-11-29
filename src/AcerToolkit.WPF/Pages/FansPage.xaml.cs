using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using AcerToolkit.Lib;
using AcerToolkit.Lib.Hardware;
using AcerToolkit.Lib.Monitoring;
using AcerToolkit.Lib.Settings;
using AcerToolkit.WPF.Controls;
using AcerToolkit.WPF.Services;
using Wpf.Ui.Controls;

namespace AcerToolkit.WPF.Pages;

public partial class FansPage : UiPage
{
    private static readonly Color CpuColor = Color.FromRgb(0xE8, 0x1F, 0x3A);
    private static readonly Color GpuColor = Color.FromRgb(0x2E, 0xA8, 0xFF);
    private static readonly Color SystemColor = Color.FromRgb(0x9A, 0xA0, 0xA6);

    private readonly AcerController _controller = AppServices.Controller;
    private readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private bool _loading = true;

    public FansPage()
    {
        InitializeComponent();
        var caps = _controller.Capabilities;
        _unsupported.IsOpen = !caps.FanControl;
        _modeCard.IsEnabled = caps.FanControl;
        _coolBoostCard.Visibility = caps.CoolBoost ? Visibility.Visible : Visibility.Collapsed;
        foreach (var mode in Enum.GetValues<FanMode>())
            _mode.Items.Add(new ComboBoxItem { Content = mode.ToString(), Tag = mode });
        _cpuCurve.AccentColor = CpuColor;
        _gpuCurve.AccentColor = GpuColor;

        _saveTimer.Tick += async (_, _) =>
        {
            _saveTimer.Stop();
            AppServices.Store.Save();
            await _controller.ApplyFansAsync();
        };

        Loaded += async (_, _) =>
        {
            _controller.Sensors.Updated += OnSensors;
            _controller.StateChanged += OnStateChanged;
            Load();
            ShowSensors(_controller.Sensors.Latest);
            if (caps.CoolBoost)
                _coolBoost.IsChecked = await _controller.GetCoolBoostAsync() == true;
        };
        Unloaded += (_, _) =>
        {
            _controller.Sensors.Updated -= OnSensors;
            _controller.StateChanged -= OnStateChanged;
            if (_saveTimer.IsEnabled)
            {
                _saveTimer.Stop();
                AppServices.Store.Save();
                _ = _controller.ApplyFansAsync();
            }
        };
    }

    private void OnStateChanged() => Dispatcher.BeginInvoke(Load);

    private FanSettings Fans => AppServices.Settings.Fans;

    private void Load()
    {
        _loading = true;
        _mode.SelectedItem = _mode.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (FanMode)i.Tag == Fans.Mode);
        _cpuBoost.Value = Fans.CpuBoost;
        _gpuBoost.Value = Fans.GpuBoost;
        _cpuCurve.Points = Fans.CpuCurve;
        _gpuCurve.Points = Fans.GpuCurve;
        _antiThrottle.IsChecked = Fans.AntiThrottle;
        _cpuThreshold.Value = Fans.AntiThrottleCpuTemperature;
        _gpuThreshold.Value = Fans.AntiThrottleGpuTemperature;
        UpdateTexts();
        UpdatePanels();
        _loading = false;
    }

    private void UpdatePanels()
    {
        _customPanel.Visibility = Fans.Mode == FanMode.Custom ? Visibility.Visible : Visibility.Collapsed;
        _curvePanel.Visibility = Fans.Mode == FanMode.Curve ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateTexts()
    {
        _cpuBoostText.Text = $"{_cpuBoost.Value:0}%";
        _gpuBoostText.Text = $"{_gpuBoost.Value:0}%";
        _cpuThresholdText.Text = $"{_cpuThreshold.Value:0} °C";
        _gpuThresholdText.Text = $"{_gpuThreshold.Value:0} °C";
    }

    private void OnSensors(SensorSnapshot s) => Dispatcher.BeginInvoke(() => ShowSensors(s));

    private void ShowSensors(SensorSnapshot s)
    {
        _cpuRpm.Text = s.CpuFanRpm is { } c ? $"{c} RPM" : "-";
        _gpuRpm.Text = s.GpuFanRpm is { } g ? $"{g} RPM" : "-";
        var cpuBoost = _controller.Fans.CurrentBoost(FanId.Cpu);
        var gpuBoost = _controller.Fans.CurrentBoost(FanId.Gpu);
        _cpuStatus.Text = $"{AppServices.FormatTemperature(s.CpuTemperature)}{Boost(cpuBoost)}";
        _gpuStatus.Text = s.GpuPoweredOn == false && s.EffectiveGpuTemperature is null
            ? $"GPU sleeping{Boost(gpuBoost)}"
            : $"{AppServices.FormatTemperature(s.EffectiveGpuTemperature)}{Boost(gpuBoost)}";
        _modeHeader.Warning = _controller.Fans.AntiThrottleActive ? "Anti-throttle is running the fans at full speed." : "";

        if (Fans.Mode == FanMode.Curve)
        {
            _cpuCurve.SetCurrent(s.CpuTemperature, cpuBoost);
            _gpuCurve.SetCurrent(s.EffectiveGpuTemperature ?? s.CpuTemperature, gpuBoost);
        }

        var history = _controller.Sensors.History;
        _tempChart.SetSeries(
        [
            new ChartSeries("CPU", CpuColor, [.. history.Select(h => h.CpuTemperature)]),
            new ChartSeries("GPU", GpuColor, [.. history.Select(h => h.EffectiveGpuTemperature)]),
            new ChartSeries("System", SystemColor, [.. history.Select(h => h.SystemTemperature)]),
        ]);
        _fanChart.SetSeries(
        [
            new ChartSeries("CPU", CpuColor, [.. history.Select(h => (double?)h.CpuFanRpm)]),
            new ChartSeries("GPU", GpuColor, [.. history.Select(h => (double?)h.GpuFanRpm)]),
        ]);

        string Boost(int? boost) => Fans.Mode is FanMode.Custom or FanMode.Curve && boost is { } b && !_controller.Fans.AntiThrottleActive
            ? $" · boost {b}%"
            : _controller.Fans.AntiThrottleActive ? " · full speed" : "";
    }

    private async void Mode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _mode.SelectedItem is not ComboBoxItem { Tag: FanMode mode })
            return;
        await _controller.SetFanModeAsync(mode);
        UpdatePanels();
    }

    private async void CoolBoost_Click(object sender, RoutedEventArgs e) => await _controller.SetCoolBoostAsync(_coolBoost.IsChecked == true);

    private void Boost_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_cpuBoostText is null || _gpuBoostText is null)
            return;
        UpdateTexts();
        if (_loading)
            return;
        Fans.CpuBoost = (int)_cpuBoost.Value;
        Fans.GpuBoost = (int)_gpuBoost.Value;
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void Curve_Changed(object? sender, EventArgs e)
    {
        Fans.CpuCurve = [.. _cpuCurve.Points];
        Fans.GpuCurve = [.. _gpuCurve.Points];
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void ResetCpuCurve_Click(object sender, RoutedEventArgs e)
    {
        _cpuCurve.Points = FanSettings.DefaultCurve();
        Curve_Changed(this, EventArgs.Empty);
    }

    private void ResetGpuCurve_Click(object sender, RoutedEventArgs e)
    {
        _gpuCurve.Points = FanSettings.DefaultCurve();
        Curve_Changed(this, EventArgs.Empty);
    }

    private void AntiThrottle_Click(object sender, RoutedEventArgs e)
    {
        Fans.AntiThrottle = _antiThrottle.IsChecked == true;
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void Threshold_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_cpuThresholdText is null || _gpuThresholdText is null)
            return;
        UpdateTexts();
        if (_loading)
            return;
        Fans.AntiThrottleCpuTemperature = (int)_cpuThreshold.Value;
        Fans.AntiThrottleGpuTemperature = (int)_gpuThreshold.Value;
        _saveTimer.Stop();
        _saveTimer.Start();
    }
}
