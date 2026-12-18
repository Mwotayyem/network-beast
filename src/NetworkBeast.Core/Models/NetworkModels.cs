using System.Net;

namespace NetworkBeast.Core.Models;

/// <summary>Where a displayed value came from. Shown in the UI next to values.</summary>
public enum Provenance
{
    Unknown,
    WindowsApi,
    Measured,
    DeviceReported,
    UserSupplied,
    Simulated,
}

/// <summary>What kind of interface this really is. "Up" on a virtual/system adapter does not mean a link to your router.</summary>
public enum AdapterClass
{
    Physical,
    Virtual,
    VpnTunnel,
    System,
}

public enum AdapterMedia
{
    Unknown,
    Ethernet,
    WiFi,
    Cellular,
    Tunnel,
    Loopback,
    Other,
}

/// <summary>One network adapter as seen by Windows at <see cref="Timestamp"/>.</summary>
public sealed record AdapterInfo
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string Description { get; init; } = "";
    public AdapterMedia Media { get; init; }
    public bool IsUp { get; init; }
    public string OperationalStatus { get; init; } = "";
    /// <summary>Negotiated link rate in bits/s as reported by the driver; 0 or negative = unknown.</summary>
    public long LinkSpeedBps { get; init; }
    public int IPv4InterfaceIndex { get; init; } = -1;
    public int IPv6InterfaceIndex { get; init; } = -1;
    public IReadOnlyList<IpAddressEntry> Addresses { get; init; } = [];
    public IReadOnlyList<IPAddress> Gateways { get; init; } = [];
    public IReadOnlyList<IPAddress> DnsServers { get; init; } = [];
    public IReadOnlyList<IPAddress> DhcpServers { get; init; } = [];
    public bool? DhcpEnabled { get; init; }
    public string? DnsSuffix { get; init; }
    /// <summary>Physical address; sensitive. Masked in UI by default and excluded from exports.</summary>
    public string? PhysicalAddress { get; init; }
    public bool LikelyVirtual { get; init; }
    public AdapterClass Class { get; init; } = AdapterClass.Physical;
    public long BytesReceived { get; init; }
    public long BytesSent { get; init; }
    public DateTimeOffset Timestamp { get; init; }

    public bool HasGateway => Gateways.Count > 0;
    public bool HasUsableAddress => Addresses.Any(a => !a.IsLinkLocal && !a.IsApipa);
    public bool HasApipaOnly => Addresses.Any(a => a.IsApipa) && !Addresses.Any(a => a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !a.IsApipa);
}

public sealed record IpAddressEntry(IPAddress Address, int PrefixLength)
{
    public bool IsIPv6 => Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6;
    public bool IsLinkLocal => IsIPv6 && Address.IsIPv6LinkLocal;
    public bool IsApipa
    {
        get
        {
            if (IsIPv6) return false;
            var b = Address.GetAddressBytes();
            return b[0] == 169 && b[1] == 254;
        }
    }
    public override string ToString() => $"{Address}/{PrefixLength}";
}

/// <summary>A default route (0.0.0.0/0 or ::/0) from the Windows routing table.</summary>
public sealed record DefaultRoute(int InterfaceIndex, IPAddress NextHop, int RouteMetric, int InterfaceMetric)
{
    public int EffectiveMetric => RouteMetric + InterfaceMetric;
    public bool IsIPv6 => NextHop.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6;
}

public enum ActiveSelectionReason
{
    None,
    UserPreferred,
    WindowsBestRoute,
    LowestMetricDefaultRoute,
    FirstUpAdapterWithGateway,
    UpAdapterWithoutGateway,
}

/// <summary>Complete view of interfaces and routes at a moment in time.</summary>
public sealed record NetworkSnapshot
{
    public required IReadOnlyList<AdapterInfo> Adapters { get; init; }
    public IReadOnlyList<DefaultRoute> DefaultRoutes { get; init; } = [];
    public string? ActiveAdapterId { get; init; }
    public IPAddress? Gateway { get; init; }
    public Provenance GatewayProvenance { get; init; } = Provenance.Unknown;
    public ActiveSelectionReason SelectionReason { get; init; }
    public bool NetworkAvailable { get; init; }
    public DateTimeOffset Timestamp { get; init; }
    public bool IsSimulated { get; init; }

    public AdapterInfo? ActiveAdapter => ActiveAdapterId is null ? null : Adapters.FirstOrDefault(a => a.Id == ActiveAdapterId);

    public static NetworkSnapshot Empty(DateTimeOffset now) => new() { Adapters = [], Timestamp = now };
}

/// <summary>Raw counters for one adapter, read from Windows.</summary>
public readonly record struct AdapterCounters(string AdapterId, long BytesReceived, long BytesSent, long LinkSpeedBps, long TimestampTicks);

/// <summary>Instantaneous adapter-level throughput computed from monotonic counter deltas.</summary>
public sealed record RateSample(DateTimeOffset Time, string AdapterId, double DownBitsPerSec, double UpBitsPerSec, double IntervalSeconds);

public enum ProbeStatus
{
    Success,
    Timeout,
    Unreachable,
    TtlExpired,
    Error,
    Cancelled,
}

public enum ProbeMethod
{
    Icmp,
    TcpConnect,
    Dns,
}

public sealed record ProbeResult(DateTimeOffset Time, string Target, ProbeMethod Method, ProbeStatus Status, double? RttMs, string? Detail = null, IPAddress? RespondingAddress = null)
{
    public bool Ok => Status == ProbeStatus.Success && RttMs.HasValue;
}

public sealed record DnsCheckResult(string HostName, bool Success, double ElapsedMs, IReadOnlyList<IPAddress> Addresses, string? Error);

public sealed record TraceHop(int Ttl, IPAddress? Address, double? RttMs, ProbeStatus Status)
{
    public bool Responded => Address is not null && (Status == ProbeStatus.Success || Status == ProbeStatus.TtlExpired);
}

public enum SpeedTestSource
{
    BoundedHttpDownload,
    ManualImport,
}

public sealed record SpeedTestResult
{
    public required DateTimeOffset Time { get; init; }
    public required SpeedTestSource Source { get; init; }
    public double? DownMbps { get; init; }
    public double? UpMbps { get; init; }
    public long BytesTransferred { get; init; }
    public double DurationSeconds { get; init; }
    public string Note { get; init; } = "";
    public double? IdleRttMs { get; init; }
    public double? LoadedRttMs { get; init; }
}

/// <summary>Configured diagnostic target. Host may be an IP literal or a DNS name.</summary>
public sealed record DiagnosticTarget(string Id, string DisplayName, string Host, bool BuiltIn = false)
{
    public override string ToString() => DisplayName;
}

/// <summary>Identity info about the router/gateway with explicit provenance per field.</summary>
public sealed record RouterIdentity
{
    public ProvenancedValue Brand { get; init; } = ProvenancedValue.Unknown;
    public ProvenancedValue Model { get; init; } = ProvenancedValue.Unknown;
    public ProvenancedValue Firmware { get; init; } = ProvenancedValue.Unknown;
    public ProvenancedValue Isp { get; init; } = ProvenancedValue.Unknown;
    public ProvenancedValue FriendlyName { get; init; } = ProvenancedValue.Unknown;
}

public sealed record ProvenancedValue(string? Value, Provenance Source, DateTimeOffset? Time = null)
{
    public static ProvenancedValue Unknown { get; } = new(null, Provenance.Unknown);
    public bool HasValue => !string.IsNullOrWhiteSpace(Value);
}

/// <summary>Result of an opt-in UPnP device description query against the gateway.</summary>
public sealed record UpnpDeviceDescription(string? FriendlyName, string? Manufacturer, string? ModelName, string? ModelNumber, string? ModelDescription, string DescriptionUrlHost, DateTimeOffset Time);
