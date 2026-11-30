using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using AcerToolkit.Lib;
using AcerToolkit.Lib.Updates;

namespace AcerToolkit.WPF.Services;

/// <summary>
/// Looks for a newer release once a day (a minute after start, then every 24 hours), announces it once with a notice, and
/// installs it when asked: Setup.exe for an installed copy, the zip's files for a portable one, then a restart.
/// </summary>
public sealed class UpdateService
{
    private static readonly TimeSpan FirstCheck = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Interval = TimeSpan.FromHours(24);

    private readonly DispatcherTimer _timer = new();
    private bool _busy;

    public UpdateService()
    {
        Current = AppVersion.Parse(AppServices.Version) ?? new AppVersion(0, 0, 0, "");
        var exe = Environment.ProcessPath ?? "";
        var selfContained = Assembly.GetEntryAssembly()?.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "SelfContained")?.Value;
        Flavor = Updater.DetectFlavor(exe, string.Equals(selfContained, "true", StringComparison.OrdinalIgnoreCase));
        _timer.Tick += async (_, _) =>
        {
            _timer.Interval = Interval;
            if (AppServices.Settings.CheckForUpdates)
                await CheckAsync(announce: true);
        };
    }

    public AppVersion Current { get; }
    public AppFlavor Flavor { get; }

    /// <summary>The newer release found by the last check, or null.</summary>
    public UpdateInfo? Available { get; private set; }

    public DateTime? LastChecked { get; private set; }

    /// <summary>Why the last check or install failed, or null.</summary>
    public string? Error { get; private set; }

    /// <summary>0..1 while downloading, otherwise null.</summary>
    public double? Progress { get; private set; }

    public bool Busy => _busy;

    /// <summary>Raised on the UI thread whenever anything above changed.</summary>
    public event Action? Changed;

    public void Start()
    {
        _timer.Interval = FirstCheck;
        _timer.Start();
    }

    public async Task CheckAsync(bool announce)
    {
        if (_busy)
            return;
        _busy = true;
        Error = null;
        Changed?.Invoke();
        try
        {
            var settings = AppServices.Settings;
            Available = await Updater.CheckAsync(Current, Flavor, settings.IncludeBetaUpdates || Current.IsPrerelease);
            LastChecked = DateTime.Now;
            Log.Write(Available is { } u ? $"Update: {u.Version} is available ({u.Asset?.Name ?? "no download for this copy"})" : $"Update: {Current} is the newest");
            if (announce && Available is { } update && settings.AnnouncedUpdate != update.Version.ToString())
            {
                AppServices.Store.Update(s => s.AnnouncedUpdate = update.Version.ToString());
                AppServices.Osd?.Show(new AppNotification(NotificationKind.Info, $"Acer Toolkit {update.Version} is available",
                    "Update from the tray menu or Settings."));
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or System.Text.Json.JsonException
                                       or InvalidOperationException or KeyNotFoundException)
        {
            Error = "Couldn't reach GitHub. Check your connection and try again.";
            Log.Write("Update check failed", ex);
        }
        finally
        {
            _busy = false;
            Changed?.Invoke();
        }
    }

    /// <summary>Downloads and installs <see cref="Available"/>, then quits so the new version can start. False when it failed.</summary>
    public async Task<bool> InstallAsync()
    {
        if (_busy || Available is not { Asset: not null } update || Environment.ProcessPath is not { } exe)
            return false;
        _busy = true;
        Error = null;
        Progress = 0;
        Changed?.Invoke();
        try
        {
            var progress = new Progress<double>(p =>
            {
                Progress = p;
                Changed?.Invoke();
            });
            var file = await Updater.DownloadAsync(update, progress);
            Log.Write($"Update: installing {update.Version}");
            if (Flavor == AppFlavor.Installed)
            {
                Updater.RunSetup(file, exe);
            }
            else
            {
                await Task.Run(() => Updater.InstallZip(file, Path.GetDirectoryName(exe)!));
                Updater.Restart(exe);
            }
            App.Current.Quit();
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or InvalidDataException
                                       or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Error = ex is InvalidDataException or UnauthorizedAccessException ? ex.Message : "The update couldn't be downloaded or installed. Try again, or download it from GitHub.";
            Log.Write("Update failed", ex);
            Progress = null;
            _busy = false;
            Changed?.Invoke();
            return false;
        }
    }

    /// <summary>Shows the update in Settings, from the tray menu.</summary>
    public static void ShowInSettings()
    {
        AppServices.ShowMainWindow();
        Application.Current.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => Windows.MainWindow.Navigate("settings"));
    }
}
