using System.Net;
using NetworkBeast.Core.Diagnostics;
using NetworkBeast.Core.Models;

namespace NetworkBeast.Core.Topology;

/// <summary>
/// Builds the bounded logical topology from real snapshot data. Unknown parts become explicit
/// placeholders; nothing is guessed (no vendor, no server identity, no physical path).
/// </summary>
public static class TopologyBuilder
{
    public static Topology Build(NetworkSnapshot snapshot, DiagnosticTarget target, IReadOnlyList<TraceHop>? measuredHops, DateTimeOffset now, string? userSuppliedRouterLabel = null)
    {
        var adapter = snapshot.ActiveAdapter;
        var nodes = new List<MapNode>
        {
            new()
            {
                Id = NodeIds.Computer, Kind = NodeKind.Computer, RoleKey = "Map.Node.Computer",
                State = NodeState.Available, Provenance = Provenance.WindowsApi,
            },
            adapter is null
                ? new MapNode { Id = NodeIds.Adapter, Kind = NodeKind.Adapter, RoleKey = "Map.Node.Adapter", State = NodeState.Disconnected, IsPlaceholder = true }
                : new MapNode
                {
                    Id = NodeIds.Adapter, Kind = NodeKind.Adapter, RoleKey = "Map.Node.Adapter",
                    Identifier = adapter.Name,
                    Secondary = adapter.LinkSpeedBps > 0 ? ScanOrchestrator.FormatLink(adapter.LinkSpeedBps) : null,
                    State = adapter.HasUsableAddress ? NodeState.Available : NodeState.Degraded,
                    Provenance = snapshot.IsSimulated ? Provenance.Simulated : Provenance.WindowsApi,
                },
            snapshot.Gateway is null
                ? new MapNode { Id = NodeIds.Gateway, Kind = NodeKind.Gateway, RoleKey = "Map.Node.Gateway", State = adapter is null ? NodeState.Disconnected : NodeState.Unknown, IsPlaceholder = true }
                : new MapNode
                {
                    Id = NodeIds.Gateway, Kind = NodeKind.Gateway, RoleKey = "Map.Node.Gateway",
                    Identifier = snapshot.Gateway.ToString(),
                    Secondary = string.IsNullOrWhiteSpace(userSuppliedRouterLabel) ? null : userSuppliedRouterLabel,
                    State = NodeState.NotTested,
                    Provenance = snapshot.IsSimulated ? Provenance.Simulated : snapshot.GatewayProvenance,
                },
            new()
            {
                Id = NodeIds.Internet, Kind = NodeKind.Internet, RoleKey = "Map.Node.Internet",
                State = adapter is null ? NodeState.Disconnected : NodeState.NotTested, Provenance = Provenance.Unknown,
            },
            new()
            {
                Id = NodeIds.Target, Kind = NodeKind.Target, RoleKey = "Map.Node.Target",
                Identifier = target.Host, Secondary = target.DisplayName,
                State = adapter is null ? NodeState.Disconnected : NodeState.NotTested, Provenance = Provenance.UserSupplied,
            },
        };

        var edges = new List<MapEdge>
        {
            new() { Id = EdgeIds.PcAdapter, From = NodeIds.Computer, To = NodeIds.Adapter, Kind = EdgeKind.Internal, CarriesAdapterTraffic = adapter is not null, State = adapter is null ? EdgeState.Failed : EdgeState.Idle },
            new() { Id = EdgeIds.AdapterGateway, From = NodeIds.Adapter, To = NodeIds.Gateway, Kind = EdgeKind.LocalLink, CarriesAdapterTraffic = adapter is not null && snapshot.Gateway is not null, State = snapshot.Gateway is null ? EdgeState.Unknown : EdgeState.Idle },
            new() { Id = EdgeIds.GatewayInternet, From = NodeIds.Gateway, To = NodeIds.Internet, Kind = EdgeKind.Logical, State = EdgeState.Idle },
            new() { Id = EdgeIds.InternetTarget, From = NodeIds.Internet, To = NodeIds.Target, Kind = EdgeKind.Logical, State = EdgeState.Idle },
        };

        if (measuredHops is { Count: > 0 } && measuredHops.Any(h => h.Responded))
        {
            string prev = NodeIds.Gateway;
            foreach (var hop in measuredHops.OrderBy(h => h.Ttl))
            {
                if (hop.Address is not null && snapshot.Gateway is not null && hop.Address.Equals(snapshot.Gateway)) continue;
                bool isFinal = hop.Status == ProbeStatus.Success;
                if (isFinal) break; // final reply is the target itself
                var id = NodeIds.Hop(hop.Ttl);
                nodes.Add(new MapNode
                {
                    Id = id, Kind = NodeKind.Hop, RoleKey = "Map.Node.Hop", HopTtl = hop.Ttl,
                    Identifier = hop.Responded ? hop.Address!.ToString() : "*",
                    State = hop.Responded ? NodeState.Available : NodeState.Unknown,
                    RttMs = hop.RttMs, LastProbe = now, Provenance = hop.Responded ? Provenance.Measured : Provenance.Unknown,
                    IsPlaceholder = !hop.Responded,
                });
                edges.Add(new MapEdge { Id = $"{prev}-{id}", From = prev, To = id, Kind = EdgeKind.MeasuredHop, State = hop.Responded ? EdgeState.Ok : EdgeState.Unknown });
                prev = id;
            }
            if (prev != NodeIds.Gateway)
                edges.Add(new MapEdge { Id = $"{prev}-{NodeIds.Target}", From = prev, To = NodeIds.Target, Kind = EdgeKind.MeasuredHop, State = EdgeState.Ok });
        }

        return new Topology(nodes, edges, now, snapshot.IsSimulated);
    }

    public const int MaxDevicesOnMap = 12;

    /// <summary>
    /// Adds observed LAN devices around the gateway as logical relationships. No per-device traffic is implied:
    /// adapter counters belong to this PC only. Order: reachable first, then most recently seen.
    /// </summary>
    public static Topology WithDevices(Topology t, IEnumerable<Devices.DeviceRecord> devices, DateTimeOffset now)
    {
        if (t.Node(NodeIds.Gateway) is not { IsPlaceholder: false }) return t;
        var pick = devices.Where(d => !d.IsGateway && !d.IsThisPc)
            .OrderBy(d => d.Presence(now)).ThenByDescending(d => d.LastSeen).Take(MaxDevicesOnMap).ToList();
        var nodes = t.Nodes.ToList();
        var edges = t.Edges.ToList();
        foreach (var d in pick)
        {
            var id = NodeIds.Device(d.Id);
            var presence = d.Presence(now);
            nodes.Add(new MapNode
            {
                Id = id, Kind = NodeKind.Device, RoleKey = $"DeviceType.{d.Type}", DeviceId = d.Id, DeviceType = d.Type,
                Identifier = d.DisplayName ?? d.IPv4, Secondary = d.IPv4,
                State = presence == Devices.PresenceState.ReachableNow ? NodeState.Available : presence == Devices.PresenceState.RecentlySeen ? NodeState.NotTested : NodeState.Unknown,
                LastProbe = d.LastReachable ?? d.LastSeen, Provenance = Provenance.Measured,
            });
        }
        // Logical links: a device reached through a relay (repeater) hangs off that relay when it is on the map too.
        var onMap = pick.Select(d => d.Id).ToHashSet();
        foreach (var d in pick)
        {
            var id = NodeIds.Device(d.Id);
            var from = d.ViaDeviceId is { } via && onMap.Contains(via) ? NodeIds.Device(via) : NodeIds.Gateway;
            edges.Add(new MapEdge { Id = $"{from}-{id}", From = from, To = id, Kind = EdgeKind.LanDevice, State = EdgeState.Idle });
        }
        return t with { Nodes = nodes, Edges = edges };
    }

    /// <summary>Edges that a probe on the given leg conceptually traverses (for pulse animation).</summary>
    public static IReadOnlyList<string> PathFor(ProbeLeg leg) => leg switch
    {
        ProbeLeg.Local => [EdgeIds.PcAdapter],
        ProbeLeg.Gateway => [EdgeIds.PcAdapter, EdgeIds.AdapterGateway],
        ProbeLeg.Dns => [EdgeIds.PcAdapter, EdgeIds.AdapterGateway, EdgeIds.GatewayInternet],
        ProbeLeg.Target => [EdgeIds.PcAdapter, EdgeIds.AdapterGateway, EdgeIds.GatewayInternet, EdgeIds.InternetTarget],
        _ => [],
    };

    /// <summary>Apply live-monitor statistics (outside scans) to gateway/target node states.</summary>
    public static Topology ApplyLive(Topology t, RttStats? gateway, RttStats? target, RuleThresholds th, DateTimeOffset? gatewayLast, DateTimeOffset? targetLast, bool wireless = false)
    {
        var nodes = t.Nodes.ToList();
        var edges = t.Edges.ToList();

        void SetNode(string id, NodeState s, double? rtt, DateTimeOffset? last)
        {
            int i = nodes.FindIndex(n => n.Id == id);
            if (i >= 0 && !nodes[i].IsPlaceholder) nodes[i] = nodes[i] with { State = s, RttMs = rtt ?? nodes[i].RttMs, LastProbe = last ?? nodes[i].LastProbe };
        }
        void SetEdge(string id, EdgeState s)
        {
            int i = edges.FindIndex(e => e.Id == id);
            if (i >= 0) edges[i] = edges[i] with { State = s };
        }

        bool targetReachable = target is { Received: > 0 };
        if (gateway is { Sent: > 0 } g)
        {
            var ctx = th.Context(wireless, null, "60 s", Metrics.MetricSource.LiveProbe);
            var s = g.Received == 0 ? NodeState.Inconclusive
                : Poorish(Metrics.MetricClassifier.Loss(g, ctx), Metrics.MetricClassifier.Rtt(Metrics.MetricKind.GatewayRtt, g, ctx)) ? NodeState.Degraded : NodeState.Available;
            SetNode(NodeIds.Gateway, s, g.MedianMs, gatewayLast);
            SetEdge(EdgeIds.AdapterGateway, g.Received > 0 || targetReachable ? (s == NodeState.Degraded ? EdgeState.Degraded : EdgeState.Ok) : EdgeState.Inconclusive);
        }
        if (target is { Sent: > 0 } tt)
        {
            NodeState s;
            if (tt.Received == 0) s = NodeState.Inconclusive; // ICMP may be filtered; not proof of an outage
            else
            {
                var ctx = th.Context(wireless, null, "60 s", Metrics.MetricSource.LiveProbe);
                s = Poorish(Metrics.MetricClassifier.Loss(tt, ctx), Metrics.MetricClassifier.Rtt(Metrics.MetricKind.TargetRtt, tt, ctx), Metrics.MetricClassifier.Jitter(tt, ctx))
                    ? NodeState.Degraded : NodeState.Available;
            }
            SetNode(NodeIds.Target, s, tt.MedianMs, targetLast);
            var es = tt.Received == 0 ? EdgeState.Inconclusive : s == NodeState.Degraded ? EdgeState.Degraded : EdgeState.Ok;
            SetEdge(EdgeIds.GatewayInternet, es);
            SetEdge(EdgeIds.InternetTarget, es);
            int ii = nodes.FindIndex(n => n.Id == NodeIds.Internet);
            if (ii >= 0) nodes[ii] = nodes[ii] with { State = tt.Received > 0 ? NodeState.Available : NodeState.Inconclusive };
        }
        return t with { Nodes = nodes, Edges = edges };
    }

    /// <summary>Same rule as the scan: a node turns "degraded" only when the shared policy says Poor or worse.</summary>
    private static bool Poorish(params Metrics.MetricAssessment[] a) => a.Any(x => x.IsGraded && x.Level >= Metrics.QualityLevel.Poor);

    public static bool SameAddress(string? a, IPAddress? b) => a is not null && b is not null && IPAddress.TryParse(a, out var pa) && pa.Equals(b);
}
