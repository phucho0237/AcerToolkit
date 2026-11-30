using System.Diagnostics;
using System.Windows;
using AcerToolkit.Lib;
using AcerToolkit.Lib.Updates;
using AcerToolkit.WPF.Services;
using Wpf.Ui.Controls;

namespace AcerToolkit.WPF.Windows;

/// <summary>
/// "Acer Toolkit X is available": shown when a check at start (or the daily one) finds a version the user hasn't skipped.
/// Update now installs it here with a progress bar; Update later asks again at the next start; Skip this version stops
/// asking until a newer one comes out.
/// </summary>
public partial class UpdateWindow : UiWindow
{
    private static UpdateWindow? _open;
    private readonly UpdateInfo _update;

    public UpdateWindow(UpdateInfo update)
    {
        InitializeComponent();
        _update = update;
        var updates = AppServices.Updates;
        _title.Text = $"Acer Toolkit {update.Version} is available";
        _current.Text = $"You have version {updates.Current}.";
        _how.Text = updates.Flavor == AppFlavor.Installed
            ? "Update now downloads the installer from GitHub, checks it, and runs it on its own. Acer Toolkit closes and starts again when it's done. Your settings are kept."
            : "Update now downloads the new version from GitHub, checks it, and replaces the files in this folder. Acer Toolkit closes and starts again. Your settings are kept.";
        updates.Changed += ShowProgress;
        Closed += (_, _) =>
        {
            updates.Changed -= ShowProgress;
            _open = null;
        };
    }

    /// <summary>
    /// Empty space between the buttons and the bottom of the window, in pixels (the self-test checks it). WPF-UI's window
    /// style has a minimum height of 320, taller than this prompt, hence MinHeight="0" in the XAML.
    /// </summary>
    public double GapBelowFooter
    {
        get
        {
            var bottom = _footer.TranslatePoint(new Point(0, _footer.ActualHeight), _root).Y;
            return _root.ActualHeight - bottom;
        }
    }

    /// <summary>Shows the prompt, or brings it forward when it's already open.</summary>
    public static UpdateWindow Prompt(UpdateInfo update)
    {
        if (_open is not null)
        {
            _open.Activate();
            return _open;
        }
        Log.Write($"Update: asking about {update.Version}");
        _open = new UpdateWindow(update);
        if (Application.Current.MainWindow is MainWindow { IsVisible: true } main)
        {
            _open.Owner = main;
            _open.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        _open.Show();
        _open.Activate();
        return _open;
    }

    /// <summary>Keeps the prompt above the main window, also when the window is opened after the prompt.</summary>
    public static void KeepAbove(Window main)
    {
        if (_open is not null && _open.Owner != main && main.IsVisible)
            _open.Owner = main;
    }

    /// <summary>
    /// The main window is going to the tray: closing an owner closes the windows it owns, so the prompt is let go first
    /// and stays open on its own.
    /// </summary>
    public static void Release(Window main)
    {
        if (_open is null || _open.Owner != main)
            return;
        _open.Owner = null;
        _open.Show();
        _open.WindowState = WindowState.Normal;
    }

    private void ShowProgress()
    {
        var updates = AppServices.Updates;
        if (updates.Progress is { } p)
        {
            _progressPanel.Visibility = Visibility.Visible;
            _progress.Value = p;
            _status.Text = p >= 1 ? "Installing…" : $"Downloading… {p:0%}";
        }
        else
        {
            _progressPanel.Visibility = Visibility.Collapsed;
        }
        _error.Text = updates.Error ?? "";
        _error.Visibility = updates.Error is null ? Visibility.Collapsed : Visibility.Visible;
        _now.IsEnabled = _later.IsEnabled = _skip.IsEnabled = !updates.Busy;
    }

    private void WhatsNew_Click(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo(_update.Page.AbsoluteUri) { UseShellExecute = true });

    private async void Now_Click(object sender, RoutedEventArgs e)
    {
        if (_update.Asset is null)
        {
            // No download for this copy: the release page has the others.
            WhatsNew_Click(sender, e);
            Close();
            return;
        }
        await AppServices.Updates.InstallAsync(); // quits on success; on failure the error shows here
    }

    private void Later_Click(object sender, RoutedEventArgs e) => Close();

    private void Skip_Click(object sender, RoutedEventArgs e)
    {
        AppServices.Updates.Skip(_update.Version);
        Close();
    }
}
