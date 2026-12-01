using System.Runtime.InteropServices;

namespace AcerToolkit.Lib.Power;

public sealed record PowerPlan(Guid Id, string Name, bool Active)
{
    public override string ToString() => Name;
}

/// <summary>The Windows power mode slider (Windows 10/11 "Power mode": efficiency, balanced, performance).</summary>
public enum WindowsPowerMode
{
    BestPowerEfficiency,
    Balanced,
    BestPerformance,
}

/// <summary>Windows power plans and the power mode overlay, through powrprof.dll.</summary>
public static unsafe partial class PowerPlans
{
    private const uint ACCESS_SCHEME = 16;

    private static readonly Guid OverlayEfficiency = new("961cc777-2547-4f9d-8174-7d86181b8a7a");
    private static readonly Guid OverlayBalanced = Guid.Empty;
    private static readonly Guid OverlayPerformance = new("ded574b5-45a0-4f42-8737-46345c09c238");

    [LibraryImport("powrprof.dll")]
    private static partial uint PowerEnumerate(nint rootPowerKey, Guid* schemeGuid, Guid* subGroup, uint accessFlags, uint index, byte* buffer, ref uint bufferSize);

    [LibraryImport("powrprof.dll")]
    private static partial uint PowerReadFriendlyName(nint rootPowerKey, Guid* schemeGuid, Guid* subGroup, Guid* setting, byte* buffer, ref uint bufferSize);

    [LibraryImport("powrprof.dll")]
    private static partial uint PowerGetActiveScheme(nint userRootPowerKey, out nint activePolicyGuid);

    [LibraryImport("powrprof.dll")]
    private static partial uint PowerSetActiveScheme(nint userRootPowerKey, Guid* schemeGuid);

    [LibraryImport("powrprof.dll")]
    private static partial uint PowerGetEffectiveOverlayScheme(out Guid effectiveOverlayGuid);

    [LibraryImport("powrprof.dll")]
    private static partial uint PowerSetActiveOverlayScheme(Guid* overlaySchemeGuid);

    [LibraryImport("kernel32.dll")]
    private static partial nint LocalFree(nint mem);

    public static Guid? ActivePlanId()
    {
        if (PowerGetActiveScheme(0, out var ptr) != 0 || ptr == 0)
            return null;
        var id = *(Guid*)ptr;
        LocalFree(ptr);
        return id;
    }

    public static IReadOnlyList<PowerPlan> List()
    {
        var active = ActivePlanId();
        var plans = new List<PowerPlan>();
        for (uint i = 0; ; i++)
        {
            Guid id;
            var size = (uint)sizeof(Guid);
            if (PowerEnumerate(0, null, null, ACCESS_SCHEME, i, (byte*)&id, ref size) != 0)
                break;
            plans.Add(new PowerPlan(id, FriendlyName(id) ?? id.ToString(), id == active));
        }
        return plans;
    }

    public static bool Activate(Guid id) => PowerSetActiveScheme(0, &id) == 0;

    private static string? FriendlyName(Guid id)
    {
        uint size = 0;
        PowerReadFriendlyName(0, &id, null, null, null, ref size);
        if (size == 0)
            return null;
        // Any account can name a plan: a long name goes on the heap, and the text is read only as far as the buffer goes.
        if (size > 64 * 1024)
            return null;
        var bytes = new byte[size];
        fixed (byte* buffer = bytes)
        {
            if (PowerReadFriendlyName(0, &id, null, null, buffer, ref size) != 0)
                return null;
            var text = new string((char*)buffer, 0, (int)Math.Min(size, (uint)bytes.Length) / 2);
            var end = text.IndexOf('\0');
            return end >= 0 ? text[..end] : text;
        }
    }

    public static WindowsPowerMode? GetWindowsPowerMode()
    {
        try
        {
            if (PowerGetEffectiveOverlayScheme(out var overlay) != 0)
                return null;
            return overlay == OverlayEfficiency ? WindowsPowerMode.BestPowerEfficiency
                : overlay == OverlayPerformance ? WindowsPowerMode.BestPerformance
                : WindowsPowerMode.Balanced;
        }
        catch (EntryPointNotFoundException)
        {
            return null;
        }
    }

    public static bool SetWindowsPowerMode(WindowsPowerMode mode)
    {
        var overlay = mode switch
        {
            WindowsPowerMode.BestPowerEfficiency => OverlayEfficiency,
            WindowsPowerMode.BestPerformance => OverlayPerformance,
            _ => OverlayBalanced,
        };
        try
        {
            return PowerSetActiveOverlayScheme(&overlay) == 0;
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    }
}
