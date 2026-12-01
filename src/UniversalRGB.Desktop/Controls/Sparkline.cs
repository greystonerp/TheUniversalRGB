using System.Windows;
using System.Windows.Media;

namespace UniversalRGB.Desktop.Controls;

/// <summary>A small live graph: the newest value at the right edge, gaps where there was no reading.</summary>
public sealed class Sparkline : FrameworkElement
{
    public static readonly DependencyProperty ValuesProperty = DependencyProperty.Register(
        nameof(Values), typeof(IReadOnlyList<double?>), typeof(Sparkline), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(
        nameof(Maximum), typeof(double), typeof(Sparkline), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty CapacityProperty = DependencyProperty.Register(
        nameof(Capacity), typeof(int), typeof(Sparkline), new FrameworkPropertyMetadata(60, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty StrokeProperty = DependencyProperty.Register(
        nameof(Stroke), typeof(Brush), typeof(Sparkline), new FrameworkPropertyMetadata(Brushes.Cyan, FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<double?>? Values
    {
        get => (IReadOnlyList<double?>?)GetValue(ValuesProperty);
        set => SetValue(ValuesProperty, value);
    }

    /// <summary>Top of the graph; 0 scales to the largest value shown.</summary>
    public double Maximum
    {
        get => (double)GetValue(MaximumProperty);
        set => SetValue(MaximumProperty, value);
    }

    public int Capacity
    {
        get => (int)GetValue(CapacityProperty);
        set => SetValue(CapacityProperty, value);
    }

    public Brush Stroke
    {
        get => (Brush)GetValue(StrokeProperty);
        set => SetValue(StrokeProperty, value);
    }

    protected override void OnRender(DrawingContext dc)
    {
        var values = Values?.ToArray();
        var w = ActualWidth;
        var h = ActualHeight;
        if (values is null || values.Length < 2 || w <= 0 || h <= 0)
        {
            return;
        }

        var top = Maximum > 0 ? Maximum : Math.Max(1, values.Where(v => v.HasValue).Select(v => v!.Value).DefaultIfEmpty(0).Max() * 1.15);
        var step = w / Math.Max(1, Capacity - 1);
        var pen = new Pen(Stroke, 1.6) { LineJoin = PenLineJoin.Round };
        pen.Freeze();
        var fill = Stroke.CloneCurrentValue();
        fill.Opacity = 0.16;
        fill.Freeze();

        // One segment per run of readings without gaps.
        var segment = new List<Point>();
        for (var i = 0; i <= values.Length; i++)
        {
            if (i < values.Length && values[i] is { } v)
            {
                var x = w - ((values.Length - 1 - i) * step);
                var y = h - (Math.Clamp(v / top, 0, 1) * (h - 2)) - 1;
                segment.Add(new Point(x, y));
                continue;
            }

            Draw(dc, segment, pen, fill, h);
            segment.Clear();
        }
    }

    private static void Draw(DrawingContext dc, List<Point> points, Pen pen, Brush fill, double height)
    {
        if (points.Count < 2)
        {
            return;
        }

        var area = new StreamGeometry();
        using (var ctx = area.Open())
        {
            ctx.BeginFigure(new Point(points[0].X, height), isFilled: true, isClosed: true);
            ctx.PolyLineTo(points, isStroked: false, isSmoothJoin: false);
            ctx.LineTo(new Point(points[^1].X, height), isStroked: false, isSmoothJoin: false);
        }

        area.Freeze();
        dc.DrawGeometry(fill, null, area);

        var line = new StreamGeometry();
        using (var ctx = line.Open())
        {
            ctx.BeginFigure(points[0], isFilled: false, isClosed: false);
            ctx.PolyLineTo(points.Skip(1).ToList(), isStroked: true, isSmoothJoin: true);
        }

        line.Freeze();
        dc.DrawGeometry(null, pen, line);
    }
}
