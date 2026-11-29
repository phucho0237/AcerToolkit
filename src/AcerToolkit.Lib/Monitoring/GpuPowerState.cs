using System.Runtime.InteropServices;

namespace AcerToolkit.Lib.Monitoring;

/// <summary>
/// Whether the NVIDIA GPU is powered (D0), from Windows' own records of the device: asking this never wakes the GPU,
/// unlike asking its driver. Optimus puts the dGPU in D3cold whenever nothing runs on it.
/// </summary>
internal static unsafe partial class GpuPowerState
{
    private const uint CM_GETIDLIST_FILTER_PRESENT = 0x100;
    private const uint CM_GETIDLIST_FILTER_CLASS = 0x200;
    private const string DisplayClass = "{4d36e968-e325-11ce-bfc1-08002be10318}";

    [StructLayout(LayoutKind.Sequential)]
    private struct DevPropKey
    {
        public Guid Fmtid;
        public uint Pid;
    }

    private static readonly DevPropKey PowerData = new() { Fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), Pid = 32 };

    [LibraryImport("cfgmgr32.dll", EntryPoint = "CM_Get_Device_ID_List_SizeW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint GetIdListSize(out uint length, string filter, uint flags);

    [LibraryImport("cfgmgr32.dll", EntryPoint = "CM_Get_Device_ID_ListW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint GetIdList(string filter, char* buffer, uint length, uint flags);

    [LibraryImport("cfgmgr32.dll", EntryPoint = "CM_Locate_DevNodeW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint LocateDevNode(out uint devInst, string deviceId, uint flags);

    [LibraryImport("cfgmgr32.dll", EntryPoint = "CM_Get_DevNode_PropertyW")]
    private static partial uint GetDevNodeProperty(uint devInst, DevPropKey* key, out uint type, byte* buffer, ref uint size, uint flags);

    private static string? _nvidiaId;

    /// <summary>The NVIDIA display adapter's instance id, or null when there is none.</summary>
    public static string? NvidiaDeviceId => _nvidiaId ??= FindNvidia();

    /// <summary>True in D0, false in D1–D3, null when Windows doesn't say (then the GPU is treated as on).</summary>
    public static bool? IsPoweredOn()
    {
        if (NvidiaDeviceId is not { } id)
            return null;
        if (LocateDevNode(out var devInst, id, 0) != 0)
            return null;
        var buffer = stackalloc byte[64];
        uint size = 64;
        var key = PowerData;
        if (GetDevNodeProperty(devInst, &key, out _, buffer, ref size, 0) != 0 || size < 8)
            return null;
        var state = *(int*)(buffer + 4); // CM_POWER_DATA.PD_MostRecentPowerState: 1 = D0
        return state == 1;
    }

    private static string? FindNvidia()
    {
        const uint flags = CM_GETIDLIST_FILTER_CLASS | CM_GETIDLIST_FILTER_PRESENT;
        if (GetIdListSize(out var length, DisplayClass, flags) != 0 || length == 0)
            return null;
        var buffer = new char[length];
        fixed (char* p = buffer)
        {
            if (GetIdList(DisplayClass, p, length, flags) != 0)
                return null;
        }
        return new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(id => id.Contains("VEN_10DE", StringComparison.OrdinalIgnoreCase));
    }
}
