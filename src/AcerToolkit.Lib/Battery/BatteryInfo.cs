using System.Management;
using AcerToolkit.Lib.Power;

namespace AcerToolkit.Lib.Battery;

/// <summary>The battery as Windows' battery driver reports it.</summary>
public sealed record BatteryInfo
{
    public int? Percent { get; init; }
    public bool? OnAc { get; init; }
    public bool Charging { get; init; }
    public bool Discharging { get; init; }

    /// <summary>Watts in (positive) or out (negative).</summary>
    public double? RateWatts { get; init; }
    public double? VoltageVolts { get; init; }
    public int? RemainingMWh { get; init; }
    public int? FullChargeMWh { get; init; }
    public int? DesignMWh { get; init; }
    public int? CycleCount { get; init; }
    public int? LifeSeconds { get; init; }
    public string? Manufacturer { get; init; }
    public string? DeviceName { get; init; }
    public string? Chemistry { get; init; }

    /// <summary>Full-charge capacity against design capacity, in percent.</summary>
    public double? Health => FullChargeMWh is { } full && DesignMWh is { } design and > 0 ? Math.Min(100.0 * full / design, 100) : null;

    /// <summary>Time to full at the current rate, when charging.</summary>
    public TimeSpan? TimeToFull =>
        Charging && RateWatts is > 0.5 && RemainingMWh is { } rem && FullChargeMWh is { } full && full > rem
            ? TimeSpan.FromHours((full - rem) / 1000.0 / RateWatts.Value)
            : null;

    public static BatteryInfo Read()
    {
        var info = new BatteryInfo
        {
            Percent = PowerSource.BatteryPercent(),
            OnAc = PowerSource.IsOnAc(),
            LifeSeconds = PowerSource.BatteryLifeSeconds(),
        };
        try
        {
            foreach (var o in Query("SELECT * FROM BatteryStatus"))
            {
                var charging = o["Charging"] as bool? ?? false;
                var discharging = o["Discharging"] as bool? ?? false;
                var chargeRate = ToInt(o["ChargeRate"]);
                var dischargeRate = ToInt(o["DischargeRate"]);
                double? rate = charging && chargeRate is > 0 ? chargeRate / 1000.0
                    : discharging && dischargeRate is > 0 ? -dischargeRate / 1000.0
                    : 0;
                info = info with
                {
                    Charging = charging,
                    Discharging = discharging,
                    RateWatts = rate,
                    VoltageVolts = ToInt(o["Voltage"]) is { } mv and > 0 ? mv / 1000.0 : null,
                    RemainingMWh = ToInt(o["RemainingCapacity"]),
                };
                break;
            }
            foreach (var o in Query("SELECT FullChargedCapacity FROM BatteryFullChargedCapacity"))
            {
                info = info with { FullChargeMWh = ToInt(o["FullChargedCapacity"]) };
                break;
            }
            foreach (var o in Query("SELECT * FROM BatteryStaticData"))
            {
                info = info with
                {
                    DesignMWh = ToInt(o["DesignedCapacity"]),
                    Manufacturer = (o["ManufactureName"] as string)?.Trim(),
                    DeviceName = (o["DeviceName"] as string)?.Trim(),
                    Chemistry = ChemistryName(ToInt(o["Chemistry"])),
                };
                break;
            }
            foreach (var o in Query("SELECT CycleCount FROM BatteryCycleCount"))
            {
                info = info with { CycleCount = ToInt(o["CycleCount"]) is > 0 and var c ? c : null };
                break;
            }
        }
        catch (ManagementException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
        return info;
    }

    private static string? ChemistryName(int? code)
    {
        if (code is not { } c || c == 0)
            return null;
        var chars = new[] { (char)(c & 0xFF), (char)((c >> 8) & 0xFF), (char)((c >> 16) & 0xFF), (char)((c >> 24) & 0xFF) };
        var text = new string(chars).Trim('\0', ' ');
        return text switch
        {
            "LION" or "LiOn" or "Li-I" => "Lithium-ion",
            "LiP" or "LIP" or "LiPo" => "Lithium polymer",
            "" => null,
            _ => text,
        };
    }

    private static int? ToInt(object? value) => value switch
    {
        null => null,
        uint u => (int)Math.Min(u, int.MaxValue),
        int i => i,
        ushort s => s,
        ulong l => (int)Math.Min(l, int.MaxValue),
        _ => null,
    };

    private static IEnumerable<ManagementBaseObject> Query(string wql)
    {
        using var searcher = new ManagementObjectSearcher(@"root\WMI", wql);
        using var results = searcher.Get();
        foreach (var o in results)
        {
            using (o)
                yield return o;
        }
    }
}
