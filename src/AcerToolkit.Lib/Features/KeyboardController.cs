using AcerToolkit.Lib.Hardware;
using AcerToolkit.Lib.Settings;

namespace AcerToolkit.Lib.Features;

/// <summary>The AN515-57's four-zone RGB keyboard, through the embedded controller's WMI methods.</summary>
public sealed class KeyboardController(AcerDevice device)
{
    private readonly object _gate = new();

    /// <summary>Sends a lighting setup: the zone colours first (for Static), then the effect record.</summary>
    public bool Apply(KeyboardLighting lighting)
    {
        lock (_gate)
        {
            var ok = true;
            if (lighting.Effect == KeyboardEffect.Static)
            {
                for (var zone = 1; zone <= KeyboardProtocol.Zones; zone++)
                {
                    var hex = zone - 1 < lighting.ZoneColors.Length ? lighting.ZoneColors[zone - 1] : lighting.Color;
                    ok &= device.SetZoneColor(zone, RgbColor.FromHex(hex));
                }
            }
            var payload = KeyboardProtocol.BacklightPayload(lighting.Effect, lighting.Speed, lighting.Brightness,
                lighting.Direction, RgbColor.FromHex(lighting.Color));
            ok &= device.SetKeyboardBacklight(payload);
            Log.Write($"Keyboard: {lighting.Effect} speed {lighting.Speed} brightness {lighting.Brightness}% → {(ok ? "ok" : "refused")}");
            return ok;
        }
    }

    /// <summary>Turns the backlight off (brightness 0) and keeps the effect.</summary>
    public bool TurnOff(KeyboardLighting current)
    {
        var off = current.Clone();
        off.Brightness = 0;
        return Apply(off);
    }

    /// <summary>What the firmware has now, as a lighting setup; null when it doesn't answer.</summary>
    public KeyboardLighting? Read()
    {
        lock (_gate)
        {
            if (KeyboardProtocol.DecodeBacklight(device.GetKeyboardBacklight()) is not { } record)
                return null;
            var zones = new string[KeyboardProtocol.Zones];
            for (var zone = 1; zone <= KeyboardProtocol.Zones; zone++)
                zones[zone - 1] = (device.GetZoneColor(zone) ?? record.Color).ToHex();
            return new KeyboardLighting
            {
                Effect = record.Effect,
                Speed = record.Speed,
                Brightness = record.Brightness,
                Direction = record.Direction,
                Color = record.Color.ToHex(),
                ZoneColors = zones,
            };
        }
    }
}
