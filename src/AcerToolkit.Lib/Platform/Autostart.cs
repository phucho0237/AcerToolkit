using System.Diagnostics;
using System.Security;
using System.Security.Principal;

namespace AcerToolkit.Lib.Platform;

/// <summary>
/// Starts Acer Toolkit at sign-in through a Task Scheduler task with the highest privileges, so it starts elevated without
/// a UAC prompt (as Legion Toolkit does). With it comes a service that sets the keyboard lighting at boot and on waking,
/// before sign-in (<see cref="KeyboardService"/>).
/// </summary>
public static class Autostart
{
    private const string TaskName = "AcerToolkit Autostart";

    /// <summary>The task 1.0.1 and 1.0.2-beta.1 set the keyboard at boot with; the service replaces it.</summary>
    private const string OldBootTaskName = "AcerToolkit Keyboard at boot";

    public static bool IsEnabled() => Run("/Query", "/TN", $"\"{TaskName}\"") == 0;

    /// <param name="settingsPath">The user's settings.json, read by the keyboard service (which runs as SYSTEM).</param>
    public static bool Enable(string executable, string settingsPath)
    {
        if (!EnableLogonTask(executable))
            return false;
        // Started now too, not only at the next boot, so it is running (and services.msc says so) straight away.
        if (InstallService(executable, settingsPath))
            StartService();
        return true;
    }

    private static void StartService()
    {
        try
        {
            ServiceManager.Start(KeyboardService.Name);
        }
        catch (Exception ex) when (ex is InvalidOperationException or global::System.ComponentModel.Win32Exception or global::System.ServiceProcess.TimeoutException)
        {
            Log.Write("The keyboard service could not be started", ex);
        }
    }

    /// <summary>
    /// At each start, when autostart is on: installs the keyboard service for versions before it, points it at this copy
    /// and restarts it when it still runs an older one (a portable update renames the old exe and leaves it running, and
    /// 1.0.2-beta.2 and beta.3 ran it from AcerToolkit.exe).
    /// </summary>
    public static void RefreshService(string executable, string settingsPath)
    {
        if (!IsEnabled() || !InstallService(executable, settingsPath))
            return;
        try
        {
            if (ServiceManager.ProcessId(KeyboardService.Name) is { } pid && !RunsFrom(pid, ServiceExecutable(executable)))
            {
                Log.Write("Keyboard service: restarting it on this version");
                ServiceManager.Stop(KeyboardService.Name, TimeSpan.FromSeconds(15));
            }
            ServiceManager.Start(KeyboardService.Name);
        }
        catch (Exception ex) when (ex is InvalidOperationException or global::System.ComponentModel.Win32Exception or global::System.ServiceProcess.TimeoutException)
        {
            Log.Write("The keyboard service could not be started", ex);
        }
    }

    /// <summary>Stops the keyboard service so the installer can replace the exe it runs from; it starts again with the app.</summary>
    public static void StopService()
    {
        try
        {
            ServiceManager.Stop(KeyboardService.Name, TimeSpan.FromSeconds(15));
        }
        catch (Exception ex) when (ex is InvalidOperationException or global::System.ComponentModel.Win32Exception or global::System.ServiceProcess.TimeoutException)
        {
            Log.Write("The keyboard service could not be stopped", ex);
        }
    }

    /// <summary>
    /// The exe the service runs: AcerToolkit.Service.exe next to <paramref name="executable"/>, which starts fast enough
    /// to set the lighting while Windows is still loading, or the app itself when it isn't there (a debug build).
    /// </summary>
    public static string ServiceExecutable(string executable)
    {
        var service = Path.Combine(Path.GetDirectoryName(executable) ?? "", KeyboardService.Executable);
        return File.Exists(service) ? service : executable;
    }

    /// <summary>
    /// The command line quotes both paths; the Service Control Manager starts it after WMI. Also removes the old boot task.
    /// </summary>
    private static bool InstallService(string executable, string settingsPath)
    {
        try
        {
            ServiceManager.Install(KeyboardService.Name, KeyboardService.DisplayName, KeyboardService.Description,
                $"\"{ServiceExecutable(executable)}\" {KeyboardService.Argument} \"{settingsPath}\"", "Winmgmt");
        }
        catch (Exception ex) when (ex is global::System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Log.Write("The keyboard service could not be installed", ex);
            return false;
        }
        if (Run("/Query", "/TN", $"\"{OldBootTaskName}\"") == 0 && Run("/Delete", "/F", "/TN", $"\"{OldBootTaskName}\"") != 0)
            Log.Write("The old keyboard boot task could not be removed");
        return true;
    }

    private static bool RunsFrom(int pid, string executable)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.MainModule?.FileName is { } path && string.Equals(Path.GetFullPath(path), Path.GetFullPath(executable), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or global::System.ComponentModel.Win32Exception)
        {
            return true;
        }
    }

    private static bool EnableLogonTask(string executable)
    {
        var user = WindowsIdentity.GetCurrent().Name;
        var xml = $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo>
                <Description>Starts Acer Toolkit when you sign in.</Description>
              </RegistrationInfo>
              <Triggers>
                <LogonTrigger>
                  <Enabled>true</Enabled>
                  <UserId>{SecurityElement.Escape(user)}</UserId>
                  <Delay>PT5S</Delay>
                </LogonTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author">
                  <UserId>{SecurityElement.Escape(user)}</UserId>
                  <LogonType>InteractiveToken</LogonType>
                  <RunLevel>HighestAvailable</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>true</AllowHardTerminate>
                <StartWhenAvailable>false</StartWhenAvailable>
                <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
                <IdleSettings>
                  <StopOnIdleEnd>false</StopOnIdleEnd>
                  <RestartOnIdle>false</RestartOnIdle>
                </IdleSettings>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Enabled>true</Enabled>
                <Hidden>false</Hidden>
                <RunOnlyIfIdle>false</RunOnlyIfIdle>
                <WakeToRun>false</WakeToRun>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>5</Priority>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>"{SecurityElement.Escape(executable)}"</Command>
                  <Arguments>--minimized</Arguments>
                </Exec>
              </Actions>
            </Task>
            """;
        return Create(TaskName, xml);
    }

    private static bool Create(string name, string xml)
    {
        var file = Path.Combine(Path.GetTempPath(), $"AcerToolkit-task-{Guid.NewGuid():N}.xml");
        try
        {
            File.WriteAllText(file, xml, global::System.Text.Encoding.Unicode);
            return Run("/Create", "/F", "/TN", $"\"{name}\"", "/XML", $"\"{file}\"") == 0;
        }
        finally
        {
            try
            {
                File.Delete(file);
            }
            catch (IOException)
            {
            }
        }
    }

    public static bool Disable()
    {
        try
        {
            ServiceManager.Delete(KeyboardService.Name);
        }
        catch (Exception ex) when (ex is global::System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Log.Write("The keyboard service could not be removed", ex);
        }
        if (Run("/Query", "/TN", $"\"{OldBootTaskName}\"") == 0 && Run("/Delete", "/F", "/TN", $"\"{OldBootTaskName}\"") != 0)
            Log.Write("The old keyboard boot task could not be removed");
        return !IsEnabled() || Run("/Delete", "/F", "/TN", $"\"{TaskName}\"") == 0;
    }

    private static int Run(params string[] args)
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
        catch (Exception ex) when (ex is global::System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Log.Write("schtasks failed", ex);
            return -1;
        }
    }
}
