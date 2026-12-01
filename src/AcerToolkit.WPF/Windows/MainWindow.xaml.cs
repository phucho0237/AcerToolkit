using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using AcerToolkit.Lib;
using AcerToolkit.WPF.Services;
using Wpf.Ui.Common;
using Wpf.Ui.Controls;

namespace AcerToolkit.WPF.Windows;

public partial class MainWindow : UiWindow
{
    private static MainWindow? _instance;

    public MainWindow()
    {
        InitializeComponent();
        _instance = this;

        ShowStatus();

        Closing += OnClosing;
        Closed += OnClosed;
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized && AppServices.Settings.MinimizeToTrayOnClose)
                Dispatcher.BeginInvoke(ReleaseToTray);
        };
    }

    private bool _releasing;

    /// <summary>What the engine can do, as the pages were built with: they are built again when it changes.</summary>
    private string? _builtFor;

    /// <summary>The connection to the service came or went, or what the laptop can do changed.</summary>
    public static void ConnectionChanged()
    {
        if (_instance is not { } window)
            return;
        var now = CapabilitiesKey();
        if (window._builtFor is { } built && built != now && window.IsVisible)
        {
            // The pages show what the engine said when they were built: build the window again.
            window.ReleaseToTray();
            AppServices.ShowMainWindow();
            return;
        }
        window.ShowStatus();
    }

    private static string CapabilitiesKey()
    {
        var client = AppServices.Controller;
        return $"{client.State}|{client.Capabilities.Diagnostics}";
    }

    /// <summary>The bar at the bottom: the service, the firmware, the model, NitroSense.</summary>
    private void ShowStatus()
    {
        var client = AppServices.Controller;
        _builtFor ??= CapabilitiesKey();
        var machine = client.Machine;
        _deviceBadgeText.Text = string.IsNullOrWhiteSpace(machine.Model) ? "Unknown device" : machine.Model;
        _warningBar.Visibility = _errorBar.Visibility = _startService.Visibility = Visibility.Collapsed;

        string? error = client.Status switch
        {
            ClientStatus.NotInstalled => "The Acer Toolkit service isn't installed, so nothing reaches the hardware. Install Acer Toolkit with its Setup, or run this copy as administrator.",
            ClientStatus.ServiceStopped => "The Acer Toolkit service isn't running, so nothing reaches the hardware.",
            ClientStatus.Connecting => "Connecting to the Acer Toolkit service…",
            ClientStatus.VersionMismatch => "The Acer Toolkit service is another version than this app. Install Acer Toolkit again with its Setup.",
            _ => null,
        };
        if (error is null && client.State == AcerToolkit.Lib.Ipc.EngineState.Starting)
            error = "The service is waiting for the Acer firmware…";
        if (error is not null)
        {
            _errorText.Text = error;
            _errorBar.Visibility = Visibility.Visible;
            _startService.Visibility = client.Status == ClientStatus.ServiceStopped ? Visibility.Visible : Visibility.Collapsed;
        }
        else if (!client.Ready && AcerToolkit.Lib.Hardware.DeviceCapabilities.PreviewRequested)
        {
            _warningText.Text = "Preview mode: every feature is shown, but nothing is sent to the hardware (this PC has no Acer gaming firmware).";
            _warningBar.Visibility = Visibility.Visible;
        }
        else if (!client.Ready)
        {
            _errorText.Text = client.State == AcerToolkit.Lib.Ipc.EngineState.Failed
                ? $"The Acer Toolkit service couldn't start: {client.Error}"
                : $"The Acer gaming firmware interface wasn't found. Acer Toolkit only works on the Acer Nitro 5 {Lib.Platform.MachineInfo.SupportedModelList}.";
            _errorBar.Visibility = Visibility.Visible;
        }
        else if (!machine.IsSupportedModel)
        {
            _warningText.Text = $"Acer Toolkit is made for the Nitro 5 {Lib.Platform.MachineInfo.SupportedModelList}; this is a {machine.Model}. Features may not behave as expected.";
            _warningBar.Visibility = Visibility.Visible;
        }
        else if (IsNitroSenseRunning())
        {
            _warningText.Text = "NitroSense is running. Close or uninstall it, otherwise the two fight over the fans and lighting.";
            _warningBar.Visibility = Visibility.Visible;
        }
    }

    private async void StartService_Click(object sender, RoutedEventArgs e)
    {
        _startService.IsEnabled = false;
        var started = await Task.Run(ToolkitClient.StartServiceElevated);
        _startService.IsEnabled = true;
        if (!started)
            Toast("Service", "The service didn't start. Details are in the log.", error: true);
    }

    /// <summary>
    /// Going to the tray closes the window for real rather than hiding it: its pages, charts and render resources are
    /// freed (about half of what Acer Toolkit holds), and <see cref="AppServices.ShowMainWindow"/> builds a new one.
    /// </summary>
    public void ReleaseToTray()
    {
        if (_releasing)
            return;
        _releasing = true;
        UpdateWindow.Release(this);
        Hide();
        Close();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        if (_instance == this)
            _instance = null;
        if (Application.Current.MainWindow == this)
            Application.Current.MainWindow = null;
        AppServices.ReleaseMemory();
    }

    private static bool IsNitroSenseRunning()
    {
        foreach (var name in new[] { "NitroSense", "PredatorSense", "PSAdminAgent", "PSSvc" })
        {
            var processes = Process.GetProcessesByName(name);
            var running = processes.Length > 0;
            foreach (var p in processes)
                p.Dispose();
            if (running)
                return true;
        }
        return false;
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_releasing || AppServices.Settings.MinimizeToTrayOnClose)
        {
            _releasing = true; // let it close: the app stays in the tray (ShutdownMode is OnExplicitShutdown)
            UpdateWindow.Release(this);
            return;
        }
        e.Cancel = true;
        App.Current.Quit();
    }

    /// <summary>A short message at the bottom of the window.</summary>
    public static void Toast(string title, string message, bool error = false)
    {
        if (_instance is null)
            return;
        _instance._snackbar.Show(title, message, error ? SymbolRegular.ErrorCircle24 : SymbolRegular.Checkmark24,
            error ? ControlAppearance.Danger : ControlAppearance.Secondary);
    }

    public static void Navigate(string tag) => _instance?._navigation.Navigate(tag);

    private void DeviceBadge_Click(object sender, System.Windows.Input.MouseButtonEventArgs e) => DeviceInfoWindow.ShowFor(this);

    private void DeviceBadge_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key is System.Windows.Input.Key.Enter or System.Windows.Input.Key.Space)
            DeviceInfoWindow.ShowFor(this);
    }
}
