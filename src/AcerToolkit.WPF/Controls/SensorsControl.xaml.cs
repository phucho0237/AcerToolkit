using System.Windows;
using System.Windows.Controls;
using AcerToolkit.Lib.Hardware;
using AcerToolkit.Lib.Monitoring;
using AcerToolkit.WPF.Services;

namespace AcerToolkit.WPF.Controls;

/// <summary>CPU and GPU at a glance: load, clock, temperature, fan (Legion Toolkit's sensors card).</summary>
public partial class SensorsControl : UserControl
{
    public SensorsControl()
    {
        InitializeComponent();
        var machine = AppServices.Controller.Machine;
        _cpuName.Text = Shorten(machine.Cpu);
        _gpuName.Text = Shorten(machine.Gpu.Split(" + ").FirstOrDefault(g => g.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)) ?? "");
        Loaded += (_, _) =>
        {
            AppServices.Controller.Sensors.Updated += OnUpdated;
            Show(AppServices.Controller.Sensors.Latest);
        };
        Unloaded += (_, _) => AppServices.Controller.Sensors.Updated -= OnUpdated;
    }

    private static string Shorten(string name) => name
        .Replace("11th Gen ", "", StringComparison.OrdinalIgnoreCase)
        .Replace("(R)", "").Replace("(TM)", "").Replace(" CPU", "").Replace("NVIDIA GeForce ", "").Replace(" Laptop GPU", "")
        .Trim();

    private void OnUpdated(SensorSnapshot s) => Dispatcher.BeginInvoke(() => Show(s));

    private void Show(SensorSnapshot s)
    {
        Set(_cpuUtilBar, _cpuUtil, s.CpuUtilization, 100, v => $"{v:0} %");
        Set(_cpuClockBar, _cpuClock, s.CpuClockMhz, s.CpuMaxClockMhz, v => $"{v / 1000:0.00} GHz");
        Set(_cpuTempBar, _cpuTemp, s.CpuTemperature, 100, v => AppServices.FormatTemperature(v));
        Set(_cpuFanBar, _cpuFan, s.CpuFanRpm, FanChannel.MaxRpm, v => $"{v:0} RPM");

        var gpu = s.Gpu;
        var asleep = s.GpuPoweredOn == false;
        if (asleep)
        {
            Set(_gpuUtilBar, _gpuUtil, null, 100, _ => "", "Off");
            Set(_gpuClockBar, _gpuClock, null, 100, _ => "", "Off");
        }
        else
        {
            Set(_gpuUtilBar, _gpuUtil, gpu?.Utilization, 100, v => $"{v:0} %");
            Set(_gpuClockBar, _gpuClock, gpu?.CoreClockMhz, gpu?.MaxCoreClockMhz is > 0 ? gpu.MaxCoreClockMhz.Value : 2100, v => $"{v:0} MHz");
        }
        Set(_gpuTempBar, _gpuTemp, s.EffectiveGpuTemperature, 100, v => AppServices.FormatTemperature(v), asleep ? "Off" : "-");
        Set(_gpuFanBar, _gpuFan, s.GpuFanRpm, FanChannel.MaxRpm, v => $"{v:0} RPM");
    }

    private static void Set(ProgressBar bar, TextBlock label, double? value, double max, Func<double, string> format, string empty = "-")
    {
        if (value is not { } v)
        {
            bar.Value = 0;
            label.Text = empty;
            return;
        }
        bar.Value = Math.Clamp(v / Math.Max(1, max) * 100, 0, 100);
        label.Text = format(v);
    }
}
