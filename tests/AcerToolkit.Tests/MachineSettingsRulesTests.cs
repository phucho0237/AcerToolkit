using AcerToolkit.Lib.Hardware;
using AcerToolkit.Lib.Monitoring;
using AcerToolkit.Lib.Settings;

namespace AcerToolkit.Tests;

public sealed class MachineSettingsRulesTests
{
    private static readonly string White = RgbColor.White.ToHex();

    [Fact]
    public void Fan_values_are_clamped_to_the_pages_ranges()
    {
        var settings = new MachineSettings
        {
            Fans = new FanSettings
            {
                Mode = (FanMode)99,
                CpuBoost = 150,
                GpuBoost = -5,
                AntiThrottleCpuTemperature = 200,
                AntiThrottleGpuTemperature = 10,
            },
        };
        settings.Normalize();

        Assert.Equal(FanMode.Auto, settings.Fans.Mode);
        Assert.Equal(100, settings.Fans.CpuBoost);
        Assert.Equal(0, settings.Fans.GpuBoost);
        Assert.Equal(98, settings.Fans.AntiThrottleCpuTemperature);
        Assert.Equal(65, settings.Fans.AntiThrottleGpuTemperature);
    }

    [Fact]
    public void Curves_are_clamped_sorted_and_cut_to_12_points()
    {
        var settings = new MachineSettings
        {
            Fans = new FanSettings
            {
                CpuCurve = [new(120, 150), null!, new(10, -5)],
                GpuCurve = [.. Enumerable.Range(0, 20).Select(i => new CurvePoint(80 - i, i))],
            },
        };
        settings.Normalize();

        Assert.Equal([new(30, 0), new(100, 100)], settings.Fans.CpuCurve);
        Assert.Equal(FanSettings.MaxPoints, settings.Fans.GpuCurve.Count);
        Assert.Equal(61, settings.Fans.GpuCurve[0].Temperature);
        Assert.True(settings.Fans.GpuCurve.Zip(settings.Fans.GpuCurve.Skip(1)).All(p => p.First.Temperature <= p.Second.Temperature));
    }

    [Fact]
    public void A_curve_of_fewer_than_2_points_is_the_default_one()
    {
        var settings = new MachineSettings { Fans = new FanSettings { CpuCurve = [new(50, 50)], GpuCurve = null! } };
        settings.Normalize();

        Assert.Equal(FanSettings.DefaultCurve(), settings.Fans.CpuCurve);
        Assert.Equal(FanSettings.DefaultCurve(), settings.Fans.GpuCurve);
    }

    [Fact]
    public void Missing_parts_get_their_defaults_and_unknown_modes_are_dropped()
    {
        var settings = new MachineSettings
        {
            PowerMode = (OperatingMode)2,
            PowerPlanForMode = new() { [OperatingMode.Turbo] = Guid.NewGuid(), [(OperatingMode)7] = Guid.NewGuid() },
            Fans = null!,
            Keyboard = null!,
            GpuOverclock = new GpuOverclockSettings { Modes = new() { [OperatingMode.Balanced] = null!, [(OperatingMode)9] = ClockOffsets.None } },
            ModeKeyCycle = [OperatingMode.Turbo, (OperatingMode)3, OperatingMode.Turbo, OperatingMode.Quiet],
            Automation = null!,
        };
        settings.Normalize();

        Assert.Null(settings.PowerMode);
        Assert.Equal([OperatingMode.Turbo], settings.PowerPlanForMode.Keys);
        Assert.NotNull(settings.Fans);
        Assert.Equal(KeyboardSettings.PresetCount, settings.Keyboard.Presets.Count);
        Assert.Empty(settings.GpuOverclock.Modes);
        Assert.Equal([OperatingMode.Turbo, OperatingMode.Quiet], settings.ModeKeyCycle);
        Assert.Empty(settings.Automation);
    }

    [Fact]
    public void Keyboard_presets_are_made_whole()
    {
        var settings = new MachineSettings
        {
            Keyboard = new KeyboardSettings
            {
                Presets = [null!, new KeyboardLighting { Speed = 20, Brightness = -1, Color = "red", ZoneColors = ["#00ff00"] }],
                ActivePreset = 9,
            },
        };
        settings.Normalize();

        var presets = settings.Keyboard.Presets;
        Assert.Equal(KeyboardSettings.PresetCount, presets.Count);
        Assert.All(presets, Assert.NotNull);
        Assert.Equal(9, presets[1].Speed);
        Assert.Equal(0, presets[1].Brightness);
        Assert.Equal(White, presets[1].Color);
        Assert.Equal(["#00ff00", White, White, White], presets[1].ZoneColors);
        Assert.Equal(KeyboardSettings.PresetCount, settings.Keyboard.ActivePreset);
    }

    [Fact]
    public void An_old_file_without_a_rule_list_loads()
    {
        // A version 1 file with "Automation": null, or with null rules, made LoadFixes throw, and the service didn't start.
        foreach (var rules in new List<AutomationRule>?[] { null, [null!, new AutomationRule { Trigger = AutomationTrigger.AcDisconnected, RefreshRate = 60 }] })
        {
            var settings = new MachineSettings { SettingsVersion = 1, Automation = rules! };

            Assert.True(MachineSettings.LoadFixes(settings));

            Assert.Equal(MachineSettings.CurrentVersion, settings.SettingsVersion);
            Assert.All(settings.Automation, Assert.NotNull);
            Assert.Equal(rules is null ? 0 : 1, settings.Automation.Count);
        }
    }

    [Fact]
    public void Rules_are_limited_and_their_values_checked()
    {
        var settings = new MachineSettings
        {
            Automation =
            [
                null!,
                new AutomationRule { Trigger = (AutomationTrigger)42 },
                new AutomationRule
                {
                    Trigger = AutomationTrigger.AppStarted,
                    Name = new string('n', 300),
                    Processes = [" ", .. Enumerable.Range(0, 60).Select(i => $"game{i}.exe")],
                    PowerMode = (OperatingMode)3,
                    FanMode = (FanMode)9,
                    KeyboardPreset = KeyboardSettings.PresetCount + 1,
                    RefreshRate = 1001,
                },
                new AutomationRule { Trigger = AutomationTrigger.Resume, KeyboardPreset = 0, RefreshRate = AutomationRule.LowestRefreshRate },
                .. Enumerable.Range(0, 150).Select(_ => new AutomationRule { Trigger = AutomationTrigger.Startup }),
            ],
        };
        settings.Normalize();

        Assert.Equal(MachineSettings.MaxRules, settings.Automation.Count);
        var app = settings.Automation[0];
        Assert.Equal(AutomationTrigger.AppStarted, app.Trigger);
        Assert.Equal(260, app.Name.Length);
        Assert.Equal(MachineSettings.MaxProcesses, app.Processes.Count);
        Assert.DoesNotContain(" ", app.Processes);
        Assert.Null(app.PowerMode);
        Assert.Null(app.FanMode);
        Assert.Null(app.KeyboardPreset);
        Assert.Null(app.RefreshRate);

        var resume = settings.Automation[1];
        Assert.Equal(0, resume.KeyboardPreset);
        Assert.Equal(AutomationRule.LowestRefreshRate, resume.RefreshRate);
    }
}
