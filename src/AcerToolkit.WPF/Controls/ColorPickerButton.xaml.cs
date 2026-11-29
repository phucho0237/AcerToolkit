using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using AcerToolkit.Lib.Hardware;

namespace AcerToolkit.WPF.Controls;

/// <summary>A colour swatch that opens a picker (square picker, a few presets, hex). Raises <see cref="ColorChanged"/> when the pick is done.</summary>
public partial class ColorPickerButton : UserControl
{
    private static readonly string[] PresetColors =
    [
        "#FF0000", "#FF2D55", "#FF6A00", "#FFD200", "#00FF44", "#00FFC8", "#00B4FF", "#0040FF", "#8A2BE2", "#FF00FF", "#FFFFFF",
    ];

    private Color _color = Colors.Red;
    private Color _opened;
    private bool _updating;

    public event EventHandler? ColorChanged;

    public ColorPickerButton()
    {
        InitializeComponent();
        foreach (var hex in PresetColors)
        {
            var color = (Color)ColorConverter.ConvertFromString(hex);
            var swatch = new Button
            {
                Width = 18, Height = 18, Margin = new Thickness(2), Padding = new Thickness(0), MinWidth = 0, MinHeight = 0,
                Background = new SolidColorBrush(color), BorderThickness = new Thickness(1), ToolTip = hex,
            };
            swatch.Click += (_, _) => SetColor(color, updatePicker: true);
            _presets.Children.Add(swatch);
        }
        SetColor(_color, updatePicker: true);
    }

    public Color Color
    {
        get => _color;
        set => SetColor(value, updatePicker: true);
    }

    public string Hex
    {
        get => $"#{_color.R:X2}{_color.G:X2}{_color.B:X2}";
        set
        {
            var rgb = RgbColor.FromHex(value);
            SetColor(Color.FromRgb(rgb.R, rgb.G, rgb.B), updatePicker: true);
        }
    }

    private void SetColor(Color color, bool updatePicker)
    {
        _updating = true;
        _color = Color.FromRgb(color.R, color.G, color.B);
        _swatch.Background = new SolidColorBrush(_color);
        if (updatePicker)
            _picker.SelectedColor = _color;
        _hex.Text = Hex;
        _updating = false;
    }

    private void Button_Click(object sender, RoutedEventArgs e)
    {
        _opened = _color;
        _popup.IsOpen = true;
    }

    private void Picker_ColorChanged(object sender, RoutedEventArgs e)
    {
        if (!_updating)
            SetColor(_picker.SelectedColor, updatePicker: false);
    }

    private void Hex_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
            ApplyHex();
    }

    private void Hex_LostFocus(object sender, RoutedEventArgs e) => ApplyHex();

    private void ApplyHex()
    {
        var text = _hex.Text.Trim();
        if (!text.StartsWith('#'))
            text = "#" + text;
        if (text.Length == 7 && uint.TryParse(text[1..], System.Globalization.NumberStyles.HexNumber, null, out _))
            Hex = text;
        else
            _hex.Text = Hex;
    }

    private void Ok_Click(object sender, RoutedEventArgs e) => _popup.IsOpen = false;

    private void Popup_Closed(object? sender, EventArgs e)
    {
        if (_color != _opened)
            ColorChanged?.Invoke(this, EventArgs.Empty);
    }
}
