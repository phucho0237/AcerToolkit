using System.Diagnostics;
using System.Security;
using System.Security.Principal;

namespace AcerToolkit.Lib.Platform;

/// <summary>
/// Starts Acer Toolkit at sign-in through a Task Scheduler task with the highest privileges, so it starts elevated without
/// a UAC prompt (as Legion Toolkit does). A second task sets the keyboard lighting at boot, before sign-in
/// (<see cref="BootLighting"/>).
/// </summary>
public static class Autostart
{
    private const string TaskName = "AcerToolkit Autostart";
    private const string BootTaskName = "AcerToolkit Keyboard at boot";

    public static bool IsEnabled() => Run("/Query", "/TN", $"\"{TaskName}\"") == 0;

    /// <param name="settingsPath">The user's settings.json, read by the boot task (which runs as SYSTEM).</param>
    public static bool Enable(string executable, string settingsPath)
    {
        if (!EnableLogonTask(executable))
            return false;
        if (!EnableBootTask(executable, settingsPath))
            Log.Write("The keyboard boot task could not be created");
        return true;
    }

    /// <summary>
    /// Creates the boot task again when autostart is on: for versions before it existed, and when the app has moved.
    /// </summary>
    public static void RefreshBootTask(string executable, string settingsPath)
    {
        if (IsEnabled() && !EnableBootTask(executable, settingsPath))
            Log.Write("The keyboard boot task could not be created");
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

    /// <summary>
    /// As SYSTEM (S-1-5-18), which needs no one signed in: at boot, and on waking, which also covers a power-on with
    /// Fast Startup (Windows resumes from hibernation then, so the boot trigger doesn't fire). For waking it listens for
    /// the earliest events: Kernel-Boot 27 (logged as the system starts, also with Fast Startup) and Kernel-Power 107
    /// (resumed); Power-Troubleshooter 1 comes seconds later and is kept as a fallback. Several may fire for one power-on:
    /// a second run while the first is busy is ignored, and a later one just sends the same lighting.
    /// </summary>
    private static bool EnableBootTask(string executable, string settingsPath) => Create(BootTaskName, BootTaskXml(executable, settingsPath));

    internal static string BootTaskXml(string executable, string settingsPath)
    {
        const string wake = """
            <QueryList>
              <Query Id="0" Path="System">
                <Select Path="System">*[System[Provider[@Name='Microsoft-Windows-Kernel-Boot'] and EventID=27]]</Select>
                <Select Path="System">*[System[Provider[@Name='Microsoft-Windows-Kernel-Power'] and EventID=107]]</Select>
                <Select Path="System">*[System[Provider[@Name='Microsoft-Windows-Power-Troubleshooter'] and EventID=1]]</Select>
              </Query>
            </QueryList>
            """;
        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo>
                <Description>Sets the keyboard lighting from Acer Toolkit's settings when Windows starts or wakes, before you sign in.</Description>
              </RegistrationInfo>
              <Triggers>
                <BootTrigger>
                  <Enabled>true</Enabled>
                </BootTrigger>
                <EventTrigger>
                  <Enabled>true</Enabled>
                  <Subscription>{SecurityElement.Escape(wake)}</Subscription>
                </EventTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author">
                  <UserId>S-1-5-18</UserId>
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
                <ExecutionTimeLimit>PT5M</ExecutionTimeLimit>
                <Priority>5</Priority>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>"{SecurityElement.Escape(executable)}"</Command>
                  <Arguments>{BootLighting.Argument} "{SecurityElement.Escape(settingsPath)}"</Arguments>
                </Exec>
              </Actions>
            </Task>
            """;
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
        if (Run("/Query", "/TN", $"\"{BootTaskName}\"") == 0 && Run("/Delete", "/F", "/TN", $"\"{BootTaskName}\"") != 0)
            Log.Write("The keyboard boot task could not be removed");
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
