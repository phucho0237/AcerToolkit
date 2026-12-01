using System.Management;

namespace AcerToolkit.Lib.Automation;

/// <summary>Raises an event when a process starts or ends (WMI process traces; administrators only).</summary>
public sealed class ProcessWatcher : IDisposable
{
    private ManagementEventWatcher? _start;
    private ManagementEventWatcher? _stop;

    /// <summary>(process name, started). Raised on a WMI thread.</summary>
    public event Action<string, bool>? Changed;

    public bool Start()
    {
        try
        {
            _start = new ManagementEventWatcher(new WqlEventQuery("SELECT ProcessName FROM Win32_ProcessStartTrace"));
            _start.EventArrived += (_, e) => Raise(e, true);
            _start.Start();
            _stop = new ManagementEventWatcher(new WqlEventQuery("SELECT ProcessName FROM Win32_ProcessStopTrace"));
            _stop.EventArrived += (_, e) => Raise(e, false);
            _stop.Start();
            return true;
        }
        catch (Exception ex) when (ex is ManagementException or UnauthorizedAccessException)
        {
            Log.Write("Process watcher could not start", ex);
            Dispose();
            return false;
        }
    }

    private void Raise(EventArrivedEventArgs e, bool started)
    {
        // One for every process that starts or ends: released now rather than when the finalizer gets to it.
        using var trace = e.NewEvent;
        if (trace["ProcessName"] is string name && !string.IsNullOrWhiteSpace(name))
            Changed?.Invoke(name, started);
    }

    public void Dispose()
    {
        foreach (var watcher in new[] { _start, _stop })
        {
            if (watcher is null)
                continue;
            try
            {
                watcher.Stop();
            }
            catch (ManagementException)
            {
            }
            watcher.Dispose();
        }
        _start = _stop = null;
    }
}
