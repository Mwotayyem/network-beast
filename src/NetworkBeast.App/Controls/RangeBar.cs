using System.Windows;
using System.Windows.Media;
using NetworkBeast.App.Services;

namespace NetworkBeast.App.Controls;

public sealed record RangeSegment(double From, double To, string BrushKey);

/// <summary>Quality bands as a horizontal bar with the current value marked. Always left-to-right (numbers).</summary>
public sealed class RangeBar : FrameworkElement
{
    public static readonly DependencyProperty SegmentsProperty = DependencyProperty.Register(nameof(Segments), typeof(IReadOnlyList<RangeSegment>), typeof(RangeBar),
        new FrameworkPropertyMetadata(Array.Empty<RangeSegment>(), FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty MarkerProperty = DependencyProperty.Register(nameof(Marker), typeof(double?), typeof(RangeBar),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<RangeSegment> Segments { get => (IReadOnlyList<RangeSegment>)GetValue(SegmentsProperty); set => SetValue(SegmentsProperty, value); }
    public double? Marker { get => (double?)GetValue(MarkerProperty); set => SetValue(MarkerProperty, value); }

    public RangeBar()
    {
        Height = 14;
        FlowDirection = FlowDirection.LeftToRight;
        ThemeService.ThemeChanged += InvalidateVisual;
    }

    protected override void OnRender(DrawingContext dc)
    {
        var segs = Segments;
        if (segs is null || segs.Count == 0 || ActualWidth < 20) return;
        double min = segs[0].From, max = segs[^1].To;
        if (max <= min) return;
        double w = ActualWidth, barY = 2, barH = 6;
        for (int i = 0; i < segs.Count; i++)
        {
            var s = segs[i];
            double x0 = (s.From - min) / (max - min) * w, x1 = (s.To - min) / (max - min) * w;
            var b = ThemeService.Brush(s.BrushKey).CloneCurrentValue();
            b.Opacity = 0.75;
            b.Freeze();
            dc.DrawRectangle(b, null, new Rect(x0 + (i == 0 ? 0 : 1), barY, Math.Max(1, x1 - x0 - 1), barH));
        }
        if (Marker is double m)
        {
            double x = Math.Clamp((m - min) / (max - min), 0, 1) * w;
            var pen = new Pen(ThemeService.Brush("Text.Primary"), 2);
            pen.Freeze();
            dc.DrawLine(pen, new Point(x, 0), new Point(x, barY + barH + 4));
            var tri = new StreamGeometry();
            using (var g = tri.Open()) { g.BeginFigure(new Point(x - 4, barY + barH + 6), true, true); g.LineTo(new Point(x + 4, barY + barH + 6), true, false); g.LineTo(new Point(x, barY + barH + 1), true, false); }
            tri.Freeze();
            dc.DrawGeometry(ThemeService.Brush("Text.Primary"), null, tri);
        }
    }
}
