using System.Text;
using static AcerToolkit.Lib.Hardware.AcerProtocol;

namespace AcerToolkit.Lib.Hardware;

/// <summary>What the firmware of this laptop answers. Probed once at start; every probe is a read.</summary>
public sealed record DeviceCapabilities
{
    public static DeviceCapabilities None { get; } = new();

    public bool FirmwarePresent { get; init; }
    public bool AccessDenied { get; init; }
    public IReadOnlyList<SensorId> Sensors { get; init; } = [];
    public bool FanControl { get; init; }
    public bool CoolBoost { get; init; }
    public IReadOnlyList<OperatingMode> OperatingModes { get; init; } = [];
    public bool GpuSwitch { get; init; }
    public bool RgbKeyboard { get; init; }
    public bool BacklightAutoOff { get; init; }
    public bool WindowsKeyLock { get; init; }
    public bool LcdOverdrive { get; init; }
    public bool BatteryChargeLimit { get; init; }
    public bool BatteryCalibration { get; init; }
    public bool UsbCharging { get; init; }
    public bool BatteryBoostFlag { get; init; }
    public bool BootAnimation { get; init; }

    /// <summary>The BIOS setup has a switch for showing a custom boot logo (misc setting 0x08 answers 0 or 1).</summary>
    public bool CustomBootLogoSwitch { get; init; }

    /// <summary>The gaming SMBIOS record 0x0D says the firmware shows a custom boot logo from FIOEM.</summary>
    public bool CustomBootLogoRecord { get; init; }

    /// <summary>The gaming interface version from SMBIOS, e.g. 2.83.</summary>
    public double? GamingInterfaceVersion { get; init; }
    public string Diagnostics { get; init; } = "";

    public bool HasSensor(SensorId id) => Sensors.Contains(id);

    /// <summary>
    /// <c>ACERTOOLKIT_PREVIEW=1</c> on a PC without the Acer firmware: every card is shown so the UI can be looked at, but
    /// <see cref="FirmwarePresent"/> stays false, so nothing is sent to the hardware.
    /// </summary>
    public static bool PreviewRequested => Environment.GetEnvironmentVariable("ACERTOOLKIT_PREVIEW") == "1";

    private static DeviceCapabilities Preview { get; } = new()
    {
        Sensors = Enum.GetValues<SensorId>(),
        FanControl = true,
        CoolBoost = true,
        OperatingModes = [OperatingMode.Quiet, OperatingMode.Balanced, OperatingMode.Performance, OperatingMode.Turbo],
        GpuSwitch = true,
        RgbKeyboard = true,
        BacklightAutoOff = true,
        WindowsKeyLock = true,
        LcdOverdrive = true,
        BatteryChargeLimit = true,
        BatteryCalibration = true,
        UsbCharging = true,
        BootAnimation = true,
        CustomBootLogoRecord = true,
        Diagnostics = "Preview mode (ACERTOOLKIT_PREVIEW=1): AcerGamingFunction is not present, every feature is shown but none is sent to the hardware.",
    };

    public static DeviceCapabilities Probe(AcerDevice device)
    {
        var log = new StringBuilder();
        void Log(string line) => log.AppendLine(line);
        static string Hex(ulong? v) => v is { } x ? $"0x{x:X}" : "error";

        try
        {
            if (!device.IsPresent)
                return PreviewRequested ? Preview : new DeviceCapabilities { Diagnostics = "AcerGamingFunction is not present: this is not an Acer gaming laptop, or its WMI driver is missing." };

            // Sensors: the AN515-57 answers 0x227000000 → CPU temp, CPU fan, system temp, GPU fan, GPU temp.
            var sensorsRaw = device.Raw(GamingClass, "GetGamingSysInfo", SupportedSensorsQuery);
            Log($"GetGamingSysInfo(0x00) = {Hex(sensorsRaw)}");
            var sensors = new HashSet<SensorId>();
            if (sensorsRaw is { } sr && IsOk(sr))
            {
                var mask = sr >> 24;
                foreach (var id in Enum.GetValues<SensorId>())
                {
                    if ((mask & (1UL << ((int)id - 1))) != 0)
                        sensors.Add(id);
                }
            }
            foreach (var id in Enum.GetValues<SensorId>())
            {
                if (!sensors.Contains(id) && device.ReadSensor(id) is not null)
                    sensors.Add(id);
            }
            if (sensors.Contains(SensorId.GpuFanSpeed))
                sensors.Add(SensorId.GpuTemperature); // reads 0 while the dGPU sleeps
            Log($"=> sensors: {string.Join(", ", sensors)}");

            var cpuBehavior = device.Raw(GamingClass, "GetGamingFanBehavior", FanBehaviorQuery(FanChannel.Cpu));
            Log($"GetGamingFanBehavior(CPU) = {Hex(cpuBehavior)}");
            var fanControl = sensors.Contains(SensorId.CpuFanSpeed) && cpuBehavior is { } cb && IsOk(cb);

            var actionClass = device.Transport.IsClassAvailable(ActionClass);
            var coolRaw = actionClass ? device.Raw(ActionClass, "GetFunction", CoolBoostGetInput) : null;
            Log($"APGeAction CoolBoost = {Hex(coolRaw)}");

            var maskRaw = device.Raw(GamingClass, "GetGamingMiscSetting", MiscGetInput(MiscSetting.SupportedOperatingModes));
            var modeRaw = device.Raw(GamingClass, "GetGamingMiscSetting", MiscGetInput(MiscSetting.OperatingMode));
            Log($"misc SupportedOperatingModes = {Hex(maskRaw)}, OperatingMode = {Hex(modeRaw)}");
            IReadOnlyList<OperatingMode> modes = [];
            if (maskRaw is { } m && IsOk(m) && DecodeOperatingModeMask(m) is { Count: > 0 } decoded)
                modes = decoded;
            else if (modeRaw is { } cur && IsOk(cur) && Enum.IsDefined((OperatingMode)MiscValue(cur)))
                modes = [OperatingMode.Quiet, OperatingMode.Balanced, OperatingMode.Performance];
            if (modes.Count > 0 && !modes.Contains(OperatingMode.Balanced))
                modes = [.. modes.Append(OperatingMode.Balanced).Order()];

            var gpuSupportRaw = device.Raw(GamingClass, "GetGamingMiscSetting", MiscGetInput(MiscSetting.GpuModeSupport));
            var gpuModeRaw = device.Raw(GamingClass, "GetGamingMiscSetting", MiscGetInput(MiscSetting.GpuMode));
            Log($"misc GpuModeSupport = {Hex(gpuSupportRaw)}, GpuMode = {Hex(gpuModeRaw)}");
            var gpuModes = gpuSupportRaw is { } g && IsOk(g) ? MiscValue(g) : 0;
            var gpuSwitch = (gpuModes & 3) == 3 && gpuModeRaw is { } gm && IsOk(gm) && MiscValue(gm) != 0xFF;

            var backlight = device.GetKeyboardBacklight();
            Log($"GetGamingKBBacklight = {(backlight is null ? "error" : Convert.ToHexString(backlight))}");
            var zone1 = device.Raw(GamingClass, "GetGamingRgbKb", KeyboardProtocol.ZoneColorQuery(1));
            Log($"GetGamingRgbKb(1) = {Hex(zone1)}");
            var rgb = backlight is not null || (zone1 is { } z && IsOk(z));

            var timeoutRaw = actionClass ? device.Raw(ActionClass, "GetFunction", KeyboardProtocol.BacklightTimeoutQuery(KeyboardProtocol.BacklightHotkey)) : null;
            Log($"APGeAction backlight timeout (0x84) = {Hex(timeoutRaw)}");
            var autoOff = timeoutRaw is { } t && IsOk(t);

            var profileRaw = device.Raw(GamingClass, "GetGamingProfile", KeyboardProtocol.ProfileQuery);
            Log($"GetGamingProfile = {Hex(profileRaw)}");
            var profileOk = profileRaw is { } p && IsOk(p);
            var winKey = profileOk && KeyboardProtocol.WindowsKeyValue(profileRaw!.Value) is not null;
            var overdrive = profileOk && KeyboardProtocol.LcdOverdriveSupported(profileRaw!.Value);

            var batteryOutputs = device.Transport.IsClassAvailable(BatteryClass)
                ? device.Call(BatteryClass, "GetBatteryHealthControlStatus", BatteryProtocol.StatusArguments())
                : null;
            Log($"BatteryControl status = {batteryOutputs?.ToString() ?? "error"}");
            var batteryStatus = batteryOutputs is { } bo ? BatteryProtocol.DecodeStatus(bo) : null;

            var usbRaw = actionClass ? device.Raw(ActionClass, "GetFunction", UsbChargingQuery) : null;
            Log($"APGeAction USB charging = {Hex(usbRaw)}");

            var boostRaw = device.Raw(GamingClass, "GetGamingSysInfo", BatteryStatusQuery);
            Log($"GetGamingSysInfo(0x02) = {Hex(boostRaw)}");

            var bootRaw = device.Raw(GamingClass, "GetGamingMiscSetting", MiscGetInput(MiscSetting.BootAnimation));
            Log($"misc BootAnimation = {Hex(bootRaw)}");
            var customLogoRaw = device.Raw(GamingClass, "GetGamingMiscSetting", MiscGetInput(MiscSetting.CustomBootLogo));
            Log($"misc CustomBootLogo = {Hex(customLogoRaw)}");
            var smbios = AcerSmbios.Read();
            Log($"SMBIOS gaming interface {smbios.GamingVersion?.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) ?? "absent"}, records: {string.Join(" ", smbios.GamingRecords.Select(r => $"{r.Id:X2}={r.Value:X}"))}");

            var caps = new DeviceCapabilities
            {
                FirmwarePresent = true,
                Sensors = [.. sensors.Order()],
                FanControl = fanControl,
                CoolBoost = coolRaw is { } c && IsOk(c),
                OperatingModes = modes,
                GpuSwitch = gpuSwitch,
                RgbKeyboard = rgb,
                BacklightAutoOff = autoOff,
                WindowsKeyLock = winKey,
                LcdOverdrive = overdrive,
                BatteryChargeLimit = batteryStatus?.HealthModeSupported == true,
                BatteryCalibration = batteryStatus?.CalibrationSupported == true,
                UsbCharging = usbRaw is { } u && IsOk(u),
                BatteryBoostFlag = boostRaw is { } b && IsOk(b),
                BootAnimation = bootRaw is { } br && IsOk(br) && MiscValue(br) is 0 or 1,
                CustomBootLogoSwitch = customLogoRaw is { } cl && IsOk(cl) && MiscValue(cl) is 0 or 1,
                CustomBootLogoRecord = smbios.Gaming(GamingRecord.CustomBootLogo) == 1,
                GamingInterfaceVersion = smbios.GamingVersion,
            };
            Log($"=> fans={caps.FanControl} coolBoost={caps.CoolBoost} modes=[{string.Join(", ", caps.OperatingModes)}] gpuSwitch={caps.GpuSwitch}");
            Log($"=> rgb={caps.RgbKeyboard} autoOff={caps.BacklightAutoOff} winKey={caps.WindowsKeyLock} overdrive={caps.LcdOverdrive}");
            Log($"=> chargeLimit={caps.BatteryChargeLimit} calibration={caps.BatteryCalibration} usbCharging={caps.UsbCharging} bootAnimation={caps.BootAnimation} customBootLogo record={caps.CustomBootLogoRecord} switch={caps.CustomBootLogoSwitch}");
            return caps with { Diagnostics = log.ToString() };
        }
        catch (AcerWmiAccessDeniedException)
        {
            return new DeviceCapabilities { AccessDenied = true, Diagnostics = "Access denied: the Acer gaming firmware needs administrator rights (the Acer Toolkit service runs as SYSTEM)." };
        }
    }
}
