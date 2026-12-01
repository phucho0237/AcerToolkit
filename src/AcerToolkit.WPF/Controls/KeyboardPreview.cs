using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using AcerToolkit.Lib.Hardware;
using AcerToolkit.Lib.Settings;

namespace AcerToolkit.WPF.Controls;

/// <summary>
/// Plays the lighting effect on the Keyboard page's four zone blocks, as the keyboard shows it: the effect changes each
/// zone's colour and brightness over time (Wave and Shifting travel in the chosen direction). The firmware doesn't report
/// its animation, so this is a simulation of it, not a copy of the keyboard.
/// </summary>
public sealed class KeyboardPreview
{
    /// <summary>A zone that is dark, or the whole keyboard when the backlight is off.</summary>
    private const double DarkOpacity = 0.08;

    private readonly FrameworkElement _host;
    private readonly Border[] _zones;
    private readonly SolidColorBrush[] _fills;
    private readonly DropShadowEffect[] _glows;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private bool _running;
    private KeyboardEffect _effect = KeyboardEffect.Static;
    private int _speed = 5, _brightness = 100;
    private KeyboardDirection _direction = KeyboardDirection.Right;
    private Color _color = Colors.White;
    private Color[] _zoneColors = [Colors.White, Colors.White, Colors.White, Colors.White];
    private bool _off;

    /// <param name="host">The element holding the zones: the animation runs while it's loaded and visible.</param>
    /// <param name="zones">The four zone blocks, left to right.</param>
    public KeyboardPreview(FrameworkElement host, params Border[] zones)
    {
        _host = host;
        _zones = zones;
        _fills = [.. zones.Select(_ => new SolidColorBrush(Colors.White))];
        _glows = [.. zones.Select(_ => new DropShadowEffect { BlurRadius = 22, ShadowDepth = 0, Opacity = 0.8 })];
        for (var i = 0; i < zones.Length; i++)
        {
            zones[i].Background = _fills[i];
            zones[i].Effect = _glows[i];
        }
        host.IsVisibleChanged += (_, _) => UpdateTimer();
        host.Loaded += (_, _) => UpdateTimer();
        host.Unloaded += (_, _) => UpdateTimer();
    }

    /// <summary>Seconds into the animation; set to draw one moment (the self-test does), null to follow the clock.</summary>
    public double? Time { get; set; }

    public void Show(KeyboardLighting lighting, bool off)
    {
        _effect = lighting.Effect;
        _speed = Math.Clamp(lighting.Speed, KeyboardProtocol.MinSpeed, KeyboardProtocol.MaxSpeed);
        _brightness = Math.Clamp(lighting.Brightness, 0, 100);
        _direction = lighting.Direction;
        _color = ToColor(lighting.Color);
        _zoneColors = [.. Enumerable.Range(0, KeyboardProtocol.Zones)
            .Select(i => ToColor(i < lighting.ZoneColors.Length ? lighting.ZoneColors[i] : lighting.Color))];
        _off = off || _brightness == 0;
        UpdateTimer();
        Draw();
    }

    private bool Animated => !_off && _effect != KeyboardEffect.Static;

    /// <summary>
    /// Draws on every frame WPF renders (in step with the screen) while an animated effect is shown. The handler is a static
    /// event's, so it is always removed when the page goes, or the page would never be freed.
    /// </summary>
    private void UpdateTimer()
    {
        var run = Animated && _host.IsVisible && _host.IsLoaded && Time is null;
        if (run == _running)
            return;
        _running = run;
        if (run)
            CompositionTarget.Rendering += OnRendering;
        else
            CompositionTarget.Rendering -= OnRendering;
    }

    private void OnRendering(object? sender, EventArgs e) => Draw();

    /// <summary>Colours the blocks for the current moment: a lit zone at the brightness's opacity and glowing, as before.</summary>
    private void Draw()
    {
        var t = Time ?? _clock.Elapsed.TotalSeconds;
        var lit = 0.35 + 0.65 * _brightness / 100.0;
        for (var z = 0; z < _zones.Length && z < KeyboardProtocol.Zones; z++)
        {
            var (color, level) = Zone(z, _off ? 0 : t);
            if (_off)
                level = 0;
            _fills[z].Color = color;
            _glows[z].Color = color;
            _glows[z].Opacity = 0.8 * level;
            _zones[z].Opacity = DarkOpacity + (lit - DarkOpacity) * level;
        }
    }

    /// <summary>Zone <paramref name="zone"/>'s colour and brightness (0-1) at <paramref name="t"/> seconds.</summary>
    private (Color Color, double Level) Zone(int zone, double t)
    {
        // Speed 1 takes about 7 s a cycle, speed 9 about 1.4 s.
        var period = 7.0 - (_speed - 1) * 0.7;
        var phase = t / period;
        // Left to right: zone 1 leads. Right to left: zone 4 leads.
        var position = _direction == KeyboardDirection.Left ? KeyboardProtocol.Zones - 1 - zone : zone;
        switch (_effect)
        {
            case KeyboardEffect.Static:
                return (_zoneColors[zone], 1);
            case KeyboardEffect.Breathing:
                return (_color, Breath(phase));
            case KeyboardEffect.Neon:
                return (Hue(phase), 1);
            case KeyboardEffect.Wave:
                return (Hue(phase - position * 0.25), 1);
            case KeyboardEffect.Shifting:
            {
                // A band of light that crosses the keyboard and comes back in from the start, with soft edges.
                var head = Frac(phase) * (KeyboardProtocol.Zones + 2) - 1;
                return (_color, Ease(1 - Math.Abs(head - position) / 1.4));
            }
            case KeyboardEffect.Zoom:
            {
                // Lights from the middle of the keyboard out to its ends.
                var fromMiddle = zone is 1 or 2 ? 0 : 1;
                return (_color, Breath(phase - fromMiddle * 0.2));
            }
            case KeyboardEffect.Meteor:
            {
                // A bright head that lights each zone quickly, then a tail that fades out slowly, from left to right.
                var head = Frac(phase) * (KeyboardProtocol.Zones + 3) - 0.5;
                var behind = head - zone;
                return (_color, behind < 0 ? Ease(1 + behind / 0.5) : behind < 0.4 ? 1 : Math.Exp(-(behind - 0.4) * 1.3));
            }
            case KeyboardEffect.Twinkling:
            {
                // Each zone flashes at its own moments and fades out.
                var slot = t / (period * 0.6) + zone * 0.37;
                var n = (int)Math.Floor(slot);
                var lit = Random(n, zone) < 0.55;
                return (_color, lit ? Breath(Frac(slot)) : 0);
            }
            default:
                return (_color, 1);
        }
    }

    private static double Frac(double x) => x - Math.Floor(x);

    /// <summary>0-1 with soft ends (smoothstep): light that eases in and out instead of starting and stopping sharply.</summary>
    private static double Ease(double x)
    {
        x = Math.Clamp(x, 0, 1);
        return x * x * (3 - 2 * x);
    }

    /// <summary>0 → 1 → 0 over one cycle, smoothly.</summary>
    private static double Breath(double phase) => 0.5 - 0.5 * Math.Cos(2 * Math.PI * Frac(phase));

    private static double Random(int n, int zone)
    {
        var h = unchecked((uint)(n * 374761393 + zone * 668265263));
        h = unchecked((h ^ (h >> 13)) * 1274126177);
        return (h ^ (h >> 16)) / (double)uint.MaxValue;
    }

    private static Color Hue(double phase)
    {
        var h = Frac(phase) * 6;
        var x = 1 - Math.Abs(h % 2 - 1);
        var (r, g, b) = (int)h switch
        {
            0 => (1.0, x, 0.0),
            1 => (x, 1.0, 0.0),
            2 => (0.0, 1.0, x),
            3 => (0.0, x, 1.0),
            4 => (x, 0.0, 1.0),
            _ => (1.0, 0.0, x),
        };
        return Color.FromRgb((byte)(r * 255), (byte)(g * 255), (byte)(b * 255));
    }

    private static Color ToColor(string? hex)
    {
        var c = RgbColor.FromHex(hex);
        return Color.FromRgb(c.R, c.G, c.B);
    }
}
