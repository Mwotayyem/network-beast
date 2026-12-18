using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace NetworkBeast.App.Controls;

public sealed record ChartSeries(string Label, string BrushKey, double[] Values, bool Dashed = false, bool MarkGaps = false);

/// <summary>Immutable chart payload. NaN values render as gaps (e.g. lost probes).</summary>
public sealed record ChartData(IReadOnlyList<ChartSeries> Series, Func<double, string> FormatY, string XCaption, double MinMax = 1)
{
    public static ChartData Empty { get; } = new([], v => v.ToString("0", CultureInfo.InvariantCulture), "");
}

/// <summary>Small allocation-light time-series chart (one OnRender per data update).</summary>
public sealed class TimeSeriesChart : FrameworkElement
{
    public static readonly DependencyProperty DataProperty = DependencyProperty.Register(nameof(Data), typeof(ChartData), typeof(TimeSeriesChart),
        new FrameworkPropertyMetadata(ChartData.Empty, FrameworkPropertyMetadataOptions.AffectsRender));

    public ChartData Data { get => (ChartData)GetValue(DataProperty); set => SetValue(DataProperty, value); }

    public TimeSeriesChart()
    {
        Services.ThemeService.ThemeChanged += InvalidateVisual;
        MinHeight = 120;
        FlowDirection = FlowDirection.LeftToRight; // time axis always flows left→right (oldest → newest)
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w < 40 || h < 40) return;
        var data = Data ?? ChartData.Empty;
        var grid = Services.ThemeService.Brush("Border.Subtle");
        var label = Services.ThemeService.Brush("Text.Muted");
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        const double left = 52, bottom = 18, top = 6, right = 8;
        double pw = w - left - right, ph = h - top - bottom;

        double max = data.MinMax;
        foreach (var s in data.Series) foreach (var v in s.Values) if (!double.IsNaN(v) && v > max) max = v;
        max = NiceCeiling(max);

        var gridPen = new Pen(grid, 1);
        gridPen.Freeze();
        var tf = new Typeface("Segoe UI");
        for (int i = 0; i <= 4; i++)
        {
            double y = top + ph - ph * i / 4.0;
            dc.DrawLine(gridPen, new Point(left, Math.Round(y) + 0.5), new Point(w - right, Math.Round(y) + 0.5));
            var ft = new FormattedText(data.FormatY(max * i / 4.0), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tf, 10, label, dpi);
            dc.DrawText(ft, new Point(left - ft.Width - 6, y - ft.Height / 2));
        }
        if (data.XCaption.Length > 0)
        {
            var cap = new FormattedText(data.XCaption, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, tf, 10, label, dpi);
            dc.DrawText(cap, new Point(w - right - cap.Width, h - cap.Height));
        }

        foreach (var s in data.Series)
        {
            if (s.Values.Length < 2) continue;
            var brush = Services.ThemeService.Brush(s.BrushKey);
            var pen = new Pen(brush, 1.8) { LineJoin = PenLineJoin.Round };
            if (s.Dashed) pen.DashStyle = DashStyles.Dash;
            pen.Freeze();
            var geo = new StreamGeometry();
            using (var ctx = geo.Open())
            {
                bool open = false;
                int n = s.Values.Length;
                for (int i = 0; i < n; i++)
                {
                    double v = s.Values[i];
                    if (double.IsNaN(v)) { open = false; continue; }
                    var p = new Point(left + pw * i / (n - 1), top + ph - ph * Math.Min(v, max) / max);
                    if (!open) { ctx.BeginFigure(p, false, false); open = true; }
                    else ctx.LineTo(p, true, true);
                }
            }
            geo.Freeze();
            dc.DrawGeometry(null, pen, geo);
            // lost samples as small markers on the baseline
            int count = s.Values.Length;
            for (int i = 0; i < count; i++)
                if (s.MarkGaps && double.IsNaN(s.Values[i]))
                    dc.DrawRectangle(Services.ThemeService.Brush("State.Bad"), null, new Rect(left + pw * i / (count - 1) - 1, top + ph - 3, 2, 3));
        }
    }

    private static double NiceCeiling(double v)
    {
        if (v <= 0) return 1;
        double exp = Math.Pow(10, Math.Floor(Math.Log10(v)));
        double f = v / exp;
        double nice = f <= 1 ? 1 : f <= 2 ? 2 : f <= 2.5 ? 2.5 : f <= 5 ? 5 : 10;
        return nice * exp;
    }
}

/// <summary>Tiny sparkline. NaN = gap.</summary>
public sealed class SparkLine : FrameworkElement
{
    public static readonly DependencyProperty ValuesProperty = DependencyProperty.Register(nameof(Values), typeof(double[]), typeof(SparkLine),
        new FrameworkPropertyMetadata(Array.Empty<double>(), FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty StrokeProperty = DependencyProperty.Register(nameof(Stroke), typeof(Brush), typeof(SparkLine),
        new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));

    public double[] Values { get => (double[])GetValue(ValuesProperty); set => SetValue(ValuesProperty, value); }
    public Brush Stroke { get => (Brush)GetValue(StrokeProperty); set => SetValue(StrokeProperty, value); }

    public SparkLine() { Height = 28; FlowDirection = FlowDirection.LeftToRight; IsHitTestVisible = false; }

    protected override void OnRender(DrawingContext dc)
    {
        var v = Values;
        if (v is null || v.Length < 2) return;
        double w = ActualWidth, h = ActualHeight;
        double max = 0;
        foreach (var x in v) if (!double.IsNaN(x) && x > max) max = x;
        if (max <= 0) max = 1;
        var pen = new Pen(Stroke, 1.5) { LineJoin = PenLineJoin.Round };
        pen.Freeze();
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            bool open = false;
            for (int i = 0; i < v.Length; i++)
            {
                if (double.IsNaN(v[i])) { open = false; continue; }
                var p = new Point(w * i / (v.Length - 1), h - 2 - (h - 4) * v[i] / max);
                if (!open) { ctx.BeginFigure(p, false, false); open = true; } else ctx.LineTo(p, true, true);
            }
        }
        geo.Freeze();
        dc.DrawGeometry(null, pen, geo);
    }
}
