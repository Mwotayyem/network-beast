using NetworkBeast.Core.Models;

namespace NetworkBeast.Core.History;

public sealed record DailyLatencySummary(DateOnly Day, LatencySeriesKind Kind, int Minutes, int Sent, int Received, double? AvgMs, double? WorstP95Ms, double? AvgJitterMs)
{
    public double LossPercent => Sent == 0 ? 0 : 100.0 * (Sent - Received) / Sent;
}

public sealed record HourOfDayStat(int Hour, int Minutes, double? AvgP95Ms, bool Elevated);

public sealed record ScanComparison(ScanReport Current, ScanReport Previous, double? TargetAvgDeltaMs, double? TargetLossDelta, double? GatewayAvgDeltaMs, bool VerdictChanged);

public static class HistoryAnalytics
{
    /// <summary>Minimum minutes in an hour bucket before we show an hour-of-day pattern.</summary>
    public const int MinMinutesPerHourBucket = 10;

    public static IReadOnlyList<DailyLatencySummary> Daily(IEnumerable<LatencyAggregate> rows)
    {
        return rows
            .GroupBy(r => (Day: DateOnly.FromDateTime(r.MinuteStart.LocalDateTime), r.Kind))
            .OrderByDescending(g => g.Key.Day).ThenBy(g => g.Key.Kind)
            .Select(g =>
            {
                var withData = g.Where(x => x.AvgMs.HasValue).ToList();
                double? avg = withData.Count == 0 ? null : Math.Round(withData.Sum(x => x.AvgMs!.Value * x.Received) / Math.Max(1, withData.Sum(x => x.Received)), 1);
                double? worst = withData.Where(x => x.P95Ms.HasValue).Select(x => x.P95Ms!.Value).DefaultIfEmpty(double.NaN).Max();
                if (worst is double w && double.IsNaN(w)) worst = null;
                var jit = g.Where(x => x.JitterMs.HasValue).Select(x => x.JitterMs!.Value).ToList();
                return new DailyLatencySummary(g.Key.Day, g.Key.Kind, g.Count(), g.Sum(x => x.Sent), g.Sum(x => x.Received), avg, worst, jit.Count == 0 ? null : Math.Round(jit.Average(), 1));
            })
            .ToList();
    }

    /// <summary>
    /// Hour-of-day pattern for one series kind. Returns empty unless enough data exists; an hour is
    /// "elevated" when its average p95 exceeds 1.5× the median across hours with data.
    /// </summary>
    public static IReadOnlyList<HourOfDayStat> HourOfDay(IEnumerable<LatencyAggregate> rows, LatencySeriesKind kind)
    {
        var buckets = rows.Where(r => r.Kind == kind && r.P95Ms.HasValue)
            .GroupBy(r => r.MinuteStart.LocalDateTime.Hour)
            .ToDictionary(g => g.Key, g => g.ToList());
        var qualified = buckets.Where(b => b.Value.Count >= MinMinutesPerHourBucket).ToDictionary(b => b.Key, b => b.Value.Average(x => x.P95Ms!.Value));
        if (qualified.Count < 3) return [];
        var sorted = qualified.Values.OrderBy(v => v).ToList();
        double median = sorted.Count % 2 == 1 ? sorted[sorted.Count / 2] : (sorted[sorted.Count / 2 - 1] + sorted[sorted.Count / 2]) / 2;
        return Enumerable.Range(0, 24).Select(h =>
        {
            int minutes = buckets.TryGetValue(h, out var l) ? l.Count : 0;
            double? p = qualified.TryGetValue(h, out var v) ? Math.Round(v, 1) : null;
            return new HourOfDayStat(h, minutes, p, p is double pv && pv > median * 1.5 && pv - median >= 5);
        }).ToList();
    }

    public static ScanComparison? CompareWithPrevious(ScanReport current, IEnumerable<ScanReport> history)
    {
        var prev = history.Where(r => r.Id != current.Id && !r.Cancelled && r.Started < current.Started && r.TargetHost == current.TargetHost)
            .OrderByDescending(r => r.Started).FirstOrDefault();
        if (prev is null) return null;
        static double? D(double? a, double? b) => a is double x && b is double y ? Math.Round(x - y, 1) : null;
        return new ScanComparison(current, prev,
            D(current.TargetStats?.AvgMs, prev.TargetStats?.AvgMs),
            current.TargetStats is { Sent: > 0 } && prev.TargetStats is { Sent: > 0 } ? Math.Round(current.TargetStats.LossPercent - prev.TargetStats.LossPercent, 1) : null,
            D(current.GatewayStats?.AvgMs, prev.GatewayStats?.AvgMs),
            current.Verdict != prev.Verdict);
    }
}
