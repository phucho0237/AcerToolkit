// Adapted from OpenSense (https://github.com/archivesteak/opensense), GPL-3.0-or-later.
using System.Globalization;

namespace AcerToolkit.Lib.Hardware;

/// <summary>Keyboard backlight effects understood by <c>SetGamingKBBacklight</c>. Values are the firmware encoding.</summary>
public enum KeyboardEffect : byte
{
    Static = 0,
    Breathing = 1,
    Neon = 2,
    Wave = 3,
    Shifting = 4,
    Zoom = 5,
    Meteor = 6,
    Twinkling = 7,
}

/// <summary>Wave's and Shifting's direction byte. The controller only tells 1 from the rest.</summary>
public enum KeyboardDirection : byte
{
    Right = 1,
    Left = 2,
}

public readonly record struct RgbColor(byte R, byte G, byte B)
{
    public static RgbColor White { get; } = new(255, 255, 255);
    public static RgbColor Black { get; } = new(0, 0, 0);

    public string ToHex() => $"#{R:X2}{G:X2}{B:X2}";

    /// <summary><c>#RRGGBB</c> (the # is optional); white for anything else, so a damaged saved colour can't stop the lighting.</summary>
    public static RgbColor FromHex(string? hex)
    {
        var s = (hex ?? "").TrimStart('#');
        return s.Length == 6 && uint.TryParse(s, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var rgb)
            ? new RgbColor((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb)
            : White;
    }

    public override string ToString() => ToHex();
}

/// <summary>Bit-level encoding of keyboard lighting and keyboard/display settings (NitroSense layout, as on the AN515-57).</summary>
public static class KeyboardProtocol
{
    public const int Zones = 4;
    public const int MinSpeed = 1;
    public const int MaxSpeed = 9;

    /// <summary>The backlight auto-off hotkey function of the AN515-57 (SMBIOS type 0xAA record 0x84).</summary>
    public const byte BacklightHotkey = 0x84;

    /// <summary>NitroSense offers five brightness steps; the firmware takes 0..100.</summary>
    public static IReadOnlyList<int> BrightnessLevels { get; } = [0, 25, 50, 75, 100];

    public static IReadOnlyList<KeyboardEffect> Effects { get; } =
    [
        KeyboardEffect.Static, KeyboardEffect.Breathing, KeyboardEffect.Neon, KeyboardEffect.Wave, KeyboardEffect.Shifting,
        KeyboardEffect.Zoom, KeyboardEffect.Meteor, KeyboardEffect.Twinkling,
    ];

    /// <summary>Neon and Wave are rainbow effects: the firmware draws its own colours.</summary>
    public static bool UsesColor(KeyboardEffect effect) => effect is not (KeyboardEffect.Static or KeyboardEffect.Neon or KeyboardEffect.Wave);

    public static bool UsesDirection(KeyboardEffect effect) => effect is KeyboardEffect.Wave or KeyboardEffect.Shifting;

    public static bool UsesSpeed(KeyboardEffect effect) => effect != KeyboardEffect.Static;

    /// <summary>
    /// The 16-byte <c>SetGamingKBBacklight</c> payload as NitroSense sends it: an 8-byte record (effect, speed, brightness,
    /// flags, direction, R, G, B), repeated, with byte 9 set to 1 and Wave flagged with <c>0x08</c> in byte 3. Meteor and
    /// Twinkling get PredatorSense's tail, without which Twinkling stays dark on the AN515-57.
    /// </summary>
    public static byte[] BacklightPayload(KeyboardEffect effect, int speed, int brightness, KeyboardDirection direction, RgbColor color)
    {
        Span<byte> record =
        [
            (byte)effect,
            (byte)(UsesSpeed(effect) ? Math.Clamp(speed, MinSpeed, MaxSpeed) : 0),
            (byte)Math.Clamp(brightness, 0, 100),
            (byte)(effect == KeyboardEffect.Wave ? 0x08 : 0),
            (byte)(UsesDirection(effect) ? direction : 0),
            UsesColor(effect) ? color.R : (byte)0,
            UsesColor(effect) ? color.G : (byte)0,
            UsesColor(effect) ? color.B : (byte)0,
        ];
        var payload = new byte[16];
        record.CopyTo(payload);
        if (effect is KeyboardEffect.Meteor or KeyboardEffect.Twinkling)
            payload[8] = 0x03;
        else
            record.CopyTo(payload.AsSpan(8));
        payload[9] = 1;
        return payload;
    }

    /// <summary><c>SetGamingRgbKb</c>: zone 1..4 and its colour.</summary>
    public static ulong ZoneColorInput(int zone, RgbColor color) =>
        (1UL << (zone - 1)) | ((ulong)color.R << 8) | ((ulong)color.G << 16) | ((ulong)color.B << 24);

    public static uint ZoneColorQuery(int zone) => 1u << (zone - 1);

    /// <summary><c>SetGamingLED</c>: which zones are lit, 0x08 and bit 40 + n for zone n + 1 (all four: <c>0xF0000000008</c>).
    /// The AN515-57 (gaming interface 2.83) takes it as this integer; from 2.86 it is a 12- or 16-byte array.</summary>
    public static ulong ZoneEnableInput(IReadOnlyList<bool> zonesOn)
    {
        var input = 0x08UL;
        for (var i = 0; i < zonesOn.Count && i < 4; i++)
        {
            if (zonesOn[i])
                input |= 1UL << (40 + i);
        }
        return input;
    }

    /// <summary>R, G, B in bytes 1-3 (AN515-57: <c>0x552DFF00</c> is #FF2D55).</summary>
    public static RgbColor ZoneColorValue(ulong output) => new((byte)(output >> 8), (byte)(output >> 16), (byte)(output >> 24));

    /// <summary>The 8-byte backlight record from <c>GetGamingKBBacklight</c>.</summary>
    public static (KeyboardEffect Effect, int Speed, int Brightness, KeyboardDirection Direction, RgbColor Color)? DecodeBacklight(byte[]? record)
    {
        if (record is not { Length: >= 8 } || !Enum.IsDefined((KeyboardEffect)record[0]))
            return null;
        return ((KeyboardEffect)record[0], Math.Clamp((int)record[1], MinSpeed, MaxSpeed), Math.Clamp((int)record[2], 0, 100),
            record[4] == 2 ? KeyboardDirection.Left : KeyboardDirection.Right, new RgbColor(record[5], record[6], record[7]));
    }

    // --- backlight auto-off (APGeAction, hotkey function 0x84) ------------------------------

    public static uint BacklightTimeoutQuery(byte hotkey) => 0x01u | ((uint)hotkey << 8) | 0x80000u;

    /// <summary>The brightness goes out as the nearest of <see cref="BrightnessLevels"/> (the firmware turns any other value into 50 %).</summary>
    public static ulong BacklightTimeoutInput(byte hotkey, int brightnessPercent, int timeoutSeconds) =>
        0x02UL | ((ulong)hotkey << 8) | 0x80000UL | ((ulong)(byte)NearestLevel(brightnessPercent) << 32) | ((ulong)(byte)timeoutSeconds << 40);

    public static int NearestLevel(int percent) => BrightnessLevels.MinBy(level => Math.Abs(level - percent));

    public static int BacklightBrightnessValue(ulong output) => (int)((output >> 32) & 0xFF);

    public static int BacklightTimeoutValue(ulong output) => (int)((output >> 40) & 0xFF);

    /// <summary>The only auto-off delay NitroSense offers.</summary>
    public const int AutoOffSeconds = 30;

    // --- gaming profile settings (Windows key, LCD overdrive) ------------------------------

    public const uint ProfileQuery = 0;

    public static ulong WindowsKeyInput(bool enabled) => 0x02UL | ((enabled ? 1UL : 0UL) << 24);

    public static bool? WindowsKeyValue(ulong output) => ((output >> 24) & 0xFF) switch { 0 => false, 1 => true, _ => null };

    public static ulong LcdOverdriveInput(bool on) => 0x10UL | ((on ? 1UL : 0UL) << 48);

    public static bool LcdOverdriveValue(ulong output) => ((output >> 48) & 0xFF) == 1;

    /// <summary>The firmware answers 0 or 1 for panels that have overdrive and 0xFF for the others.</summary>
    public static bool LcdOverdriveSupported(ulong output) => ((output >> 48) & 0xFF) is 0 or 1;
}
