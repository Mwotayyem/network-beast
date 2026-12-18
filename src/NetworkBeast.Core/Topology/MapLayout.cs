namespace NetworkBeast.Core.Topology;

public readonly record struct MapPoint(double X, double Y);

public sealed record MapLayoutResult(IReadOnlyDictionary<string, MapPoint> Positions, double NodeRadius, double HopRadius, bool Vertical, double HopSpacing = 0, double DeviceRadius = 0);

/// <summary>
/// Responsive layout of the logical chain PC → adapter → gateway → internet → target, plus measured hops and
/// observed LAN devices. Horizontal on wide areas, vertical on narrow ones; mirrored for right-to-left languages.
/// Hops keep a minimum spacing and stagger into extra rows instead of overlapping. Mirroring only swaps positions —
/// edge direction (and therefore upload/download meaning) is preserved.
/// </summary>
public static class MapLayout
{
    public static readonly string[] Chain = [NodeIds.Computer, NodeIds.Adapter, NodeIds.Gateway, NodeIds.Internet, NodeIds.Target];
    public const double VerticalBreakpoint = 620;
    /// <summary>Minimum horizontal distance between hop centres (room for a short "#n" label).</summary>
    public const double MinHopSpacing = 56;

    public static MapLayoutResult Compute(Topology topology, double width, double height, bool rightToLeft)
    {
        var pos = new Dictionary<string, MapPoint>();
        if (width <= 0 || height <= 0) return new MapLayoutResult(pos, 0, 0, false);

        bool vertical = width < VerticalBreakpoint;
        var hops = topology.Nodes.Where(n => n.Kind == NodeKind.Hop).OrderBy(n => n.HopTtl).ToList();
        var devices = topology.Nodes.Where(n => n.Kind == NodeKind.Device).ToList();
        bool lower = hops.Count > 0 || devices.Count > 0;
        double radius, hopSpacing = 0;
        if (!vertical)
        {
            radius = Math.Clamp(Math.Min(width / 15, height / 6.2), 24, 50);
            double[] fx = [0.085, 0.285, 0.5, 0.715, 0.915];
            double y = lower ? height * 0.32 : height * 0.44;
            for (int i = 0; i < Chain.Length; i++) pos[Chain[i]] = new MapPoint(width * fx[i], y);

            if (hops.Count > 0)
            {
                double x0 = width * (devices.Count > 0 ? 0.56 : 0.5), x1 = width * 0.95;
                hopSpacing = PlaceRow(hops.Select(h => h.Id).ToList(), x0, x1, height * 0.72, height * 0.12, pos);
            }
            if (devices.Count > 0)
            {
                double x0 = width * 0.05, x1 = width * (hops.Count > 0 ? 0.5 : 0.95);
                PlaceRow(devices.Select(d => d.Id).ToList(), x0, x1, height * 0.72, height * 0.14, pos, minSpacing: 92);
            }
        }
        else
        {
            radius = Math.Clamp(Math.Min(width / 7, height / 13), 22, 40);
            double x = lower ? width * 0.3 : width * 0.5;
            for (int i = 0; i < Chain.Length; i++) pos[Chain[i]] = new MapPoint(x, height * (0.09 + 0.205 * i));
            var side = hops.Select(h => h.Id).Concat(devices.Select(d => d.Id)).ToList();
            if (side.Count > 0)
            {
                double y0 = height * 0.08, y1 = height * 0.95;
                double step = (y1 - y0) / (side.Count + 1);
                hopSpacing = step;
                for (int i = 0; i < side.Count; i++) pos[side[i]] = new MapPoint(width * (i % 2 == 0 ? 0.74 : 0.86), y0 + step * (i + 1));
            }
        }

        if (rightToLeft)
            foreach (var k in pos.Keys.ToList()) pos[k] = pos[k] with { X = width - pos[k].X };

        return new MapLayoutResult(pos, radius, Math.Max(9, radius * 0.36), vertical, hopSpacing, Math.Max(12, radius * 0.42));
    }

    /// <summary>
    /// Places ids evenly between x0 and x1. If the gap would fall below the minimum spacing, the row is split into
    /// staggered rows (zig-zag) so no two labels overlap. Returns the effective horizontal spacing.
    /// </summary>
    private static double PlaceRow(IReadOnlyList<string> ids, double x0, double x1, double y, double rowGap, Dictionary<string, MapPoint> pos, double minSpacing = MinHopSpacing)
    {
        if (ids.Count == 0) return 0;
        double span = Math.Max(1, x1 - x0);
        int rows = 1;
        while (span / Math.Ceiling(ids.Count / (double)rows) < minSpacing && rows < 4) rows++;
        int perRow = (int)Math.Ceiling(ids.Count / (double)rows);
        double step = span / perRow;
        for (int i = 0; i < ids.Count; i++)
        {
            int row = i % rows;            // interleave so neighbours alternate rows
            int col = i / rows;
            double offset = rows > 1 ? row * step / rows : 0;
            pos[ids[i]] = new MapPoint(x0 + step * (col + 0.5) + offset, y + row * rowGap - (rows - 1) * rowGap / 2);
        }
        return step; // distance between neighbours on the same row
    }
}
