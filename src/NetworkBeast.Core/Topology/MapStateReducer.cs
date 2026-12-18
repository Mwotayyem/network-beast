using NetworkBeast.Core.Models;

namespace NetworkBeast.Core.Topology;

/// <summary>
/// Pure reducer: (topology, real scan event) → topology. Node/edge states change only in response
/// to events emitted by <see cref="Diagnostics.ScanOrchestrator"/>.
/// </summary>
public static class MapStateReducer
{
    public static Topology Apply(Topology t, ScanEvent e)
    {
        var nodes = t.Nodes.ToList();
        var edges = t.Edges.ToList();

        void N(string id, Func<MapNode, MapNode> f) { int i = nodes.FindIndex(n => n.Id == id); if (i >= 0) nodes[i] = f(nodes[i]); }
        void NS(string id, NodeState s) => N(id, n => n with { State = s });
        void ES(string id, EdgeState s) { int i = edges.FindIndex(x => x.Id == id); if (i >= 0) edges[i] = edges[i] with { State = s }; }
        NodeState Cur(string id) => nodes.FirstOrDefault(n => n.Id == id)?.State ?? NodeState.Unknown;
        bool Placeholder(string id) => nodes.FirstOrDefault(n => n.Id == id)?.IsPlaceholder ?? true;

        switch (e.Kind)
        {
            case ScanEventKind.ScanStarted:
                for (int i = 0; i < nodes.Count; i++)
                {
                    var n = nodes[i];
                    if (n.Kind is NodeKind.Hop or NodeKind.Device) continue;
                    nodes[i] = n with
                    {
                        State = n.Kind == NodeKind.Computer ? NodeState.Available : n.IsPlaceholder ? n.State : NodeState.NotTested,
                        RttMs = n.Kind is NodeKind.Gateway or NodeKind.Target ? null : n.RttMs,
                    };
                }
                for (int i = 0; i < edges.Count; i++)
                    if (edges[i].Kind is not (EdgeKind.MeasuredHop or EdgeKind.LanDevice)) edges[i] = edges[i] with { State = EdgeState.Idle };
                break;

            case ScanEventKind.PhaseStarted:
                switch (e.Phase)
                {
                    case ScanPhase.DiscoverInterfaces:
                    case ScanPhase.VerifyAdapter:
                        if (!Placeholder(NodeIds.Adapter)) NS(NodeIds.Adapter, NodeState.Testing);
                        ES(EdgeIds.PcAdapter, EdgeState.Testing);
                        break;
                    case ScanPhase.CheckGateway:
                        if (!Placeholder(NodeIds.Gateway)) NS(NodeIds.Gateway, NodeState.Testing);
                        ES(EdgeIds.AdapterGateway, EdgeState.Testing);
                        break;
                    case ScanPhase.CheckDns:
                        NS(NodeIds.Internet, NodeState.Testing);
                        ES(EdgeIds.GatewayInternet, EdgeState.Testing);
                        break;
                    case ScanPhase.ProbeTarget:
                        NS(NodeIds.Target, NodeState.Testing);
                        ES(EdgeIds.InternetTarget, EdgeState.Testing);
                        break;
                }
                break;

            case ScanEventKind.ProbeReply when e.Probe is { } p:
                {
                    string? id = e.Leg switch { ProbeLeg.Gateway => NodeIds.Gateway, ProbeLeg.Target => NodeIds.Target, _ => null };
                    if (id is not null && p.Ok && p.Method == ProbeMethod.Icmp)
                        N(id, n => n with { RttMs = p.RttMs, LastProbe = p.Time });
                    else if (id is not null)
                        N(id, n => n with { LastProbe = p.Time });
                }
                break;

            case ScanEventKind.PhaseCompleted:
                ApplyPhase(e, NS, ES, Cur, Placeholder);
                break;

            case ScanEventKind.ScanCancelled:
                for (int i = 0; i < nodes.Count; i++)
                    if (nodes[i].State == NodeState.Testing) nodes[i] = nodes[i] with { State = NodeState.Skipped };
                for (int i = 0; i < edges.Count; i++)
                    if (edges[i].State == EdgeState.Testing) edges[i] = edges[i] with { State = EdgeState.Idle };
                break;

            case ScanEventKind.ScanCompleted:
                for (int i = 0; i < nodes.Count; i++)
                    if (nodes[i].State == NodeState.Testing) nodes[i] = nodes[i] with { State = NodeState.Inconclusive };
                for (int i = 0; i < edges.Count; i++)
                    if (edges[i].State == EdgeState.Testing) edges[i] = edges[i] with { State = EdgeState.Inconclusive };
                break;
        }

        return t with { Nodes = nodes, Edges = edges };
    }

    private static void ApplyPhase(ScanEvent e, Action<string, NodeState> NS, Action<string, EdgeState> ES, Func<string, NodeState> cur, Func<string, bool> placeholder)
    {
        var o = e.Outcome;
        switch (e.Phase)
        {
            case ScanPhase.DiscoverInterfaces:
                if (o == PhaseOutcome.Failed) { NS(NodeIds.Adapter, NodeState.Disconnected); ES(EdgeIds.PcAdapter, EdgeState.Failed); }
                break;
            case ScanPhase.VerifyAdapter:
                switch (o)
                {
                    case PhaseOutcome.Success: NS(NodeIds.Adapter, NodeState.Available); ES(EdgeIds.PcAdapter, EdgeState.Ok); break;
                    case PhaseOutcome.Failed: NS(NodeIds.Adapter, NodeState.Degraded); ES(EdgeIds.PcAdapter, EdgeState.Failed); break;
                    case PhaseOutcome.Skipped: NS(NodeIds.Adapter, NodeState.Disconnected); ES(EdgeIds.PcAdapter, EdgeState.Failed); break;
                }
                break;
            case ScanPhase.CheckGateway:
                switch (o)
                {
                    case PhaseOutcome.Success: NS(NodeIds.Gateway, NodeState.Available); ES(EdgeIds.AdapterGateway, EdgeState.Ok); break;
                    case PhaseOutcome.Attention: NS(NodeIds.Gateway, NodeState.Degraded); ES(EdgeIds.AdapterGateway, EdgeState.Degraded); break;
                    case PhaseOutcome.Inconclusive: NS(NodeIds.Gateway, NodeState.Inconclusive); ES(EdgeIds.AdapterGateway, EdgeState.Inconclusive); break;
                    case PhaseOutcome.Skipped:
                        if (!placeholder(NodeIds.Gateway)) NS(NodeIds.Gateway, NodeState.Skipped);
                        ES(EdgeIds.AdapterGateway, EdgeState.Unknown); break;
                }
                break;
            case ScanPhase.CheckDns:
                switch (o)
                {
                    case PhaseOutcome.Success: NS(NodeIds.Internet, NodeState.Available); ES(EdgeIds.GatewayInternet, EdgeState.Ok); break;
                    case PhaseOutcome.Attention: NS(NodeIds.Internet, NodeState.Degraded); ES(EdgeIds.GatewayInternet, EdgeState.Degraded); break;
                    case PhaseOutcome.Failed: NS(NodeIds.Internet, NodeState.Inconclusive); ES(EdgeIds.GatewayInternet, EdgeState.Inconclusive); break;
                    case PhaseOutcome.Skipped: NS(NodeIds.Internet, NodeState.Skipped); ES(EdgeIds.GatewayInternet, EdgeState.Unknown); break;
                }
                break;
            case ScanPhase.ProbeTarget:
                switch (o)
                {
                    case PhaseOutcome.Success:
                        NS(NodeIds.Target, NodeState.Available); ES(EdgeIds.InternetTarget, EdgeState.Ok);
                        NS(NodeIds.Internet, NodeState.Available); ES(EdgeIds.GatewayInternet, EdgeState.Ok);
                        if (cur(NodeIds.Gateway) == NodeState.Inconclusive) ES(EdgeIds.AdapterGateway, EdgeState.Ok); // gateway forwards traffic
                        break;
                    case PhaseOutcome.Attention:
                        NS(NodeIds.Target, NodeState.Degraded); ES(EdgeIds.InternetTarget, EdgeState.Degraded);
                        if (cur(NodeIds.Internet) is NodeState.Inconclusive or NodeState.NotTested or NodeState.Skipped) NS(NodeIds.Internet, NodeState.Available);
                        if (cur(NodeIds.Gateway) == NodeState.Inconclusive) ES(EdgeIds.AdapterGateway, EdgeState.Ok);
                        break;
                    case PhaseOutcome.Inconclusive:
                        // ICMP filtered but a TCP handshake succeeded: path works, ping evidence missing.
                        NS(NodeIds.Target, NodeState.Inconclusive); ES(EdgeIds.InternetTarget, EdgeState.Ok);
                        if (cur(NodeIds.Gateway) == NodeState.Inconclusive) ES(EdgeIds.AdapterGateway, EdgeState.Ok);
                        break;
                    case PhaseOutcome.Failed: NS(NodeIds.Target, NodeState.Unreachable); ES(EdgeIds.InternetTarget, EdgeState.Failed); break;
                    case PhaseOutcome.Skipped: NS(NodeIds.Target, NodeState.Skipped); ES(EdgeIds.InternetTarget, EdgeState.Unknown); break;
                }
                break;
        }
    }
}
