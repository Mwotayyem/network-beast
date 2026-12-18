using System.Net;
using NetworkBeast.Core.Diagnostics;
using NetworkBeast.Core.Models;
using NetworkBeast.Core.Topology;

namespace NetworkBeast.Tests;

public class TopologyTests
{
    private static NetworkSnapshot Snap(AdapterInfo? a, IPAddress? gw, Provenance gwProv = Provenance.WindowsApi) => new()
    {
        Adapters = a is null ? [] : [a],
        ActiveAdapterId = a?.Id,
        Gateway = gw,
        GatewayProvenance = gwProv,
        Timestamp = DateTimeOffset.Now,
    };

    [Fact]
    public void Offline_builds_placeholders_not_guesses()
    {
        var t = TopologyBuilder.Build(Snap(null, null), Sample.TestTarget, null, DateTimeOffset.Now);
        var adapter = t.Node(NodeIds.Adapter)!;
        var gw = t.Node(NodeIds.Gateway)!;
        Assert.True(adapter.IsPlaceholder);
        Assert.Equal(NodeState.Disconnected, adapter.State);
        Assert.True(gw.IsPlaceholder);
        Assert.Null(gw.Identifier);
        Assert.Equal(NodeState.Disconnected, t.Node(NodeIds.Target)!.State);
    }

    [Fact]
    public void Gateway_identity_is_unknown_unless_user_supplied()
    {
        var snap = Snap(Sample.Adapter(gateway: Sample.Gateway), Sample.Gateway);
        var plain = TopologyBuilder.Build(snap, Sample.TestTarget, null, DateTimeOffset.Now);
        Assert.Equal("10.20.30.1", plain.Node(NodeIds.Gateway)!.Identifier);
        Assert.Null(plain.Node(NodeIds.Gateway)!.Secondary);
        Assert.Equal(Provenance.WindowsApi, plain.Node(NodeIds.Gateway)!.Provenance);

        var labelled = TopologyBuilder.Build(snap, Sample.TestTarget, null, DateTimeOffset.Now, "My router (user supplied)");
        Assert.Equal("My router (user supplied)", labelled.Node(NodeIds.Gateway)!.Secondary);
    }

    [Fact]
    public void Adapter_traffic_is_only_drawn_on_local_edges()
    {
        var t = TopologyBuilder.Build(Snap(Sample.Adapter(gateway: Sample.Gateway), Sample.Gateway), Sample.TestTarget, null, DateTimeOffset.Now);
        Assert.True(t.Edge(EdgeIds.PcAdapter)!.CarriesAdapterTraffic);
        Assert.True(t.Edge(EdgeIds.AdapterGateway)!.CarriesAdapterTraffic);
        Assert.False(t.Edge(EdgeIds.GatewayInternet)!.CarriesAdapterTraffic);
        Assert.False(t.Edge(EdgeIds.InternetTarget)!.CarriesAdapterTraffic);
        Assert.Equal(EdgeKind.Logical, t.Edge(EdgeIds.GatewayInternet)!.Kind);
    }

    [Fact]
    public void Hops_appear_only_when_measured_and_timeouts_are_unknown()
    {
        var snap = Snap(Sample.Adapter(gateway: Sample.Gateway), Sample.Gateway);
        var none = TopologyBuilder.Build(snap, Sample.TestTarget, [new TraceHop(1, null, null, ProbeStatus.Timeout)], DateTimeOffset.Now);
        Assert.DoesNotContain(none.Nodes, n => n.Kind == NodeKind.Hop);

        var hops = new[]
        {
            new TraceHop(1, Sample.Gateway, 1, ProbeStatus.TtlExpired),
            new TraceHop(2, IPAddress.Parse("198.51.100.2"), 5, ProbeStatus.TtlExpired),
            new TraceHop(3, null, null, ProbeStatus.Timeout),
            new TraceHop(4, Sample.Target, 20, ProbeStatus.Success),
        };
        var t = TopologyBuilder.Build(snap, Sample.TestTarget, hops, DateTimeOffset.Now);
        var hopNodes = t.Nodes.Where(n => n.Kind == NodeKind.Hop).ToList();
        Assert.Equal(2, hopNodes.Count); // gateway and final target excluded
        Assert.Equal(NodeState.Available, hopNodes[0].State);
        Assert.Equal(NodeState.Unknown, hopNodes[1].State);
        Assert.Equal("*", hopNodes[1].Identifier);
        Assert.Contains(t.Edges, e => e.To == NodeIds.Target && e.Kind == EdgeKind.MeasuredHop);
    }

    [Fact]
    public void Reducer_follows_real_events()
    {
        var t = TopologyBuilder.Build(Snap(Sample.Adapter(gateway: Sample.Gateway), Sample.Gateway), Sample.TestTarget, null, DateTimeOffset.Now);
        var now = DateTimeOffset.Now;
        t = MapStateReducer.Apply(t, new ScanEvent { Kind = ScanEventKind.ScanStarted, Time = now });
        Assert.Equal(NodeState.NotTested, t.Node(NodeIds.Gateway)!.State);

        t = MapStateReducer.Apply(t, new ScanEvent { Kind = ScanEventKind.PhaseStarted, Time = now, Phase = ScanPhase.CheckGateway });
        Assert.Equal(NodeState.Testing, t.Node(NodeIds.Gateway)!.State);
        Assert.Equal(EdgeState.Testing, t.Edge(EdgeIds.AdapterGateway)!.State);

        var probe = new ProbeResult(now, "10.20.30.1", ProbeMethod.Icmp, ProbeStatus.Success, 2);
        t = MapStateReducer.Apply(t, new ScanEvent { Kind = ScanEventKind.ProbeReply, Time = now, Phase = ScanPhase.CheckGateway, Leg = ProbeLeg.Gateway, Probe = probe });
        Assert.Equal(2, t.Node(NodeIds.Gateway)!.RttMs);

        t = MapStateReducer.Apply(t, new ScanEvent { Kind = ScanEventKind.PhaseCompleted, Time = now, Phase = ScanPhase.CheckGateway, Outcome = PhaseOutcome.Inconclusive });
        Assert.Equal(NodeState.Inconclusive, t.Node(NodeIds.Gateway)!.State);

        t = MapStateReducer.Apply(t, new ScanEvent { Kind = ScanEventKind.PhaseStarted, Time = now, Phase = ScanPhase.ProbeTarget });
        t = MapStateReducer.Apply(t, new ScanEvent { Kind = ScanEventKind.PhaseCompleted, Time = now, Phase = ScanPhase.ProbeTarget, Outcome = PhaseOutcome.Success });
        Assert.Equal(NodeState.Available, t.Node(NodeIds.Target)!.State);
        Assert.Equal(NodeState.Available, t.Node(NodeIds.Internet)!.State);
        Assert.Equal(EdgeState.Ok, t.Edge(EdgeIds.AdapterGateway)!.State); // forwarding proven by target reply
        Assert.Equal(NodeState.Inconclusive, t.Node(NodeIds.Gateway)!.State); // still honest about ICMP
    }

    [Fact]
    public void Cancel_clears_testing_states()
    {
        var t = TopologyBuilder.Build(Snap(Sample.Adapter(gateway: Sample.Gateway), Sample.Gateway), Sample.TestTarget, null, DateTimeOffset.Now);
        t = MapStateReducer.Apply(t, new ScanEvent { Kind = ScanEventKind.PhaseStarted, Time = DateTimeOffset.Now, Phase = ScanPhase.ProbeTarget });
        t = MapStateReducer.Apply(t, new ScanEvent { Kind = ScanEventKind.ScanCancelled, Time = DateTimeOffset.Now });
        Assert.DoesNotContain(t.Nodes, n => n.State == NodeState.Testing);
        Assert.DoesNotContain(t.Edges, e => e.State == EdgeState.Testing);
        Assert.Equal(NodeState.Skipped, t.Node(NodeIds.Target)!.State);
    }

    [Fact]
    public async Task Full_scan_through_reducer_ends_with_no_testing_nodes()
    {
        var clock = new FakeClock();
        var orch = new ScanOrchestrator(FakeNetwork.Connected(), new ScriptedPing(clock), new FakeDns(), new FakeTcp(clock), clock);
        var t = TopologyBuilder.Build(FakeNetwork.Connected().GetSnapshot("auto", ""), Sample.TestTarget, null, DateTimeOffset.Now);
        var events = new List<ScanEvent>();
        await orch.RunAsync(new ScanOptions { Target = Sample.TestTarget, ProbeSpacingMs = 0, TargetProbeCount = 3, GatewayProbeCount = 2 }, events.Add, CancellationToken.None);
        foreach (var e in events) t = MapStateReducer.Apply(t, e);
        Assert.DoesNotContain(t.Nodes, n => n.State == NodeState.Testing);
        Assert.All(t.Nodes.Where(n => n.Kind != NodeKind.Computer), n => Assert.Equal(NodeState.Available, n.State));
    }

    [Fact]
    public void Live_stats_with_no_target_replies_is_inconclusive_not_down()
    {
        var t = TopologyBuilder.Build(Snap(Sample.Adapter(gateway: Sample.Gateway), Sample.Gateway), Sample.TestTarget, null, DateTimeOffset.Now);
        var live = TopologyBuilder.ApplyLive(t, new RttStats { Sent = 5, Received = 5, MedianMs = 1 }, new RttStats { Sent = 5, Received = 0, LossPercent = 100 }, RuleThresholds.Default, null, null);
        Assert.Equal(NodeState.Available, live.Node(NodeIds.Gateway)!.State);
        Assert.Equal(NodeState.Inconclusive, live.Node(NodeIds.Target)!.State);
    }
}

public class AnimationTests
{
    [Theory]
    [InlineData(false, true, false, false, true, false, MotionPreference.FollowSystem, MotionMode.Full)]
    [InlineData(false, false, false, false, true, false, MotionPreference.FollowSystem, MotionMode.Reduced)]
    [InlineData(false, false, false, false, true, false, MotionPreference.Full, MotionMode.Full)]
    [InlineData(false, true, false, false, true, false, MotionPreference.Reduced, MotionMode.Reduced)]
    [InlineData(true, true, false, false, true, false, MotionPreference.Full, MotionMode.Static)]   // gaming
    [InlineData(false, true, true, false, true, false, MotionPreference.Full, MotionMode.Static)]   // paused
    [InlineData(false, true, false, true, true, false, MotionPreference.Full, MotionMode.Static)]   // minimized
    [InlineData(false, true, false, false, false, false, MotionPreference.Full, MotionMode.Static)] // hidden
    [InlineData(false, true, false, false, true, true, MotionPreference.FollowSystem, MotionMode.Reduced)] // cpu backoff
    public void Motion_policy(bool gaming, bool sysAnim, bool paused, bool minimized, bool visible, bool backoff, MotionPreference pref, MotionMode expected)
    {
        var mode = MotionPolicy.Decide(new MotionInputs
        {
            GamingActive = gaming, SystemAnimationsEnabled = sysAnim, UserPaused = paused, WindowMinimized = minimized,
            MapVisible = visible, CpuBackoff = backoff, Preference = pref,
        });
        Assert.Equal(expected, mode);
    }

    [Fact]
    public void Flow_visual_is_none_below_floor_and_monotonic_and_capped()
    {
        Assert.Equal(FlowVisual.None, EdgeTrafficAnimationState.For(500, 1_000_000_000));
        Assert.Equal(FlowVisual.None, EdgeTrafficAnimationState.For(double.NaN, 1_000_000_000));
        var low = EdgeTrafficAnimationState.For(50_000, 1_000_000_000);
        var mid = EdgeTrafficAnimationState.For(20_000_000, 1_000_000_000);
        var high = EdgeTrafficAnimationState.For(900_000_000, 1_000_000_000);
        Assert.True(low.ParticleCount <= mid.ParticleCount && mid.ParticleCount <= high.ParticleCount);
        Assert.True(low.SpeedPxPerSec < high.SpeedPxPerSec);
        Assert.True(EdgeTrafficAnimationState.For(50_000_000_000, 1_000_000_000).ParticleCount <= EdgeTrafficAnimationState.MaxParticlesPerDirection);
    }

    [Fact]
    public void Pulse_tracker_follows_sent_and_reply_and_is_bounded()
    {
        var tracker = new PulseTracker();
        var now = DateTimeOffset.Now;
        tracker.Apply(new ScanEvent { Kind = ScanEventKind.ProbeSent, Time = now, Leg = ProbeLeg.Gateway, ProbeSequence = 1 }, 0);
        Assert.Equal(PulseOutcome.Pending, tracker.Snapshot().Single().Outcome);
        Assert.Equal([EdgeIds.PcAdapter, EdgeIds.AdapterGateway], tracker.Snapshot().Single().PathEdgeIds);

        tracker.Apply(new ScanEvent { Kind = ScanEventKind.ProbeReply, Time = now, Leg = ProbeLeg.Gateway, ProbeSequence = 1, Probe = new ProbeResult(now, "x", ProbeMethod.Icmp, ProbeStatus.Timeout, null) }, 0.5);
        Assert.Equal(PulseOutcome.Failure, tracker.Snapshot().Single().Outcome);
        tracker.Prune(0.5 + PulseTracker.ResolvedLingerSeconds + 0.1);
        Assert.Equal(0, tracker.Count);

        for (int i = 0; i < 20; i++) tracker.Apply(new ScanEvent { Kind = ScanEventKind.ProbeSent, Time = now, Leg = ProbeLeg.Target, ProbeSequence = i }, i);
        Assert.Equal(PulseTracker.MaxPulses, tracker.Count);
        tracker.Apply(new ScanEvent { Kind = ScanEventKind.ScanCancelled, Time = now }, 30);
        Assert.Equal(0, tracker.Count);
    }
}
