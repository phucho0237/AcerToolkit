// Adapted from OpenSense (https://github.com/archivesteak/opensense), GPL-3.0-or-later.
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace AcerToolkit.Lib.Monitoring;

/// <summary>
/// A PawnIO executor with one official signed module loaded. PawnIO (https://pawnio.eu) is the signed kernel driver
/// LibreHardwareMonitor and FanControl use to read CPU registers; it is installed system-wide by its own setup, and only
/// elevated processes may use it. The module is embedded from PawnIO.Modules (LGPL-2.1).
/// </summary>
internal sealed unsafe class PawnIOModule : IDisposable
{
    private static readonly Lazy<Library?> Shared = new(Library.TryLoad);

    private readonly Library _library;
    private nint _handle;

    private PawnIOModule(Library library, nint handle)
    {
        _library = library;
        _handle = handle;
    }

    /// <summary>PawnIO is installed. Only looks at the files: the driver library is loaded once the user turns PawnIO on.</summary>
    public static bool IsInstalled => Library.InstallDirectory() is not null;

    /// <summary>Opens an executor and loads the embedded module <paramref name="name"/> (e.g. "IntelMSR").</summary>
    public static PawnIOModule? TryOpen(string name)
    {
        if (Shared.Value is not { } library)
            return null;

        byte[] blob;
        using (var stream = typeof(PawnIOModule).Assembly.GetManifestResourceStream($"PawnIO.{name}.bin"))
        {
            if (stream is null)
                return null;
            blob = new byte[stream.Length];
            stream.ReadExactly(blob);
        }

        nint handle;
        var hr = library.Open(&handle);
        if (hr < 0)
            return null;
        fixed (byte* data = blob)
            hr = library.Load(handle, data, (nuint)blob.Length);
        if (hr < 0)
        {
            library.Close(handle);
            return null;
        }
        return new PawnIOModule(library, handle);
    }

    /// <summary>Runs <paramref name="function"/> with one argument and one result; null if the driver refused.</summary>
    public ulong? Call(string function, ulong argument)
    {
        ObjectDisposedException.ThrowIf(_handle == 0, this);

        Span<byte> name = stackalloc byte[function.Length + 1];
        Encoding.ASCII.GetBytes(function, name);
        name[^1] = 0;

        ulong output;
        nuint written;
        int hr;
        fixed (byte* functionName = name)
            hr = _library.Execute(_handle, functionName, &argument, 1, &output, 1, &written);
        return hr >= 0 && written == 1 ? output : null;
    }

    public void Dispose()
    {
        if (_handle == 0)
            return;
        _library.Close(_handle);
        _handle = 0;
    }

    /// <summary>PawnIOLib.dll from the PawnIO install (see PawnIOLib.h).</summary>
    private sealed class Library
    {
        public readonly delegate* unmanaged[Stdcall]<nint*, int> Open;
        public readonly delegate* unmanaged[Stdcall]<nint, byte*, nuint, int> Load;
        public readonly delegate* unmanaged[Stdcall]<nint, byte*, ulong*, nuint, ulong*, nuint, nuint*, int> Execute;
        public readonly delegate* unmanaged[Stdcall]<nint, int> Close;

        private Library(nint module)
        {
            Open = (delegate* unmanaged[Stdcall]<nint*, int>)NativeLibrary.GetExport(module, "pawnio_open");
            Load = (delegate* unmanaged[Stdcall]<nint, byte*, nuint, int>)NativeLibrary.GetExport(module, "pawnio_load");
            Execute = (delegate* unmanaged[Stdcall]<nint, byte*, ulong*, nuint, ulong*, nuint, nuint*, int>)NativeLibrary.GetExport(module, "pawnio_execute");
            Close = (delegate* unmanaged[Stdcall]<nint, int>)NativeLibrary.GetExport(module, "pawnio_close");
        }

        public static Library? TryLoad()
        {
            if (InstallDirectory() is not { } directory ||
                !NativeLibrary.TryLoad(Path.Combine(directory, "PawnIOLib.dll"), out var module))
                return null;
            try
            {
                return new Library(module);
            }
            catch (EntryPointNotFoundException)
            {
                NativeLibrary.Free(module);
                return null;
            }
        }

        public static string? InstallDirectory()
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO");
            return key?.GetValue("InstallLocation") is string location && File.Exists(Path.Combine(location, "PawnIOLib.dll"))
                ? location
                : null;
        }
    }
}

/// <summary>
/// Intel: package temperature = TjMax − the IA32_PACKAGE_THERM_STATUS digital readout (what ThrottleStop and HWiNFO show).
/// The AN515-57 has an 11th-gen Intel CPU.
/// </summary>
internal sealed class IntelPackageSensor : IDisposable
{
    private const ulong TemperatureTarget = 0x1A2;  // MSR_TEMPERATURE_TARGET; bits 23:16 = TjMax, 29:24 = TCC offset
    private const ulong PackageThermStatus = 0x1B1; // IA32_PACKAGE_THERM_STATUS; bits 22:16 = degrees below TjMax
    private const ulong RaplPowerUnit = 0x606;      // MSR_RAPL_POWER_UNIT; bits 3:0 = power unit, 1/2^n W
    private const ulong PackagePowerLimit = 0x610;  // MSR_PKG_POWER_LIMIT; PL1 = bits 14:0, PL2 = bits 46:32

    private readonly PawnIOModule _module;
    private readonly int _tjMax;

    private IntelPackageSensor(PawnIOModule module, int tjMax)
    {
        _module = module;
        _tjMax = tjMax;
    }

    public int TjMax => _tjMax;

    /// <summary>Where the CPU starts slowing itself down (TjMax less its TCC offset), updated with every read.</summary>
    public int? Limit { get; private set; }

    public static IntelPackageSensor? TryOpen()
    {
        if (!global::System.Runtime.Intrinsics.X86.X86Base.IsSupported)
            return null;
        if ((global::System.Runtime.Intrinsics.X86.X86Base.CpuId(6, 0).Eax & (1 << 6)) == 0)
            return null;
        if (PawnIOModule.TryOpen("IntelMSR") is not { } module)
            return null;

        var tjMax = module.Call("ioctl_read_msr", TemperatureTarget) is { } target ? (int)((target >> 16) & 0xFF) : 0;
        if (tjMax is < 60 or > 130)
        {
            module.Dispose();
            return null;
        }
        var sensor = new IntelPackageSensor(module, tjMax);
        if (sensor.Read() is null)
        {
            sensor.Dispose();
            return null;
        }
        return sensor;
    }

    public double? Read()
    {
        if (_module.Call("ioctl_read_msr", PackageThermStatus) is not { } status)
            return null;
        if (_module.Call("ioctl_read_msr", TemperatureTarget) is { } target)
            Limit = _tjMax - (int)((target >> 24) & 0x3F);
        var celsius = _tjMax - (int)((status >> 16) & 0x7F);
        return celsius > 0 ? celsius : null;
    }

    /// <summary>
    /// The package power limits PL1 (long term) and PL2 (short term) in watts, from the MSR. The firmware's power modes
    /// should move these; Intel DTT can also set limits elsewhere (MMIO), which this doesn't see.
    /// </summary>
    /// <summary>Why <see cref="ReadPowerLimits"/> last returned null.</summary>
    public string? PowerLimitsError { get; private set; }

    public (double Pl1, double Pl2)? ReadPowerLimits()
    {
        if (_module.Call("ioctl_read_msr", RaplPowerUnit) is not { } unit)
        {
            PowerLimitsError = "MSR 0x606 (power unit) can't be read";
            return null;
        }
        if (_module.Call("ioctl_read_msr", PackagePowerLimit) is not { } limit)
        {
            PowerLimitsError = "MSR 0x610 (package power limit) can't be read";
            return null;
        }
        var watts = 1.0 / (1 << (int)(unit & 0xF));
        return ((limit & 0x7FFF) * watts, ((limit >> 32) & 0x7FFF) * watts);
    }

    public void Dispose() => _module.Dispose();
}
