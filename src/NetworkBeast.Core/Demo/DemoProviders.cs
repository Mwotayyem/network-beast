using System.Net;
using NetworkBeast.Core.Abstractions;
using NetworkBeast.Core.Models;

namespace NetworkBeast.Core.Demo;

/// <summary>
/// DEMO — SIMULATED data for onboarding only. Off by default, clearly labelled in the UI, and blocked
/// from history by <see cref="History.GuardedHistoryStore"/>. Uses documentation/test address ranges.
/// </summary>
public sealed class DemoNetworkProvider(IClock clock) : INetworkInfoProvider
{
    public static readonly IPAddress DemoGateway = IPAddress.Parse("10.123.45.1");
    public static readonly IPAddress DemoAddress = IPAddress.Parse("10.123.45.67");
    private const string DemoId = "{DEMO-SIMULATED-ADAPTER}";
    private long _rx = 10_000_000, _tx = 2_000_000;
    private readonly Random _rng = new(7);

    public bool IsSimulated => true;

    public NetworkSnapshot GetSnapshot(string preferredAdapterId, string manualGateway)
    {
        var now = clock.Now;
        var adapter = new AdapterInfo
        {
            Id = DemoId,
            Name = "DEMO Ethernet (simulated)",
            Description = "Simulated adapter — not real hardware",
            Media = AdapterMedia.Ethernet,
            IsUp = true,
            OperationalStatus = "Up",
            LinkSpeedBps = 1_000_000_000,
            IPv4InterfaceIndex = 99,
            Addresses = [new IpAddressEntry(DemoAddress, 24)],
            Gateways = [DemoGateway],
            DnsServers = [DemoGateway],
            DhcpEnabled = true,
            PhysicalAddress = "020000000000",
            Timestamp = now,
        };
        return new NetworkSnapshot
        {
            Adapters = [adapter],
            DefaultRoutes = [new DefaultRoute(99, DemoGateway, 25, 0)],
            ActiveAdapterId = DemoId,
            Gateway = DemoGateway,
            GatewayProvenance = Provenance.Simulated,
            SelectionReason = ActiveSelectionReason.WindowsBestRoute,
            NetworkAvailable = true,
            Timestamp = now,
            IsSimulated = true,
        };
    }

    public AdapterCounters? ReadCounters(string adapterId)
    {
        double t = clock.MonotonicTicks / (double)clock.TicksPerSecond;
        lock (_rng)
        {
            _rx += (long)(2_000_000 + 1_500_000 * Math.Sin(t / 4) + _rng.Next(0, 400_000));
            _tx += (long)(250_000 + 200_000 * Math.Cos(t / 5) + _rng.Next(0, 80_000));
        }
        return new AdapterCounters(adapterId, _rx, _tx, 1_000_000_000, clock.MonotonicTicks);
    }
}

public sealed class DemoPingClient(IClock clock) : IPingClient
{
    private readonly Random _rng = new(11);

    public async Task<ProbeResult> PingAsync(IPAddress address, int timeoutMs, CancellationToken ct, int ttl = 128)
    {
        double rtt;
        bool lost;
        lock (_rng)
        {
            bool gateway = address.Equals(DemoNetworkProvider.DemoGateway);
            rtt = gateway ? 0.5 + _rng.NextDouble() * 2 : 18 + _rng.NextDouble() * 12;
            lost = _rng.NextDouble() < (gateway ? 0.0 : 0.02);
        }
        try { await Task.Delay(lost ? Math.Min(timeoutMs, 300) : (int)Math.Max(1, rtt), ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return new ProbeResult(clock.Now, address.ToString(), ProbeMethod.Icmp, ProbeStatus.Cancelled, null); }
        if (ttl < 4 && !address.Equals(DemoNetworkProvider.DemoGateway))
            return new ProbeResult(clock.Now, address.ToString(), ProbeMethod.Icmp, ProbeStatus.TtlExpired, rtt / 2, "simulated", IPAddress.Parse($"198.51.100.{ttl}"));
        return lost
            ? new ProbeResult(clock.Now, address.ToString(), ProbeMethod.Icmp, ProbeStatus.Timeout, null, "simulated")
            : new ProbeResult(clock.Now, address.ToString(), ProbeMethod.Icmp, ProbeStatus.Success, Math.Round(rtt, 1), "simulated", address);
    }
}

public sealed class DemoDnsProbe : IDnsProbe
{
    public Task<DnsCheckResult> ResolveAsync(string host, int timeoutMs, CancellationToken ct)
        => Task.FromResult(new DnsCheckResult(host, true, 12, [IPAddress.Parse("203.0.113.10")], null));
}

public sealed class DemoTcpProbe(IClock clock) : ITcpProbe
{
    public Task<ProbeResult> ConnectAsync(IPAddress address, int port, int timeoutMs, CancellationToken ct)
        => Task.FromResult(new ProbeResult(clock.Now, $"{address}:{port}", ProbeMethod.TcpConnect, ProbeStatus.Success, 21, "simulated"));
}

/// <summary>Demo mode never reads the real LAN.</summary>
public sealed class EmptyNeighborTable : Devices.INeighborTable
{
    public IReadOnlyList<Devices.NeighborEntry> Read() => [];
}