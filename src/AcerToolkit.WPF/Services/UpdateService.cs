using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using AcerToolkit.Lib;
using AcerToolkit.Lib.Updates;

namespace AcerToolkit.WPF.Services;

/// <summary>
/// With automatic updates on, looks for a newer release each time Acer Toolkit starts (and once a day while it runs). A new
/// version the user hasn't skipped is asked about (<see cref="Windows.UpdateWindow"/>) over the main window, when that
/// opens: started to the tray, the prompt waits until the window is opened. Installs it when asked:
/// Setup.exe for an installed copy, the zip's files for a portable one, then a restart.
/// </summary>
public sealed class UpdateService
{
    /// <summary>The check starts quietly at launch, so its answer is ready when the main window opens.</summary>
    private static readonly TimeSpan FirstCheck = TimeSpan.FromMilliseconds(200);

    /// <summary>At sign-in the network may not be up yet: a failed check is tried again soon.</summary>
    private static readonly TimeSpan Retry = TimeSpan.FromMinutes(2);

    private static readonly TimeSpan Interval = TimeSpan.FromHours(24);
    private const int MaxRetries = 5;

    private readonly DispatcherTimer _timer = new();
    private bool _busy;
    private int _retries;

    /// <summary>The version already asked about since this start ("Update later" waits for the next start).</summary>
    private AppVersion? _asked;

    /// <summary>Found by a check and waiting for the main window to open.</summary>
    private UpdateInfo? _pending;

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
            if (!AppServices.Settings.CheckForUpdates)
                return;
            await CheckAsync(prompt: true);
            if (Error is not null && _retries++ < MaxRetries)
                _timer.Interval = Retry;
            else if (Error is null)
                _retries = 0;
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

    /// <summary>The user chose "Skip this version" for <see cref="Available"/>.</summary>
    public bool AvailableSkipped => Available is { } u && AppServices.Settings.SkippedUpdate == u.Version.ToString();

    /// <summary>Raised on the UI thread whenever anything above changed.</summary>
    public event Action? Changed;

    public void Start()
    {
        _timer.Interval = FirstCheck;
        _timer.Start();
    }

    /// <param name="prompt">Ask about a new version (not one skipped or already asked about since this start).</param>
    public async Task CheckAsync(bool prompt)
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
            if (prompt && Available is { } update && !AvailableSkipped && update.Version != _asked)
            {
                _pending = update;
                PromptOverMainWindow();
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
                // Setup closes this app once its UAC prompt is answered; still running when it exits means it didn't install.
                using var setup = Updater.RunSetup(file);
                await setup.WaitForExitAsync();
                Log.Write($"Update: Setup exited with {setup.ExitCode} before closing the app");
                // Setup refuses a folder outside Program Files that other users could change: it can't be fixed silently.
                var refusal = setup.ExitCode == Updater.SetupCannotProceed ? Updater.ReadSetupRefusal(Updater.SetupLogPath(file)) : null;
                if (refusal is not null)
                    Log.Write($"Update: Setup refused the folder: {refusal}");
                Error = refusal is not null
                    ? $"Setup didn't update Acer Toolkit, because of where it is installed. {refusal} To update, uninstall Acer Toolkit "
                      + "(keep its settings when asked), then run the new Setup.exe yourself and choose another folder."
                    : "Setup didn't install the update. Was its administrator prompt declined?";
                Progress = null;
                _busy = false;
                Changed?.Invoke();
                return false;
            }
            await Task.Run(() => Updater.InstallZip(file, Path.GetDirectoryName(exe)!));
            Updater.Restart(exe);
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

    /// <summary>"Skip this version": no more prompts until a newer one is out. Settings still offers it.</summary>
    public void Skip(AppVersion version)
    {
        Log.Write($"Update: skipping {version}");
        AppServices.Store.Update(s => s.SkippedUpdate = version.ToString());
        Changed?.Invoke();
    }

    /// <summary>
    /// Asks about a pending update once the main window is open (called when it opens, and after a check). The prompt
    /// opens after the window has drawn, so it appears over it.
    /// </summary>
    public void PromptOverMainWindow()
    {
        if (_pending is not { } update || Application.Current.MainWindow is not Windows.MainWindow { IsVisible: true } main)
            return;
        _pending = null;
        if (update.Version == _asked || AvailableSkipped)
            return;
        _asked = update.Version;
        main.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => Windows.UpdateWindow.Prompt(update));
    }

    /// <summary>The prompt again, from the tray menu or Settings.</summary>
    public void ShowPrompt()
    {
        if (Available is { } update)
            Windows.UpdateWindow.Prompt(update);
    }
}
