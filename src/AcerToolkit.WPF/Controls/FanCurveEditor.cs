using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using AcerToolkit.Lib.Settings;

namespace AcerToolkit.WPF.Controls;

/// <summary>
/// A fan curve: temperature (X) against boost over Auto (Y). Points are dragged with the mouse; each stays between its
/// neighbours, and boosts snap to the firmware's 10 % steps. Double-click adds a point (up to 12); double-click or
/// right-click on a point removes it (down to 2). A clicked point can be moved with the arrow keys and removed with Delete.
/// </summary>
public sealed class FanCurveEditor : FrameworkElement
{
    private const double MinTemperature = 30, MaxTemperature = 100;
    private const double PointRadius = 6;
    private const double Left = 44, Right = 14, Top = 12, Bottom = 30;

    /// <summary>Points a curve may have, as in OpenSense.</summary>
    public const int MinPoints = 2, MaxPoints = 12;

    private List<CurvePoint> _points = FanSettings.DefaultCurve();
    private int _selected = -1;
    private int _dragging = -1;
    private int _hover = -1;
    private double? _currentTemperature;
    private int? _currentBoost;

    public event EventHandler? CurveChanged;

    public Color AccentColor { get; set; } = Color.FromRgb(0xE8, 0x1F, 0x3A);

    public IReadOnlyList<CurvePoint> Points
    {
        get => _points;
        set
        {
            _points = [.. value.OrderBy(p => p.Temperature)];
            _selected = -1;
            InvalidateVisual();
        }
    }

    /// <summary>Marks where the fan is now on the curve.</summary>
    public void SetCurrent(double? temperature, int? boost)
    {
        _currentTemperature = temperature;
        _currentBoost = boost;
        InvalidateVisual();
    }

    public FanCurveEditor()
    {
        Focusable = true;
        Cursor = Cursors.Arrow;
        MinHeight = 220;
    }

    private Rect Plot => new(Left, Top, Math.Max(10, ActualWidth - Left - Right), Math.Max(10, ActualHeight - Top - Bottom));

    private Point ToScreen(double temperature, double boost)
    {
        var plot = Plot;
        return new Point(
            plot.Left + plot.Width * (temperature - MinTemperature) / (MaxTemperature - MinTemperature),
            plot.Bottom - plot.Height * boost / 100);
    }

    private (double Temperature, double Boost) FromScreen(Point p)
    {
        var plot = Plot;
        return (MinTemperature + (p.X - plot.Left) / plot.Width * (MaxTemperature - MinTemperature),
            (plot.Bottom - p.Y) / plot.Height * 100);
    }

    private int HitTest(Point p)
    {
        for (var i = 0; i < _points.Count; i++)
        {
            var s = ToScreen(_points[i].Temperature, _points[i].Boost);
            if ((s - p).Length <= PointRadius + 4)
                return i;
        }
        return -1;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        var position = e.GetPosition(this);
        var hit = HitTest(position);
        if (e.ClickCount == 2)
        {
            // Double-click: on a point removes it, anywhere else adds one there.
            if (hit >= 0)
                RemovePoint(hit);
            else
                AddPoint(position);
            e.Handled = true;
            return;
        }
        _selected = hit;
        _dragging = hit;
        if (_dragging >= 0)
        {
            CaptureMouse();
            e.Handled = true;
        }
        InvalidateVisual();
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        var hit = HitTest(e.GetPosition(this));
        if (hit >= 0)
        {
            RemovePoint(hit);
            e.Handled = true;
        }
    }

    /// <summary>Adds a point under the mouse, its boost kept between its neighbours' so the curve only goes up.</summary>
    private void AddPoint(Point position)
    {
        if (!IsEnabled || _points.Count >= MaxPoints)
            return;
        var (t, b) = FromScreen(position);
        var plot = Plot;
        if (position.X < plot.Left - PointRadius || position.X > plot.Right + PointRadius || position.Y < plot.Top - PointRadius || position.Y > plot.Bottom + PointRadius)
            return;
        var temperature = (int)Math.Round(Math.Clamp(t, MinTemperature, MaxTemperature));
        if (_points.Any(p => Math.Abs(p.Temperature - temperature) < 1))
            return;
        var below = _points.LastOrDefault(p => p.Temperature < temperature);
        var above = _points.FirstOrDefault(p => p.Temperature > temperature);
        var boost = (int)(Math.Round(Math.Clamp(b, 0, 100) / 10) * 10);
        boost = Math.Clamp(boost, below?.Boost ?? 0, above?.Boost ?? 100);
        var point = new CurvePoint(temperature, boost);
        _points = [.. _points.Append(point).OrderBy(p => p.Temperature)];
        _selected = _points.IndexOf(point);
        _hover = _selected;
        InvalidateVisual();
        CurveChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RemovePoint(int index)
    {
        if (!IsEnabled || index < 0 || index >= _points.Count || _points.Count <= MinPoints)
            return;
        _points.RemoveAt(index);
        _selected = -1;
        _hover = -1;
        _dragging = -1;
        Cursor = Cursors.Arrow;
        InvalidateVisual();
        CurveChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Delete removes the selected point; the arrow keys move it by a degree or a 10 % step.</summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (_selected < 0 || _selected >= _points.Count || !IsEnabled)
            return;
        var p = _points[_selected];
        switch (e.Key)
        {
            case Key.Delete or Key.Back:
                RemovePoint(_selected);
                e.Handled = true;
                return;
            case Key.Left or Key.Right:
            {
                var low = _selected > 0 ? _points[_selected - 1].Temperature + 1 : (int)MinTemperature;
                var high = _selected < _points.Count - 1 ? _points[_selected + 1].Temperature - 1 : (int)MaxTemperature;
                p = p with { Temperature = Math.Clamp(p.Temperature + (e.Key == Key.Left ? -1 : 1), low, high) };
                break;
            }
            case Key.Up or Key.Down:
            {
                var low = _selected > 0 ? _points[_selected - 1].Boost : 0;
                var high = _selected < _points.Count - 1 ? _points[_selected + 1].Boost : 100;
                p = p with { Boost = Math.Clamp(p.Boost + (e.Key == Key.Down ? -10 : 10), low, high) };
                break;
            }
            case Key.Escape:
                _selected = -1;
                InvalidateVisual();
                return;
            default:
                return;
        }
        e.Handled = true;
        if (p != _points[_selected])
        {
            _points[_selected] = p;
            InvalidateVisual();
            CurveChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var p = e.GetPosition(this);
        if (_dragging < 0)
        {
            var hover = HitTest(p);
            if (hover != _hover)
            {
                _hover = hover;
                Cursor = hover >= 0 ? Cursors.Hand : Cursors.Arrow;
                InvalidateVisual();
            }
            return;
        }

        var (t, b) = FromScreen(p);
        var lowT = _dragging > 0 ? _points[_dragging - 1].Temperature + 1 : MinTemperature;
        var highT = _dragging < _points.Count - 1 ? _points[_dragging + 1].Temperature - 1 : MaxTemperature;
        var temperature = (int)Math.Round(Math.Clamp(t, lowT, highT));
        var boost = (int)(Math.Round(Math.Clamp(b, 0, 100) / 10) * 10);
        // Curves only go up: a point's boost stays between its neighbours'.
        var lowB = _dragging > 0 ? _points[_dragging - 1].Boost : 0;
        var highB = _dragging < _points.Count - 1 ? _points[_dragging + 1].Boost : 100;
        boost = Math.Clamp(boost, lowB, highB);
        var updated = new CurvePoint(temperature, boost);
        if (updated != _points[_dragging])
        {
            _points[_dragging] = updated;
            InvalidateVisual();
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (_dragging < 0)
            return;
        _dragging = -1;
        ReleaseMouseCapture();
        CurveChanged?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        if (_hover >= 0)
        {
            _hover = -1;
            InvalidateVisual();
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (ActualWidth < 60 || ActualHeight < 60)
            return;
        var plot = Plot;
        var text = (TryFindResource("TextFillColorSecondaryBrush") as Brush) ?? Brushes.Gray;
        var gridPen = new Pen((TryFindResource("ControlStrokeColorDefaultBrush") as Brush) ?? Brushes.DimGray, 1);
        gridPen.Freeze();
        var typeface = new Typeface("Segoe UI");
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight));

        for (var boost = 0; boost <= 100; boost += 20)
        {
            var y = ToScreen(MinTemperature, boost).Y;
            dc.DrawLine(gridPen, new Point(plot.Left, y), new Point(plot.Right, y));
            var label = new FormattedText($"{boost}%", CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, 10, text, dpi);
            dc.DrawText(label, new Point(plot.Left - label.Width - 8, y - label.Height / 2));
        }
        for (var t = (int)MinTemperature; t <= MaxTemperature; t += 10)
        {
            var x = ToScreen(t, 0).X;
            dc.DrawLine(gridPen, new Point(x, plot.Top), new Point(x, plot.Bottom));
            var label = new FormattedText($"{t}°", CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, 10, text, dpi);
            dc.DrawText(label, new Point(x - label.Width / 2, plot.Bottom + 6));
        }

        var accent = new SolidColorBrush(AccentColor);
        accent.Freeze();
        var fill = new SolidColorBrush(Color.FromArgb(0x30, AccentColor.R, AccentColor.G, AccentColor.B));
        fill.Freeze();
        var linePen = new Pen(accent, 2) { LineJoin = PenLineJoin.Round };
        linePen.Freeze();

        if (_points.Count > 0)
        {
            var area = new StreamGeometry();
            using (var ctx = area.Open())
            {
                var first = ToScreen(MinTemperature, _points[0].Boost);
                ctx.BeginFigure(new Point(first.X, plot.Bottom), true, true);
                ctx.LineTo(first, false, false);
                foreach (var p in _points)
                    ctx.LineTo(ToScreen(p.Temperature, p.Boost), true, true);
                var last = ToScreen(MaxTemperature, _points[^1].Boost);
                ctx.LineTo(last, true, true);
                ctx.LineTo(new Point(last.X, plot.Bottom), false, false);
            }
            area.Freeze();
            dc.DrawGeometry(fill, null, area);

            var line = new StreamGeometry();
            using (var ctx = line.Open())
            {
                ctx.BeginFigure(ToScreen(MinTemperature, _points[0].Boost), false, false);
                foreach (var p in _points)
                    ctx.LineTo(ToScreen(p.Temperature, p.Boost), true, true);
                ctx.LineTo(ToScreen(MaxTemperature, _points[^1].Boost), true, true);
            }
            line.Freeze();
            dc.DrawGeometry(null, linePen, line);
        }

        var background = (TryFindResource("SolidBackgroundFillColorBaseBrush") as Brush) ?? Brushes.Black;
        for (var i = 0; i < _points.Count; i++)
        {
            var s = ToScreen(_points[i].Temperature, _points[i].Boost);
            var r = i == _hover || i == _dragging || i == _selected ? PointRadius + 2 : PointRadius;
            dc.DrawEllipse(i == _selected ? accent : background, linePen, s, r, r);
            if (i == _hover || i == _dragging || i == _selected)
            {
                var label = new FormattedText($"{_points[i].Temperature}° → {_points[i].Boost}%", CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight, typeface, 11, (TryFindResource("TextFillColorPrimaryBrush") as Brush) ?? Brushes.White, dpi);
                var lx = Math.Clamp(s.X - label.Width / 2, plot.Left, plot.Right - label.Width);
                dc.DrawText(label, new Point(lx, Math.Max(0, s.Y - 26)));
            }
        }

        if (_currentTemperature is { } ct && _currentBoost is { } cb)
        {
            var s = ToScreen(Math.Clamp(ct, MinTemperature, MaxTemperature), cb);
            var dash = new Pen(text, 1) { DashStyle = DashStyles.Dash };
            dash.Freeze();
            dc.DrawLine(dash, new Point(s.X, plot.Top), new Point(s.X, plot.Bottom));
            dc.DrawEllipse(accent, null, s, 4, 4);
        }
    }
}
