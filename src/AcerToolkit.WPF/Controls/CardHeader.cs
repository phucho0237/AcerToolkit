using System.Windows;
using System.Windows.Controls;
using Wpf.Ui.Common;
using Wpf.Ui.Controls;

namespace AcerToolkit.WPF.Controls;

/// <summary>A card's title, subtitle and optional warning, as Legion Toolkit's cards show them.</summary>
public sealed class CardHeader : UserControl
{
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(nameof(Title), typeof(string), typeof(CardHeader),
        new PropertyMetadata("", (d, _) => ((CardHeader)d).Refresh()));

    public static readonly DependencyProperty SubtitleProperty = DependencyProperty.Register(nameof(Subtitle), typeof(string), typeof(CardHeader),
        new PropertyMetadata("", (d, _) => ((CardHeader)d).Refresh()));

    public static readonly DependencyProperty WarningProperty = DependencyProperty.Register(nameof(Warning), typeof(string), typeof(CardHeader),
        new PropertyMetadata("", (d, _) => ((CardHeader)d).Refresh()));

    private readonly System.Windows.Controls.TextBlock _title = new() { FontSize = 14, FontWeight = FontWeights.Medium, TextWrapping = TextWrapping.Wrap };
    private readonly System.Windows.Controls.TextBlock _subtitle = new() { FontSize = 12, Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap };
    private readonly System.Windows.Controls.TextBlock _warning = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel _warningRow = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };

    public CardHeader()
    {
        _title.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
        _subtitle.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        _warning.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "SystemFillColorCautionBrush");
        var icon = new SymbolIcon { Symbol = SymbolRegular.ErrorCircle24, FontSize = 12, Margin = new Thickness(0, 1, 4, 0) };
        icon.SetResourceReference(ForegroundProperty, "SystemFillColorCautionBrush");
        _warningRow.Children.Add(icon);
        _warningRow.Children.Add(_warning);

        var panel = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        panel.Children.Add(_title);
        panel.Children.Add(_subtitle);
        panel.Children.Add(_warningRow);
        Content = panel;
        Refresh();
    }

    public string Title
    {
        get => (string)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public string Subtitle
    {
        get => (string)GetValue(SubtitleProperty);
        set => SetValue(SubtitleProperty, value);
    }

    public string Warning
    {
        get => (string)GetValue(WarningProperty);
        set => SetValue(WarningProperty, value);
    }

    private void Refresh()
    {
        _title.Text = Title;
        _subtitle.Text = Subtitle;
        _subtitle.Visibility = string.IsNullOrWhiteSpace(Subtitle) ? Visibility.Collapsed : Visibility.Visible;
        _warning.Text = Warning;
        _warningRow.Visibility = string.IsNullOrWhiteSpace(Warning) ? Visibility.Collapsed : Visibility.Visible;
    }
}
