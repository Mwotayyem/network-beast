using System.Net;
using NetworkBeast.Core.Abstractions;
using NetworkBeast.Core.Models;

namespace NetworkBeast.Tests;

/// <summary>Artificial test fixtures. Addresses intentionally use 10.20.30.0/24 and documentation ranges.</summary>
internal static class Sample
{
    public static readonly IPAddress Gateway = IPAddress.Parse("10.20.30.1");
    public static readonly IPAddress Host = IPAddress.Parse("10.20.30.40");
    public static readonly IPAddress Target = IPAddress.Parse("198.51.100.20");

    public static AdapterInfo Adapter(string id = "eth-test", string name = "Test Ethernet", int v4 = 7, bool up = true, AdapterMedia media = AdapterMedia.Ethernet,
        long link = 1_000_000_000, IPAddress? gateway = null, bool virt = false, IpAddressEntry[]? addresses = null) => new()
    {
        Id = id,
        Name = name,
        Description = name + " (test driver)",
        Media = media,
        IsUp = up,
        OperationalStatus = up ? "Up" : "Down",
        LinkSpeedBps = link,
        IPv4InterfaceIndex = v4,
        Addresses = addresses ?? [new IpAddressEntry(Host, 24)],
        Gateways = gateway is null ? [] : [gateway],
        DnsServers = [Gateway],
        LikelyVirtual = virt,
        Timestamp = DateTimeOffset.Now,
    };

    public static DiagnosticTarget TestTarget => new("t1", "Test target", Target.ToString());
}

internal sealed class FakeClock : IClock
{
    public DateTimeOffset Now { get; set; } = new(2026, 1, 15, 10, 0, 0, TimeSpan.FromHours(3));
    public long MonotonicTicks { get; set; } = 1_000_000;
    public long TicksPerSecond => 1_000_000;
    public void Advance(TimeSpan t) { Now += t; MonotonicTicks += (long)(t.TotalSeconds * TicksPerSecond); }
}

internal sealed class FakeNetwork : INetworkInfoProvider
{
    public bool IsSimulated { get; set; }
    public Func<NetworkSnapshot> SnapshotFactory { get; set; } = () => NetworkSnapshot.Empty(DateTimeOffset.Now);
    public int SnapshotCalls { get; private set; }
    public Func<string, AdapterCounters?> Counters { get; set; } = _ => null;

    public NetworkSnapshot GetSnapshot(string preferredAdapterId, string manualGateway) { SnapshotCalls++; return SnapshotFactory(); }
    public AdapterCounters? ReadCounters(string adapterId) => Counters(adapterId);

    public static FakeNetwork Connected(AdapterInfo? adapter = null, IPAddress? gateway = null)
    {
        adapter ??= Sample.Adapter(gateway: gateway ?? Sample.Gateway);
        var gw = gateway ?? Sample.Gateway;
        return new FakeNetwork
        {
            SnapshotFactory = () => new NetworkSnapshot
            {
                Adapters = [adapter],
                ActiveAdapterId = adapter.Id,
                Gateway = gw,
                GatewayProvenance = Provenance.WindowsApi,
                NetworkAvailable = true,
                Timestamp = DateTimeOffset.Now,
            },
        };
    }
}

internal sealed class ScriptedPing(IClock clock) : IPingClient
{
    public Func<IPAddress, int, ProbeStatus> Status { get; set; } = (_, _) => ProbeStatus.Success;
    public Func<IPAddress, int, double> Rtt { get; set; } = (_, _) => 10;
    public List<IPAddress> Calls { get; } = [];
    public Func<IPAddress, Task>? BeforeReply { get; set; }

    public async Task<ProbeResult> PingAsync(IPAddress address, int timeoutMs, CancellationToken ct, int ttl = 128)
    {
        int n;
        lock (Calls) { Calls.Add(address); n = Calls.Count(c => c.Equals(address)); }
        if (BeforeReply is not null)
        {
            try { await BeforeReply(address).WaitAsync(ct); }
            catch (OperationCanceledException) { return new ProbeResult(clock.Now, address.ToString(), ProbeMethod.Icmp, ProbeStatus.Cancelled, null); }
        }
        if (ct.IsCancellationRequested) return new ProbeResult(clock.Now, address.ToString(), ProbeMethod.Icmp, ProbeStatus.Cancelled, null);
        var st = Status(address, n);
        return new ProbeResult(clock.Now, address.ToString(), ProbeMethod.Icmp, st, st == ProbeStatus.Success ? Rtt(address, n) : null);
    }
}

internal sealed class FakeDns : IDnsProbe
{
    public bool Succeed { get; set; } = true;
    public double ElapsedMs { get; set; } = 12;
    public Task<DnsCheckResult> ResolveAsync(string host, int timeoutMs, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(Succeed
            ? new DnsCheckResult(host, true, ElapsedMs, [Sample.Target], null)
            : new DnsCheckResult(host, false, ElapsedMs, [], "HostNotFound"));
    }
}

internal sealed class FakeTcp(IClock clock) : ITcpProbe
{
    public bool Succeed { get; set; }
    public int Calls { get; private set; }
    public Task<ProbeResult> ConnectAsync(IPAddress address, int port, int timeoutMs, CancellationToken ct)
    {
        Calls++;
        return Task.FromResult(new ProbeResult(clock.Now, $"{address}:{port}", ProbeMethod.TcpConnect, Succeed ? ProbeStatus.Success : ProbeStatus.Timeout, Succeed ? 25 : null));
    }
}

internal sealed class FakeProcesses : IProcessQuery
{
    public HashSet<string> Running { get; } = new(StringComparer.OrdinalIgnoreCase);
    public IReadOnlySet<string> GetRunningProcessNames() => new HashSet<string>(Running, StringComparer.OrdinalIgnoreCase);
}

internal sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nb-tests-" + Guid.NewGuid().ToString("N"));
    public TempDir() => Directory.CreateDirectory(Path);
    public void Dispose()
    {
        try { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); Directory.Delete(Path, true); } catch { }
    }
}
