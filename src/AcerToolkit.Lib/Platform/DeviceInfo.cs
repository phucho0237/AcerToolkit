using System.Management;
using AcerToolkit.Lib.Battery;
using Microsoft.Win32;

namespace AcerToolkit.Lib.Platform;

/// <summary>
/// Everything the "About your device" window shows: model, firmware, processor, graphics, memory, board, drives,
/// screens and battery. Read from WMI and the registry; takes a second or two, so call it off the UI thread.
/// Nothing here wakes the NVIDIA GPU: video memory comes from the driver's registry key, not from the GPU.
/// </summary>
public sealed record DeviceInfo
{
    public string Manufacturer { get; init; } = "";
    public string Model { get; init; } = "";
    public string Family { get; init; } = "";
    public string Sku { get; init; } = "";
    public string SerialNumber { get; init; } = "";

    /// <summary>
    /// Acer's part number (P/N), e.g. NH.QEHSV.001: the first 10 characters of an Acer serial number, which has 22. The
    /// firmware's own SKU field is often left as zeros. Null when the serial isn't in Acer's format.
    /// </summary>
    public string? PartNumber =>
        SerialNumber.Length == 22 && SerialNumber.All(char.IsAsciiLetterOrDigit) && char.IsAsciiLetter(SerialNumber[0])
            ? $"{SerialNumber[..2]}.{SerialNumber[2..7]}.{SerialNumber[7..10]}".ToUpperInvariant()
            : null;
    public string BiosVersion { get; init; } = "";
    public DateTime? BiosDate { get; init; }
    public string Windows { get; init; } = "";
    public CpuInfo? Cpu { get; init; }
    public IReadOnlyList<GpuInfo> Gpus { get; init; } = [];
    public IReadOnlyList<MemoryModule> Memory { get; init; } = [];
    public BoardInfo? Board { get; init; }
    public IReadOnlyList<DriveInfo> Drives { get; init; } = [];
    public IReadOnlyList<ScreenInfo> Screens { get; init; } = [];
    public BatteryInfo? Battery { get; init; }
    public string? BatterySerial { get; init; }
    public DateTime? BatteryManufactured { get; init; }

    public sealed record CpuInfo(string Name, int Cores, int Threads, int MaxClockMhz, int L2Kb, int L3Kb);

    public sealed record GpuInfo(string Name, string Vendor, long? MemoryBytes, string DriverVersion, DateTime? DriverDate);

    public sealed record MemoryModule(string Slot, long CapacityBytes, string Type, int SpeedMts, string Manufacturer, string PartNumber);

    public sealed record BoardInfo(string Manufacturer, string Product, string Version);

    public sealed record DriveInfo(string Letter, string Label, long SizeBytes, long FreeBytes, string DiskModel)
    {
        public long UsedBytes => SizeBytes - FreeBytes;
    }

    public sealed record ScreenInfo(string Name, int Width, int Height, int RefreshRate, bool Primary, bool BuiltIn, double? DiagonalInches, string Adapter);

    public long TotalMemoryBytes => Memory.Sum(m => m.CapacityBytes);

    public static DeviceInfo Read()
    {
        var info = new DeviceInfo { Windows = WindowsName() };
        Try(() =>
        {
            foreach (var o in Query("SELECT Manufacturer, Model, SystemFamily, SystemSKUNumber FROM Win32_ComputerSystem"))
                info = info with
                {
                    Manufacturer = Str(o["Manufacturer"]),
                    Model = Str(o["Model"]),
                    Family = Str(o["SystemFamily"]),
                    Sku = Placeholder(Str(o["SystemSKUNumber"])) ? "" : Str(o["SystemSKUNumber"]),
                };
        });
        Try(() =>
        {
            foreach (var o in Query("SELECT SMBIOSBIOSVersion, SerialNumber, ReleaseDate FROM Win32_BIOS"))
                info = info with { BiosVersion = Str(o["SMBIOSBIOSVersion"]), SerialNumber = Str(o["SerialNumber"]), BiosDate = Date(o["ReleaseDate"]) };
        });
        Try(() =>
        {
            foreach (var o in Query("SELECT Name, NumberOfCores, NumberOfLogicalProcessors, MaxClockSpeed, L2CacheSize, L3CacheSize FROM Win32_Processor"))
            {
                info = info with
                {
                    Cpu = new CpuInfo(Str(o["Name"]), Int(o["NumberOfCores"]), Int(o["NumberOfLogicalProcessors"]), Int(o["MaxClockSpeed"]),
                        Int(o["L2CacheSize"]), Int(o["L3CacheSize"])),
                };
                break;
            }
        });
        Try(() => info = info with { Gpus = ReadGpus() });
        Try(() =>
        {
            var modules = new List<MemoryModule>();
            foreach (var o in Query("SELECT DeviceLocator, BankLabel, Capacity, Speed, ConfiguredClockSpeed, Manufacturer, PartNumber, SMBIOSMemoryType FROM Win32_PhysicalMemory"))
            {
                var speed = Int(o["ConfiguredClockSpeed"]) is > 0 and var configured ? configured : Int(o["Speed"]);
                var slot = Str(o["DeviceLocator"]);
                modules.Add(new MemoryModule(slot.Length > 0 ? slot : Str(o["BankLabel"]), Long(o["Capacity"]), MemoryType(Int(o["SMBIOSMemoryType"])),
                    speed, Str(o["Manufacturer"]), Str(o["PartNumber"])));
            }
            info = info with { Memory = modules };
        });
        Try(() =>
        {
            foreach (var o in Query("SELECT Manufacturer, Product, Version FROM Win32_BaseBoard"))
            {
                info = info with { Board = new BoardInfo(Str(o["Manufacturer"]), Str(o["Product"]), Str(o["Version"])) };
                break;
            }
        });
        Try(() => info = info with { Drives = ReadDrives() });
        Try(() => info = info with { Screens = ReadScreens() });
        Try(() => info = info with { Battery = BatteryInfo.Read() });
        Try(() =>
        {
            foreach (var o in Query("SELECT SerialNumber, ManufactureDate FROM BatteryStaticData", @"root\WMI"))
            {
                info = info with { BatterySerial = Str(o["SerialNumber"]) is { Length: > 0 } s ? s : null, BatteryManufactured = Date(o["ManufactureDate"]) };
                break;
            }
        });
        return info;
    }

    /// <summary>"Windows 11 Pro 24H2 (build 26100.2605)". The registry still says "Windows 10" on 11, so the build decides.</summary>
    private static string WindowsName()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            if (key is null)
                return Environment.OSVersion.VersionString;
            var product = key.GetValue("ProductName") as string ?? "Windows";
            var build = int.TryParse(key.GetValue("CurrentBuild") as string, out var b) ? b : Environment.OSVersion.Version.Build;
            if (build >= 22000)
                product = product.Replace("Windows 10", "Windows 11");
            var display = key.GetValue("DisplayVersion") as string;
            var ubr = key.GetValue("UBR") is int u ? $".{u}" : "";
            return $"{product}{(string.IsNullOrEmpty(display) ? "" : " " + display)} (build {build}{ubr})";
        }
        catch (Exception)
        {
            return Environment.OSVersion.VersionString;
        }
    }

    private static List<GpuInfo> ReadGpus()
    {
        var gpus = new List<GpuInfo>();
        foreach (var o in Query("SELECT Name, PNPDeviceID, DriverVersion, DriverDate, AdapterCompatibility FROM Win32_VideoController"))
        {
            var name = Str(o["Name"]);
            var pnp = Str(o["PNPDeviceID"]);
            if (name.Length == 0 || !pnp.StartsWith("PCI", StringComparison.OrdinalIgnoreCase))
                continue; // Skip remote-desktop and virtual adapters.
            var vendor = pnp.Contains("VEN_10DE", StringComparison.OrdinalIgnoreCase) ? "NVIDIA"
                : pnp.Contains("VEN_8086", StringComparison.OrdinalIgnoreCase) ? "Intel"
                : pnp.Contains("VEN_1002", StringComparison.OrdinalIgnoreCase) ? "AMD"
                : Str(o["AdapterCompatibility"]);
            var driver = Str(o["DriverVersion"]);
            if (vendor == "NVIDIA" && NvidiaVersion(driver) is { } nv)
                driver = $"{nv} ({driver})";
            gpus.Add(new GpuInfo(name, vendor, VideoMemory(pnp), driver, Date(o["DriverDate"])));
        }
        return gpus;
    }

    /// <summary>The driver package version 32.0.15.6094 is NVIDIA's 560.94: the last five digits of the last two parts.</summary>
    private static string? NvidiaVersion(string driver)
    {
        var parts = driver.Split('.');
        if (parts.Length != 4)
            return null;
        var digits = parts[2] + parts[3].PadLeft(4, '0');
        if (digits.Length < 5 || !digits.All(char.IsAsciiDigit))
            return null;
        digits = digits[^5..];
        return $"{int.Parse(digits[..3])}.{digits[3..]}";
    }

    /// <summary>Video memory from the display driver's class key. Win32_VideoController.AdapterRAM stops at 4 GB.</summary>
    private static long? VideoMemory(string pnpDeviceId)
    {
        using var cls = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
        if (cls is null)
            return null;
        foreach (var sub in cls.GetSubKeyNames())
        {
            if (!int.TryParse(sub, out _))
                continue;
            try
            {
                using var key = cls.OpenSubKey(sub);
                if (key?.GetValue("MatchingDeviceId") is not string matching
                    || !pnpDeviceId.StartsWith(matching, StringComparison.OrdinalIgnoreCase))
                    continue;
                switch (key.GetValue("HardwareInformation.qwMemorySize"))
                {
                    case long q and > 0:
                        return q;
                    case byte[] { Length: 8 } qb:
                        return BitConverter.ToInt64(qb);
                }
                switch (key.GetValue("HardwareInformation.MemorySize"))
                {
                    case int d and not 0:
                        return (uint)d;
                    case byte[] { Length: >= 4 } db:
                        return BitConverter.ToUInt32(db);
                }
            }
            catch (System.Security.SecurityException)
            {
                // Some subkeys (Properties) are locked; skip them.
            }
        }
        return null;
    }

    private static List<DriveInfo> ReadDrives()
    {
        var drives = new List<DriveInfo>();
        foreach (var o in Query("SELECT DeviceID, VolumeName, Size, FreeSpace FROM Win32_LogicalDisk WHERE DriveType = 3"))
        {
            var letter = Str(o["DeviceID"]);
            var model = "";
            try
            {
                foreach (var partition in Query($"ASSOCIATORS OF {{Win32_LogicalDisk.DeviceID='{letter}'}} WHERE AssocClass = Win32_LogicalDiskToPartition"))
                {
                    var partitionId = Str(partition["DeviceID"]).Replace("\\", "\\\\").Replace("'", "\\'");
                    foreach (var disk in Query($"ASSOCIATORS OF {{Win32_DiskPartition.DeviceID='{partitionId}'}} WHERE AssocClass = Win32_DiskDriveToDiskPartition"))
                    {
                        model = Str(disk["Model"]);
                        break;
                    }
                    break;
                }
            }
            catch (ManagementException)
            {
            }
            drives.Add(new DriveInfo(letter, Str(o["VolumeName"]), Long(o["Size"]), Long(o["FreeSpace"]), model));
        }
        return drives;
    }

    private static List<ScreenInfo> ReadScreens()
    {
        // EDID names and sizes, keyed by the monitor's instance path (DISPLAY\BOE0A1C\4&2d0f5a8&0&UID8388688_0).
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var sizes = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var builtIn = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Try(() =>
        {
            foreach (var o in Query("SELECT InstanceName, UserFriendlyName, ManufacturerName FROM WmiMonitorID", @"root\WMI"))
            {
                var name = Edid(o["UserFriendlyName"]);
                if (name.Length == 0)
                    name = Edid(o["ManufacturerName"]);
                names[Str(o["InstanceName"])] = name;
            }
        });
        Try(() =>
        {
            foreach (var o in Query("SELECT InstanceName, MaxHorizontalImageSize, MaxVerticalImageSize FROM WmiMonitorBasicDisplayParams", @"root\WMI"))
            {
                double w = Int(o["MaxHorizontalImageSize"]), h = Int(o["MaxVerticalImageSize"]);
                if (w > 0 && h > 0)
                    sizes[Str(o["InstanceName"])] = Math.Sqrt(w * w + h * h) / 2.54;
            }
        });
        Try(() =>
        {
            foreach (var o in Query("SELECT InstanceName, VideoOutputTechnology FROM WmiMonitorConnectionParams", @"root\WMI"))
            {
                // Internal, LVDS, embedded DisplayPort, embedded UDI.
                if ((uint)Long(o["VideoOutputTechnology"]) is 0x80000000 or 6 or 11 or 13)
                    builtIn.Add(Str(o["InstanceName"]));
            }
        });

        var screens = new List<ScreenInfo>();
        foreach (var d in Display.ActiveDisplays())
        {
            // \\?\DISPLAY#BOE0A1C#4&2d0f5a8&0&UID8388688#{guid} -> DISPLAY\BOE0A1C\4&2d0f5a8&0&UID8388688
            string? instance = null;
            if (d.MonitorInterface?.Split('#') is { Length: >= 3 } parts)
            {
                var prefix = $"DISPLAY\\{parts[1]}\\{parts[2]}";
                instance = names.Keys.Concat(sizes.Keys).FirstOrDefault(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
            }
            var name = instance is not null && names.TryGetValue(instance, out var n) && n.Length > 0 ? n : "Display";
            var inches = instance is not null && sizes.TryGetValue(instance, out var s) ? s : (double?)null;
            var isBuiltIn = instance is not null && builtIn.Contains(instance);
            screens.Add(new ScreenInfo(name, d.Width, d.Height, d.RefreshRate, d.Primary, isBuiltIn, inches, d.Adapter));
        }
        return [.. screens.OrderByDescending(s => s.BuiltIn).ThenByDescending(s => s.Primary)];
    }

    private static string MemoryType(int smbios) => smbios switch
    {
        20 => "DDR",
        21 => "DDR2",
        24 => "DDR3",
        26 => "DDR4",
        27 => "LPDDR",
        28 => "LPDDR2",
        29 => "LPDDR3",
        30 => "LPDDR4",
        34 => "DDR5",
        35 => "LPDDR5",
        _ => "",
    };

    private static string Edid(object? value) =>
        value is ushort[] chars ? new string([.. chars.TakeWhile(c => c != 0).Select(c => (char)c)]).Trim() : "";

    private static string Str(object? value) => (value as string)?.Trim() ?? "";

    /// <summary>
    /// What firmware puts in a field nobody filled in: all zeros (the AN515-57's SKU), or the board vendor's template text.
    /// </summary>
    private static bool Placeholder(string value) =>
        value.Length == 0 || value.All(c => c == '0')
        || value.Equals("Default string", StringComparison.OrdinalIgnoreCase)
        || value.Equals("To be filled by O.E.M.", StringComparison.OrdinalIgnoreCase)
        || value.Equals("System SKUNumber", StringComparison.OrdinalIgnoreCase);

    private static int Int(object? value) => value is null ? 0 : (int)Math.Min(Convert.ToInt64(value), int.MaxValue);

    private static long Long(object? value) => value is null ? 0 : Convert.ToInt64(value);

    private static DateTime? Date(object? value)
    {
        if (value is not string { Length: >= 14 } s || s.StartsWith("0000") || s.StartsWith("*"))
            return null;
        try
        {
            return ManagementDateTimeConverter.ToDateTime(s);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static void Try(Action action)
    {
        try
        {
            action();
        }
        catch (Exception e) when (e is ManagementException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException
            or InvalidCastException or FormatException or OverflowException)
        {
            // Leave that part empty.
        }
    }

    private static IEnumerable<ManagementBaseObject> Query(string wql, string scope = @"root\CIMV2")
    {
        using var searcher = new ManagementObjectSearcher(scope, wql);
        using var results = searcher.Get();
        foreach (var o in results)
        {
            using (o)
                yield return o;
        }
    }
}
