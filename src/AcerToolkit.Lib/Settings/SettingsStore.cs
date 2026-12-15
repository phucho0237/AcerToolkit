using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;
using AcerToolkit.Lib.Hardware;

namespace AcerToolkit.Lib.Settings;

/// <summary>
/// What the hardware does, kept by the service (OpenSense's machine settings) in %ProgramData%\AcerToolkit\settings.json:
/// every account on the laptop shares it, and it is in force before anyone signs in.
/// </summary>
public sealed partial class MachineSettings
{
    // Power
    public OperatingMode? PowerMode { get; set; }
    public bool SyncWindowsPowerMode { get; set; } = true;
    public Dictionary<OperatingMode, Guid> PowerPlanForMode { get; set; } = [];

    // Fans and lighting
    public FanSettings Fans { get; set; } = new();
    public KeyboardSettings Keyboard { get; set; } = new();
    public GpuOverclockSettings GpuOverclock { get; set; } = new();

    // Keys
    public bool ModeKeyCyclesPowerMode { get; set; } = true;
    public List<OperatingMode> ModeKeyCycle { get; set; } = [OperatingMode.Quiet, OperatingMode.Balanced, OperatingMode.Performance];

    // Sensors
    /// <summary>Off by default: PawnIO is a kernel driver the user installs and turns on themselves.</summary>
    public bool UsePawnIO { get; set; }
    public bool UseNvidiaSensors { get; set; } = true;

    // Automation
    public bool AutomationEnabled { get; set; } = true;
    public List<AutomationRule> Automation { get; set; } =
    [
        new() { Name = "Plugged in", Trigger = AutomationTrigger.AcConnected, Enabled = false, PowerMode = OperatingMode.Balanced, RefreshRate = AutomationRule.HighestRefreshRate },
        new() { Name = "On battery", Trigger = AutomationTrigger.AcDisconnected, Enabled = false, PowerMode = OperatingMode.Quiet, RefreshRate = AutomationRule.LowestRefreshRate },
    ];

    /// <summary>Which one-time fixes to saved settings have run (see <see cref="Migrate"/>).</summary>
    public int SettingsVersion { get; set; }

    /// <summary>The settings 1.0 kept in a user's own folder were brought over (once, by the first app to connect).</summary>
    public bool Imported { get; set; }

    public const int CurrentVersion = 3;

    /// <summary>
    /// One-time fixes to settings saved by older versions. 2: the shipped "Plugged in" rule didn't undo the "On battery"
    /// rule's 60 Hz, so the screen stayed at 60 Hz on AC (issue #1); it now goes back to the highest rate. 3: the settings
    /// moved to the service (nothing to change in them).
    /// </summary>
    public static bool Migrate(MachineSettings settings)
    {
        if (settings.SettingsVersion >= CurrentVersion)
            return false;
        if (settings.SettingsVersion < 2)
        {
            // A damaged file may have no rule list, or null rules: Normalize tidies those after this.
            var rules = (settings.Automation ?? []).Where(r => r is not null).ToList();
            var lowers = rules.Where(r => r.Trigger == AutomationTrigger.AcDisconnected && r.RefreshRate is not null).ToList();
            foreach (var rule in rules.Where(r => r.Trigger == AutomationTrigger.AcConnected && r.Name == "Plugged in" && r.RefreshRate is null))
            {
                // An enabled "Plugged in" rule changes only if an enabled rule lowers the rate; a disabled one takes the new default.
                if (lowers.Any(r => r.Enabled) || !rule.Enabled && lowers.Count > 0)
                    rule.RefreshRate = AutomationRule.HighestRefreshRate;
            }
        }
        settings.SettingsVersion = CurrentVersion;
        return true;
    }

    /// <summary>For a file read from disk: <see cref="Migrate"/>, then <see cref="Normalize"/>. True when Migrate changed it.</summary>
    public static bool LoadFixes(MachineSettings settings)
    {
        var migrated = Migrate(settings);
        settings.Normalize();
        return migrated;
    }

    /// <summary>A deep copy (through JSON, as it travels over the pipe).</summary>
    public MachineSettings Clone() => SettingsJson.Clone(this);
}

/// <summary>The app's own choices, for each Windows account, in %LocalAppData%\AcerToolkit\settings.json.</summary>
public sealed class AppSettings
{
    // Appearance and behaviour
    public AppTheme Theme { get; set; } = AppTheme.System;

    /// <summary>Windows' accent colour instead of Acer's red. Off by default.</summary>
    public bool UseWindowsAccent { get; set; }
    public TemperatureUnit TemperatureUnit { get; set; } = TemperatureUnit.Celsius;
    public bool MinimizeToTrayOnClose { get; set; } = true;
    public bool StartMinimized { get; set; }
    public bool Autostart { get; set; }
    public bool ShowOsd { get; set; } = true;
    public bool CompactDashboard { get; set; }

    // Updates
    /// <summary>Automatic updates: asks GitHub at each start (and once a day) and offers a newer release.</summary>
    public bool CheckForUpdates { get; set; } = true;
    public bool IncludeBetaUpdates { get; set; }

    /// <summary>"Skip this version": no prompt for this one; a newer one is offered again.</summary>
    public string? SkippedUpdate { get; set; }

    // Keys
    public bool NitroSenseKeyOpensApp { get; set; } = true;
}

/// <summary>Where the settings live (OpenSense's SettingsPaths).</summary>
public static class SettingsPaths
{
    /// <summary>%LocalAppData%\AcerToolkit: the app's settings and log, for each account.</summary>
    public static string UserDirectory { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AcerToolkit");

    /// <summary>%ProgramData%\AcerToolkit: the service's settings and log.</summary>
    public static string MachineDirectory { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "AcerToolkit");

    public static string UserFile => Path.Combine(UserDirectory, "settings.json");

    public static string MachineFile => Path.Combine(MachineDirectory, "settings.json");

    /// <summary>The settings 1.0 kept, copied aside before the app saves its own over them, until the service takes them.</summary>
    public static string LegacyFile => Path.Combine(UserDirectory, "settings-1.0.json");

    /// <summary>
    /// Creates the service's folder, or puts its permissions back, as OpenSense does: only SYSTEM and Administrators may
    /// change what is in it; everyone may read it (the app shows the service's log).
    /// <para>
    /// Anyone may create folders in ProgramData, so before the service writes there as SYSTEM, a folder it didn't make is
    /// moved aside: a link (junction or symbolic link) to somewhere else, or one owned by someone other than SYSTEM or
    /// Administrators. Inside it, a link or a file someone else owns is deleted (a portable copy may have made the folder
    /// with ProgramData's permissions, which let any user add files).
    /// </para>
    /// </summary>
    /// <exception cref="InvalidOperationException">The folder still can't be trusted; it must not be used.</exception>
    [SupportedOSPlatform("windows")]
    public static void SecureMachineDirectory()
    {
        var path = MachineDirectory;
        if (File.Exists(path) || Directory.Exists(path) && !Trusted(new DirectoryInfo(path)))
        {
            var aside = $"{path}.untrusted-{Guid.NewGuid():N}";
            if (File.Exists(path))
                File.Move(path, aside);
            else
                Directory.Move(path, aside); // a link is moved, not what it points to
            Log.Write($"Settings folder: {path} wasn't made by Acer Toolkit; moved to {aside}");
        }

        var security = MachineDirectorySecurity();
        if (!Directory.Exists(path))
            security.CreateDirectory(path); // with its permissions from the start
        var directory = new DirectoryInfo(path);
        directory.SetAccessControl(security);
        if (!Trusted(directory))
            throw new InvalidOperationException($"{path} isn't owned by SYSTEM or Administrators");

        foreach (var entry in directory.EnumerateFileSystemInfos())
        {
            if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint) || entry is FileInfo file && !Trusted(file))
            {
                Log.Write($"Settings folder: removing {entry.Name}, which Acer Toolkit didn't make");
                if (entry is DirectoryInfo link)
                    link.Delete(recursive: false); // the link only
                else
                    entry.Delete();
            }
        }
    }

    /// <summary>Not a link, and owned by SYSTEM or Administrators.</summary>
    [SupportedOSPlatform("windows")]
    private static bool Trusted(FileSystemInfo entry)
    {
        if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
            return false;
        var owner = (entry is DirectoryInfo d ? (FileSystemSecurity)d.GetAccessControl() : ((FileInfo)entry).GetAccessControl())
            .GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        return owner is not null && (owner.IsWellKnown(WellKnownSidType.LocalSystemSid) || owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid));
    }

    [SupportedOSPlatform("windows")]
    private static DirectorySecurity MachineDirectorySecurity()
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
        void Allow(WellKnownSidType sid, FileSystemRights rights) => security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(sid, null), rights, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None, AccessControlType.Allow));
        Allow(WellKnownSidType.LocalSystemSid, FileSystemRights.FullControl);
        Allow(WellKnownSidType.BuiltinAdministratorsSid, FileSystemRights.FullControl);
        Allow(WellKnownSidType.BuiltinUsersSid, FileSystemRights.ReadAndExecute);
        return security;
    }
}

/// <summary>The JSON the settings are saved in, and travel over the pipe in.</summary>
public static class SettingsJson
{
    public static JsonSerializerOptions Options { get; } = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static T Clone<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, Options), Options)!;
}

/// <summary>Loads and saves settings as JSON: written to a temporary file first, and a damaged file is kept aside.</summary>
public sealed class SettingsStore<T> where T : class, new()
{
    private readonly object _gate = new();

    public string FilePath { get; }

    public T Settings { get; private set; }

    /// <summary>No settings file existed at start: nothing has been chosen yet.</summary>
    public bool IsFirstRun { get; }

    /// <param name="migrate">One-time fixes to an older file; true when it changed something (it is then saved).</param>
    /// <param name="initialize">Marks new defaults as current (nothing is written until something changes).</param>
    public SettingsStore(string path, Func<T, bool>? migrate = null, Action<T>? initialize = null)
    {
        FilePath = path;
        IsFirstRun = !File.Exists(FilePath);
        Settings = Load(out var loaded);
        if (!loaded)
            initialize?.Invoke(Settings);
        else if (migrate?.Invoke(Settings) == true)
            Save();
    }

    /// <summary>Reads the file. <paramref name="loaded"/> is false when there is none or it can't be read: then it must not be overwritten.</summary>
    private T Load(out bool loaded)
    {
        loaded = false;
        try
        {
            if (File.Exists(FilePath) && JsonSerializer.Deserialize<T>(ReadWithRetry(FilePath), SettingsJson.Options) is { } settings)
            {
                loaded = true;
                return settings;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            Log.Write("Settings could not be read; starting from defaults", ex);
            try
            {
                File.Copy(FilePath, FilePath + ".broken", overwrite: true);
            }
            catch (Exception copy) when (copy is IOException or UnauthorizedAccessException)
            {
            }
        }
        return new();
    }

    /// <summary>Another program (antivirus, backup) may hold the file for a moment at sign-in: try a few times before giving up.</summary>
    public static string ReadWithRetry(string path)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return File.ReadAllText(path);
            }
            catch (IOException) when (attempt < 5 && File.Exists(path))
            {
                Thread.Sleep(200);
            }
        }
    }

    public void Save()
    {
        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                var temp = FilePath + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(Settings, SettingsJson.Options));
                File.Move(temp, FilePath, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Write("Settings could not be saved", ex);
            }
        }
    }

    /// <summary>Changes the settings and saves them.</summary>
    public void Update(Action<T> change)
    {
        lock (_gate)
            change(Settings);
        Save();
    }

    /// <summary>Puts <paramref name="settings"/> in place of the current ones, without saving.</summary>
    public void Replace(T settings)
    {
        lock (_gate)
            Settings = settings;
    }

    public void Reset()
    {
        lock (_gate)
            Settings = new();
        Save();
    }
}
