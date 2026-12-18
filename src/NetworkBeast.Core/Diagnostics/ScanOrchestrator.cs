using System.Globalization;
using System.Net;
using NetworkBeast.Core.Abstractions;
using NetworkBeast.Core.Models;

namespace NetworkBeast.Core.Diagnostics;

public sealed record ScanOptions
{
    public required DiagnosticTarget Target { get; init; }
    public string DnsTestHost { get; init; } = "example.com";
    public int TargetProbeCount { get; init; } = 10;
    public int GatewayProbeCount { get; init; } = 10;
    public int ProbeTimeoutMs { get; init; } = 1000;
    /// <summary>Real pacing between real probes (not an imitation delay).</summary>
    public int ProbeSpacingMs { get; init; } = 200;
    public string PreferredAdapterId { get; init; } = "auto";
    public string ManualGateway { get; init; } = "";
    public RuleThresholds Thresholds { get; init; } = RuleThresholds.Default;
    public int[] TcpFallbackPorts { get; init; } = [443, 80, 53];
}

/// <summary>
/// Runs the 6-phase scan. Every emitted <see cref="ScanEvent"/> corresponds to a real operation
/// (snapshot read, probe sent, reply/timeout received). The UI animates only from these events.
/// </summary>
public sealed class ScanOrchestrator
{
    private readonly INetworkInfoProvider _net;
    private readonly IPingClient _ping;
    private readonly IDnsProbe _dns;
    private readonly ITcpProbe _tcp;
    private readonly IClock _clock;

    public ScanOrchestrator(INetworkInfoProvider net, IPingClient ping, IDnsProbe dns, ITcpProbe tcp, IClock clock)
    {
        _net = net; _ping = ping; _dns = dns; _tcp = tcp; _clock = clock;
    }

    private static string F(double v) => v.ToString("0.#", CultureInfo.InvariantCulture);

    public async Task<ScanReport> RunAsync(ScanOptions o, Action<ScanEvent> sink, CancellationToken ct)
    {
        bool sim = _net.IsSimulated;
        var started = _clock.Now;
        var phases = new List<PhaseResult>();
        var gatewayProbes = new List<ProbeResult>();
        var targetProbes = new List<ProbeResult>();
        DnsCheckResult? dnsResult = null;
        double? tcpRtt = null;
        bool targetSkipped = false;
        bool cancelled = false;
        string? resolvedTarget = null;
        NetworkSnapshot? snap = null;
        AdapterInfo? adapter = null;
        IPAddress? gateway = null;

        void Emit(ScanEvent e) { try { sink(e with { IsSimulated = sim }); } catch { /* UI sink must never break the scan */ } }
        void PhaseStart(ScanPhase p, ProbeLeg leg = ProbeLeg.None) => Emit(new ScanEvent { Kind = ScanEventKind.PhaseStarted, Time = _clock.Now, Phase = p, Leg = leg, MessageKey = $"Scan.Phase.{p}" });
        void PhaseDone(ScanPhase p, PhaseOutcome outcome, string key, params string[] args)
        {
            var now = _clock.Now;
            phases.Add(new PhaseResult(p, outcome, key, args, now));
            Emit(new ScanEvent { Kind = ScanEventKind.PhaseCompleted, Time = now, Phase = p, Outcome = outcome, MessageKey = key, MessageArgs = args, Leg = LegOf(p) });
        }

        Emit(new ScanEvent { Kind = ScanEventKind.ScanStarted, Time = started, MessageKey = "Scan.Started", MessageArgs = [o.Target.DisplayName] });

        try
        {
            // 1. Discover interfaces / route
            PhaseStart(ScanPhase.DiscoverInterfaces, ProbeLeg.Local);
            ct.ThrowIfCancellationRequested();
            snap = await Task.Run(() => _net.GetSnapshot(o.PreferredAdapterId, o.ManualGateway), ct).ConfigureAwait(false);
            adapter = snap.ActiveAdapter;
            gateway = snap.Gateway;
            if (adapter is null)
                PhaseDone(ScanPhase.DiscoverInterfaces, PhaseOutcome.Failed, "Scan.Discover.NoAdapter", snap.Adapters.Count.ToString(CultureInfo.InvariantCulture));
            else
                PhaseDone(ScanPhase.DiscoverInterfaces, PhaseOutcome.Success, "Scan.Discover.Ok", snap.Adapters.Count.ToString(CultureInfo.InvariantCulture), adapter.Name);

            // 2. Verify local adapter
            PhaseStart(ScanPhase.VerifyAdapter, ProbeLeg.Local);
            ct.ThrowIfCancellationRequested();
            if (adapter is null)
                PhaseDone(ScanPhase.VerifyAdapter, PhaseOutcome.Skipped, "Scan.Skipped.NoAdapter");
            else if (adapter.HasApipaOnly)
                PhaseDone(ScanPhase.VerifyAdapter, PhaseOutcome.Failed, "Scan.Adapter.Apipa", adapter.Name);
            else if (!adapter.HasUsableAddress)
                PhaseDone(ScanPhase.VerifyAdapter, PhaseOutcome.Failed, "Scan.Adapter.NoAddress", adapter.Name);
            else
                PhaseDone(ScanPhase.VerifyAdapter, PhaseOutcome.Success, "Scan.Adapter.Ok", adapter.Name, FormatLink(adapter.LinkSpeedBps));

            // 3. Gateway
            PhaseStart(ScanPhase.CheckGateway, ProbeLeg.Gateway);
            if (adapter is null)
                PhaseDone(ScanPhase.CheckGateway, PhaseOutcome.Skipped, "Scan.Skipped.NoAdapter");
            else if (gateway is null)
                PhaseDone(ScanPhase.CheckGateway, PhaseOutcome.Skipped, "Scan.Gateway.Unknown");
            else
            {
                await ProbeSeriesAsync(gateway, o.GatewayProbeCount, o, ProbeLeg.Gateway, ScanPhase.CheckGateway, gatewayProbes, Emit, ct).ConfigureAwait(false);
                var gs = RttStatistics.Compute(gatewayProbes);
                if (gs.Received == 0)
                    PhaseDone(ScanPhase.CheckGateway, PhaseOutcome.Inconclusive, "Scan.Gateway.NoIcmp", gateway.ToString(), gs.Sent.ToString(CultureInfo.InvariantCulture));
                else if (NeedsAttention(Metrics.MetricClassifier.Loss(gs, Ctx(o, adapter, gateway.ToString())), Metrics.MetricClassifier.Rtt(Metrics.MetricKind.GatewayRtt, gs, Ctx(o, adapter, gateway.ToString()))))
                    PhaseDone(ScanPhase.CheckGateway, PhaseOutcome.Attention, "Scan.Gateway.Loss", gateway.ToString(), F(gs.LossPercent), F(gs.AvgMs ?? 0));
                else
                    PhaseDone(ScanPhase.CheckGateway, PhaseOutcome.Success, "Scan.Gateway.Ok", gateway.ToString(), F(gs.AvgMs ?? 0), F(gs.P95Ms ?? 0));
            }

            // 4. DNS readiness (system resolver)
            PhaseStart(ScanPhase.CheckDns, ProbeLeg.Dns);
            if (adapter is null)
                PhaseDone(ScanPhase.CheckDns, PhaseOutcome.Skipped, "Scan.Skipped.NoAdapter");
            else
            {
                Emit(new ScanEvent { Kind = ScanEventKind.ProbeSent, Time = _clock.Now, Phase = ScanPhase.CheckDns, Leg = ProbeLeg.Dns, ProbeSequence = 1, MessageKey = "Scan.Dns.Query", MessageArgs = [o.DnsTestHost] });
                dnsResult = await _dns.ResolveAsync(o.DnsTestHost, Math.Max(1500, o.ProbeTimeoutMs * 2), ct).ConfigureAwait(false);
                var dnsProbe = new ProbeResult(_clock.Now, o.DnsTestHost, ProbeMethod.Dns, dnsResult.Success ? ProbeStatus.Success : ProbeStatus.Error, dnsResult.Success ? dnsResult.ElapsedMs : null, dnsResult.Error);
                Emit(new ScanEvent { Kind = ScanEventKind.ProbeReply, Time = _clock.Now, Phase = ScanPhase.CheckDns, Leg = ProbeLeg.Dns, ProbeSequence = 1, Probe = dnsProbe });
                if (dnsResult.Success)
                    PhaseDone(ScanPhase.CheckDns, Metrics.MetricClassifier.Dns(dnsResult, Ctx(o, adapter, o.DnsTestHost)).Level >= Metrics.QualityLevel.Poor ? PhaseOutcome.Attention : PhaseOutcome.Success, "Scan.Dns.Ok", o.DnsTestHost, F(dnsResult.ElapsedMs), dnsResult.Addresses.Count.ToString(CultureInfo.InvariantCulture));
                else
                    PhaseDone(ScanPhase.CheckDns, PhaseOutcome.Failed, "Scan.Dns.Fail", o.DnsTestHost, dnsResult.Error ?? "?");
            }

            // 5. Selected internet target
            PhaseStart(ScanPhase.ProbeTarget, ProbeLeg.Target);
            IPAddress? targetIp = null;
            if (adapter is null)
            {
                targetSkipped = true;
                PhaseDone(ScanPhase.ProbeTarget, PhaseOutcome.Skipped, "Scan.Skipped.NoAdapter");
            }
            else
            {
                if (IPAddress.TryParse(o.Target.Host, out var literal)) targetIp = literal;
                else
                {
                    var r = await _dns.ResolveAsync(o.Target.Host, Math.Max(1500, o.ProbeTimeoutMs * 2), ct).ConfigureAwait(false);
                    targetIp = r.Success ? r.Addresses.OrderBy(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6).FirstOrDefault() : null;
                }

                if (targetIp is null)
                {
                    targetSkipped = true;
                    PhaseDone(ScanPhase.ProbeTarget, PhaseOutcome.Skipped, "Scan.Target.Unresolved", o.Target.Host);
                }
                else
                {
                    resolvedTarget = targetIp.ToString();
                    await ProbeSeriesAsync(targetIp, o.TargetProbeCount, o, ProbeLeg.Target, ScanPhase.ProbeTarget, targetProbes, Emit, ct).ConfigureAwait(false);
                    var ts = RttStatistics.Compute(targetProbes);
                    if (ts.Received == 0)
                    {
                        // ICMP may be filtered. Try a TCP handshake as a second, independent method.
                        foreach (var port in o.TcpFallbackPorts)
                        {
                            ct.ThrowIfCancellationRequested();
                            Emit(new ScanEvent { Kind = ScanEventKind.ProbeSent, Time = _clock.Now, Phase = ScanPhase.ProbeTarget, Leg = ProbeLeg.Target, ProbeSequence = 1000 + port, MessageKey = "Scan.Target.TcpTry", MessageArgs = [port.ToString(CultureInfo.InvariantCulture)] });
                            var tcp = await _tcp.ConnectAsync(targetIp, port, o.ProbeTimeoutMs, ct).ConfigureAwait(false);
                            Emit(new ScanEvent { Kind = ScanEventKind.ProbeReply, Time = _clock.Now, Phase = ScanPhase.ProbeTarget, Leg = ProbeLeg.Target, ProbeSequence = 1000 + port, Probe = tcp });
                            if (tcp.Ok) { tcpRtt = tcp.RttMs; break; }
                        }
                        if (tcpRtt is double tr)
                            PhaseDone(ScanPhase.ProbeTarget, PhaseOutcome.Inconclusive, "Scan.Target.IcmpBlockedTcpOk", resolvedTarget, F(tr));
                        else
                            PhaseDone(ScanPhase.ProbeTarget, PhaseOutcome.Failed, "Scan.Target.Unreachable", resolvedTarget);
                    }
                    else
                    {
                        var tctx = Ctx(o, adapter, resolvedTarget);
                        bool bad = NeedsAttention(Metrics.MetricClassifier.Loss(ts, tctx), Metrics.MetricClassifier.Rtt(Metrics.MetricKind.TargetRtt, ts, tctx), Metrics.MetricClassifier.Jitter(ts, tctx));
                        PhaseDone(ScanPhase.ProbeTarget, bad ? PhaseOutcome.Attention : PhaseOutcome.Success, "Scan.Target.Ok",
                            resolvedTarget, F(ts.AvgMs ?? 0), F(ts.P95Ms ?? 0), F(ts.JitterProxyMs ?? 0), F(ts.LossPercent));
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            cancelled = true;
        }

        // 6. Aggregate & explain (runs even when cancelled, to finish the timeline honestly)
        bool routeChanged = false;
        if (!cancelled && adapter is not null)
        {
            try
            {
                var after = _net.GetSnapshot(o.PreferredAdapterId, o.ManualGateway);
                routeChanged = after.ActiveAdapterId != adapter.Id || !Equals(after.Gateway, gateway);
            }
            catch { /* best effort */ }
        }

        if (cancelled)
        {
            foreach (var p in Enum.GetValues<ScanPhase>())
                if (phases.All(x => x.Phase != p))
                    phases.Add(new PhaseResult(p, PhaseOutcome.Cancelled, "Scan.Cancelled", [], _clock.Now));
        }

        var gStats = gatewayProbes.Count > 0 ? RttStatistics.Compute(gatewayProbes) : null;
        var tStats = targetProbes.Count > 0 ? RttStatistics.Compute(targetProbes) : null;
        var input = new RuleInput
        {
            Cancelled = cancelled,
            Adapter = adapter,
            Gateway = gateway?.ToString(),
            GatewayStats = gStats,
            Dns = dnsResult,
            TargetStats = tStats,
            TcpFallbackRttMs = tcpRtt,
            TargetSkipped = targetSkipped,
            RouteChangedDuringScan = routeChanged,
        };
        var findings = HealthRules.Evaluate(input, o.Thresholds);
        var verdict = HealthRules.Verdict(input, findings);

        if (!cancelled)
        {
            PhaseStart(ScanPhase.Aggregate);
            PhaseDone(ScanPhase.Aggregate, verdict switch
            {
                HealthVerdict.Healthy => PhaseOutcome.Success,
                HealthVerdict.Attention => PhaseOutcome.Attention,
                _ => PhaseOutcome.Inconclusive,
            }, $"Verdict.{verdict}", findings.Count.ToString(CultureInfo.InvariantCulture));
        }

        var report = new ScanReport
        {
            Id = Guid.NewGuid(),
            Started = started,
            Finished = _clock.Now,
            Cancelled = cancelled,
            IsSimulated = sim,
            Verdict = verdict,
            AdapterName = adapter?.Name,
            AdapterDescription = adapter?.Description,
            LinkSpeedBps = adapter?.LinkSpeedBps ?? 0,
            Gateway = gateway?.ToString(),
            TargetName = o.Target.DisplayName,
            TargetHost = o.Target.Host,
            TargetResolvedAddress = resolvedTarget,
            GatewayStats = gStats,
            TargetStats = tStats,
            TcpFallbackRttMs = tcpRtt,
            Dns = dnsResult,
            GatewayIcmpBlockedButForwarding = gStats is { Sent: > 0, Received: 0 } && (tStats is { Received: > 0 } || tcpRtt is not null),
            RouteChangedDuringScan = routeChanged,
            Phases = phases.OrderBy(p => p.Phase).ToList(),
            Findings = findings,
        };

        Emit(new ScanEvent
        {
            Kind = cancelled ? ScanEventKind.ScanCancelled : ScanEventKind.ScanCompleted,
            Time = _clock.Now,
            Outcome = cancelled ? PhaseOutcome.Cancelled : PhaseOutcome.Success,
            MessageKey = cancelled ? "Scan.Cancelled" : $"Verdict.{verdict}",
            MessageArgs = cancelled ? [] : [findings.Count.ToString(CultureInfo.InvariantCulture)],
        });
        return report;
    }

    private async Task ProbeSeriesAsync(IPAddress address, int count, ScanOptions o, ProbeLeg leg, ScanPhase phase, List<ProbeResult> sink, Action<ScanEvent> emit, CancellationToken ct)
    {
        for (int i = 1; i <= count; i++)
        {
            ct.ThrowIfCancellationRequested();
            emit(new ScanEvent { Kind = ScanEventKind.ProbeSent, Time = _clock.Now, Phase = phase, Leg = leg, ProbeSequence = i, MessageKey = "Scan.ProbeSent", MessageArgs = [address.ToString(), i.ToString(CultureInfo.InvariantCulture), count.ToString(CultureInfo.InvariantCulture)] });
            var r = await _ping.PingAsync(address, o.ProbeTimeoutMs, ct).ConfigureAwait(false);
            if (r.Status == ProbeStatus.Cancelled) ct.ThrowIfCancellationRequested();
            sink.Add(r);
            emit(new ScanEvent { Kind = ScanEventKind.ProbeReply, Time = _clock.Now, Phase = phase, Leg = leg, ProbeSequence = i, Probe = r });
            if (i < count && o.ProbeSpacingMs > 0)
                await Task.Delay(o.ProbeSpacingMs, ct).ConfigureAwait(false);
        }
    }

    private static Metrics.MetricContext Ctx(ScanOptions o, AdapterInfo? adapter, string? target)
        => o.Thresholds.Context(adapter?.Media == AdapterMedia.WiFi, target, "", Metrics.MetricSource.ScanProbe);

    /// <summary>Phase shows "Attention" only when the shared policy grades something Poor or worse.</summary>
    private static bool NeedsAttention(params Metrics.MetricAssessment[] a) => a.Any(x => x.IsGraded && x.Level >= Metrics.QualityLevel.Poor);

    private static ProbeLeg LegOf(ScanPhase p) => p switch
    {
        ScanPhase.DiscoverInterfaces or ScanPhase.VerifyAdapter => ProbeLeg.Local,
        ScanPhase.CheckGateway => ProbeLeg.Gateway,
        ScanPhase.CheckDns => ProbeLeg.Dns,
        ScanPhase.ProbeTarget => ProbeLeg.Target,
        _ => ProbeLeg.None,
    };

    public static string FormatLink(long bps)
    {
        if (bps <= 0) return "?";
        if (bps >= 1_000_000_000) return (bps / 1_000_000_000d).ToString("0.##", CultureInfo.InvariantCulture) + "\u00A0Gbps";
        if (bps >= 1_000_000) return (bps / 1_000_000d).ToString("0.##", CultureInfo.InvariantCulture) + "\u00A0Mbps";
        return (bps / 1000d).ToString("0.##", CultureInfo.InvariantCulture) + "\u00A0Kbps";
    }
}
