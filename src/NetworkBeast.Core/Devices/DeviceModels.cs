using System.Net;

namespace NetworkBeast.Core.Devices;

/// <summary>Windows neighbor (ARP / NDP) cache state. "Reachable" means Windows confirmed it recently.</summary>
public enum NeighborState
{
    Unreachable,
    Incomplete,
    Probe,
    Delay,
    Stale,
    Reachable,
    Permanent,
    Unknown,
}

public sealed record NeighborEntry(IPAddress Address, string? Mac, int InterfaceIndex, NeighborState State, bool IsRouter = false);

/// <summary>How a device was observed. Router-reported is never claimed without a supported router API.</summary>
public enum DeviceSource
{
    NeighborCache,
    PingReply,
    Mdns,
    Ssdp,
    ReverseDns,
    ThisPc,
    DefaultGateway,
    UserLabel,
}

public enum DeviceType
{
    Unknown,
    Computer,
    Laptop,
    Phone,
    Tablet,
    Tv,
    Streamer,
    Console,
    Printer,
    Speaker,
    Router,
    SmartHome,
    Storage,
}

/// <summary>What we can honestly say about presence. "Connected" requires router confirmation, which we do not have.</summary>
public enum PresenceState
{
    ReachableNow,
    RecentlySeen,
    SeenEarlier,
    Unknown,
}

/// <summary>One raw observation of a host from one source at one time.</summary>
public sealed record DeviceObservation
{
    public required DeviceSource Source { get; init; }
    public required DateTimeOffset Time { get; init; }
    public IPAddress? Address { get; init; }
    public string? Mac { get; init; }
    public string? Name { get; init; }
    public DeviceType TypeHint { get; init; }
    /// <summary>Localization key explaining the type hint (e.g. "Dev.Why.Mdns.Cast").</summary>
    public string? TypeReasonKey { get; init; }
    public string? TypeReasonArg { get; init; }
    public bool Reachable { get; init; }
    public NeighborState? NeighborState { get; init; }
    public string? Model { get; init; }
    public string? Manufacturer { get; init; }
}

public sealed record DeviceName(string Value, DeviceSource Source);

/// <summary>Persisted device record. Identity is the MAC when known; IP-only records are provisional.</summary>
public sealed record DeviceRecord
{
    public required string Id { get; init; }
    public string? Mac { get; init; }
    public bool MacRandomized { get; init; }
    public string? IPv4 { get; init; }
    public List<string> IPv4History { get; init; } = [];
    public List<string> IPv6 { get; init; } = [];
    public List<DeviceName> Names { get; init; } = [];
    public string? UserLabel { get; init; }
    public bool IsMine { get; init; }
    public bool Favorite { get; init; }
    public DeviceType Type { get; init; }
    public Metrics.Confidence TypeConfidence { get; init; } = Metrics.Confidence.Low;
    public string? TypeReasonKey { get; init; }
    public string? TypeReasonArg { get; init; }
    public string? Model { get; init; }
    public string? Manufacturer { get; init; }
    public List<DeviceSource> Sources { get; init; } = [];
    public DateTimeOffset FirstSeen { get; init; }
    public DateTimeOffset LastSeen { get; init; }
    public DateTimeOffset? LastReachable { get; init; }
    public NeighborState? LastNeighborState { get; init; }
    public bool IsGateway { get; init; }
    public bool IsThisPc { get; init; }
    /// <summary>
    /// This MAC answers ARP for several IPv4 addresses (a MAC-translating repeater or bridge). Its MAC is then only
    /// its identity for its own address; the others are separate devices behind it.
    /// </summary>
    public bool ProxiesOtherDevices { get; init; }
    /// <summary>Id of the relaying device this one is reached through. Such records are tracked by IP only.</summary>
    public string? ViaDeviceId { get; init; }

    /// <summary>Best display name: user label, then announced name, then reverse DNS; never invented.</summary>
    public string? DisplayName => UserLabel
        ?? Names.OrderBy(n => n.Source switch { DeviceSource.Mdns => 0, DeviceSource.Ssdp => 1, DeviceSource.ThisPc => 2, DeviceSource.ReverseDns => 3, _ => 4 }).FirstOrDefault()?.Value;

    public PresenceState Presence(DateTimeOffset now)
    {
        if (LastReachable is DateTimeOffset r && now - r <= DeviceInventory.ReachableWindow) return PresenceState.ReachableNow;
        if (now - LastSeen <= DeviceInventory.RecentWindow) return PresenceState.RecentlySeen;
        if (LastSeen > DateTimeOffset.MinValue) return PresenceState.SeenEarlier;
        return PresenceState.Unknown;
    }
}

/// <summary>Authorized discovery scope: the active interface's own IPv4 subnet (and its IPv6 neighbours).</summary>
public sealed record LanScope(int InterfaceIndex, int IPv6InterfaceIndex, IPAddress LocalAddress, int PrefixLength, IPAddress? Gateway)
{
    public const int MinSweepPrefix = 22;

    public uint Network => ToUInt(LocalAddress) & Mask;
    public uint Mask => PrefixLength == 0 ? 0 : uint.MaxValue << (32 - PrefixLength);
    public uint Broadcast => Network | ~Mask;
    public int HostCount => PrefixLength >= 31 ? 0 : (int)Math.Min(int.MaxValue, (long)Broadcast - Network - 1);
    public bool SweepAllowed => PrefixLength >= MinSweepPrefix && PrefixLength <= 30;

    public bool Contains(IPAddress a)
    {
        if (a.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) return false;
        uint v = ToUInt(a);
        return (v & Mask) == Network && v != Network && v != Broadcast;
    }

    public IEnumerable<IPAddress> Hosts()
    {
        if (!SweepAllowed) yield break;
        for (uint v = Network + 1; v < Broadcast; v++) yield return FromUInt(v);
    }

    public static uint ToUInt(IPAddress a)
    {
        var b = a.GetAddressBytes();
        return (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
    }

    public static IPAddress FromUInt(uint v) => new([(byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v]);

    /// <summary>Builds the scope from the active adapter, or null when there is no usable private IPv4 LAN.</summary>
    public static LanScope? From(Models.NetworkSnapshot snap)
    {
        var a = snap.ActiveAdapter;
        if (a is null) return null;
        var v4 = a.Addresses.FirstOrDefault(x => !x.IsIPv6 && !x.IsApipa);
        if (v4 is null || v4.PrefixLength is < 16 or > 30) return null;
        // Only private ranges: never sweep a public or carrier-grade subnet.
        if (!Privacy.Redactor.IsNonPublic(v4.Address) || IsCgnat(v4.Address)) return null;
        return new LanScope(a.IPv4InterfaceIndex, a.IPv6InterfaceIndex, v4.Address, v4.PrefixLength, snap.Gateway);
    }

    private static bool IsCgnat(IPAddress a) { var b = a.GetAddressBytes(); return b[0] == 100 && b[1] >= 64 && b[1] <= 127; }
}
