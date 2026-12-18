using NetworkBeast.Core.Models;

namespace NetworkBeast.Core.Diagnostics;

public static class RttStatistics
{
    /// <summary>
    /// Computes RTT statistics. Cancelled probes are excluded (they were never completed);
    /// every other non-success counts as lost. p95 uses the nearest-rank method.
    /// </summary>
    public static RttStats Compute(IEnumerable<ProbeResult> probes)
    {
        var list = probes.Where(p => p.Status != ProbeStatus.Cancelled).OrderBy(p => p.Time).ToList();
        if (list.Count == 0) return RttStats.Empty;

        var ok = list.Where(p => p.Ok).Select(p => p.RttMs!.Value).ToList();
        int sent = list.Count;
        int received = ok.Count;
        var stats = new RttStats
        {
            Sent = sent,
            Received = received,
            LossPercent = sent == 0 ? 0 : Math.Round(100.0 * (sent - received) / sent, 2),
            WindowStart = list[0].Time,
            WindowEnd = list[^1].Time,
        };
        if (received == 0) return stats;

        var sorted = ok.OrderBy(x => x).ToList();
        return stats with
        {
            MinMs = sorted[0],
            MaxMs = sorted[^1],
            AvgMs = Math.Round(sorted.Average(), 2),
            MedianMs = Median(sorted),
            P95Ms = NearestRank(sorted, 95),
            JitterProxyMs = JitterProxy(ok),
        };
    }

    public static double Median(IReadOnlyList<double> sorted)
    {
        if (sorted.Count == 0) throw new ArgumentException("empty", nameof(sorted));
        int mid = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2.0;
    }

    public static double NearestRank(IReadOnlyList<double> sorted, double percentile)
    {
        if (sorted.Count == 0) throw new ArgumentException("empty", nameof(sorted));
        int rank = (int)Math.Ceiling(percentile / 100.0 * sorted.Count);
        rank = Math.Clamp(rank, 1, sorted.Count);
        return sorted[rank - 1];
    }

    /// <summary>Mean absolute difference between consecutive successful RTTs (in time order).</summary>
    public static double? JitterProxy(IReadOnlyList<double> rttsInOrder)
    {
        if (rttsInOrder.Count < 2) return null;
        double sum = 0;
        for (int i = 1; i < rttsInOrder.Count; i++) sum += Math.Abs(rttsInOrder[i] - rttsInOrder[i - 1]);
        return Math.Round(sum / (rttsInOrder.Count - 1), 2);
    }
}
