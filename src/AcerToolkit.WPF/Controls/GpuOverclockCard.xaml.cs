using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using AcerToolkit.Lib;
using AcerToolkit.Lib.Hardware;
using AcerToolkit.Lib.Monitoring;
using AcerToolkit.WPF.Services;
using AcerToolkit.WPF.Windows;

namespace AcerToolkit.WPF.Controls;

/// <summary>
/// OpenSense's GPU overclock: a core and a memory clock offset for each power mode, put into the NVIDIA driver while the
/// GPU is awake. Off by default; off leaves the clocks to the driver and to tools such as MSI Afterburner.
/// </summary>
public partial class GpuOverclockCard : UserControl
{
    /// <summary>Used until the driver has said its limits: a mild range for a laptop RTX 30.</summary>
    private static readonly GpuClockLimits DefaultLimits = new(-200, 200, -500, 1000);

    private const int CoreStep = 15, MemoryStep = 50;

    private readonly AcerController _controller = AppServices.Controller;
    private readonly DispatcherTimer _save = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private bool _loading = true;

    public GpuOverclockCard()
    {
        InitializeComponent();
        _expander.IsExpanded = DeviceCapabilities.PreviewRequested;
        _save.Tick += (_, _) =>
        {
            _save.Stop();
            _controller.GpuOverclockChanged();
            ShowStatus();
        };
        Loaded += (_, _) => Build();
    }

    private void Build()
    {
        _loading = true;
        var settings = AppServices.Settings.GpuOverclock;
        _enabled.IsChecked = settings.Enabled;
        var limits = settings.Limits ?? DefaultLimits;
        _modes.Children.Clear();
        var modes = _controller.Capabilities.OperatingModes.Count > 0 ? _controller.Capabilities.OperatingModes : [OperatingMode.Balanced];
        foreach (var mode in modes)
        {
            var offsets = settings.Modes.TryGetValue(mode, out var o) && o is not null ? limits.Clamp(o) : ClockOffsets.None;
            _modes.Children.Add(new TextBlock
            {
                Text = modes.Count > 1 ? AcerController.Name(mode) : "Offsets",
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 10, 0, 0),
                Foreground = (System.Windows.Media.Brush)FindResource("TextFillColorPrimaryBrush"),
            });
            _modes.Children.Add(SliderRow("Core", limits.CoreMin, limits.CoreMax, CoreStep, offsets.CoreMhz,
                v => Update(mode, o => o with { CoreMhz = v })));
            _modes.Children.Add(SliderRow("Memory", limits.MemoryMin, limits.MemoryMax, MemoryStep, offsets.MemoryMhz,
                v => Update(mode, o => o with { MemoryMhz = v })));
        }
        _modes.IsEnabled = settings.Enabled;
        _modes.Opacity = settings.Enabled ? 1 : 0.5;
        ShowStatus();
        _loading = false;
    }

    private Grid SliderRow(string label, int min, int max, int step, int value, Action<int> changed)
    {
        var row = new Grid { Margin = new Thickness(0, 2, 0, 0) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(70) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(84) });
        var name = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, Foreground = (System.Windows.Media.Brush)FindResource("TextFillColorSecondaryBrush") };
        var slider = new Slider
        {
            Minimum = min,
            Maximum = Math.Max(min, max),
            Value = Math.Clamp(value, min, Math.Max(min, max)),
            TickFrequency = step,
            IsSnapToTickEnabled = true,
            SmallChange = step,
            LargeChange = step * 4,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var text = new TextBlock { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right, Foreground = (System.Windows.Media.Brush)FindResource("TextFillColorPrimaryBrush") };
        void Show() => text.Text = $"{(int)slider.Value:+0;-0;0} MHz";
        Show();
        slider.ValueChanged += (_, _) =>
        {
            Show();
            if (!_loading)
                changed((int)slider.Value);
        };
        Grid.SetColumn(slider, 1);
        Grid.SetColumn(text, 2);
        row.Children.Add(name);
        row.Children.Add(slider);
        row.Children.Add(text);
        return row;
    }

    private void Update(OperatingMode mode, Func<ClockOffsets, ClockOffsets> change)
    {
        AppServices.Store.Update(s =>
        {
            var current = s.GpuOverclock.Modes.TryGetValue(mode, out var o) && o is not null ? o : ClockOffsets.None;
            s.GpuOverclock.Modes[mode] = change(current);
        });
        _save.Stop();
        _save.Start();
    }

    private void ShowStatus()
    {
        var settings = AppServices.Settings.GpuOverclock;
        var limits = settings.Limits is { } l
            ? $"The driver allows core {l.CoreMin:+0;-0;0} to {l.CoreMax:+0;-0;0} MHz and memory {l.MemoryMin:+0;-0;0} to {l.MemoryMax:+0;-0;0} MHz."
            : "The driver's limits haven't been read yet; until then the sliders use a mild range.";
        var applied = _controller.AppliedGpuClocks is { } a
            ? $" Now in the driver: core {a.CoreMhz:+0;-0;0} MHz, memory {a.MemoryMhz:+0;-0;0} MHz."
            : "";
        _status.Text = (settings.Enabled
            ? "Applied while the GPU is awake, for the power mode in force. "
            : "Off: the clocks are left to the driver and to tools such as MSI Afterburner. ")
            + limits + applied + " Memory offsets are double data rate, as in Afterburner. Raise in small steps and test with a game.";
    }

    private void Enabled_Click(object sender, RoutedEventArgs e)
    {
        if (_loading)
            return;
        var on = _enabled.IsChecked == true;
        AppServices.Store.Update(s => s.GpuOverclock.Enabled = on);
        _modes.IsEnabled = on;
        _modes.Opacity = on ? 1 : 0.5;
        if (on)
            _expander.IsExpanded = true;
        _controller.GpuOverclockChanged();
        ShowStatus();
    }

    private async void Read_Click(object sender, RoutedEventArgs e)
    {
        var reading = await _controller.ReadGpuClocksAsync();
        if (reading is null)
        {
            MainWindow.Toast("GPU overclock", _controller.Sensors.GpuClocksUnsupported
                ? "This NVIDIA driver doesn't offer clock offsets for this GPU."
                : "The NVIDIA driver didn't answer. Is the NVIDIA driver installed?", error: true);
            return;
        }
        MainWindow.Toast("GPU overclock", "Read the driver's limits.");
        Build();
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        AppServices.Store.Update(s => s.GpuOverclock.Modes.Clear());
        _controller.GpuOverclockChanged();
        Build();
    }
}
