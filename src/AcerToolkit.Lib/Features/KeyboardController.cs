using AcerToolkit.Lib.Hardware;
using AcerToolkit.Lib.Settings;

namespace AcerToolkit.Lib.Features;

/// <summary>The AN515-57's four-zone RGB keyboard, through the embedded controller's WMI methods.</summary>
public sealed class KeyboardController(AcerDevice device)
{
    private readonly object _gate = new();

    /// <summary>
    /// Sends a lighting setup in OpenSense's order (its EcKeyboardBackend): an effect is the backlight record alone; Static
    /// switches all four zones on, then sends the record, then each zone's colour.
    /// </summary>
    public bool Apply(KeyboardLighting lighting)
    {
        lock (_gate)
        {
            var payload = KeyboardProtocol.BacklightPayload(lighting.Effect, lighting.Speed, lighting.Brightness,
                lighting.Direction, RgbColor.FromHex(lighting.Color));
            bool ok;
            if (lighting.Effect != KeyboardEffect.Static)
            {
                ok = device.SetKeyboardBacklight(payload);
            }
            else
            {
                ok = device.SetZonesEnabled([.. Enumerable.Repeat(true, KeyboardProtocol.Zones)]);
                ok &= device.SetKeyboardBacklight(payload);
                for (var zone = 1; zone <= KeyboardProtocol.Zones; zone++)
                {
                    var hex = zone - 1 < lighting.ZoneColors.Length ? lighting.ZoneColors[zone - 1] : lighting.Color;
                    ok &= device.SetZoneColor(zone, RgbColor.FromHex(hex));
                }
            }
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

    /// <summary>The keyboard shows <paramref name="wanted"/>: only what the effect uses is compared, as the firmware keeps it.</summary>
    public static bool SameLighting(KeyboardLighting shown, KeyboardLighting wanted)
    {
        var effect = wanted.Effect;
        if (shown.Effect != effect || shown.Brightness != Math.Clamp(wanted.Brightness, 0, 100))
            return false;
        if (KeyboardProtocol.UsesSpeed(effect) && shown.Speed != Math.Clamp(wanted.Speed, KeyboardProtocol.MinSpeed, KeyboardProtocol.MaxSpeed))
            return false;
        if (KeyboardProtocol.UsesDirection(effect) && shown.Direction != wanted.Direction)
            return false;
        if (KeyboardProtocol.UsesColor(effect) && !Same(shown.Color, wanted.Color))
            return false;
        if (effect == KeyboardEffect.Static)
        {
            for (var i = 0; i < KeyboardProtocol.Zones; i++)
            {
                var want = i < wanted.ZoneColors.Length ? wanted.ZoneColors[i] : wanted.Color;
                if (i >= shown.ZoneColors.Length || !Same(shown.ZoneColors[i], want))
                    return false;
            }
        }
        return true;

        static bool Same(string a, string b) => RgbColor.FromHex(a) == RgbColor.FromHex(b);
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
