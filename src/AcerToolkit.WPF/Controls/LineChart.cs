using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace AcerToolkit.WPF.Controls;

/// <summary>A series for <see cref="LineChart"/>: its values (oldest first; null = gap), name and colour.</summary>
public sealed record ChartSeries(string Name, Color Color, IReadOnlyList<double?> Values);

/// <summary>A light line chart of the last few minutes of readings, drawn directly (no chart library).</summary>
public sealed class LineChart : FrameworkElement
{
    private IReadOnlyList<ChartSeries> _series = [];

    public double Minimum { get; set; }
    public double Maximum { get; set; } = 100;

    /// <summary>How many samples the X axis spans.</summary>
    public int Capacity { get; set; } = 300;

    public string Unit { get; set; } = "";

    public void SetSeries(IReadOnlyList<ChartSeries> series)
    {
        _series = series;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth;
        var h = ActualHeight;
        if (w < 40 || h < 30)
            return;

        var text = (TryFindResource("TextFillColorSecondaryBrush") as Brush) ?? Brushes.Gray;
        var grid = new Pen((TryFindResource("ControlStrokeColorDefaultBrush") as Brush) ?? Brushes.DimGray, 1);
        grid.Freeze();
        var typeface = new Typeface("Segoe UI");
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        const double left = 36, bottom = 4, top = 4;
        var plotW = w - left - 4;
        var plotH = h - top - bottom;
        var range = Math.Max(1, Maximum - Minimum);

        // Horizontal grid lines with labels.
        for (var i = 0; i <= 4; i++)
        {
            var value = Minimum + range * i / 4;
            var y = top + plotH - plotH * i / 4;
            dc.DrawLine(grid, new Point(left, y), new Point(w - 4, y));
            var label = new FormattedText($"{value:0}{Unit}", CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, 10, text, dpi);
            dc.DrawText(label, new Point(left - label.Width - 6, y - label.Height / 2));
        }

        foreach (var series in _series)
        {
            var values = series.Values;
            if (values.Count < 2)
                continue;
            var pen = new Pen(new SolidColorBrush(series.Color), 1.6) { LineJoin = PenLineJoin.Round };
            pen.Freeze();
            var geometry = new StreamGeometry();
            using (var ctx = geometry.Open())
            {
                var started = false;
                var offset = Capacity - values.Count;
                for (var i = 0; i < values.Count; i++)
                {
                    if (values[i] is not { } v)
                    {
                        started = false;
                        continue;
                    }
                    var x = left + plotW * (offset + i) / Math.Max(1, Capacity - 1);
                    var y = top + plotH - plotH * (Math.Clamp(v, Minimum, Maximum) - Minimum) / range;
                    if (!started)
                    {
                        ctx.BeginFigure(new Point(x, y), false, false);
                        started = true;
                    }
                    else
                    {
                        ctx.LineTo(new Point(x, y), true, true);
                    }
                }
            }
            geometry.Freeze();
            dc.DrawGeometry(null, pen, geometry);
        }
    }
}
