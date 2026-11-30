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

        var controller = AppServices.Controller;
        var machine = controller.Machine;
        _deviceBadgeText.Text = string.IsNullOrWhiteSpace(machine.Model) ? "Unknown device" : machine.Model;

        if (!controller.Ready && AcerToolkit.Lib.Hardware.DeviceCapabilities.PreviewRequested)
        {
            _warningText.Text = "Preview mode: every feature is shown, but nothing is sent to the hardware (this PC has no Acer gaming firmware).";
            _warningBar.Visibility = Visibility.Visible;
        }
        else if (!controller.Ready)
        {
            _errorText.Text = controller.Capabilities.AccessDenied
                ? "Acer Toolkit needs administrator rights to talk to the firmware. Restart it as administrator."
                : "The Acer gaming firmware interface wasn't found. Acer Toolkit only works on the Acer Nitro 5 AN515-57.";
            _errorBar.Visibility = Visibility.Visible;
        }
        else if (!machine.IsSupportedModel)
        {
            _warningText.Text = $"Acer Toolkit is made for the Nitro 5 AN515-57; this is a {machine.Model}. Features may not behave as expected.";
            _warningBar.Visibility = Visibility.Visible;
        }
        else if (IsNitroSenseRunning())
        {
            _warningText.Text = "NitroSense is running. Close or uninstall it, otherwise the two fight over the fans and lighting.";
            _warningBar.Visibility = Visibility.Visible;
        }

        Closing += OnClosing;
        Closed += OnClosed;
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized && AppServices.Settings.MinimizeToTrayOnClose)
                Dispatcher.BeginInvoke(ReleaseToTray);
        };
    }

    private bool _releasing;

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
