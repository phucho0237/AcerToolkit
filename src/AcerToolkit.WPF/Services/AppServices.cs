using System.Reflection;
using System.Windows;
using AcerToolkit.Lib;
using AcerToolkit.Lib.Settings;

namespace AcerToolkit.WPF.Services;

/// <summary>The app's long-lived services, set up once at start.</summary>
public static class AppServices
{
    /// <summary>The engine, through the service's pipe (or hosted here in a portable copy).</summary>
    public static ToolkitClient Controller { get; set; } = null!;
    public static SettingsStore<AppSettings> Store { get; set; } = null!;
    public static TrayIcon? Tray { get; set; }
    public static OsdService? Osd { get; set; }
    public static NitroSenseKey? Keys { get; set; }
    public static UpdateService Updates { get; set; } = null!;

    public static AppSettings Settings => Store.Settings;

    public static string Version =>
        Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "1.0.0";

    public static void ShowMainWindow()
    {
        // The window only exists while it's open (see MainWindow.ReleaseToTray): build it again when asked.
        if (Application.Current.MainWindow is not Windows.MainWindow window)
        {
            window = new Windows.MainWindow();
            Application.Current.MainWindow = window;
        }
        if (!window.IsVisible)
            window.Show();
        if (window.WindowState == WindowState.Minimized)
            window.WindowState = WindowState.Normal;
        window.Activate();
        window.Topmost = true;
        window.Topmost = false;
        window.Focus();
        Windows.UpdateWindow.KeepAbove(window);
        Updates?.PromptOverMainWindow();
    }

    /// <summary>
    /// After the window closed to the tray: once the UI is idle, one full compacting collection, so the memory its pages
    /// held goes back to Windows instead of waiting in the heap for the next garbage collection.
    /// </summary>
    public static void ReleaseMemory() =>
        Application.Current.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, () =>
        {
            System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            using var self = System.Diagnostics.Process.GetCurrentProcess();
            SetProcessWorkingSetSize(self.Handle, -1, -1);
        });

    /// <summary>Hands the process's resident pages back to Windows; those still in use come back as they're touched.</summary>
    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessWorkingSetSize(IntPtr process, nint minimum, nint maximum);

    public static void ToggleMainWindow()
    {
        if (Application.Current.MainWindow is Windows.MainWindow { IsVisible: true, IsActive: true } window && window.WindowState != WindowState.Minimized)
            window.ReleaseToTray();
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
