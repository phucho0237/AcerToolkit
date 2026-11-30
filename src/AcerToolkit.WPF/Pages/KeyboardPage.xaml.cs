using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using AcerToolkit.Lib;
using AcerToolkit.Lib.Hardware;
using AcerToolkit.Lib.Settings;
using AcerToolkit.WPF.Controls;
using AcerToolkit.WPF.Services;
using AcerToolkit.WPF.Windows;
using Wpf.Ui.Common;
using Wpf.Ui.Controls;
using Button = Wpf.Ui.Controls.Button;

namespace AcerToolkit.WPF.Pages;

public partial class KeyboardPage : UiPage
{
    private readonly ToolkitClient _controller = AppServices.Controller;
    private readonly DispatcherTimer _applyTimer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private readonly List<Button> _presetButtonList = [];
    private bool _loading = true;

    public KeyboardPage()
    {
        InitializeComponent();
        var caps = _controller.Capabilities;
        _unsupported.IsOpen = !caps.RgbKeyboard;
        _lightingPanel.Visibility = caps.RgbKeyboard ? Visibility.Visible : Visibility.Collapsed;
        _applyOnStartupCard.Visibility = caps.RgbKeyboard ? Visibility.Visible : Visibility.Collapsed;
        _autoOffCard.Visibility = caps.BacklightAutoOff ? Visibility.Visible : Visibility.Collapsed;
        _winKeyCard.Visibility = caps.WindowsKeyLock ? Visibility.Visible : Visibility.Collapsed;
        GroupVisibility.Update(_root);

        foreach (var effect in KeyboardProtocol.Effects)
            _effect.Items.Add(new ComboBoxItem { Content = effect.ToString(), Tag = effect });
        _direction.Items.Add(new ComboBoxItem { Content = "Left to right", Tag = KeyboardDirection.Right });
        _direction.Items.Add(new ComboBoxItem { Content = "Right to left", Tag = KeyboardDirection.Left });

        for (var i = 0; i <= Keyboard.Presets.Count; i++)
        {
            var preset = i;
            var button = new Button
            {
                Content = i == 0 ? "Off" : $"Preset {i}",
                Height = 36,
                Margin = new Thickness(0, 0, i == Keyboard.Presets.Count ? 0 : 8, 0),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Icon = i == 0 ? SymbolRegular.LightbulbFilament24 : SymbolRegular.Empty,
            };
            button.Click += async (_, _) => await SelectPresetAsync(preset);
            _presetButtonList.Add(button);
            _presetButtons.Children.Add(button);
        }

        _applyTimer.Tick += async (_, _) =>
        {
            _applyTimer.Stop();
            await ApplyCurrentAsync();
        };

        Loaded += async (_, _) =>
        {
            _controller.StateChanged += OnStateChanged;
            LoadPreset();
            await LoadTogglesAsync();
        };
        Unloaded += (_, _) => _controller.StateChanged -= OnStateChanged;
    }

    private static KeyboardSettings Keyboard => AppServices.Controller.Settings.Keyboard;

    /// <summary>The preset being edited: the active one, or preset 1 while the backlight is off.</summary>
    private int EditedPreset => Keyboard.ActivePreset is >= 1 and var p && p <= Keyboard.Presets.Count ? p : 1;

    private KeyboardLighting Edited => Keyboard.Presets[EditedPreset - 1];

    private void OnStateChanged() => Dispatcher.BeginInvoke(LoadPreset);

    private void LoadPreset()
    {
        _loading = true;
        var lighting = Edited;
        _effect.SelectedItem = _effect.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (KeyboardEffect)i.Tag == lighting.Effect);
        _direction.SelectedItem = _direction.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (KeyboardDirection)i.Tag == lighting.Direction);
        _brightness.Value = lighting.Brightness;
        _speed.Value = lighting.Speed;
        _color.Hex = lighting.Color;
        var zones = new[] { _zone1, _zone2, _zone3, _zone4 };
        for (var i = 0; i < zones.Length; i++)
            zones[i].Hex = i < lighting.ZoneColors.Length ? lighting.ZoneColors[i] : lighting.Color;
        for (var i = 0; i < _presetButtonList.Count; i++)
            _presetButtonList[i].Appearance = i == Keyboard.ActivePreset ? ControlAppearance.Primary : ControlAppearance.Secondary;
        UpdateVisibility();
        UpdatePreview();
        _loading = false;
    }

    private async Task LoadTogglesAsync()
    {
        var caps = _controller.Capabilities;
        _applyOnStartup.IsChecked = Keyboard.ApplyOnStartup;
        if (caps.BacklightAutoOff)
            _autoOff.IsChecked = await _controller.GetBacklightAutoOffAsync() == true;
        if (caps.WindowsKeyLock)
            _winKeyLock.IsChecked = (await _controller.GetProfileAsync()).WinKeyEnabled == false;
    }

    private void UpdateVisibility()
    {
        var effect = Edited.Effect;
        _speedCard.Visibility = KeyboardProtocol.UsesSpeed(effect) ? Visibility.Visible : Visibility.Collapsed;
        _directionCard.Visibility = KeyboardProtocol.UsesDirection(effect) ? Visibility.Visible : Visibility.Collapsed;
        _colorCard.Visibility = KeyboardProtocol.UsesColor(effect) ? Visibility.Visible : Visibility.Collapsed;
        _zoneCards.Visibility = effect == KeyboardEffect.Static ? Visibility.Visible : Visibility.Collapsed;
        _brightnessText.Text = $"{_brightness.Value:0}%";
        _speedText.Text = $"{_speed.Value:0}";
    }

    private void UpdatePreview()
    {
        var lighting = Edited;
        var off = Keyboard.ActivePreset == 0 || lighting.Brightness == 0;
        var opacity = off ? 0.08 : 0.35 + 0.65 * lighting.Brightness / 100.0;
        var previews = new[] { _zone1Preview, _zone2Preview, _zone3Preview, _zone4Preview };
        Brush[] brushes = lighting.Effect switch
        {
            KeyboardEffect.Static => [.. lighting.ZoneColors.Take(4).Select(Brush)],
            KeyboardEffect.Neon or KeyboardEffect.Wave => [Brush("#FF0040"), Brush("#FFD000"), Brush("#00FF80"), Brush("#0080FF")],
            _ => [.. Enumerable.Repeat(Brush(lighting.Color), 4)],
        };
        for (var i = 0; i < previews.Length; i++)
        {
            previews[i].Background = i < brushes.Length ? brushes[i] : Brushes.Transparent;
            previews[i].Opacity = opacity;
            previews[i].Effect = off ? null : new System.Windows.Media.Effects.DropShadowEffect
            {
                Color = (brushes[i] as SolidColorBrush)?.Color ?? Colors.White, BlurRadius = 22, ShadowDepth = 0, Opacity = 0.8,
            };
        }
        _previewEffect.Text = off ? "Off" : lighting.Effect == KeyboardEffect.Static ? "" : lighting.Effect.ToString();

        // A gentle pulse hints at the animated effects.
        var animated = !off && lighting.Effect != KeyboardEffect.Static;
        _zonesPreview.BeginAnimation(OpacityProperty, animated
            ? new DoubleAnimation(1, 0.55, TimeSpan.FromSeconds(1.2 - lighting.Speed * 0.1)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever }
            : null);
        if (!animated)
            _zonesPreview.Opacity = 1;

        static SolidColorBrush Brush(string hex)
        {
            var c = RgbColor.FromHex(hex);
            return new SolidColorBrush(Color.FromRgb(c.R, c.G, c.B));
        }
    }

    private async Task SelectPresetAsync(int preset)
    {
        _applyTimer.Stop();
        await _controller.ApplyKeyboardPresetAsync(preset, notify: false);
        LoadPreset();
    }

    /// <summary>A change to the edited preset: save it, show it, send it shortly (debounced).</summary>
    private void Changed()
    {
        if (_loading)
            return;
        if (Keyboard.ActivePreset == 0)
            Keyboard.ActivePreset = EditedPreset;
        for (var i = 0; i < _presetButtonList.Count; i++)
            _presetButtonList[i].Appearance = i == Keyboard.ActivePreset ? ControlAppearance.Primary : ControlAppearance.Secondary;
        UpdateVisibility();
        UpdatePreview();
        _applyTimer.Stop();
        _applyTimer.Start();
    }

    /// <summary>The edited preset goes to the service, which keeps it, and is shown on the keyboard.</summary>
    private async Task ApplyCurrentAsync()
    {
        await _controller.SaveSettingsAsync();
        if (!await _controller.PreviewLightingAsync(Edited))
            MainWindow.Toast("Keyboard", "The firmware refused the lighting.", error: true);
    }

    private void Effect_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _effect.SelectedItem is not ComboBoxItem { Tag: KeyboardEffect effect })
            return;
        Edited.Effect = effect;
        Changed();
    }

    private void Direction_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _direction.SelectedItem is not ComboBoxItem { Tag: KeyboardDirection direction })
            return;
        Edited.Direction = direction;
        Changed();
    }

    private void Slider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_brightnessText is null || _speedText is null)
            return;
        _brightnessText.Text = $"{_brightness.Value:0}%";
        _speedText.Text = $"{_speed.Value:0}";
        if (_loading)
            return;
        Edited.Brightness = (int)_brightness.Value;
        Edited.Speed = (int)_speed.Value;
        Changed();
    }

    private void Color_Changed(object? sender, EventArgs e)
    {
        Edited.Color = _color.Hex;
        Changed();
    }

    private void Zone_Changed(object? sender, EventArgs e)
    {
        Edited.ZoneColors = [_zone1.Hex, _zone2.Hex, _zone3.Hex, _zone4.Hex];
        Changed();
    }

    private void SyncZones_Click(object sender, RoutedEventArgs e)
    {
        var hex = _zone1.Hex;
        _loading = true;
        _zone2.Hex = _zone3.Hex = _zone4.Hex = hex;
        _loading = false;
        Edited.ZoneColors = [hex, hex, hex, hex];
        Changed();
    }

    private async void ReadFromKeyboard_Click(object sender, RoutedEventArgs e)
    {
        if (await _controller.ReadLightingAsync() is not { } read)
        {
            MainWindow.Toast("Keyboard", "The firmware didn't answer.", error: true);
            return;
        }
        var index = EditedPreset - 1;
        Keyboard.Presets[index] = read;
        Keyboard.ActivePreset = index + 1;
        await _controller.SaveSettingsAsync();
        LoadPreset();
        MainWindow.Toast("Keyboard", $"Preset {index + 1} now holds what the keyboard shows.");
    }

    private async void ApplyOnStartup_Click(object sender, RoutedEventArgs e) =>
        await _controller.UpdateSettings(s => s.Keyboard.ApplyOnStartup = _applyOnStartup.IsChecked == true);

    private async void AutoOff_Click(object sender, RoutedEventArgs e) => await _controller.SetBacklightAutoOffAsync(_autoOff.IsChecked == true);

    private async void WinKeyLock_Click(object sender, RoutedEventArgs e) => await _controller.SetWindowsKeyEnabledAsync(_winKeyLock.IsChecked != true);
}
