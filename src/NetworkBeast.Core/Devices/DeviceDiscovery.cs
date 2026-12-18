using System.Net;
using NetworkBeast.Core.Abstractions;
using NetworkBeast.Core.Models;

namespace NetworkBeast.Core.Devices;

/// <summary>Reads the Windows neighbor (ARP/NDP) cache. Passive: sends nothing.</summary>
public interface INeighborTable
{
    IReadOnlyList<NeighborEntry> Read();
}

/// <summary>A bounded LAN announcement listener (mDNS / DNS-SD and SSDP/UPnP descriptions).</summary>
public interface IAnnouncementBrowser
{
    Task<IReadOnlyList<DeviceObservation>> BrowseAsync(LanScope scope, TimeSpan listen, CancellationToken ct);
}

public interface IReverseNameResolver
{
    Task<string?> ResolveAsync(IPAddress address, int timeoutMs, CancellationToken ct);
}

public interface IDeviceStore
{
    IReadOnlyList<DeviceRecord> LoadDevices();
    void SaveDevices(IReadOnlyList<DeviceRecord> devices);
    void ClearDevices();
}

public sealed record DiscoveryOptions
{
    /// <summary>Ping each address in the scope once (bounded, rate limited). Only with explicit consent.</summary>
    public bool SubnetSweep { get; init; }
    public bool CheckReachability { get; init; } = true;
    public bool Announcements { get; init; } = true;
    public bool ReverseDns { get; init; } = true;
    public int MaxConcurrentPings { get; init; } = 16;
    public int PingTimeoutMs { get; init; } = 600;
    /// <summary>Minimum delay between starting two sweep pings (rate limit ≈ 1000 / value per second).</summary>
    public int SweepSpacingMs { get; init; } = 8;
    public TimeSpan AnnouncementListen { get; init; } = TimeSpan.FromSeconds(3);
}

public enum DiscoveryStage
{
    Scope,
    Sweep,
    NeighborTable,
    Reachability,
    Announcements,
    Names,
    Merge,
    Done,
}

public sealed record DiscoveryProgress(DiscoveryStage Stage, int Done, int Total);

public sealed record DiscoveryResult
{
    public required DateTimeOffset Time { get; init; }
    public LanScope? Scope { get; init; }
    public IReadOnlyList<DeviceRecord> Devices { get; init; } = [];
    public IReadOnlyList<string> NewDeviceIds { get; init; } = [];
    public int ObservationCount { get; init; }
    public bool Cancelled { get; init; }
    public string? SkipReasonKey { get; init; }
    public IReadOnlyList<DiscoveryStage> StagesRun { get; init; } = [];
}

/// <summary>
/// Runs a consented, bounded discovery of the user's own LAN and merges it into the local inventory.
/// Never touches anything outside the active interface's private subnet; never sweeps while gaming.
/// </summary>
public sealed class DeviceDiscoveryService(INeighborTable neighbors, IPingClient ping, IAnnouncementBrowser? announcements, IReverseNameResolver? names,
    IDeviceStore store, IClock clock, IAppLog? log = null)
{
    private readonly SemaphoreSlim _single = new(1, 1);

    public bool IsRunning => _single.CurrentCount == 0;

    public async Task<DiscoveryResult> RefreshAsync(NetworkSnapshot snapshot, DiscoveryOptions options, bool gaming, IProgress<DiscoveryProgress>? progress, CancellationToken ct)
    {
        if (!await _single.WaitAsync(0, ct).ConfigureAwait(false))
            return new DiscoveryResult { Time = clock.Now, SkipReasonKey = "Dev.Skip.Busy", Devices = store.LoadDevices() };
        try { return await RunAsync(snapshot, options, gaming, progress, ct).ConfigureAwait(false); }
        finally { _single.Release(); }
    }

    private async Task<DiscoveryResult> RunAsync(NetworkSnapshot snapshot, DiscoveryOptions options, bool gaming, IProgress<DiscoveryProgress>? progress, CancellationToken ct)
    {
        var stages = new List<DiscoveryStage>();
        var existing = store.LoadDevices();
        progress?.Report(new DiscoveryProgress(DiscoveryStage.Scope, 0, 1));
        var scope = LanScope.From(snapshot);
        if (scope is null)
            return new DiscoveryResult { Time = clock.Now, Devices = existing, SkipReasonKey = snapshot.ActiveAdapter is null ? "Dev.Skip.NoAdapter" : "Dev.Skip.NoPrivateLan" };
        stages.Add(DiscoveryStage.Scope);

        // Gaming: passive only, whatever was requested.
        if (gaming) options = options with { SubnetSweep = false, CheckReachability = false, Announcements = false, ReverseDns = false };

        var obs = new List<DeviceObservation>();
        bool cancelled = false;
        try
        {
            if (options.SubnetSweep && scope.SweepAllowed)
            {
                stages.Add(DiscoveryStage.Sweep);
                var hosts = scope.Hosts().Where(h => !h.Equals(scope.LocalAddress)).ToList();
                obs.AddRange(await PingManyAsync(hosts, options, DiscoveryStage.Sweep, progress, options.SweepSpacingMs, ct).ConfigureAwait(false));
            }

            stages.Add(DiscoveryStage.NeighborTable);
            progress?.Report(new DiscoveryProgress(DiscoveryStage.NeighborTable, 0, 1));
            var rows = DeviceInventory.Scoped(neighbors.Read(), scope).ToList();
            var now = clock.Now;
            obs.AddRange(rows.Select(r => new DeviceObservation
            {
                Source = DeviceSource.NeighborCache, Time = now, Address = r.Address, Mac = r.Mac, NeighborState = r.State,
            }));

            if (options.CheckReachability)
            {
                stages.Add(DiscoveryStage.Reachability);
                var known = rows.Where(r => r.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork).Select(r => r.Address)
                    .Concat(existing.Where(d => d.IPv4 is not null).Select(d => IPAddress.Parse(d.IPv4!)))
                    .Where(scope.Contains).Distinct().Where(a => !a.Equals(scope.LocalAddress)).Take(256).ToList();
                obs.AddRange(await PingManyAsync(known, options, DiscoveryStage.Reachability, progress, 0, ct).ConfigureAwait(false));
            }

            if (options.Announcements && announcements is not null)
            {
                stages.Add(DiscoveryStage.Announcements);
                progress?.Report(new DiscoveryProgress(DiscoveryStage.Announcements, 0, 1));
                try { obs.AddRange(await announcements.BrowseAsync(scope, options.AnnouncementListen, ct).ConfigureAwait(false)); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { log?.Warn("Announcement browse failed: " + ex.GetType().Name); }
            }

            if (options.ReverseDns && names is not null)
            {
                stages.Add(DiscoveryStage.Names);
                var ips = obs.Where(o => o.Address is { AddressFamily: System.Net.Sockets.AddressFamily.InterNetwork }).Select(o => o.Address!).Distinct().Take(128).ToList();
                int done = 0;
                using var gate = new SemaphoreSlim(4);
                var tasks = ips.Select(async ip =>
                {
                    await gate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        var n = await names.ResolveAsync(ip, 1500, ct).ConfigureAwait(false);
                        progress?.Report(new DiscoveryProgress(DiscoveryStage.Names, Interlocked.Increment(ref done), ips.Count));
                        if (string.IsNullOrWhiteSpace(n)) return null;
                        var guess = DeviceInventory.GuessFromHostName(n);
                        return new DeviceObservation
                        {
                            Source = DeviceSource.ReverseDns, Time = clock.Now, Address = ip, Name = TrimDomain(n),
                            TypeHint = guess?.Type ?? DeviceType.Unknown, TypeReasonKey = guess is null ? null : "Dev.Why.HostName", TypeReasonArg = guess?.Pattern,
                        };
                    }
                    finally { gate.Release(); }
                });
                obs.AddRange((await Task.WhenAll(tasks).ConfigureAwait(false)).Where(o => o is not null)!);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            cancelled = true; // keep partial evidence gathered so far
        }

        // This PC and the default gateway are known facts, not guesses.
        var t = clock.Now;
        var self = snapshot.ActiveAdapter!;
        obs.Add(new DeviceObservation
        {
            Source = DeviceSource.ThisPc, Time = t, Address = scope.LocalAddress, Mac = self.PhysicalAddress, Name = Environment.MachineName,
            TypeHint = DeviceType.Computer, TypeReasonKey = "Dev.Why.ThisPc", Reachable = true,
        });
        if (scope.Gateway is { } gw && scope.Contains(gw))
            obs.Add(new DeviceObservation { Source = DeviceSource.DefaultGateway, Time = t, Address = gw, TypeHint = DeviceType.Router, TypeReasonKey = "Dev.Why.Gateway" });

        stages.Add(DiscoveryStage.Merge);
        var merged = DeviceInventory.Merge(existing, obs, scope, t);
        store.SaveDevices(merged.Devices);
        stages.Add(DiscoveryStage.Done);
        progress?.Report(new DiscoveryProgress(DiscoveryStage.Done, 1, 1));
        return new DiscoveryResult
        {
            Time = t, Scope = scope, Devices = merged.Devices, NewDeviceIds = existing.Count == 0 ? [] : merged.NewDeviceIds,
            ObservationCount = obs.Count, Cancelled = cancelled, StagesRun = stages,
        };
    }

    private async Task<List<DeviceObservation>> PingManyAsync(IReadOnlyList<IPAddress> hosts, DiscoveryOptions o, DiscoveryStage stage, IProgress<DiscoveryProgress>? progress, int spacingMs, CancellationToken ct)
    {
        var result = new List<DeviceObservation>();
        int done = 0;
        using var gate = new SemaphoreSlim(Math.Clamp(o.MaxConcurrentPings, 1, 32));
        var tasks = new List<Task>();
        try
        {
            foreach (var h in hosts)
            {
                ct.ThrowIfCancellationRequested();
                await gate.WaitAsync(ct).ConfigureAwait(false);
                tasks.Add(Task.Run(async () =>
                {
                    try
                    {
                        var r = await ping.PingAsync(h, o.PingTimeoutMs, ct).ConfigureAwait(false);
                        if (r.Ok) lock (result) result.Add(new DeviceObservation { Source = DeviceSource.PingReply, Time = clock.Now, Address = h, Reachable = true });
                    }
                    finally
                    {
                        gate.Release();
                        progress?.Report(new DiscoveryProgress(stage, Interlocked.Increment(ref done), hosts.Count));
                    }
                }, CancellationToken.None));
                if (spacingMs > 0) await Task.Delay(spacingMs, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            // Never leave in-flight probes behind (and never dispose the gate under them).
            try { await Task.WhenAll(tasks).ConfigureAwait(false); } catch { /* individual probe failures are not fatal */ }
        }
        ct.ThrowIfCancellationRequested();
        lock (result) return [.. result];
    }

    private static string TrimDomain(string n)
    {
        n = n.TrimEnd('.');
        foreach (var suffix in new[] { ".local", ".lan", ".home", ".localdomain", ".home.arpa" })
            if (n.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return n[..^suffix.Length];
        return n;
    }
}
