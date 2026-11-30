using System.Diagnostics;
using AcerToolkit.Lib.Features;
using AcerToolkit.Lib.Hardware;
using AcerToolkit.Lib.Settings;

namespace AcerToolkit.Lib.Platform;

/// <summary>
/// Sets the keyboard lighting when Windows starts, before anyone signs in. The keyboard comes up in the firmware's red
/// after a power-on, and Acer Toolkit itself only starts at sign-in. A SYSTEM task (see <see cref="Autostart"/>) runs
/// <c>AcerToolkit.exe --boot-lighting "&lt;settings.json&gt;"</c> at boot and on waking, which sends the active preset
/// from the user's settings and exits, so nothing stays in memory.
/// </summary>
public static class BootLighting
{
    public const string Argument = "--boot-lighting";

    /// <summary>How long to wait for WMI, which may still be starting this early.</summary>
    private static readonly TimeSpan FirmwareWait = TimeSpan.FromSeconds(60);

    /// <summary>
    /// The keyboard may put its own lighting back a few seconds after a power-on, as it does after sleep: it's read once a
    /// second for this long and the preset sent again if it changed.
    /// </summary>
    private static readonly TimeSpan Watch = TimeSpan.FromSeconds(12);

    private const int MaxResends = 3;

    /// <summary>The settings path after <see cref="Argument"/>, or null when the argument isn't there.</summary>
    public static string? SettingsPathFrom(string[] args)
    {
        var i = Array.FindIndex(args, a => a.Equals(Argument, StringComparison.OrdinalIgnoreCase));
        return i < 0 ? null : i + 1 < args.Length ? args[i + 1] : "";
    }

    /// <returns>The process exit code.</returns>
    public static int Run(string settingsPath)
    {
        var started = Stopwatch.StartNew();
        if (string.IsNullOrWhiteSpace(settingsPath) || !File.Exists(settingsPath))
            return 1;
        Log.UseDirectory(Path.GetDirectoryName(Path.GetFullPath(settingsPath))!);
        try
        {
            // Waking while signed in: the running app checks the keyboard itself.
            if (AppRunning())
                return 0;

            var keyboard = new SettingsStore(settingsPath).Settings.Keyboard;
            if (!keyboard.ApplyOnStartup)
                return 0;
            var wanted = Wanted(keyboard);

            using var transport = WaitForFirmware();
            if (transport is null)
            {
                Log.Write("Boot lighting: the Acer firmware didn't answer");
                return 1;
            }

            var controller = new KeyboardController(new AcerDevice(transport));
            var preset = keyboard.ActivePreset;
            Log.Write($"Boot lighting: sending {(preset >= 1 && preset <= keyboard.Presets.Count ? $"preset {preset}" : "backlight off")}, " +
                $"{started.Elapsed.TotalSeconds:0.0} s after starting");
            controller.Apply(wanted);

            var watch = Stopwatch.StartNew();
            var resends = 0;
            while (watch.Elapsed < Watch)
            {
                Thread.Sleep(1000);
                if (controller.Read() is not { } shown || KeyboardController.SameLighting(shown, wanted))
                    continue;
                if (++resends > MaxResends)
                {
                    Log.Write("Boot lighting: the keyboard keeps changing it back; leaving it to Acer Toolkit");
                    break;
                }
                Log.Write($"Boot lighting: the keyboard changed it back after {watch.Elapsed.TotalSeconds:0} s; sending it again");
                controller.Apply(wanted);
            }
            return 0;
        }
        catch (Exception ex)
        {
            Log.Write("Boot lighting failed", ex);
            return 1;
        }
    }

    /// <summary>The active preset, or the last one at brightness 0 for "Off", as the app sends it.</summary>
    private static KeyboardLighting Wanted(KeyboardSettings keyboard)
    {
        var presets = keyboard.Presets;
        var preset = keyboard.ActivePreset;
        if (preset >= 1 && preset <= presets.Count)
            return presets[preset - 1];
        var off = presets.Count > 0 ? presets[Math.Clamp(preset, 1, presets.Count) - 1].Clone() : new KeyboardLighting();
        off.Brightness = 0;
        return off;
    }

    /// <summary>
    /// A connection to the firmware once it answers with a keyboard backlight record; null after <see cref="FirmwareWait"/>.
    /// Only that one call, not the app's full probe, so the lighting goes out as early as possible.
    /// </summary>
    private static WmiTransport? WaitForFirmware()
    {
        var deadline = DateTime.UtcNow + FirmwareWait;
        while (true)
        {
            // A fresh connection each try: one that found nothing remembers that.
            var transport = new WmiTransport();
            try
            {
                var device = new AcerDevice(transport);
                if (device.IsPresent && device.GetKeyboardBacklight() is not null)
                    return transport;
            }
            catch (AcerWmiException)
            {
            }
            transport.Dispose();
            if (DateTime.UtcNow >= deadline)
                return null;
            Thread.Sleep(500);
        }
    }

    private static bool AppRunning()
    {
        using var self = Process.GetCurrentProcess();
        var others = Process.GetProcessesByName(self.ProcessName);
        try
        {
            return others.Any(p => p.Id != self.Id);
        }
        finally
        {
            foreach (var p in others)
                p.Dispose();
        }
    }
}
