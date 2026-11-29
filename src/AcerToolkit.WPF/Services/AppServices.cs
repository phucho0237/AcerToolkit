using System.Reflection;
using System.Windows;
using AcerToolkit.Lib;
using AcerToolkit.Lib.Settings;

namespace AcerToolkit.WPF.Services;

/// <summary>The app's long-lived services, set up once at start.</summary>
public static class AppServices
{
    public static AcerController Controller { get; set; } = null!;
    public static SettingsStore Store { get; set; } = null!;
    public static TrayIcon? Tray { get; set; }
    public static OsdService? Osd { get; set; }
    public static NitroSenseKey? Keys { get; set; }

    public static AppSettings Settings => Store.Settings;

    public static string Version =>
        Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "1.0.0";

    public static void ShowMainWindow()
    {
        if (Application.Current.MainWindow is not { } window)
            return;
        if (!window.IsVisible)
            window.Show();
        if (window.WindowState == WindowState.Minimized)
            window.WindowState = WindowState.Normal;
        window.Activate();
        window.Topmost = true;
        window.Topmost = false;
        window.Focus();
    }

    public static void ToggleMainWindow()
    {
        if (Application.Current.MainWindow is { IsVisible: true, IsActive: true } window && window.WindowState != WindowState.Minimized)
            window.Hide();
        else
            ShowMainWindow();
    }

    /// <summary>Temperature in the unit the user picked.</summary>
    public static string FormatTemperature(double? celsius)
    {
        if (celsius is not { } c)
            return "-";
        return Settings.TemperatureUnit == TemperatureUnit.Fahrenheit ? $"{c * 9 / 5 + 32:0} °F" : $"{c:0} °C";
    }
}
