using System.Globalization;
using NetworkBeast.Core.Models;

namespace NetworkBeast.Core.Metrics;

/// <summary>
/// The single place that turns raw measurements into verdicts. Every screen (KPIs, map, scan report,
/// monitor table, gaming sessions, history) uses this, so the same evidence always gets the same verdict.
/// Small samples yield InsufficientData instead of a confident grade; one lost probe never means "Critical".
/// </summary>
public static class MetricClassifier
{
    private static string F(double v) => v.ToString("0.#", CultureInfo.InvariantCulture);
    // Windows reports sub-millisecond replies as 0 ms; show them as "<1" exactly like the metric cards do.
    private static string Ms(double v) => v < 1 ? "<1" : F(v);
    private static string UpperMs(double v) => v < 1 ? "1" : F(v);

    private static MetricAssessment Base(MetricKind kind, MetricContext c, bool wireless = false) => new()
    {
        Kind = kind,
        Level = QualityLevel.NotMeasured,
        Unit = MetricPolicy.UnitOf(kind),
        Direction = MetricPolicy.DirectionOf(kind),
        Bands = MetricPolicy.Bands(kind, c.Profile, wireless),
        Profile = c.Profile,
        Target = c.Target,
        Window = c.Window,
        Source = c.Source,
        MeasuredAt = c.MeasuredAt,
        Stale = c.MeasuredAt is DateTimeOffset t && c.Now - t > c.StaleAfter,
        ReasonKey = "Q.Reason.NotMeasured",
    };

    private static MetricAssessment Finish(MetricAssessment a)
    {
        // Stale data is never trusted at full confidence.
        if (a.Stale && a.IsGraded) return a with { Confidence = Confidence.Low };
        return a;
    }

    /// <summary>RTT (gateway or target) graded on the median of successful replies.</summary>
    public static MetricAssessment Rtt(MetricKind kind, RttStats? s, MetricContext c)
    {
        var a = Base(kind, c, c.WirelessLink);
        if (s is null || s.Sent == 0) return a;
        a = a with { Samples = s.Received };
        if (s.Received == 0)
            return Finish(a with { Level = QualityLevel.Inconclusive, ReasonKey = "Q.Reason.NoReplies", ReasonArgs = [s.Sent.ToString(CultureInfo.InvariantCulture)] });
        if (s.Received < MetricPolicy.MinRttReplies)
            return Finish(a with { Level = QualityLevel.InsufficientData, Value = s.MedianMs, ReasonKey = "Q.Reason.TooFew", ReasonArgs = [s.Received.ToString(CultureInfo.InvariantCulture), MetricPolicy.MinRttReplies.ToString(CultureInfo.InvariantCulture)] });
        double v = s.MedianMs ?? s.AvgMs ?? 0;
        var level = MetricPolicy.Grade(v, a.Bands, a.Direction);
        return Finish(a with
        {
            Level = level,
            Value = v,
            Confidence = MetricPolicy.ConfidenceFromSamples(s.Received, 8, 20),
            ReasonKey = "Q.Reason.Median",
            ReasonArgs = [Ms(v), s.Received.ToString(CultureInfo.InvariantCulture), UpperMs(s.P95Ms ?? v)],
        });
    }

    /// <summary>RTT variation (jitter proxy). Needs at least 5 replies.</summary>
    public static MetricAssessment Jitter(RttStats? s, MetricContext c)
    {
        var a = Base(MetricKind.Jitter, c);
        if (s is null || s.Sent == 0) return a;
        a = a with { Samples = s.Received };
        if (s.Received == 0) return Finish(a with { Level = QualityLevel.Inconclusive, ReasonKey = "Q.Reason.NoReplies", ReasonArgs = [s.Sent.ToString(CultureInfo.InvariantCulture)] });
        if (s.Received < MetricPolicy.MinJitterReplies || s.JitterProxyMs is null)
            return Finish(a with { Level = QualityLevel.InsufficientData, Value = s.JitterProxyMs, ReasonKey = "Q.Reason.TooFew", ReasonArgs = [s.Received.ToString(CultureInfo.InvariantCulture), MetricPolicy.MinJitterReplies.ToString(CultureInfo.InvariantCulture)] });
        double v = s.JitterProxyMs.Value;
        return Finish(a with
        {
            Level = MetricPolicy.Grade(v, a.Bands, a.Direction),
            Value = v,
            Confidence = MetricPolicy.ConfidenceFromSamples(s.Received, 10, 30),
            ReasonKey = "Q.Reason.Jitter",
            ReasonArgs = [F(v), s.Received.ToString(CultureInfo.InvariantCulture)],
        });
    }

    /// <summary>
    /// Packet loss. Needs ≥ 10 probes. Total loss is Inconclusive (ICMP may be filtered). A single lost probe is
    /// capped at Fair whatever the window size, because one drop is not a pattern (1 of 62 used to read as Poor).
    /// </summary>
    public static MetricAssessment Loss(RttStats? s, MetricContext c)
    {
        var a = Base(MetricKind.PacketLoss, c);
        if (s is null || s.Sent == 0) return a;
        int lost = s.Sent - s.Received;
        a = a with { Samples = s.Sent, Value = s.LossPercent };
        if (s.Received == 0)
            return Finish(a with { Level = QualityLevel.Inconclusive, ReasonKey = "Q.Reason.NoReplies", ReasonArgs = [s.Sent.ToString(CultureInfo.InvariantCulture)] });
        if (s.Sent < MetricPolicy.MinLossProbes)
            return Finish(a with { Level = QualityLevel.InsufficientData, ReasonKey = "Q.Reason.TooFewLoss", ReasonArgs = [s.Sent.ToString(CultureInfo.InvariantCulture), MetricPolicy.MinLossProbes.ToString(CultureInfo.InvariantCulture)] });
        var level = MetricPolicy.Grade(s.LossPercent, a.Bands, a.Direction);
        string reason = "Q.Reason.Loss";
        if (lost == 1 && (int)level > (int)QualityLevel.Fair)
        {
            level = QualityLevel.Fair;
            reason = "Q.Reason.SingleLoss";
        }
        return Finish(a with
        {
            Level = level,
            Confidence = MetricPolicy.ConfidenceFromSamples(s.Sent, 30, 100),
            ReasonKey = reason,
            ReasonArgs = [lost.ToString(CultureInfo.InvariantCulture), s.Sent.ToString(CultureInfo.InvariantCulture), F(s.LossPercent)],
        });
    }

    public static MetricAssessment Dns(DnsCheckResult? d, MetricContext c)
    {
        var a = Base(MetricKind.DnsLookup, c);
        if (d is null) return a;
        a = a with { Samples = 1, Target = d.HostName };
        if (!d.Success)
            return Finish(a with { Level = QualityLevel.Critical, Confidence = Confidence.Low, ReasonKey = "Q.Reason.DnsFailed", ReasonArgs = [d.HostName, d.Error ?? "?"] });
        return Finish(a with
        {
            Level = MetricPolicy.Grade(d.ElapsedMs, a.Bands, a.Direction),
            Value = d.ElapsedMs,
            Confidence = Confidence.Low, // one lookup, possibly cached
            ReasonKey = "Q.Reason.DnsSingle",
            ReasonArgs = [Ms(d.ElapsedMs)],
        });
    }

    /// <summary>Adapter negotiated link rate. Compared with the plan only when the user entered one.</summary>
    public static MetricAssessment LinkSpeed(long linkBps, MetricContext c)
    {
        var a = Base(MetricKind.LinkSpeed, c);
        if (linkBps <= 0) return a with { Level = QualityLevel.Unknown, ReasonKey = "Q.Reason.LinkUnknown" };
        double mbps = linkBps / 1_000_000d;
        a = a with { Value = mbps, Samples = 1, Confidence = Confidence.High, Source = MetricSource.OsReported };
        if (c.PlanDownMbps is double plan && plan > 0)
        {
            double ratio = mbps / plan;
            var lvl = ratio >= 1.0 ? QualityLevel.Excellent : ratio >= 0.9 ? QualityLevel.Good : ratio >= 0.5 ? QualityLevel.Poor : QualityLevel.Critical;
            return a with { Level = lvl, ReasonKey = ratio >= 1 ? "Q.Reason.LinkAbovePlan" : "Q.Reason.LinkBelowPlan", ReasonArgs = [F(mbps), F(plan)] };
        }
        return a with { Level = MetricPolicy.Grade(mbps, a.Bands, a.Direction), ReasonKey = c.WirelessLink ? "Q.Reason.LinkWifi" : "Q.Reason.Link", ReasonArgs = [F(mbps)] };
    }

    /// <summary>Current traffic is usage, never a quality grade.</summary>
    public static MetricAssessment Usage(double? downBps, double? upBps, MetricContext c)
    {
        var a = Base(MetricKind.CurrentUsage, c) with { Source = MetricSource.OsCounters };
        if (downBps is null) return a;
        double d = downBps.Value / 1_000_000d, u = (upBps ?? 0) / 1_000_000d;
        string planPart = c.PlanDownMbps is double p && p > 0 ? F(Math.Round(100 * d / p, 1)) : "";
        return Finish(a with
        {
            Level = QualityLevel.Informational,
            Value = d,
            Samples = 1,
            Confidence = Confidence.High,
            ReasonKey = planPart.Length > 0 ? "Q.Reason.UsageOfPlan" : "Q.Reason.Usage",
            ReasonArgs = planPart.Length > 0 ? [F(d), F(u), planPart] : [F(d), F(u)],
        });
    }

    /// <summary>A measured or imported speed test. Uses the plan ratio when a plan is known.</summary>
    public static MetricAssessment SpeedTest(MetricKind kind, double? mbps, MetricContext c)
    {
        var a = Base(kind, c) with { Source = c.Source };
        // A speed test stays meaningful for weeks, not minutes.
        a = a with { Stale = c.MeasuredAt is DateTimeOffset t && c.Now - t > TimeSpan.FromDays(30) };
        if (mbps is null) return a with { ReasonKey = "Q.Reason.NoSpeedTest" };
        double? plan = kind == MetricKind.SpeedTestDown ? c.PlanDownMbps : c.PlanUpMbps;
        a = a with { Value = mbps, Samples = 1, Confidence = Confidence.Medium };
        if (plan is double p && p > 0)
        {
            double ratio = mbps.Value / p;
            return Finish(a with
            {
                Level = MetricPolicy.Grade(ratio, MetricPolicy.PlanRatioBands, MetricDirection.HigherIsBetter),
                ReasonKey = "Q.Reason.SpeedVsPlan",
                ReasonArgs = [F(mbps.Value), F(p), F(Math.Round(ratio * 100))],
            });
        }
        return Finish(a with { Level = MetricPolicy.Grade(mbps.Value, a.Bands, a.Direction), ReasonKey = "Q.Reason.SpeedAbsolute", ReasonArgs = [F(mbps.Value)] });
    }

    /// <summary>Intermediate hop RTT: shown with a caveat, never graded (routers deprioritise ICMP to themselves).</summary>
    public static MetricAssessment Hop(TraceHop hop, MetricContext c)
    {
        var a = Base(MetricKind.HopRtt, c) with { Source = MetricSource.Traceroute, Target = hop.Address?.ToString() };
        if (!hop.Responded) return a with { Level = QualityLevel.Unknown, ReasonKey = "Q.Reason.HopSilent" };
        return a with { Level = QualityLevel.Informational, Value = hop.RttMs, Samples = 1, Confidence = Confidence.Low, ReasonKey = "Q.Reason.Hop" };
    }
}
