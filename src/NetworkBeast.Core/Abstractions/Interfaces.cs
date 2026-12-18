using System.Net;
using NetworkBeast.Core.Models;

namespace NetworkBeast.Core.Abstractions;

public interface IClock
{
    DateTimeOffset Now { get; }
    /// <summary>Monotonic timestamp in <see cref="System.Diagnostics.Stopwatch"/> ticks.</summary>
    long MonotonicTicks { get; }
    long TicksPerSecond { get; }
}

public sealed class SystemClock : IClock
{
    public static SystemClock Instance { get; } = new();
    public DateTimeOffset Now => DateTimeOffset.Now;
    public long MonotonicTicks => System.Diagnostics.Stopwatch.GetTimestamp();
    public long TicksPerSecond => System.Diagnostics.Stopwatch.Frequency;
}

/// <summary>Reads adapters, routes and counters from the OS (or a simulator in demo mode).</summary>
public interface INetworkInfoProvider
{
    bool IsSimulated { get; }
    NetworkSnapshot GetSnapshot(string preferredAdapterId, string manualGateway);
    AdapterCounters? ReadCounters(string adapterId);
}

public interface IPingClient
{
    Task<ProbeResult> PingAsync(IPAddress address, int timeoutMs, CancellationToken ct, int ttl = 128);
}

public interface IDnsProbe
{
    Task<DnsCheckResult> ResolveAsync(string host, int timeoutMs, CancellationToken ct);
}

public interface ITcpProbe
{
    Task<ProbeResult> ConnectAsync(IPAddress address, int port, int timeoutMs, CancellationToken ct);
}

public interface ITraceRouteService
{
    IAsyncEnumerable<TraceHop> TraceAsync(IPAddress destination, int maxHops, int timeoutMs, CancellationToken ct);
}

public interface IProcessQuery
{
    /// <summary>Names (without .exe) of currently running processes. Read-only OS query.</summary>
    IReadOnlySet<string> GetRunningProcessNames();
}

public interface ISettingsStore
{
    AppSettings Load();
    void Save(AppSettings settings);
    string SettingsPath { get; }
}

public interface IRouterDiscovery
{
    /// <summary>Opt-in only: asks the gateway for its UPnP device description. Never logs in.</summary>
    Task<UpnpDeviceDescription?> QueryUpnpAsync(IPAddress gateway, CancellationToken ct);
}

public interface ISpeedTester
{
    /// <summary>Manual, bounded download from a user-provided URL.</summary>
    Task<SpeedTestResult> RunDownloadAsync(Uri url, long maxBytes, TimeSpan maxDuration, IProgress<double>? progressMbps, CancellationToken ct);
}

public sealed record AppResourceSample(DateTimeOffset Time, double CpuPercent, long WorkingSetBytes, long ManagedHeapBytes, int ThreadCount);

public interface IAppResourceMonitor
{
    AppResourceSample Sample();
}
