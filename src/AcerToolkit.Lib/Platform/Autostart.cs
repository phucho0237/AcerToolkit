using System.Diagnostics;
using Microsoft.Win32;

namespace AcerToolkit.Lib.Platform;

/// <summary>
/// Starts Acer Toolkit at sign-in from the user's Run key, as OpenSense's installed copy does: the hardware is the service's
/// (see <see cref="ToolkitService"/>), so the app needs no administrator rights, and no elevated task.
/// </summary>
public static class Autostart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "AcerToolkit";

    public static bool IsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(ValueName) is string;
    }

    public static bool Enable(string executable)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            key.SetValue(ValueName, $"\"{executable}\" --minimized");
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            Log.Write("Start with Windows could not be turned on", ex);
            return false;
        }
    }

    public static bool Disable()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            key?.DeleteValue(ValueName, throwOnMissingValue: false);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            Log.Write("Start with Windows could not be turned off", ex);
            return false;
        }
    }

    /// <summary>
    /// "Start with Windows" in 1.0 was an elevated logon task: when the user had it on, the Run value takes its place (the
    /// task itself is removed by Setup, which can).
    /// </summary>
    public static void MoveFromLogonTask(string executable, bool wanted)
    {
        if (wanted && !IsEnabled())
        {
            Log.Write("Start with Windows: now from the Run key");
            Enable(executable);
        }
    }
}

/// <summary>
/// The Acer Toolkit service (AcerToolkit.Service.exe, LocalSystem, started with Windows after WMI), which owns the
/// hardware. Setup installs and starts it through <c>AcerToolkit.exe --install-service</c>, and removes it on uninstall.
/// </summary>
public static class ToolkitService
{
    public const string Name = Ipc.ToolkitPipe.ServiceName;
    public const string DisplayName = "Acer Toolkit";
    public const string Description = "Runs Acer Toolkit's fans, power modes, keyboard lighting and battery settings, from the moment Windows starts.";
    public const string Executable = "AcerToolkit.Service.exe";

    /// <summary>The tasks 1.0 used: the elevated logon task, and the one that set the keyboard at boot (1.0.1, 1.0.2-beta.1).</summary>
    private static readonly string[] OldTasks = ["AcerToolkit Autostart", "AcerToolkit Keyboard at boot"];

    public static bool IsInstalled => Ipc.ToolkitPipe.IsServiceInstalled;

    /// <summary>Installs the service (or points it at this copy) and starts it. Needs administrator rights.</summary>
    /// <param name="directory">The folder AcerToolkit.Service.exe is in.</param>
    public static bool Install(string directory)
    {
        var exe = Path.Combine(directory, Executable);
        if (!File.Exists(exe))
        {
            Log.Write($"Service: {exe} is missing");
            return false;
        }
        try
        {
            if (ServiceManager.Exists(Name))
                Stop();
            ServiceManager.Install(Name, DisplayName, Description, $"\"{exe}\"", "Winmgmt");
            Log.Write($"Service: installed from {exe}");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Log.Write("Service: could not be installed", ex);
            return false;
        }
        RemoveOldTasks();
        return Start();
    }

    public static bool Start()
    {
        try
        {
            ServiceManager.Start(Name);
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or System.ServiceProcess.TimeoutException)
        {
            Log.Write("Service: could not be started", ex);
            return false;
        }
    }

    /// <summary>Stops the service, which hands the fans back to Auto, and waits for it.</summary>
    public static void Stop()
    {
        try
        {
            ServiceManager.Stop(Name, TimeSpan.FromSeconds(20));
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or System.ServiceProcess.TimeoutException)
        {
            Log.Write("Service: could not be stopped", ex);
        }
    }

    /// <summary>Stops and deletes the service, and the tasks 1.0 used.</summary>
    public static void Remove()
    {
        Stop();
        try
        {
            ServiceManager.Delete(Name);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Log.Write("Service: could not be removed", ex);
        }
        RemoveOldTasks();
    }

    private static void RemoveOldTasks()
    {
        foreach (var task in OldTasks)
        {
            if (Schtasks("/Query", "/TN", $"\"{task}\"") == 0 && Schtasks("/Delete", "/F", "/TN", $"\"{task}\"") != 0)
                Log.Write($"The task \"{task}\" could not be removed");
        }
    }

    private static int Schtasks(params string[] args)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("schtasks.exe", string.Join(' ', args))
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            if (process is null)
                return -1;
            process.StandardOutput.ReadToEnd();
            process.StandardError.ReadToEnd();
            process.WaitForExit(10000);
            return process.ExitCode;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Log.Write("schtasks failed", ex);
            return -1;
        }
    }
}
