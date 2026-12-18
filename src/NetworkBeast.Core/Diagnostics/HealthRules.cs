using System.Globalization;
using NetworkBeast.Core.Models;

namespace NetworkBeast.Core.Diagnostics;

/// <summary>
/// Context for rules. Quality bands come from <see cref="Metrics.MetricPolicy"/> for the chosen use profile, so
/// scan findings, live badges, map nodes and reports all share one policy.
/// </summary>
public sealed record RuleThresholds(Metrics.UseProfile Profile, double? PlanDownMbps, double? PlanUpMbps)
{
    public static RuleThresholds From(AppSettings s) => new(s.Profile, s.PlanDownMbps, s.PlanUpMbps);
    public static RuleThresholds Default { get; } = new(Metrics.UseProfile.Browsing, null, null);

    public Metrics.MetricContext Context(bool wireless, string? target, string window, Metrics.MetricSource source) => new()
    {
        Profile = Profile, WirelessLink = wireless, Target = target, Window = window, Source = source,
        PlanDownMbps = PlanDownMbps, PlanUpMbps = PlanUpMbps, MeasuredAt = DateTimeOffset.Now,
    };
}

/// <summary>Facts a rule can look at. Everything here was measured or read from Windows during the scan.</summary>
public sealed record RuleInput
{
    public bool Cancelled { get; init; }
    public AdapterInfo? Adapter { get; init; }
    public string? Gateway { get; init; }
    public RttStats? GatewayStats { get; init; }
    public DnsCheckResult? Dns { get; init; }
    public RttStats? TargetStats { get; init; }
    public double? TcpFallbackRttMs { get; init; }
    public bool TargetSkipped { get; init; }
    public bool RouteChangedDuringScan { get; init; }
}

public interface IDiagnosticRule
{
    string Id { get; }
    IEnumerable<Finding> Evaluate(RuleInput input, RuleThresholds t);
}

/// <summary>Deterministic, explainable rule set. No AI, no cloud: thresholds and evidence only.</summary>
public static class HealthRules
{
    private static string F(double v) => v.ToString("0.#", CultureInfo.InvariantCulture);

    public static IReadOnlyList<IDiagnosticRule> All { get; } =
    [
        new Rule("offline", (i, t) => i.Adapter is null && !i.Cancelled
            ? [new Finding { RuleId = "offline", Severity = FindingSeverity.Critical, TitleKey = "F.Offline.Title", EvidenceKey = "F.Offline.Evidence", ActionKey = "F.Offline.Action" }]
            : []),

        new Rule("apipa", (i, t) => i.Adapter is { HasApipaOnly: true }
            ? [new Finding { RuleId = "apipa", Severity = FindingSeverity.Critical, TitleKey = "F.Apipa.Title", EvidenceKey = "F.Apipa.Evidence", ActionKey = "F.Apipa.Action" }]
            : []),

        new Rule("link-below-plan", (i, t) =>
        {
            if (i.Adapter is not { LinkSpeedBps: > 0 } a || t.PlanDownMbps is not double plan) return [];
            double linkMbps = a.LinkSpeedBps / 1_000_000d;
            return linkMbps < plan
                ? [new Finding { RuleId = "link-below-plan", Severity = FindingSeverity.Attention, TitleKey = "F.LinkBelowPlan.Title", EvidenceKey = "F.LinkBelowPlan.Evidence", EvidenceArgs = [F(linkMbps), F(plan)], CaveatKey = "F.LinkBelowPlan.Caveat", ActionKey = "F.LinkBelowPlan.Action" }]
                : [];
        }),

        new Rule("ethernet-100", (i, t) =>
        {
            if (i.Adapter is not { Media: AdapterMedia.Ethernet, LinkSpeedBps: > 0 and <= 100_000_000 } a || t.PlanDownMbps is not null) return [];
            return [new Finding { RuleId = "ethernet-100", Severity = FindingSeverity.Info, TitleKey = "F.Ethernet100.Title", EvidenceKey = "F.Ethernet100.Evidence", EvidenceArgs = [F(a.LinkSpeedBps / 1_000_000d)], ActionKey = "F.Ethernet100.Action" }];
        }),

        new Rule("wifi", (i, t) => i.Adapter is { Media: AdapterMedia.WiFi }
            ? [new Finding { RuleId = "wifi", Severity = FindingSeverity.Info, TitleKey = "F.Wifi.Title", EvidenceKey = "F.Wifi.Evidence", ActionKey = "F.Wifi.Action" }]
            : []),

        new Rule("virtual", (i, t) => i.Adapter is { LikelyVirtual: true } a
            ? [new Finding { RuleId = "virtual", Severity = FindingSeverity.Info, TitleKey = "F.Virtual.Title", EvidenceKey = "F.Virtual.Evidence", EvidenceArgs = [a.Name], CaveatKey = "F.Virtual.Caveat" }]
            : []),

        new Rule("no-gateway", (i, t) => i.Adapter is not null && i.Gateway is null
            ? [new Finding { RuleId = "no-gateway", Severity = FindingSeverity.Attention, TitleKey = "F.NoGateway.Title", EvidenceKey = "F.NoGateway.Evidence", ActionKey = "F.NoGateway.Action" }]
            : []),

        new Rule("gateway", (i, t) =>
        {
            if (i.GatewayStats is not { Sent: > 0 } g) return [];
            var list = new List<Finding>();
            bool targetOk = i.TargetStats is { Received: > 0 } || i.TcpFallbackRttMs is not null;
            if (g.Received == 0)
            {
                list.Add(targetOk
                    ? new Finding { RuleId = "gateway-icmp-blocked", Severity = FindingSeverity.Info, TitleKey = "F.GatewayIcmpBlocked.Title", EvidenceKey = "F.GatewayIcmpBlocked.Evidence", CaveatKey = "F.GatewayIcmpBlocked.Caveat" }
                    : new Finding { RuleId = "gateway-silent", Severity = FindingSeverity.Attention, TitleKey = "F.GatewaySilent.Title", EvidenceKey = "F.GatewaySilent.Evidence", CaveatKey = "F.GatewayIcmpBlocked.Caveat", ActionKey = "F.GatewaySilent.Action" });
                return list;
            }
            var ctx = t.Context(i.Adapter?.Media == AdapterMedia.WiFi, i.Gateway, "", Metrics.MetricSource.ScanProbe);
            var loss = Metrics.MetricClassifier.Loss(g, ctx);
            if (SeverityFor(loss, critical: true) is { } ls)
                list.Add(new Finding { RuleId = "gateway-loss", Severity = ls, TitleKey = "F.GatewayLoss.Title", EvidenceKey = "F.GatewayLoss.Evidence", EvidenceArgs = [F(g.LossPercent), g.Sent.ToString(CultureInfo.InvariantCulture)], ActionKey = "F.GatewayLoss.Action" });
            var rtt = Metrics.MetricClassifier.Rtt(Metrics.MetricKind.GatewayRtt, g, ctx);
            if (SeverityFor(rtt, critical: false) is { } rs)
                list.Add(new Finding { RuleId = "gateway-rtt", Severity = rs, TitleKey = "F.GatewayRtt.Title", EvidenceKey = "F.GatewayRtt.Evidence", EvidenceArgs = [F(g.MedianMs ?? 0), g.Received.ToString(CultureInfo.InvariantCulture), F(g.P95Ms ?? 0)], CaveatKey = "F.GatewayRtt.Caveat", ActionKey = "F.GatewayRtt.Action" });
            return list;
        }),

        new Rule("dns", (i, t) =>
        {
            if (i.Dns is null) return [];
            if (!i.Dns.Success)
                return [new Finding { RuleId = "dns-fail", Severity = FindingSeverity.Critical, TitleKey = "F.DnsFail.Title", EvidenceKey = "F.DnsFail.Evidence", EvidenceArgs = [i.Dns.HostName], CaveatKey = "F.DnsFail.Caveat", ActionKey = "F.DnsFail.Action" }];
            if (Metrics.MetricClassifier.Dns(i.Dns, t.Context(false, i.Dns.HostName, "", Metrics.MetricSource.ScanProbe)).Level >= Metrics.QualityLevel.Poor)
                return [new Finding { RuleId = "dns-slow", Severity = FindingSeverity.Info, TitleKey = "F.DnsSlow.Title", EvidenceKey = "F.DnsSlow.Evidence", EvidenceArgs = [F(i.Dns.ElapsedMs)], CaveatKey = "F.DnsSlow.Caveat" }];
            return [];
        }),

        new Rule("target", (i, t) =>
        {
            if (i.TargetSkipped || i.Cancelled) return [];
            if (i.TargetStats is not { Sent: > 0 } s) return [];
            var list = new List<Finding>();
            if (s.Received == 0)
            {
                list.Add(i.TcpFallbackRttMs is double tcp
                    ? new Finding { RuleId = "target-icmp-blocked", Severity = FindingSeverity.Info, TitleKey = "F.TargetIcmpBlocked.Title", EvidenceKey = "F.TargetIcmpBlocked.Evidence", EvidenceArgs = [F(tcp)], CaveatKey = "F.TargetIcmpBlocked.Caveat" }
                    : new Finding { RuleId = "target-unreachable", Severity = FindingSeverity.Critical, TitleKey = "F.TargetUnreachable.Title", EvidenceKey = "F.TargetUnreachable.Evidence", CaveatKey = "F.TargetUnreachable.Caveat", ActionKey = "F.TargetUnreachable.Action" });
                return list;
            }
            var ctx = t.Context(i.Adapter?.Media == AdapterMedia.WiFi, null, "", Metrics.MetricSource.ScanProbe);
            var loss = Metrics.MetricClassifier.Loss(s, ctx);
            if (SeverityFor(loss, critical: true) is { } ls)
                list.Add(new Finding { RuleId = "target-loss", Severity = ls, TitleKey = "F.TargetLoss.Title", EvidenceKey = "F.TargetLoss.Evidence", EvidenceArgs = [F(s.LossPercent), s.Sent.ToString(CultureInfo.InvariantCulture)], CaveatKey = "F.TargetLoss.Caveat", ActionKey = "F.TargetLoss.Action" });
            var rtt = Metrics.MetricClassifier.Rtt(Metrics.MetricKind.TargetRtt, s, ctx);
            if (SeverityFor(rtt, critical: false) is { } rs)
                list.Add(new Finding { RuleId = "target-rtt", Severity = rs, TitleKey = "F.TargetRtt.Title", EvidenceKey = "F.TargetRtt.Evidence", EvidenceArgs = [F(s.MedianMs ?? 0), s.Received.ToString(CultureInfo.InvariantCulture), F(s.P95Ms ?? 0)], CaveatKey = "F.TargetRtt.Caveat", ActionKey = "F.TargetRtt.Action" });
            var jit = Metrics.MetricClassifier.Jitter(s, ctx);
            if (SeverityFor(jit, critical: false) is { } js)
                list.Add(new Finding { RuleId = "target-jitter", Severity = js, TitleKey = "F.Jitter.Title", EvidenceKey = "F.Jitter.Evidence", EvidenceArgs = [F(s.JitterProxyMs ?? 0), s.Received.ToString(CultureInfo.InvariantCulture)], CaveatKey = "F.Jitter.Caveat", ActionKey = "F.Jitter.Action" });
            return list;
        }),

        new Rule("route-changed", (i, t) => i.RouteChangedDuringScan
            ? [new Finding { RuleId = "route-changed", Severity = FindingSeverity.Attention, TitleKey = "F.RouteChanged.Title", EvidenceKey = "F.RouteChanged.Evidence", ActionKey = "F.RouteChanged.Action" }]
            : []),
    ];

    /// <summary>Shared mapping from a quality grade to a finding severity (Fair = note, Poor = attention).</summary>
    public static FindingSeverity? SeverityFor(Metrics.MetricAssessment a, bool critical) => a.Level switch
    {
        Metrics.QualityLevel.Fair => FindingSeverity.Info,
        Metrics.QualityLevel.Poor => FindingSeverity.Attention,
        Metrics.QualityLevel.Critical => critical ? FindingSeverity.Critical : FindingSeverity.Attention,
        _ => null,
    };

    public static IReadOnlyList<Finding> Evaluate(RuleInput input, RuleThresholds thresholds)
        => All.SelectMany(r => r.Evaluate(input, thresholds)).OrderByDescending(f => f.Severity).ToList();

    /// <summary>Conservative verdict. Healthy requires positive ICMP evidence to the target.</summary>
    public static HealthVerdict Verdict(RuleInput input, IReadOnlyList<Finding> findings)
    {
        if (input.Cancelled || input.RouteChangedDuringScan) return HealthVerdict.Inconclusive;
        if (findings.Any(f => f.Severity >= FindingSeverity.Attention)) return HealthVerdict.Attention;
        if (input.TargetStats is { Received: > 0 }) return HealthVerdict.Healthy;
        return HealthVerdict.Inconclusive;
    }

    private sealed class Rule(string id, Func<RuleInput, RuleThresholds, IEnumerable<Finding>> eval) : IDiagnosticRule
    {
        public string Id => id;
        public IEnumerable<Finding> Evaluate(RuleInput input, RuleThresholds t) => eval(input, t);
    }
}
