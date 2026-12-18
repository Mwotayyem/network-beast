using NetworkBeast.Core.Metrics;
using NetworkBeast.Core.Models;

namespace NetworkBeast.Tests;

public class MetricClassifierTests
{
    private static RttStats Stats(int sent, int received, double median, double? jitter = 1, double? p95 = null) => new()
    {
        Sent = sent, Received = received, LossPercent = sent == 0 ? 0 : 100.0 * (sent - received) / sent,
        MedianMs = received > 0 ? median : null, AvgMs = received > 0 ? median : null, P95Ms = p95 ?? median, JitterProxyMs = received >= 2 ? jitter : null,
    };

    private static MetricContext Ctx(UseProfile p = UseProfile.Browsing, bool wifi = false) => new() { Profile = p, WirelessLink = wifi, Target = "198.51.100.20", Window = "60 s", MeasuredAt = DateTimeOffset.Now };

    [Fact]
    public void Gateway_under_one_ms_is_excellent_with_enough_samples()
    {
        var a = MetricClassifier.Rtt(MetricKind.GatewayRtt, Stats(30, 30, 0.4), Ctx());
        Assert.Equal(QualityLevel.Excellent, a.Level);
        Assert.Equal(Confidence.High, a.Confidence);
        // Same "<1" wording as the metric card, never "Typical 0 ms".
        Assert.Equal("<1", a.ReasonArgs[0]);
        Assert.Equal("<1", MetricClassifier.Rtt(MetricKind.GatewayRtt, Stats(30, 30, 0), Ctx()).ReasonArgs[0]);
    }

    [Fact]
    public void Single_reply_is_insufficient_data_not_excellent()
    {
        var a = MetricClassifier.Rtt(MetricKind.TargetRtt, Stats(1, 1, 5), Ctx(UseProfile.Gaming));
        Assert.Equal(QualityLevel.InsufficientData, a.Level);
        Assert.False(a.IsTrustworthy);
    }

    [Fact]
    public void Sixty_ms_to_a_test_target_depends_on_profile_and_is_never_universally_bad()
    {
        var s = Stats(30, 30, 60);
        Assert.Equal(QualityLevel.Good, MetricClassifier.Rtt(MetricKind.TargetRtt, s, Ctx(UseProfile.Browsing)).Level);
        Assert.Equal(QualityLevel.Good, MetricClassifier.Rtt(MetricKind.TargetRtt, s, Ctx(UseProfile.VideoCalls)).Level);
        Assert.Equal(QualityLevel.Fair, MetricClassifier.Rtt(MetricKind.TargetRtt, s, Ctx(UseProfile.Gaming)).Level);
        // The same 60 ms on the local link would be poor: gateway and target are graded differently.
        Assert.Equal(QualityLevel.Critical, MetricClassifier.Rtt(MetricKind.GatewayRtt, s, Ctx()).Level);
    }

    [Fact]
    public void Wifi_gateway_bands_are_more_tolerant()
    {
        var s = Stats(30, 30, 8);
        Assert.Equal(QualityLevel.Fair, MetricClassifier.Rtt(MetricKind.GatewayRtt, s, Ctx()).Level);
        Assert.Equal(QualityLevel.Good, MetricClassifier.Rtt(MetricKind.GatewayRtt, s, Ctx(wifi: true)).Level);
    }

    [Fact]
    public void No_replies_is_inconclusive_not_critical()
    {
        Assert.Equal(QualityLevel.Inconclusive, MetricClassifier.Rtt(MetricKind.TargetRtt, Stats(10, 0, 0), Ctx()).Level);
        Assert.Equal(QualityLevel.Inconclusive, MetricClassifier.Loss(Stats(10, 0, 0), Ctx()).Level);
    }

    [Fact]
    public void Loss_needs_enough_probes_and_one_drop_is_not_critical()
    {
        Assert.Equal(QualityLevel.InsufficientData, MetricClassifier.Loss(Stats(5, 4, 10), Ctx(UseProfile.Gaming)).Level);
        var oneOf20 = MetricClassifier.Loss(Stats(20, 19, 10), Ctx(UseProfile.Gaming)); // 5 %
        Assert.Equal(QualityLevel.Fair, oneOf20.Level);
        Assert.Equal("Q.Reason.SingleLoss", oneOf20.ReasonKey);
        // A single drop is never more than Fair, also in longer windows (a real 1-of-62 gaming session read as Poor).
        var oneOf62 = MetricClassifier.Loss(Stats(62, 61, 10), Ctx(UseProfile.Gaming)); // 1.6 %
        Assert.Equal(QualityLevel.Fair, oneOf62.Level);
        Assert.Equal("Q.Reason.SingleLoss", oneOf62.ReasonKey);
        var real = MetricClassifier.Loss(Stats(57, 55, 10), Ctx(UseProfile.Gaming)); // 3.5 % over 57 probes
        Assert.Equal(QualityLevel.Poor, real.Level);
        Assert.Equal(QualityLevel.Excellent, MetricClassifier.Loss(Stats(120, 120, 10), Ctx()).Level);
        Assert.Equal(Confidence.High, MetricClassifier.Loss(Stats(120, 120, 10), Ctx()).Confidence);
    }

    [Fact]
    public void Jitter_needs_five_replies()
    {
        Assert.Equal(QualityLevel.InsufficientData, MetricClassifier.Jitter(Stats(4, 4, 10, 2), Ctx()).Level);
        Assert.Equal(QualityLevel.Poor, MetricClassifier.Jitter(Stats(30, 30, 10, 20), Ctx(UseProfile.Gaming)).Level);
        Assert.Equal(QualityLevel.Good, MetricClassifier.Jitter(Stats(30, 30, 10, 20), Ctx(UseProfile.Browsing)).Level);
    }

    [Fact]
    public void Dns_failure_and_speed()
    {
        Assert.Equal(QualityLevel.Critical, MetricClassifier.Dns(new DnsCheckResult("x.test", false, 5, [], "fail"), Ctx()).Level);
        var ok = MetricClassifier.Dns(new DnsCheckResult("x.test", true, 12, [Sample.Target], null), Ctx());
        Assert.Equal(QualityLevel.Excellent, ok.Level);
        Assert.Equal(Confidence.Low, ok.Confidence); // one possibly-cached lookup
    }

    [Fact]
    public void Current_usage_is_never_a_quality_grade()
    {
        var a = MetricClassifier.Usage(1_000_000, 50_000, Ctx() with { PlanDownMbps = 400 });
        Assert.Equal(QualityLevel.Informational, a.Level);
        Assert.False(a.IsGraded);
        Assert.Equal("Q.Reason.UsageOfPlan", a.ReasonKey);
    }

    [Fact]
    public void Link_speed_is_compared_with_plan_only_when_plan_is_known()
    {
        Assert.Equal(QualityLevel.Excellent, MetricClassifier.LinkSpeed(1_000_000_000, Ctx()).Level);
        Assert.Equal("Q.Reason.Link", MetricClassifier.LinkSpeed(1_000_000_000, Ctx()).ReasonKey);
        Assert.Equal(QualityLevel.Poor, MetricClassifier.LinkSpeed(100_000_000, Ctx() with { PlanDownMbps = 150 }).Level);
        Assert.Equal(QualityLevel.Unknown, MetricClassifier.LinkSpeed(0, Ctx()).Level);
    }

    [Fact]
    public void Speed_test_uses_plan_ratio_or_absolute_bands()
    {
        Assert.Equal(QualityLevel.NotMeasured, MetricClassifier.SpeedTest(MetricKind.SpeedTestDown, null, Ctx()).Level);
        Assert.Equal(QualityLevel.Excellent, MetricClassifier.SpeedTest(MetricKind.SpeedTestDown, 95, Ctx() with { PlanDownMbps = 100 }).Level);
        Assert.Equal(QualityLevel.Fair, MetricClassifier.SpeedTest(MetricKind.SpeedTestDown, 60, Ctx() with { PlanDownMbps = 100 }).Level);
        Assert.Equal(QualityLevel.Good, MetricClassifier.SpeedTest(MetricKind.SpeedTestDown, 60, Ctx()).Level);
        var old = MetricClassifier.SpeedTest(MetricKind.SpeedTestDown, 60, Ctx() with { MeasuredAt = DateTimeOffset.Now.AddDays(-60) });
        Assert.True(old.Stale);
    }

    [Fact]
    public void Stale_live_data_drops_confidence()
    {
        var c = Ctx() with { MeasuredAt = DateTimeOffset.Now.AddMinutes(-10) };
        var a = MetricClassifier.Rtt(MetricKind.TargetRtt, Stats(30, 30, 10), c);
        Assert.True(a.Stale);
        Assert.Equal(Confidence.Low, a.Confidence);
        Assert.False(a.IsTrustworthy);
    }

    [Fact]
    public void Hops_are_informational_or_unknown()
    {
        Assert.Equal(QualityLevel.Informational, MetricClassifier.Hop(new TraceHop(3, Sample.Target, 40, ProbeStatus.TtlExpired), Ctx()).Level);
        Assert.Equal(QualityLevel.Unknown, MetricClassifier.Hop(new TraceHop(4, null, null, ProbeStatus.Timeout), Ctx()).Level);
    }

    [Fact]
    public void Every_band_set_is_monotonic()
    {
        foreach (var kind in Enum.GetValues<MetricKind>())
            foreach (var p in Enum.GetValues<UseProfile>())
            {
                var bands = MetricPolicy.Bands(kind, p);
                for (int i = 1; i < bands.Count; i++)
                    if (MetricPolicy.DirectionOf(kind) == MetricDirection.HigherIsBetter) Assert.True(bands[i].Limit < bands[i - 1].Limit, $"{kind}/{p}");
                    else Assert.True(bands[i].Limit > bands[i - 1].Limit, $"{kind}/{p}");
            }
    }
}

public class HealthSummaryTests
{
    private static MetricAssessment A(MetricKind k, QualityLevel l, Confidence c = Confidence.High) => new() { Kind = k, Level = l, Confidence = c };

    [Fact]
    public void Overall_is_worst_trustworthy_level_and_always_has_game_caveat()
    {
        var s = HealthSummaryBuilder.Build(true, A(MetricKind.GatewayRtt, QualityLevel.Excellent), A(MetricKind.TargetRtt, QualityLevel.Fair),
            A(MetricKind.PacketLoss, QualityLevel.Excellent), A(MetricKind.Jitter, QualityLevel.Good), null, "T");
        Assert.Equal(QualityLevel.Fair, s.Overall);
        Assert.Contains(s.Parts, p => p.Key == "S.Caveat.NotGame");
        Assert.Contains(s.Parts, p => p.Key == "S.Gw.Fast");
    }

    [Fact]
    public void Low_confidence_outlier_does_not_dominate_trusted_evidence()
    {
        var s = HealthSummaryBuilder.Build(true, A(MetricKind.GatewayRtt, QualityLevel.Excellent), A(MetricKind.TargetRtt, QualityLevel.Good),
            A(MetricKind.PacketLoss, QualityLevel.Excellent), A(MetricKind.Jitter, QualityLevel.Critical, Confidence.Low), null, "T");
        Assert.Equal(QualityLevel.Good, s.Overall);
    }

    [Fact]
    public void Early_low_confidence_readings_never_produce_an_overall_grade()
    {
        var s = HealthSummaryBuilder.Build(true, A(MetricKind.GatewayRtt, QualityLevel.Excellent, Confidence.Low), A(MetricKind.TargetRtt, QualityLevel.Excellent, Confidence.Low),
            A(MetricKind.PacketLoss, QualityLevel.InsufficientData), A(MetricKind.Jitter, QualityLevel.Excellent, Confidence.Low), null, "T");
        Assert.Equal(QualityLevel.InsufficientData, s.Overall);
    }

    [Fact]
    public void Nothing_measured_is_insufficient_and_offline_is_critical()
    {
        var nm = new MetricAssessment { Kind = MetricKind.TargetRtt, Level = QualityLevel.NotMeasured };
        Assert.Equal(QualityLevel.InsufficientData, HealthSummaryBuilder.Build(true, nm, nm, nm, nm, null, "T").Overall);
        Assert.Equal(QualityLevel.Critical, HealthSummaryBuilder.Build(false, nm, nm, nm, nm, null, "T").Overall);
    }
}
