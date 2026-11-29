using System.Runtime.InteropServices;

namespace AcerToolkit.Lib.Platform;

/// <summary>The built-in panel's refresh rate, and turning the screens off. Through user32's display settings API.</summary>
public static unsafe partial class Display
{
    private const int ENUM_CURRENT_SETTINGS = -1;
    private const uint DM_BITSPERPEL = 0x40000, DM_PELSWIDTH = 0x80000, DM_PELSHEIGHT = 0x100000, DM_DISPLAYFREQUENCY = 0x400000;
    private const uint CDS_UPDATEREGISTRY = 0x01;
    private const uint DISPLAY_DEVICE_ATTACHED_TO_DESKTOP = 0x1, DISPLAY_DEVICE_PRIMARY_DEVICE = 0x4;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DevMode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public ushort dmSpecVersion;
        public ushort dmDriverVersion;
        public ushort dmSize;
        public ushort dmDriverExtra;
        public uint dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public uint dmDisplayOrientation;
        public uint dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel;
        public uint dmPelsWidth;
        public uint dmPelsHeight;
        public uint dmDisplayFlags;
        public uint dmDisplayFrequency;
        public uint dmICMMethod;
        public uint dmICMIntent;
        public uint dmMediaType;
        public uint dmDitherType;
        public uint dmReserved1;
        public uint dmReserved2;
        public uint dmPanningWidth;
        public uint dmPanningHeight;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayDevice
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public uint StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevices(string? device, uint index, ref DisplayDevice displayDevice, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettings(string deviceName, int modeNum, ref DevMode devMode);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettingsEx(string deviceName, ref DevMode devMode, nint hwnd, uint flags, nint param);

    [LibraryImport("user32.dll", EntryPoint = "PostMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostMessage(nint hwnd, uint msg, nint wParam, nint lParam);

    /// <summary>The primary display (the built-in panel unless the user made an external one primary).</summary>
    private static string? PrimaryDevice()
    {
        var device = new DisplayDevice { cb = Marshal.SizeOf<DisplayDevice>() };
        for (uint i = 0; EnumDisplayDevices(null, i, ref device, 0); i++)
        {
            if ((device.StateFlags & DISPLAY_DEVICE_ATTACHED_TO_DESKTOP) != 0 && (device.StateFlags & DISPLAY_DEVICE_PRIMARY_DEVICE) != 0)
                return device.DeviceName;
            device.cb = Marshal.SizeOf<DisplayDevice>();
        }
        return null;
    }

    private static DevMode NewMode() => new() { dmSize = (ushort)Marshal.SizeOf<DevMode>(), dmDeviceName = "", dmFormName = "" };

    public static int? CurrentRefreshRate()
    {
        if (PrimaryDevice() is not { } name)
            return null;
        var mode = NewMode();
        return EnumDisplaySettings(name, ENUM_CURRENT_SETTINGS, ref mode) ? (int)mode.dmDisplayFrequency : null;
    }

    /// <summary>Refresh rates the primary display offers at its current resolution and colour depth.</summary>
    public static IReadOnlyList<int> RefreshRates()
    {
        if (PrimaryDevice() is not { } name)
            return [];
        var current = NewMode();
        if (!EnumDisplaySettings(name, ENUM_CURRENT_SETTINGS, ref current))
            return [];
        var rates = new SortedSet<int>();
        var mode = NewMode();
        for (var i = 0; EnumDisplaySettings(name, i, ref mode); i++)
        {
            if (mode.dmPelsWidth == current.dmPelsWidth && mode.dmPelsHeight == current.dmPelsHeight
                && mode.dmBitsPerPel == current.dmBitsPerPel && mode.dmDisplayFrequency > 1)
                rates.Add((int)mode.dmDisplayFrequency);
            mode = NewMode();
        }
        return [.. rates];
    }

    /// <summary>A screen attached to the desktop and its current mode.</summary>
    /// <param name="MonitorInterface">The monitor's device interface path (\\?\DISPLAY#...), used to find its EDID name in WMI.</param>
    public sealed record ActiveDisplay(string DeviceName, string Adapter, string? MonitorInterface, int Width, int Height, int RefreshRate, bool Primary);

    public static IReadOnlyList<ActiveDisplay> ActiveDisplays()
    {
        const uint EDD_GET_DEVICE_INTERFACE_NAME = 0x1;
        var list = new List<ActiveDisplay>();
        var adapter = new DisplayDevice { cb = Marshal.SizeOf<DisplayDevice>() };
        for (uint i = 0; EnumDisplayDevices(null, i, ref adapter, 0); i++)
        {
            if ((adapter.StateFlags & DISPLAY_DEVICE_ATTACHED_TO_DESKTOP) != 0)
            {
                var mode = NewMode();
                if (EnumDisplaySettings(adapter.DeviceName, ENUM_CURRENT_SETTINGS, ref mode))
                {
                    var monitor = new DisplayDevice { cb = Marshal.SizeOf<DisplayDevice>() };
                    var path = EnumDisplayDevices(adapter.DeviceName, 0, ref monitor, EDD_GET_DEVICE_INTERFACE_NAME) ? monitor.DeviceID : null;
                    list.Add(new ActiveDisplay(adapter.DeviceName, adapter.DeviceString, path, (int)mode.dmPelsWidth, (int)mode.dmPelsHeight,
                        (int)mode.dmDisplayFrequency, (adapter.StateFlags & DISPLAY_DEVICE_PRIMARY_DEVICE) != 0));
                }
            }
            adapter = new DisplayDevice { cb = Marshal.SizeOf<DisplayDevice>() };
        }
        return list;
    }

    public static bool SetRefreshRate(int hz)
    {
        if (hz <= 0)
            return false; // Highest/Lowest must be resolved first; a negative would wrap to a huge dmDisplayFrequency
        if (PrimaryDevice() is not { } name)
            return false;
        var mode = NewMode();
        if (!EnumDisplaySettings(name, ENUM_CURRENT_SETTINGS, ref mode))
            return false;
        if (mode.dmDisplayFrequency == hz)
            return true;
        mode.dmDisplayFrequency = (uint)hz;
        mode.dmFields = DM_DISPLAYFREQUENCY | DM_PELSWIDTH | DM_PELSHEIGHT | DM_BITSPERPEL;
        return ChangeDisplaySettingsEx(name, ref mode, 0, CDS_UPDATEREGISTRY, 0) == 0;
    }

    /// <summary>Turns every screen off until the mouse or keyboard is used.</summary>
    public static void TurnOffScreens()
    {
        const nint HWND_BROADCAST = 0xFFFF;
        const uint WM_SYSCOMMAND = 0x0112;
        const nint SC_MONITORPOWER = 0xF170;
        PostMessage(HWND_BROADCAST, WM_SYSCOMMAND, SC_MONITORPOWER, 2);
    }
}
