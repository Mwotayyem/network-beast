using System.Net;
using NetworkBeast.Core.Diagnostics;
using NetworkBeast.Core.Models;

namespace NetworkBeast.Tests;

public class ScanOrchestratorTests
{
    private static (ScanOrchestrator Orch, FakeClock Clock, ScriptedPing Ping, FakeDns Dns, FakeTcp Tcp, FakeNetwork Net) Make(FakeNetwork? net = null)
    {
        var clock = new FakeClock();
        var ping = new ScriptedPing(clock);
        var dns = new FakeDns();
        var tcp = new FakeTcp(clock);
        net ??= FakeNetwork.Connected();
        return (new ScanOrchestrator(net, ping, dns, tcp, clock), clock, ping, dns, tcp, net);
    }

    private static ScanOptions Opt => new() { Target = Sample.TestTarget, TargetProbeCount = 5, GatewayProbeCount = 3, ProbeSpacingMs = 0 };

    [Fact]
    public async Task Healthy_scan_emits_phases_in_order_and_reports_healthy()
    {
        var (orch, _, ping, _, _, _) = Make();
        ping.Rtt = (a, _) => a.Equals(Sample.Gateway) ? 1 : 20;
        var events = new List<ScanEvent>();
        var report = await orch.RunAsync(Opt, events.Add, CancellationToken.None);

        Assert.Equal(HealthVerdict.Healthy, report.Verdict);
        var started = events.Where(e => e.Kind == ScanEventKind.PhaseStarted).Select(e => e.Phase!.Value).ToList();
        Assert.Equal(Enum.GetValues<ScanPhase>(), started);
        Assert.Equal(ScanEventKind.ScanStarted, events.First().Kind);
        Assert.Equal(ScanEventKind.ScanCompleted, events.Last().Kind);
        Assert.Equal(3, report.GatewayStats!.Sent);
        Assert.Equal(5, report.TargetStats!.Sent);
        Assert.All(report.Phases, p => Assert.Equal(PhaseOutcome.Success, p.Outcome));
        Assert.False(report.IsSimulated);
    }

    [Fact]
    public async Task Every_probe_reply_follows_its_sent_event()
    {
        var (orch, _, _, _, _, _) = Make();
        var events = new List<ScanEvent>();
        await orch.RunAsync(Opt, events.Add, CancellationToken.None);
        var sent = events.Select((e, i) => (e, i)).Where(x => x.e.Kind == ScanEventKind.ProbeSent).ToList();
        foreach (var (e, i) in sent)
        {
            int reply = events.FindIndex(i, x => x.Kind == ScanEventKind.ProbeReply && x.Leg == e.Leg && x.ProbeSequence == e.ProbeSequence);
            Assert.True(reply > i);
        }
    }

    [Fact]
    public async Task Offline_skips_remaining_phases_honestly()
    {
        var net = new FakeNetwork { SnapshotFactory = () => new NetworkSnapshot { Adapters = [], Timestamp = DateTimeOffset.Now } };
        var (orch, _, ping, _, _, _) = Make(net);
        var report = await orch.RunAsync(Opt, _ => { }, CancellationToken.None);
        Assert.Empty(ping.Calls);
        Assert.Equal(PhaseOutcome.Failed, report.Phases.Single(p => p.Phase == ScanPhase.DiscoverInterfaces).Outcome);
        Assert.Equal(PhaseOutcome.Skipped, report.Phases.Single(p => p.Phase == ScanPhase.CheckGateway).Outcome);
        Assert.Equal(PhaseOutcome.Skipped, report.Phases.Single(p => p.Phase == ScanPhase.ProbeTarget).Outcome);
        Assert.Equal(HealthVerdict.Attention, report.Verdict);
        Assert.Contains(report.Findings, f => f.RuleId == "offline");
    }

    [Fact]
    public async Task Icmp_blocked_target_uses_tcp_fallback_and_is_inconclusive_not_down()
    {
        var (orch, _, ping, _, tcp, _) = Make();
        ping.Status = (a, _) => a.Equals(Sample.Target) ? ProbeStatus.Timeout : ProbeStatus.Success;
        tcp.Succeed = true;
        var report = await orch.RunAsync(Opt, _ => { }, CancellationToken.None);
        Assert.Equal(PhaseOutcome.Inconclusive, report.Phases.Single(p => p.Phase == ScanPhase.ProbeTarget).Outcome);
        Assert.Equal(25, report.TcpFallbackRttMs);
        Assert.Contains(report.Findings, f => f.RuleId == "target-icmp-blocked");
        Assert.DoesNotContain(report.Findings, f => f.RuleId == "target-unreachable");
        Assert.Equal(HealthVerdict.Inconclusive, report.Verdict);
    }

    [Fact]
    public async Task Gateway_silent_but_forwarding_is_info_only()
    {
        var (orch, _, ping, _, _, _) = Make();
        ping.Status = (a, _) => a.Equals(Sample.Gateway) ? ProbeStatus.Timeout : ProbeStatus.Success;
        var report = await orch.RunAsync(Opt, _ => { }, CancellationToken.None);
        Assert.True(report.GatewayIcmpBlockedButForwarding);
        Assert.Contains(report.Findings, f => f.RuleId == "gateway-icmp-blocked" && f.Severity == FindingSeverity.Info);
        Assert.Equal(HealthVerdict.Healthy, report.Verdict);
    }

    [Fact]
    public async Task Unreachable_target_with_no_tcp_is_critical()
    {
        var (orch, _, ping, _, tcp, _) = Make();
        ping.Status = (a, _) => a.Equals(Sample.Target) ? ProbeStatus.Timeout : ProbeStatus.Success;
        tcp.Succeed = false;
        var report = await orch.RunAsync(Opt, _ => { }, CancellationToken.None);
        Assert.Equal(3, tcp.Calls);
        Assert.Contains(report.Findings, f => f.RuleId == "target-unreachable" && f.Severity == FindingSeverity.Critical);
    }

    [Fact]
    public async Task Dns_failure_is_reported_and_name_target_skipped()
    {
        var (orch, _, _, dns, _, _) = Make();
        dns.Succeed = false;
        var opt = Opt with { Target = new DiagnosticTarget("n", "Named", "test.invalid") };
        var report = await orch.RunAsync(opt, _ => { }, CancellationToken.None);
        Assert.Equal(PhaseOutcome.Failed, report.Phases.Single(p => p.Phase == ScanPhase.CheckDns).Outcome);
        Assert.Equal(PhaseOutcome.Skipped, report.Phases.Single(p => p.Phase == ScanPhase.ProbeTarget).Outcome);
        Assert.Contains(report.Findings, f => f.RuleId == "dns-fail");
    }

    [Fact]
    public async Task Cancel_mid_probe_marks_remaining_phases_cancelled()
    {
        var (orch, _, ping, _, _, _) = Make();
        using var cts = new CancellationTokenSource();
        var gate = new TaskCompletionSource();
        ping.BeforeReply = a => a.Equals(Sample.Target) ? gate.Task : Task.CompletedTask;
        var events = new List<ScanEvent>();
        var run = orch.RunAsync(Opt, e => { lock (events) events.Add(e); if (e.Kind == ScanEventKind.ProbeSent && e.Leg == ProbeLeg.Target) cts.Cancel(); }, cts.Token);
        var report = await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(report.Cancelled);
        Assert.Equal(HealthVerdict.Inconclusive, report.Verdict);
        Assert.Equal(ScanEventKind.ScanCancelled, events.Last().Kind);
        Assert.Equal(PhaseOutcome.Cancelled, report.Phases.Single(p => p.Phase == ScanPhase.ProbeTarget).Outcome);
        Assert.Equal(PhaseOutcome.Cancelled, report.Phases.Single(p => p.Phase == ScanPhase.Aggregate).Outcome);
    }

    [Fact]
    public async Task Route_change_during_scan_is_inconclusive()
    {
        int calls = 0;
        var a = Sample.Adapter(id: "a", gateway: Sample.Gateway);
        var b = Sample.Adapter(id: "b", name: "Other", gateway: IPAddress.Parse("10.77.0.1"));
        var net = new FakeNetwork
        {
            SnapshotFactory = () =>
            {
                var ad = Interlocked.Increment(ref calls) == 1 ? a : b;
                return new NetworkSnapshot { Adapters = [ad], ActiveAdapterId = ad.Id, Gateway = ad.Gateways[0], Timestamp = DateTimeOffset.Now };
            },
        };
        var (orch, _, _, _, _, _) = Make(net);
        var report = await orch.RunAsync(Opt, _ => { }, CancellationToken.None);
        Assert.True(report.RouteChangedDuringScan);
        Assert.Equal(HealthVerdict.Inconclusive, report.Verdict);
    }

    [Fact]
    public async Task Simulated_provider_marks_events_and_report()
    {
        var net = FakeNetwork.Connected();
        net.IsSimulated = true;
        var (orch, _, _, _, _, _) = Make(net);
        var events = new List<ScanEvent>();
        var report = await orch.RunAsync(Opt, events.Add, CancellationToken.None);
        Assert.True(report.IsSimulated);
        Assert.All(events, e => Assert.True(e.IsSimulated));
    }

    [Fact]
    public async Task Sink_exceptions_do_not_break_the_scan()
    {
        var (orch, _, _, _, _, _) = Make();
        var report = await orch.RunAsync(Opt, _ => throw new InvalidOperationException("ui"), CancellationToken.None);
        Assert.Equal(HealthVerdict.Healthy, report.Verdict);
    }
}

public class HealthRulesTests
{
    private static RttStats Good => new() { Sent = 10, Received = 10, AvgMs = 20, P95Ms = 25, MedianMs = 20, JitterProxyMs = 2 };

    [Fact]
    public void Unconfigured_plan_speed_produces_no_plan_finding()
    {
        var input = new RuleInput { Adapter = Sample.Adapter(link: 100_000_000), Gateway = "10.20.30.1", TargetStats = Good };
        var findings = HealthRules.Evaluate(input, RuleThresholds.Default);
        Assert.DoesNotContain(findings, f => f.RuleId == "link-below-plan");
        Assert.Contains(findings, f => f.RuleId == "ethernet-100");
    }

    [Fact]
    public void Configured_plan_above_link_produces_attention()
    {
        var input = new RuleInput { Adapter = Sample.Adapter(link: 100_000_000), Gateway = "10.20.30.1", TargetStats = Good };
        var findings = HealthRules.Evaluate(input, RuleThresholds.Default with { PlanDownMbps = 300 });
        var f = Assert.Single(findings, x => x.RuleId == "link-below-plan");
        Assert.Equal(["100", "300"], f.EvidenceArgs);
    }

    [Fact]
    public void Healthy_requires_positive_target_evidence()
    {
        var noTarget = new RuleInput { Adapter = Sample.Adapter(), Gateway = "10.20.30.1" };
        Assert.Equal(HealthVerdict.Inconclusive, HealthRules.Verdict(noTarget, HealthRules.Evaluate(noTarget, RuleThresholds.Default)));
        var ok = noTarget with { TargetStats = Good };
        Assert.Equal(HealthVerdict.Healthy, HealthRules.Verdict(ok, HealthRules.Evaluate(ok, RuleThresholds.Default)));
    }

    [Fact]
    public void Findings_follow_the_shared_profile_policy()
    {
        var bad = new RttStats { Sent = 20, Received = 18, LossPercent = 10, AvgMs = 90, P95Ms = 150, MedianMs = 85, JitterProxyMs = 40 };
        var input = new RuleInput { Adapter = Sample.Adapter(), Gateway = "10.20.30.1", TargetStats = bad };
        var gaming = HealthRules.Evaluate(input, RuleThresholds.Default with { Profile = NetworkBeast.Core.Metrics.UseProfile.Gaming });
        Assert.Contains(gaming, f => f.RuleId == "target-loss" && f.Severity == FindingSeverity.Critical);
        Assert.Contains(gaming, f => f.RuleId == "target-rtt" && f.Severity == FindingSeverity.Attention);
        Assert.Contains(gaming, f => f.RuleId == "target-jitter" && f.Severity == FindingSeverity.Attention);
        var browsing = HealthRules.Evaluate(input, RuleThresholds.Default).Select(f => (f.RuleId, f.Severity)).ToList();
        Assert.DoesNotContain(browsing, f => f.RuleId == "target-rtt");                      // 85 ms is Good for browsing
        Assert.Contains(("target-jitter", FindingSeverity.Info), browsing);                  // Fair → note only
    }
    [Fact]
    public void Findings_are_sorted_by_severity()
    {
        var input = new RuleInput { Adapter = Sample.Adapter(media: AdapterMedia.WiFi), Gateway = "10.20.30.1", Dns = new DnsCheckResult("x", false, 5, [], "fail"), TargetStats = Good };
        var f = HealthRules.Evaluate(input, RuleThresholds.Default);
        Assert.Equal(FindingSeverity.Critical, f[0].Severity);
        Assert.Equal(FindingSeverity.Info, f[^1].Severity);
    }
}
