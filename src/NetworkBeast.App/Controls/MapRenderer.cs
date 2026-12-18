using System.Globalization;
using System.Windows;
using System.Windows.Media;
using NetworkBeast.App.Services;
using NetworkBeast.App.ViewModels;
using NetworkBeast.Core.Localization;
using NetworkBeast.Core.Topology;

namespace NetworkBeast.App.Controls;

/// <summary>
/// Draws edges, aggregate-traffic particles and probe pulses for the network map in a single OnRender.
/// Per-frame work is bounded (≤ 2×12 particles + ≤ 8 pulses). Frames are requested only while something
/// actually moves and the motion mode allows it; the frame rate is capped at ~30 fps.
/// </summary>
public sealed class MapRenderer : FrameworkElement
{
    private const double FrameInterval = 1.0 / 30.0;
    private const double PulseOutboundSeconds = 0.55;
    private const double PulseReturnSeconds = 0.45;

    private NetworkMapViewModel? _vm;
    private MapLayoutResult? _layout;
    private bool _hooked;
    private TimeSpan _lastFrame;
    private readonly Dictionary<string, Brush> _brushCache = [];
    private readonly Dictionary<string, Pen> _penCache = [];
    private Brush? _glow;

    public MapRenderer()
    {
        IsHitTestVisible = false;
        FlowDirection = FlowDirection.LeftToRight; // layout is mirrored explicitly; never mirror pixels/text
        ThemeService.ThemeChanged += () => { _brushCache.Clear(); _penCache.Clear(); _glow = null; InvalidateVisual(); };
        Unloaded += (_, _) => Unhook();
    }

    /// <summary>Count of frames rendered (diagnostics / tests of throttling).</summary>
    public long FramesRendered { get; private set; }

    public void Attach(NetworkMapViewModel vm) { _vm = vm; UpdateTicking(); InvalidateVisual(); }

    public void SetLayout(MapLayoutResult layout) { _layout = layout; InvalidateVisual(); }

    /// <summary>Starts or stops frame callbacks based on motion mode and whether anything is moving.</summary>
    public void UpdateTicking()
    {
        bool need = _vm is not null && IsVisible && _vm.Motion == MotionMode.Full && (_vm.HasRates || _vm.Pulses.Count > 0);
        if (need && !_hooked) { CompositionTarget.Rendering += OnFrame; _hooked = true; }
        else if (!need) Unhook();
        if (!need) InvalidateVisual();
    }

    private void Unhook()
    {
        if (_hooked) { CompositionTarget.Rendering -= OnFrame; _hooked = false; }
    }

    private void OnFrame(object? sender, EventArgs e)
    {
        if (e is RenderingEventArgs re)
        {
            if ((re.RenderingTime - _lastFrame).TotalSeconds < FrameInterval) return;
            _lastFrame = re.RenderingTime;
        }
        _vm?.Pulses.Prune(UiClock.Seconds);
        InvalidateVisual();
        if (_vm is not null && !_vm.HasRates && _vm.Pulses.Count == 0) UpdateTicking();
    }

    private Brush B(string key)
    {
        if (!_brushCache.TryGetValue(key, out var b)) { b = ThemeService.Brush(key); _brushCache[key] = b; }
        return b;
    }

    private Pen P(string key, double thickness, DashStyle? dash = null, double opacity = 1)
    {
        // Quantise so the cache stays small (≤ a few hundred frozen pens) even with per-frame fades.
        opacity = Math.Clamp(Math.Round(opacity, 1), 0, 1);
        thickness = Math.Round(thickness * 2) / 2;
        string k = $"{key}|{thickness}|{dash?.GetHashCode()}|{opacity}";
        if (_penCache.TryGetValue(k, out var p)) return p;
        Brush brush = B(key);
        if (opacity < 1) { brush = brush.CloneCurrentValue(); brush.Opacity = opacity; brush.Freeze(); }
        p = new Pen(brush, thickness) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        if (dash is not null) p.DashStyle = dash;
        p.Freeze();
        _penCache[k] = p;
        return p;
    }

    private static readonly DashStyle LogicalDash = new([3, 3], 0);
    private static readonly DashStyle HopDash = new([1, 3], 0);

    protected override void OnRender(DrawingContext dc)
    {
        FramesRendered++;
        if (_vm is null || _layout is null) return;
        var topo = _vm.Topology;
        var pos = _layout.Positions;
        if (pos.Count == 0) return;
        double now = UiClock.Seconds;
        double r = _layout.NodeRadius;
        var mode = _vm.Motion;

        // Soft glow behind main nodes (static, cheap).
        foreach (var id in MapLayout.Chain)
            if (pos.TryGetValue(id, out var p))
            {
                if (_glow is null)
                {
                    var g = ThemeService.Current == Core.Models.AppTheme.Light
                        ? new RadialGradientBrush(Color.FromArgb(55, 8, 116, 168), Colors.Transparent)
                        : new RadialGradientBrush(Color.FromArgb(70, 56, 189, 248), Colors.Transparent);
                    g.Freeze();
                    _glow = g;
                }
                dc.DrawEllipse(_glow, null, new Point(p.X, p.Y), r * 1.9, r * 1.9);
            }

        // Edges
        foreach (var e in topo.Edges)
        {
            if (!pos.TryGetValue(e.From, out var a) || !pos.TryGetValue(e.To, out var b)) continue;
            double ra = e.From.StartsWith("hop") ? _layout.HopRadius : e.From.StartsWith("dev:") ? _layout.DeviceRadius : r;
            double rb = e.To.StartsWith("hop") ? _layout.HopRadius : e.To.StartsWith("dev:") ? _layout.DeviceRadius : r;
            var (s, t) = Trim(a, b, ra + 3, rb + 3);
            if (s is null) continue;
            string color = e.State switch
            {
                EdgeState.Ok => "State.Ok",
                EdgeState.Degraded => "State.Warn",
                EdgeState.Failed => "State.Bad",
                EdgeState.Inconclusive => "State.Inconclusive",
                EdgeState.Testing => "State.Testing",
                _ => "Border.Strong",
            };
            var dash = e.Kind switch { EdgeKind.Logical => LogicalDash, EdgeKind.MeasuredHop or EdgeKind.LanDevice => HopDash, _ => null };
            double thick = e.Kind is EdgeKind.MeasuredHop or EdgeKind.LanDevice ? 1.5 : 2.5;
            if (e.State == EdgeState.Testing) dc.DrawLine(P("State.Testing", thick + 7, null, 0.18), s.Value, t!.Value);
            dc.DrawLine(P(color, thick, dash, e.State == EdgeState.Idle ? 0.9 : 1), s.Value, t!.Value);

        }

        // Aggregate adapter traffic: PC ↔ adapter ↔ gateway only (never beyond the gateway).
        var lane = new List<Point>();
        foreach (var id in new[] { NodeIds.Computer, NodeIds.Adapter, NodeIds.Gateway })
        {
            var edgeOk = id == NodeIds.Computer || topo.Edges.Any(x => x.To == id && x.CarriesAdapterTraffic);
            if (!edgeOk || !pos.TryGetValue(id, out var p)) break;
            lane.Add(new Point(p.X, p.Y));
        }
        if (lane.Count >= 2)
        {
            var up = EdgeTrafficAnimationState.For(_vm.UpBps, _vm.LinkSpeedBps);
            var down = EdgeTrafficAnimationState.For(_vm.DownBps, _vm.LinkSpeedBps);
            if (mode == MotionMode.Full && _vm.HasRates)
            {
                DrawParticles(dc, lane, up, -7, forward: true, "Flow.Up", now, r);
                DrawParticles(dc, lane, down, 7, forward: false, "Flow.Down", now, r);
            }
            else if (_vm.HasRates)
            {
                DrawStaticLane(dc, lane, up, -7, "Flow.Up", r);
                DrawStaticLane(dc, lane, down, 7, "Flow.Down", r);
            }
        }

        // Probe pulses (from real ProbeSent / ProbeReply events)
        foreach (var pulse in _vm.Pulses.Snapshot())
        {
            var path = PathPoints(pulse.PathEdgeIds, topo, pos);
            if (path.Count < 2) continue;
            if (mode != MotionMode.Full)
            {
                if (pulse.Outcome == PulseOutcome.Pending)
                    for (int i = 0; i < path.Count - 1; i++) dc.DrawLine(P("State.Testing", 9, null, 0.22), path[i], path[i + 1]);
                continue;
            }
            double outbound = Math.Clamp((now - pulse.SentAtSeconds) / PulseOutboundSeconds, 0, 1);
            var end = path[^1];
            switch (pulse.Outcome)
            {
                case PulseOutcome.Pending:
                    if (outbound < 1) DrawDot(dc, At(path, outbound), "State.Testing", 5.5);
                    else
                    {
                        double ph = (now * 2.2) % 1.0;
                        dc.DrawEllipse(null, P("State.Testing", 2, null, 1 - ph), end, r + 4 + ph * 14, r + 4 + ph * 14);
                    }
                    break;
                case PulseOutcome.Success:
                    {
                        double since = now - (pulse.ResolvedAtSeconds ?? now);
                        if (outbound < 1) DrawDot(dc, At(path, outbound), "State.Testing", 5.5);
                        else if (since < PulseReturnSeconds) DrawDot(dc, At(path, 1 - since / PulseReturnSeconds), "State.Ok", 5);
                        break;
                    }
                case PulseOutcome.Failure:
                    {
                        double since = now - (pulse.ResolvedAtSeconds ?? now);
                        double k = Math.Clamp(since / PulseTracker.ResolvedLingerSeconds, 0, 1);
                        dc.DrawEllipse(null, P("State.Bad", 2.5, null, 1 - k), end, r + 4 + k * 18, r + 4 + k * 18);
                        break;
                    }
            }
        }
    }

    private void DrawCaption(DrawingContext dc, string text, Point at, double dy)
    {
        var ft = new FormattedText(text, Localizer.Culture, Localizer.IsRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight,
            new Typeface("Segoe UI"), 10.5, B("Text.Muted"), VisualTreeHelper.GetDpi(this).PixelsPerDip);
        double x = Localizer.IsRightToLeft ? at.X + ft.Width / 2 : at.X - ft.Width / 2;
        dc.DrawText(ft, new Point(x, at.Y + dy));
    }

    private void DrawDot(DrawingContext dc, Point p, string key, double radius)
    {
        dc.DrawEllipse(null, P(key, radius * 1.6, null, 0.25), p, radius, radius);
        dc.DrawEllipse(B(key), null, p, radius, radius);
    }

    private void DrawParticles(DrawingContext dc, List<Point> lane, FlowVisual v, double offset, bool forward, string key, double now, double nodeRadius)
    {
        if (v.ParticleCount == 0) return;
        var shifted = Offset(lane, offset);
        double total = Length(shifted);
        if (total <= 1) return;
        double usable = Math.Max(1, total - 2 * nodeRadius);
        for (int i = 0; i < v.ParticleCount; i++)
        {
            double f = (now * v.SpeedPxPerSec / usable + i / (double)v.ParticleCount) % 1.0;
            double along = nodeRadius + f * usable;
            double frac = forward ? along / total : 1 - along / total;
            var p = At(shifted, frac);
            dc.DrawEllipse(null, P(key, v.Radius * 1.4, null, 0.22), p, v.Radius, v.Radius);
            dc.DrawEllipse(B(key), null, p, v.Radius * 0.75, v.Radius * 0.75);
        }
    }

    /// <summary>Reduced-motion representation: a still lane with arrowheads, opacity ∝ intensity.</summary>
    private void DrawStaticLane(DrawingContext dc, List<Point> lane, FlowVisual v, double offset, string key, double nodeRadius)
    {
        if (v.ParticleCount == 0) return;
        var shifted = Offset(lane, offset);
        double opacity = 0.35 + 0.6 * v.Intensity;
        var pen = P(key, 2.2, null, Math.Round(opacity, 1));
        for (int i = 0; i < shifted.Count - 1; i++)
        {
            var (s, t) = Trim(shifted[i], shifted[i + 1], nodeRadius + 4, nodeRadius + 4);
            if (s is null) continue;
            dc.DrawLine(pen, s.Value, t!.Value);
            bool forward = key == "Flow.Up";
            var tip = Mid(s.Value, t.Value);
            var dir = forward ? t.Value - s.Value : s.Value - t.Value;
            dir.Normalize();
            var n = new Vector(-dir.Y, dir.X);
            dc.DrawLine(pen, tip, tip - dir * 7 + n * 4);
            dc.DrawLine(pen, tip, tip - dir * 7 - n * 4);
        }
    }

    private static List<Point> PathPoints(IReadOnlyList<string> edgeIds, Topology topo, IReadOnlyDictionary<string, MapPoint> pos)
    {
        var pts = new List<Point>();
        foreach (var id in edgeIds)
        {
            var e = topo.Edge(id);
            if (e is null || !pos.TryGetValue(e.From, out var a) || !pos.TryGetValue(e.To, out var b)) break;
            if (pts.Count == 0) pts.Add(new Point(a.X, a.Y));
            pts.Add(new Point(b.X, b.Y));
        }
        return pts;
    }

    private static (Point? S, Point? T) Trim(MapPoint a, MapPoint b, double ra, double rb) => Trim(new Point(a.X, a.Y), new Point(b.X, b.Y), ra, rb);

    private static (Point? S, Point? T) Trim(Point a, Point b, double ra, double rb)
    {
        var d = b - a;
        double len = d.Length;
        if (len <= ra + rb + 2) return (null, null);
        d /= len;
        return (a + d * ra, b - d * rb);
    }

    private static Point Mid(Point a, Point b) => new((a.X + b.X) / 2, (a.Y + b.Y) / 2);

    private static List<Point> Offset(List<Point> pts, double off)
    {
        var res = new List<Point>(pts.Count);
        for (int i = 0; i < pts.Count; i++)
        {
            var d = i < pts.Count - 1 ? pts[i + 1] - pts[i] : pts[i] - pts[i - 1];
            if (d.Length < 0.001) { res.Add(pts[i]); continue; }
            d.Normalize();
            res.Add(pts[i] + new Vector(-d.Y, d.X) * off);
        }
        return res;
    }

    private static double Length(List<Point> pts)
    {
        double l = 0;
        for (int i = 0; i < pts.Count - 1; i++) l += (pts[i + 1] - pts[i]).Length;
        return l;
    }

    private static Point At(List<Point> pts, double frac)
    {
        frac = Math.Clamp(frac, 0, 1);
        double target = Length(pts) * frac;
        for (int i = 0; i < pts.Count - 1; i++)
        {
            double seg = (pts[i + 1] - pts[i]).Length;
            if (target <= seg || i == pts.Count - 2) return pts[i] + (pts[i + 1] - pts[i]) * (seg <= 0 ? 0 : Math.Min(1, target / seg));
            target -= seg;
        }
        return pts[^1];
    }
}
