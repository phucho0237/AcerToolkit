using System.Management;
using System.Text.RegularExpressions;

namespace AcerToolkit.Lib.Platform;

/// <summary>What Windows says about the laptop. Read once at start.</summary>
public sealed record MachineInfo(
    string Manufacturer,
    string Model,
    string BiosVersion,
    string Cpu,
    string Gpu,
    string OsVersion,
    string SerialNumber)
{
    /// <summary>The model AcerToolkit was built and tested on.</summary>
    public const string TestedModel = "AN515-57";

    /// <summary>
    /// The models AcerToolkit is made for. They share the AcerGamingFunction interface, and what each one's firmware answers
    /// is probed at start (<see cref="Hardware.DeviceCapabilities"/>), so a feature it lacks is hidden.
    /// </summary>
    public static IReadOnlyList<string> SupportedModels { get; } = [TestedModel, "AN515-55"];

    /// <summary>"AN515-57 and AN515-55", for messages.</summary>
    public static string SupportedModelList => string.Join(" and ", SupportedModels);

    public bool IsAcer => Manufacturer.Contains("Acer", StringComparison.OrdinalIgnoreCase);

    /// <summary>The supported model this is, or null.</summary>
    public string? SupportedModel => SupportedModels.FirstOrDefault(code =>
        Regex.IsMatch(Model, $"(?<![A-Za-z0-9]){Regex.Escape(code)}(?![A-Za-z0-9])", RegexOptions.IgnoreCase));

    public bool IsSupportedModel => SupportedModel is not null;

    /// <summary>Supported, but not yet confirmed on a real one of these laptops.</summary>
    public bool IsUntestedModel => SupportedModel is { } code && code != TestedModel;

    public static MachineInfo Read()
    {
        string manufacturer = "", model = "", bios = "", cpu = "", serial = "";
        var gpus = new List<string>();
        try
        {
            foreach (var o in Query("SELECT Manufacturer, Model FROM Win32_ComputerSystem"))
            {
                manufacturer = o["Manufacturer"] as string ?? "";
                model = o["Model"] as string ?? "";
            }
            foreach (var o in Query("SELECT SMBIOSBIOSVersion, SerialNumber FROM Win32_BIOS"))
            {
                bios = o["SMBIOSBIOSVersion"] as string ?? "";
                serial = o["SerialNumber"] as string ?? "";
            }
            foreach (var o in Query("SELECT Name FROM Win32_Processor"))
                cpu = (o["Name"] as string ?? "").Trim();
            foreach (var o in Query("SELECT Name FROM Win32_VideoController"))
            {
                if (o["Name"] is string name && !string.IsNullOrWhiteSpace(name))
                    gpus.Add(name.Trim());
            }
        }
        catch (ManagementException)
        {
            // Leave whatever was read.
        }
        catch (UnauthorizedAccessException)
        {
        }

        return new MachineInfo(manufacturer.Trim(), model.Trim(), bios.Trim(), cpu, string.Join(" + ", gpus),
            Environment.OSVersion.VersionString, serial.Trim());
    }

    private static IEnumerable<ManagementBaseObject> Query(string wql)
    {
        using var searcher = new ManagementObjectSearcher(@"root\CIMV2", wql);
        using var results = searcher.Get();
        foreach (var o in results)
        {
            using (o)
                yield return o;
        }
    }
}
