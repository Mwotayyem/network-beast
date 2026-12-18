using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using NetworkBeast.Core.Abstractions;
using NetworkBeast.Core.Models;

namespace NetworkBeast.Infrastructure.Probes;

/// <summary>ICMP echo via System.Net.NetworkInformation.Ping. 32-byte payload, bounded timeout.</summary>
public sealed class SystemPingClient(IClock clock) : IPingClient
{
    private static readonly byte[] Payload = new byte[32];

    public async Task<ProbeResult> PingAsync(IPAddress address, int timeoutMs, CancellationToken ct, int ttl = 128)
    {
        using var ping = new Ping();
        try
        {
            var reply = await ping.SendPingAsync(address, TimeSpan.FromMilliseconds(timeoutMs), Payload, new PingOptions(ttl, false), ct).ConfigureAwait(false);
            var status = reply.Status switch
            {
                IPStatus.Success => ProbeStatus.Success,
                IPStatus.TimedOut => ProbeStatus.Timeout,
                IPStatus.TtlExpired or IPStatus.TimeExceeded => ProbeStatus.TtlExpired,
                IPStatus.DestinationHostUnreachable or IPStatus.DestinationNetworkUnreachable or IPStatus.DestinationUnreachable
                    or IPStatus.DestinationPortUnreachable or IPStatus.DestinationProtocolUnreachable => ProbeStatus.Unreachable,
                _ => ProbeStatus.Error,
            };
            double? rtt = status == ProbeStatus.Success || status == ProbeStatus.TtlExpired ? reply.RoundtripTime : null;
            IPAddress? from = reply.Address is { } a && !a.Equals(IPAddress.Any) && !a.Equals(IPAddress.IPv6Any) ? a : null;
            return new ProbeResult(clock.Now, address.ToString(), ProbeMethod.Icmp, status, rtt, reply.Status.ToString(), from);
        }
        catch (OperationCanceledException)
        {
            return new ProbeResult(clock.Now, address.ToString(), ProbeMethod.Icmp, ProbeStatus.Cancelled, null);
        }
        catch (PingException ex)
        {
            return new ProbeResult(clock.Now, address.ToString(), ProbeMethod.Icmp, ProbeStatus.Error, null, ex.InnerException?.GetType().Name ?? ex.GetType().Name);
        }
        catch (Exception ex) when (ex is SocketException or InvalidOperationException or NotSupportedException)
        {
            return new ProbeResult(clock.Now, address.ToString(), ProbeMethod.Icmp, ProbeStatus.Error, null, ex.GetType().Name);
        }
    }
}

/// <summary>Resolves a name with the Windows resolver (results may come from the local DNS cache).</summary>
public sealed class SystemDnsProbe : IDnsProbe
{
    public async Task<DnsCheckResult> ResolveAsync(string host, int timeoutMs, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);
        var sw = Stopwatch.StartNew();
        try
        {
            var addrs = await Dns.GetHostAddressesAsync(host, cts.Token).ConfigureAwait(false);
            sw.Stop();
            return new DnsCheckResult(host, addrs.Length > 0, Math.Round(sw.Elapsed.TotalMilliseconds, 1), addrs, addrs.Length > 0 ? null : "no addresses");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new DnsCheckResult(host, false, sw.Elapsed.TotalMilliseconds, [], "timeout");
        }
        catch (SocketException ex)
        {
            return new DnsCheckResult(host, false, sw.Elapsed.TotalMilliseconds, [], ex.SocketErrorCode.ToString());
        }
        catch (ArgumentException)
        {
            return new DnsCheckResult(host, false, 0, [], "invalid name");
        }
    }
}

/// <summary>TCP handshake timing. A RST (connection refused) still proves the host answered.</summary>
public sealed class TcpConnectProbe(IClock clock) : ITcpProbe
{
    public async Task<ProbeResult> ConnectAsync(IPAddress address, int port, int timeoutMs, CancellationToken ct)
    {
        using var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);
        var sw = Stopwatch.StartNew();
        string target = $"{address}:{port}";
        try
        {
            await socket.ConnectAsync(new IPEndPoint(address, port), cts.Token).ConfigureAwait(false);
            sw.Stop();
            return new ProbeResult(clock.Now, target, ProbeMethod.TcpConnect, ProbeStatus.Success, Math.Round(sw.Elapsed.TotalMilliseconds, 1), "connected");
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionRefused)
        {
            sw.Stop();
            return new ProbeResult(clock.Now, target, ProbeMethod.TcpConnect, ProbeStatus.Success, Math.Round(sw.Elapsed.TotalMilliseconds, 1), "refused (host answered)");
        }
        catch (OperationCanceledException)
        {
            return new ProbeResult(clock.Now, target, ProbeMethod.TcpConnect, ct.IsCancellationRequested ? ProbeStatus.Cancelled : ProbeStatus.Timeout, null);
        }
        catch (SocketException ex)
        {
            return new ProbeResult(clock.Now, target, ProbeMethod.TcpConnect, ProbeStatus.Unreachable, null, ex.SocketErrorCode.ToString());
        }
    }
}

/// <summary>Bounded traceroute using ICMP with increasing TTL (one probe per hop).</summary>
public sealed class TraceRouteService(IPingClient ping) : ITraceRouteService
{
    public async IAsyncEnumerable<TraceHop> TraceAsync(IPAddress destination, int maxHops, int timeoutMs, [EnumeratorCancellation] CancellationToken ct)
    {
        maxHops = Math.Clamp(maxHops, 1, 30);
        int consecutiveTimeouts = 0;
        for (int ttl = 1; ttl <= maxHops; ttl++)
        {
            ct.ThrowIfCancellationRequested();
            var r = await ping.PingAsync(destination, timeoutMs, ct, ttl).ConfigureAwait(false);
            if (r.Status == ProbeStatus.Cancelled) yield break;
            var hop = new TraceHop(ttl, r.RespondingAddress, r.RttMs, r.Status);
            yield return hop;
            if (r.Status == ProbeStatus.Success) yield break;
            consecutiveTimeouts = r.Status == ProbeStatus.Timeout ? consecutiveTimeouts + 1 : 0;
            if (consecutiveTimeouts >= 5) yield break;
        }
    }
}

/// <summary>Read-only listing of running process names (no handles kept, nothing injected).</summary>
public sealed class ProcessQuery : IProcessQuery
{
    public IReadOnlySet<string> GetRunningProcessNames()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in Process.GetProcesses())
        {
            try { set.Add(p.ProcessName); }
            catch (InvalidOperationException) { }
            finally { p.Dispose(); }
        }
        return set;
    }
}

/// <summary>Measures this app's own CPU and memory cost.</summary>
public sealed class AppResourceMonitor(IClock clock) : IAppResourceMonitor
{
    private readonly Process _self = Process.GetCurrentProcess();
    private TimeSpan _lastCpu;
    private long _lastTicks;

    public AppResourceSample Sample()
    {
        _self.Refresh();
        var cpu = _self.TotalProcessorTime;
        long ticks = clock.MonotonicTicks;
        double pct = 0;
        if (_lastTicks != 0)
        {
            double wall = (ticks - _lastTicks) / (double)clock.TicksPerSecond;
            if (wall > 0) pct = (cpu - _lastCpu).TotalSeconds / wall / Environment.ProcessorCount * 100.0;
        }
        _lastCpu = cpu; _lastTicks = ticks;
        return new AppResourceSample(clock.Now, Math.Round(Math.Max(0, pct), 2), _self.WorkingSet64, GC.GetTotalMemory(false), _self.Threads.Count);
    }
}
