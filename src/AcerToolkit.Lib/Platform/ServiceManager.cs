using System.ComponentModel;
using System.Runtime.InteropServices;
using System.ServiceProcess;

namespace AcerToolkit.Lib.Platform;

/// <summary>
/// Creates, updates and removes a Windows service through the Service Control Manager, as <c>sc create</c> /
/// <c>sc config</c> / <c>sc failure</c> / <c>sc delete</c> do, without quoting a command line through sc.exe.
/// </summary>
internal static class ServiceManager
{
    /// <summary>
    /// Creates the service, or updates its command line and settings when it exists: own process, LocalSystem, automatic
    /// start, restarted 5 s after it fails (twice, then once a minute).
    /// </summary>
    /// <param name="dependencies">Services that must start first.</param>
    public static void Install(string name, string displayName, string description, string commandLine, params string[] dependencies)
    {
        var deps = dependencies.Length == 0 ? null : string.Join('\0', dependencies) + '\0';
        using var scm = OpenManager(ScManagerAllAccess);
        var service = OpenServiceW(scm, name, ServiceAllAccess);
        try
        {
            if (service == IntPtr.Zero)
            {
                if (Marshal.GetLastWin32Error() != ErrorServiceDoesNotExist)
                    throw new Win32Exception();
                service = CreateServiceW(scm, name, displayName, ServiceAllAccess, ServiceWin32OwnProcess, ServiceAutoStart,
                    ServiceErrorNormal, commandLine, null, IntPtr.Zero, deps, null, null);
                if (service == IntPtr.Zero)
                    throw new Win32Exception();
            }
            else if (!ChangeServiceConfigW(service, ServiceWin32OwnProcess, ServiceAutoStart, ServiceErrorNormal, commandLine, null,
                         IntPtr.Zero, deps ?? "\0", null, null, displayName))
            {
                throw new Win32Exception();
            }

            var text = new ServiceDescription { Description = description };
            if (!ChangeServiceConfig2W(service, ConfigDescription, ref text))
                throw new Win32Exception();

            var actions = new[]
            {
                new ScAction { Type = ScActionRestart, Delay = 5000 },
                new ScAction { Type = ScActionRestart, Delay = 5000 },
                new ScAction { Type = ScActionRestart, Delay = 60000 },
            };
            var handle = GCHandle.Alloc(actions, GCHandleType.Pinned);
            try
            {
                var failure = new ServiceFailureActions
                {
                    ResetPeriod = 24 * 60 * 60,
                    ActionCount = (uint)actions.Length,
                    Actions = handle.AddrOfPinnedObject(),
                };
                if (!ChangeServiceConfig2W(service, ConfigFailureActions, ref failure))
                    throw new Win32Exception();
            }
            finally
            {
                handle.Free();
            }
        }
        finally
        {
            if (service != IntPtr.Zero)
                CloseServiceHandle(service);
        }
    }

    public static bool Exists(string name)
    {
        using var scm = OpenManager(ScManagerConnect);
        var service = OpenServiceW(scm, name, ServiceQueryStatus);
        if (service == IntPtr.Zero)
            return false;
        CloseServiceHandle(service);
        return true;
    }

    /// <summary>The process the service runs in, or null when it isn't running.</summary>
    public static int? ProcessId(string name)
    {
        using var scm = OpenManager(ScManagerConnect);
        var service = OpenServiceW(scm, name, ServiceQueryStatus);
        if (service == IntPtr.Zero)
            return null;
        try
        {
            return QueryServiceStatusEx(service, 0, out var status, Marshal.SizeOf<ServiceStatusProcess>(), out _)
                && status.CurrentState != 1 && status.ProcessId != 0
                ? (int)status.ProcessId
                : null;
        }
        finally
        {
            CloseServiceHandle(service);
        }
    }

    /// <summary>Starts the service unless it's running.</summary>
    public static void Start(string name)
    {
        using var controller = new ServiceController(name);
        if (controller.Status is ServiceControllerStatus.Running or ServiceControllerStatus.StartPending)
            return;
        if (controller.Status == ServiceControllerStatus.StopPending)
            controller.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(15));
        controller.Start();
    }

    /// <summary>Stops the service and waits for it; nothing when it isn't installed or running.</summary>
    public static void Stop(string name, TimeSpan wait)
    {
        if (!Exists(name))
            return;
        using var controller = new ServiceController(name);
        if (controller.Status == ServiceControllerStatus.Stopped)
            return;
        if (controller.Status != ServiceControllerStatus.StopPending)
            controller.Stop();
        controller.WaitForStatus(ServiceControllerStatus.Stopped, wait);
    }

    /// <summary>Stops and removes the service; nothing when it isn't installed.</summary>
    public static void Delete(string name)
    {
        try
        {
            Stop(name, TimeSpan.FromSeconds(15));
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ServiceProcess.TimeoutException)
        {
            Log.Write($"The {name} service didn't stop", ex);
        }
        using var scm = OpenManager(ScManagerConnect);
        var service = OpenServiceW(scm, name, DeleteAccess);
        if (service == IntPtr.Zero)
        {
            if (Marshal.GetLastWin32Error() == ErrorServiceDoesNotExist)
                return;
            throw new Win32Exception();
        }
        try
        {
            if (!DeleteService(service) && Marshal.GetLastWin32Error() != ErrorServiceMarkedForDelete)
                throw new Win32Exception();
        }
        finally
        {
            CloseServiceHandle(service);
        }
    }

    private static Handle OpenManager(uint access)
    {
        var scm = OpenSCManagerW(null, null, access);
        return scm == IntPtr.Zero ? throw new Win32Exception() : new Handle(scm);
    }

    private sealed class Handle(IntPtr value) : IDisposable
    {
        public static implicit operator IntPtr(Handle handle) => handle._value;

        private IntPtr _value = value;

        public void Dispose()
        {
            if (_value != IntPtr.Zero)
                CloseServiceHandle(_value);
            _value = IntPtr.Zero;
        }
    }

    private const uint ScManagerConnect = 0x0001;
    private const uint ScManagerAllAccess = 0xF003F;
    private const uint ServiceQueryStatus = 0x0004;
    private const uint ServiceAllAccess = 0xF01FF;
    private const uint DeleteAccess = 0x10000;
    private const uint ServiceWin32OwnProcess = 0x10;
    private const uint ServiceAutoStart = 2;
    private const uint ServiceErrorNormal = 1;
    private const uint ConfigDescription = 1;
    private const uint ConfigFailureActions = 2;
    private const int ScActionRestart = 1;
    private const int ErrorServiceDoesNotExist = 1060;
    private const int ErrorServiceMarkedForDelete = 1072;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ServiceDescription
    {
        public string? Description;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ServiceFailureActions
    {
        public uint ResetPeriod;
        public string? RebootMessage;
        public string? Command;
        public uint ActionCount;
        public IntPtr Actions;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ScAction
    {
        public int Type;
        public uint Delay;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatusProcess
    {
        public uint ServiceType;
        public uint CurrentState;
        public uint ControlsAccepted;
        public uint Win32ExitCode;
        public uint ServiceSpecificExitCode;
        public uint CheckPoint;
        public uint WaitHint;
        public uint ProcessId;
        public uint ServiceFlags;
    }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenSCManagerW(string? machine, string? database, uint access);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenServiceW(IntPtr manager, string name, uint access);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateServiceW(IntPtr manager, string name, string displayName, uint access, uint type, uint start,
        uint errorControl, string commandLine, string? group, IntPtr tag, string? dependencies, string? account, string? password);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool ChangeServiceConfigW(IntPtr service, uint type, uint start, uint errorControl, string? commandLine,
        string? group, IntPtr tag, string? dependencies, string? account, string? password, string? displayName);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool ChangeServiceConfig2W(IntPtr service, uint level, ref ServiceDescription info);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool ChangeServiceConfig2W(IntPtr service, uint level, ref ServiceFailureActions info);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatusEx(IntPtr service, int level, out ServiceStatusProcess status, int size, out int needed);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DeleteService(IntPtr service);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr handle);
}
