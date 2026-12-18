using NetworkBeast.Core.Models;

namespace NetworkBeast.Core.Topology;

public enum NodeKind
{
    Computer,
    Adapter,
    Gateway,
    Internet,
    Target,
    Hop,
    /// <summary>A device observed on the local LAN (logical relationship to the gateway only).</summary>
    Device,
}

public enum NodeState
{
    Unknown,
    NotTested,
    Testing,
    Available,
    Degraded,
    Inconclusive,
    Unreachable,
    Disconnected,
    Skipped,
}

public enum EdgeState
{
    Idle,
    Testing,
    Ok,
    Degraded,
    Failed,
    Inconclusive,
    Unknown,
}

public enum EdgeKind
{
    Internal,
    LocalLink,
    /// <summary>Conceptual segment; we do not know the physical path.</summary>
    Logical,
    MeasuredHop,
    /// <summary>Logical "same LAN" link to an observed device. Never carries traffic visuals.</summary>
    LanDevice,
}

public sealed record MapNode
{
    public required string Id { get; init; }
    public required NodeKind Kind { get; init; }
    /// <summary>Localization key for the role label (e.g. "Map.Node.Gateway").</summary>
    public required string RoleKey { get; init; }
    /// <summary>Primary identifier (adapter name, IP, host). Not localized.</summary>
    public string? Identifier { get; init; }
    public string? Secondary { get; init; }
    public NodeState State { get; init; } = NodeState.NotTested;
    public double? RttMs { get; init; }
    public DateTimeOffset? LastProbe { get; init; }
    public Provenance Provenance { get; init; } = Provenance.Unknown;
    /// <summary>True when the node is a placeholder for something we could not identify.</summary>
    public bool IsPlaceholder { get; init; }
    public int HopTtl { get; init; }
    /// <summary>For device nodes: the inventory record id and its type.</summary>
    public string? DeviceId { get; init; }
    public Devices.DeviceType DeviceType { get; init; }
}

public sealed record MapEdge
{
    public required string Id { get; init; }
    public required string From { get; init; }
    public required string To { get; init; }
    public required EdgeKind Kind { get; init; }
    public EdgeState State { get; init; } = EdgeState.Idle;
    /// <summary>Whether aggregate adapter traffic may honestly be drawn on this edge.</summary>
    public bool CarriesAdapterTraffic { get; init; }
}

public sealed record Topology(IReadOnlyList<MapNode> Nodes, IReadOnlyList<MapEdge> Edges, DateTimeOffset BuiltAt, bool IsSimulated)
{
    public MapNode? Node(string id) => Nodes.FirstOrDefault(n => n.Id == id);
    public MapEdge? Edge(string id) => Edges.FirstOrDefault(e => e.Id == id);
    public static Topology Empty { get; } = new([], [], DateTimeOffset.MinValue, false);
}

public static class NodeIds
{
    public const string Computer = "pc";
    public const string Adapter = "adapter";
    public const string Gateway = "gateway";
    public const string Internet = "internet";
    public const string Target = "target";
    public static string Hop(int ttl) => $"hop{ttl}";
    public static string Device(string id) => "dev:" + id;
}

public static class EdgeIds
{
    public const string PcAdapter = "pc-adapter";
    public const string AdapterGateway = "adapter-gateway";
    public const string GatewayInternet = "gateway-internet";
    public const string InternetTarget = "internet-target";
}
