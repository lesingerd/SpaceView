using System.Windows;
using System.Windows.Media;
using SpaceView.Core;
using SpaceView.Models;

namespace SpaceView;

/// <summary>A small graph of used space over the last hour. X is real time, so gaps stay proportional.</summary>
public sealed class TrendSparkline : FrameworkElement
{
    /// <summary>The Y axis never spans less than this, so trivial noise looks flat.</summary>
    private const double MinSpanBytes = 256.0 * 1024 * 1024;

    public static readonly DependencyProperty PointsProperty = DependencyProperty.Register(
        nameof(Points), typeof(IReadOnlyList<UsedPoint>), typeof(TrendSparkline),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>Oldest first.</summary>
    public IReadOnlyList<UsedPoint>? Points
    {
        get => (IReadOnlyList<UsedPoint>?)GetValue(PointsProperty);
        set => SetValue(PointsProperty, value);
    }

    protected override void OnRender(DrawingContext dc)
    {
        double width = ActualWidth, height = ActualHeight;
        if (width <= 2 || height <= 3)
            return;

        dc.DrawRectangle(System.Windows.Media.Brushes.Transparent, null, new Rect(0, 0, width, height)); // for the tooltip
        dc.DrawLine(UsageBrushes.SparklineAxisPen, new System.Windows.Point(0, height - 0.5), new System.Windows.Point(width, height - 0.5));

        IReadOnlyList<UsedPoint>? points = Points;
        if (points == null || points.Count < 2)
            return;

        long min = long.MaxValue, max = long.MinValue;
        foreach (UsedPoint p in points)
        {
            min = Math.Min(min, p.UsedBytes);
            max = Math.Max(max, p.UsedBytes);
        }
        double span = Math.Max(MinSpanBytes, (double)max - min);
        double low = ((double)min + max) / 2 - span / 2;
        double hour = FreeSpaceHistory.LongWindow.TotalMilliseconds;

        System.Windows.Point At(UsedPoint p) => new(
            1 + (1 - Math.Clamp(p.AgeMs / hour, 0, 1)) * (width - 2),
            height - 2 - (p.UsedBytes - low) / span * (height - 3.5));

        var geometry = new StreamGeometry();
        using (StreamGeometryContext context = geometry.Open())
        {
            context.BeginFigure(At(points[0]), isFilled: false, isClosed: false);
            for (int i = 1; i < points.Count; i++)
                context.LineTo(At(points[i]), isStroked: true, isSmoothJoin: true);
        }
        geometry.Freeze();
        dc.DrawGeometry(null, UsageBrushes.SparklinePen, geometry);
    }
}
