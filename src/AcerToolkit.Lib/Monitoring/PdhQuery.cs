using System.Runtime.InteropServices;

namespace AcerToolkit.Lib.Monitoring;

/// <summary>Windows performance counters (the numbers Task Manager shows), read through PDH.</summary>
internal sealed unsafe partial class PdhQuery : IDisposable
{
    private const uint PDH_FMT_DOUBLE = 0x00000200;
    private const uint PDH_FMT_NOCAP100 = 0x00008000;

    [StructLayout(LayoutKind.Sequential)]
    private struct FmtCounterValue
    {
        public uint CStatus;
        public uint Padding;
        public double DoubleValue;
    }

    [LibraryImport("pdh.dll", EntryPoint = "PdhOpenQueryW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint PdhOpenQuery(string? dataSource, nint userData, out nint query);

    [LibraryImport("pdh.dll", EntryPoint = "PdhAddEnglishCounterW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint PdhAddEnglishCounter(nint query, string path, nint userData, out nint counter);

    [LibraryImport("pdh.dll")]
    private static partial uint PdhCollectQueryData(nint query);

    [LibraryImport("pdh.dll")]
    private static partial uint PdhGetFormattedCounterValue(nint counter, uint format, out uint type, out FmtCounterValue value);

    [LibraryImport("pdh.dll")]
    private static partial uint PdhCloseQuery(nint query);

    private readonly nint _query;
    private readonly Dictionary<string, nint> _counters = [];

    public PdhQuery(params string[] paths)
    {
        if (PdhOpenQuery(null, 0, out _query) != 0)
        {
            _query = 0;
            return;
        }
        foreach (var path in paths)
        {
            if (PdhAddEnglishCounter(_query, path, 0, out var counter) == 0)
                _counters[path] = counter;
        }
        PdhCollectQueryData(_query);
    }

    public void Collect()
    {
        if (_query != 0)
            PdhCollectQueryData(_query);
    }

    public double? Value(string path)
    {
        if (!_counters.TryGetValue(path, out var counter))
            return null;
        return PdhGetFormattedCounterValue(counter, PDH_FMT_DOUBLE | PDH_FMT_NOCAP100, out _, out var value) == 0 && value.CStatus <= 1
            ? value.DoubleValue
            : null;
    }

    public void Dispose()
    {
        if (_query != 0)
            PdhCloseQuery(_query);
    }
}
