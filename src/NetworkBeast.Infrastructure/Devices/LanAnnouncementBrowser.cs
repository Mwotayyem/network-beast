using System.Net;
using System.Net.Sockets;
using System.Text;
using NetworkBeast.Core.Abstractions;
using NetworkBeast.Core.Devices;

namespace NetworkBeast.Infrastructure.Devices;

/// <summary>
/// Listens for what devices on the user's own LAN openly advertise: mDNS/DNS-SD service announcements and
/// SSDP/UPnP descriptions. One bounded query round each; responses outside the LAN scope are ignored.
/// </summary>
public sealed class LanAnnouncementBrowser(IClock clock, IAppLog log) : IAnnouncementBrowser
{
    private static readonly IPEndPoint MdnsV4 = new(IPAddress.Parse("224.0.0.251"), 5353);
    private static readonly IPEndPoint SsdpV4 = new(IPAddress.Parse("239.255.255.250"), 1900);
    private const int MaxDescriptions = 24;

    public static readonly string[] ServiceTypes =
    [
        "_services._dns-sd._udp.local", "_googlecast._tcp.local", "_airplay._tcp.local", "_raop._tcp.local", "_ipp._tcp.local",
        "_printer._tcp.local", "_hap._tcp.local", "_spotify-connect._tcp.local", "_companion-link._tcp.local", "_smb._tcp.local",
        "_workstation._tcp.local", "_device-info._tcp.local", "_sonos._tcp.local", "_matter._tcp.local",
    ];

    public async Task<IReadOnlyList<DeviceObservation>> BrowseAsync(LanScope scope, TimeSpan listen, CancellationToken ct)
    {
        var mdns = SafeAsync(() => MdnsAsync(scope, listen, ct), "mDNS");
        var ssdp = SafeAsync(() => SsdpAsync(scope, listen, ct), "SSDP");
        await Task.WhenAll(mdns, ssdp).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return [.. mdns.Result, .. ssdp.Result];
    }

    private async Task<IReadOnlyList<DeviceObservation>> SafeAsync(Func<Task<IReadOnlyList<DeviceObservation>>> f, string what)
    {
        try { return await f().ConfigureAwait(false); }
        catch (OperationCanceledException) { return []; }
        catch (Exception ex) { log.Warn($"{what} browse failed: {ex.GetType().Name}"); return []; }
    }

    // ---------------- mDNS / DNS-SD ----------------

    private async Task<IReadOnlyList<DeviceObservation>> MdnsAsync(LanScope scope, TimeSpan listen, CancellationToken ct)
    {
        using var udp = new UdpClient(new IPEndPoint(scope.LocalAddress, 0));
        udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, scope.LocalAddress.GetAddressBytes());
        udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 255);
        var records = new List<(IPAddress From, DnsRecord R)>();

        await QueryRoundAsync(udp, ServiceTypes, listen, scope, records, ct).ConfigureAwait(false);
        // Second, shorter round for service types announced via _services._dns-sd that we did not ask for.
        var extra = records.Where(x => x.R.Type == DnsRecordType.Ptr && x.R.Name.Equals("_services._dns-sd._udp.local", StringComparison.OrdinalIgnoreCase))
            .Select(x => x.R.Target!).Where(t => t is not null && !ServiceTypes.Contains(t, StringComparer.OrdinalIgnoreCase)).Distinct().Take(10).ToList();
        if (extra.Count > 0) await QueryRoundAsync(udp, extra, TimeSpan.FromSeconds(1.5), scope, records, ct).ConfigureAwait(false);

        return Interpret(records, clock.Now);
    }

    private static async Task QueryRoundAsync(UdpClient udp, IReadOnlyList<string> names, TimeSpan listen, LanScope scope, List<(IPAddress, DnsRecord)> sink, CancellationToken ct)
    {
        foreach (var batch in names.Chunk(6))
        {
            var q = DnsMessage.BuildQuery(batch);
            await udp.SendAsync(q, q.Length, MdnsV4).ConfigureAwait(false);
        }
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(listen);
        try
        {
            while (true)
            {
                var res = await udp.ReceiveAsync(cts.Token).ConfigureAwait(false);
                if (!scope.Contains(res.RemoteEndPoint.Address) || res.Buffer.Length > 9000) continue;
                foreach (var r in DnsMessage.Parse(res.Buffer)) sink.Add((res.RemoteEndPoint.Address, r));
                if (sink.Count > 5000) break;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
    }

    /// <summary>Turns raw mDNS records into one observation per responding IP. Public for tests.</summary>
    public static IReadOnlyList<DeviceObservation> Interpret(IReadOnlyList<(IPAddress From, DnsRecord R)> records, DateTimeOffset now)
    {
        var result = new List<DeviceObservation>();
        foreach (var g in records.GroupBy(x => x.From))
        {
            var recs = g.Select(x => x.R).ToList();
            var instances = recs.Where(r => r.Type == DnsRecordType.Ptr && r.Target is not null && !r.Name.StartsWith("_services.", StringComparison.OrdinalIgnoreCase))
                .Select(r => r.Target!).Concat(recs.Where(r => r.Type is DnsRecordType.Srv or DnsRecordType.Txt).Select(r => r.Name))
                .Where(n => n.Contains("._", StringComparison.Ordinal)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var txt = recs.Where(r => r.Type == DnsRecordType.Txt && r.Texts is not null).SelectMany(r => r.Texts!).ToList();
            string? Txt(string key) => txt.FirstOrDefault(t => t.StartsWith(key + "=", StringComparison.OrdinalIgnoreCase))?[(key.Length + 1)..];

            string? name = Txt("fn") ?? Txt("ty");
            if (name is null)
            {
                var inst = instances.FirstOrDefault(i => !i.Contains("_device-info", StringComparison.OrdinalIgnoreCase)) ?? instances.FirstOrDefault();
                if (inst is not null) name = DnsMessage.InstanceLabel(inst);
            }
            if (name is null)
            {
                var host = recs.FirstOrDefault(r => r.Type is DnsRecordType.Srv)?.Target ?? recs.FirstOrDefault(r => r.Type is DnsRecordType.A)?.Name;
                if (host is not null) name = host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ? host[..^6] : host;
            }
            if (name is not null && System.Text.RegularExpressions.Regex.IsMatch(name, "^[0-9a-f]{12,}$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)) name = null; // opaque ids are not names

            var services = instances.Select(DnsMessage.ServiceOf).Where(s => s is not null).Select(s => s!).Distinct().ToList();
            var typed = services.Select(s => (Service: s, Type: DeviceInventory.FromServiceType(s))).FirstOrDefault(x => x.Type != DeviceType.Unknown);
            if (name is null && services.Count == 0) continue;
            result.Add(new DeviceObservation
            {
                Source = DeviceSource.Mdns,
                Time = now,
                Address = g.Key,
                Name = name,
                TypeHint = typed.Type,
                TypeReasonKey = typed.Type == DeviceType.Unknown ? null : "Dev.Why.Mdns",
                TypeReasonArg = typed.Service,
                Model = Txt("md") ?? Txt("model"),
                Reachable = true, // it just answered us
            });
        }
        return result;
    }

    // ---------------- SSDP / UPnP ----------------

    private async Task<IReadOnlyList<DeviceObservation>> SsdpAsync(LanScope scope, TimeSpan listen, CancellationToken ct)
    {
        using var udp = new UdpClient(new IPEndPoint(scope.LocalAddress, 0));
        var msg = Encoding.ASCII.GetBytes("M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nMAN: \"ssdp:discover\"\r\nMX: 2\r\nST: ssdp:all\r\n\r\n");
        await udp.SendAsync(msg, msg.Length, SsdpV4).ConfigureAwait(false);
        var locations = new Dictionary<IPAddress, Uri>();
        using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            cts.CancelAfter(listen);
            try
            {
                while (true)
                {
                    var res = await udp.ReceiveAsync(cts.Token).ConfigureAwait(false);
                    var from = res.RemoteEndPoint.Address;
                    if (!scope.Contains(from) || locations.ContainsKey(from)) continue;
                    var text = Encoding.ASCII.GetString(res.Buffer, 0, Math.Min(res.Buffer.Length, 4096));
                    foreach (var line in text.Split("\r\n"))
                        if (line.StartsWith("LOCATION:", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(line[9..].Trim(), UriKind.Absolute, out var u))
                        { locations[from] = u; break; }
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }

        var result = new List<DeviceObservation>();
        using var gate = new SemaphoreSlim(4);
        var tasks = locations.Take(MaxDescriptions).Select(async kv =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var f = await UpnpDescriptionReader.FetchAsync(kv.Value, kv.Key, TimeSpan.FromSeconds(2.5), ct).ConfigureAwait(false);
                var type = DeviceInventory.FromUpnpDeviceType(f?.DeviceType);
                var obs = new DeviceObservation
                {
                    Source = DeviceSource.Ssdp,
                    Time = clock.Now,
                    Address = kv.Key,
                    Name = f?.FriendlyName,
                    TypeHint = type,
                    TypeReasonKey = type == DeviceType.Unknown ? null : "Dev.Why.Upnp",
                    TypeReasonArg = ShortUrn(f?.DeviceType),
                    Model = f?.ModelName,
                    Manufacturer = f?.Manufacturer,
                    Reachable = true,
                };
                lock (result) result.Add(obs);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
            {
                lock (result) result.Add(new DeviceObservation { Source = DeviceSource.Ssdp, Time = clock.Now, Address = kv.Key, Reachable = true });
            }
            finally { gate.Release(); }
        }).ToList();
        try { await Task.WhenAll(tasks).ConfigureAwait(false); } catch (OperationCanceledException) { }
        lock (result) return [.. result];
    }

    private static string? ShortUrn(string? urn)
    {
        if (urn is null) return null;
        var parts = urn.Split(':');
        return parts.Length >= 4 ? parts[^2] : urn;
    }
}

/// <summary>Reverse lookup through the Windows resolver (the router's DNS often knows DHCP host names).</summary>
public sealed class SystemReverseNameResolver : IReverseNameResolver
{
    public async Task<string?> ResolveAsync(IPAddress address, int timeoutMs, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);
        try
        {
            var e = await Dns.GetHostEntryAsync(address.ToString(), cts.Token).ConfigureAwait(false);
            var name = e.HostName;
            return string.IsNullOrWhiteSpace(name) || IPAddress.TryParse(name, out _) ? null : name;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (SocketException) { return null; }
    }
}
