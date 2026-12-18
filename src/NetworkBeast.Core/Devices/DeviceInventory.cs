using System.Net;
using System.Net.Sockets;

namespace NetworkBeast.Core.Devices;

public sealed record MergeResult(IReadOnlyList<DeviceRecord> Devices, IReadOnlyList<string> NewDeviceIds);

/// <summary>
/// Pure, testable inventory logic: scoping, identity/deduplication, name and type evidence.
/// Rules: MAC is the identity when known; IPv6 privacy addresses fold into the MAC's device; an IP that moves to
/// another MAC is released from the old record; nothing outside the authorized LAN scope is recorded.
/// </summary>
public static class DeviceInventory
{
    public static readonly TimeSpan ReachableWindow = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan RecentWindow = TimeSpan.FromHours(24);
    public const int MaxIPv6PerDevice = 8;
    public const int MaxIpHistory = 10;

    public static string? NormalizeMac(string? mac)
    {
        if (string.IsNullOrWhiteSpace(mac)) return null;
        var hex = new string(mac.Where(Uri.IsHexDigit).ToArray()).ToUpperInvariant();
        if (hex.Length != 12) return null;
        if (hex == "000000000000" || hex == "FFFFFFFFFFFF") return null;
        int first = Convert.ToInt32(hex[..2], 16);
        if ((first & 0x01) == 1) return null; // multicast MAC (e.g. 01-00-5E, 33-33)
        return string.Join("-", Enumerable.Range(0, 6).Select(i => hex.Substring(i * 2, 2)));
    }

    /// <summary>Locally administered bit set: typical for phones/tablets using a private (randomized) Wi-Fi address.</summary>
    public static bool IsRandomizedMac(string mac) => (Convert.ToInt32(mac[..2], 16) & 0x02) == 0x02;

    public static bool InScope(IPAddress a, LanScope scope)
    {
        if (a.AddressFamily == AddressFamily.InterNetwork) return scope.Contains(a);
        if (a.AddressFamily == AddressFamily.InterNetworkV6) return !a.IsIPv6Multicast && !IPAddress.IPv6Loopback.Equals(a);
        return false;
    }

    /// <summary>Filters neighbor-table rows to the authorized interface and subnet.</summary>
    public static IEnumerable<NeighborEntry> Scoped(IEnumerable<NeighborEntry> rows, LanScope scope) => rows.Where(r =>
        (r.Address.AddressFamily == AddressFamily.InterNetwork ? r.InterfaceIndex == scope.InterfaceIndex : r.InterfaceIndex == scope.IPv6InterfaceIndex)
        && InScope(r.Address, scope)
        && r.State is not (NeighborState.Unreachable or NeighborState.Incomplete)
        && NormalizeMac(r.Mac) is not null);

    public static MergeResult Merge(IReadOnlyList<DeviceRecord> existing, IEnumerable<DeviceObservation> observations, LanScope scope, DateTimeOffset now)
    {
        var devices = existing.ToDictionary(d => d.Id);
        var newIds = new List<string>();
        var obs = observations.Where(o => o.Address is null || InScope(o.Address, scope)).ToList();
        var proxies = ResolveProxies(devices, obs, newIds, now);

        foreach (var o in obs.OrderBy(o => o.Mac is null)) // MAC-bearing observations first establish identity
        {
            var mac = NormalizeMac(o.Mac);
            bool v6 = o.Address?.AddressFamily == AddressFamily.InterNetworkV6;
            string? ip = o.Address?.ToString();

            // A relaying MAC seen at an address that is not its own: a separate device behind it, tracked by IP.
            string? via = null;
            if (mac is not null && proxies.TryGetValue(mac, out var proxy) && (v6 || ip != proxy.OwnIp))
            {
                // An IPv6 (privacy) address relayed under the repeater's MAC says nothing reliable about which
                // device it is; folding it in could mark a device that has its own MAC as "behind the repeater".
                if (v6) continue;
                via = proxy.RecordId;
                mac = null;
            }

            DeviceRecord? rec = null;
            if (mac is not null) rec = devices.Values.FirstOrDefault(d => d.Mac == mac);
            if (rec is null && ip is not null)
                rec = devices.Values.FirstOrDefault(d => (!v6 && d.IPv4 == ip) || (v6 && d.IPv6.Contains(ip)));
            // Never fold a device behind the relay into the relay's own record.
            if (via is not null && rec is not null && rec.Id == via) rec = null;
            // An IP-only provisional record gains a MAC once one is observed for the same IP.
            if (rec is not null && mac is not null && rec.Mac is not null && rec.Mac != mac) rec = null;

            if (rec is null)
            {
                if (mac is null && v6) continue;              // never create devices from bare IPv6 (privacy addresses)
                if (mac is null && o.Source == DeviceSource.ReverseDns) continue;
                rec = new DeviceRecord
                {
                    Id = mac is not null ? "mac:" + mac : "ip:" + ip + ":" + Guid.NewGuid().ToString("N")[..6],
                    Mac = mac,
                    MacRandomized = mac is not null && IsRandomizedMac(mac),
                    FirstSeen = o.Time,
                    LastSeen = o.Time,
                };
                if (!existing.Any(d => d.Id == rec.Id)) newIds.Add(rec.Id);
            }

            // IP moved: release it from any other record.
            if (ip is not null && !v6)
                foreach (var other in devices.Values.Where(d => d.Id != rec.Id && d.IPv4 == ip).ToList())
                    devices[other.Id] = other with { IPv4 = null, IPv4History = Push(other.IPv4History, ip) };

            rec = Apply(rec with { Mac = rec.Mac ?? mac, MacRandomized = rec.MacRandomized || (mac is not null && IsRandomizedMac(mac)) }, o, ip, v6);
            // Seen through a relay now; seen with its own MAC means it is connected directly again.
            rec = rec with { ViaDeviceId = via ?? (mac is not null ? null : rec.ViaDeviceId) };
            devices[rec.Id] = rec;
        }

        // Promote provisional IP-only records that now share an IPv4 with a MAC record (merge names/sources).
        foreach (var prov in devices.Values.Where(d => d.Mac is null).ToList())
        {
            var twin = devices.Values.FirstOrDefault(d => d.Mac is not null && d.IPv4 is not null && d.IPv4 == prov.IPv4);
            if (twin is null) continue;
            devices[twin.Id] = twin with
            {
                Names = twin.Names.Concat(prov.Names).DistinctBy(n => (n.Value, n.Source)).ToList(),
                Sources = twin.Sources.Union(prov.Sources).ToList(),
                LastReachable = Max(twin.LastReachable, prov.LastReachable),
                Type = twin.TypeConfidence >= prov.TypeConfidence ? twin.Type : prov.Type,
                TypeConfidence = twin.TypeConfidence >= prov.TypeConfidence ? twin.TypeConfidence : prov.TypeConfidence,
                TypeReasonKey = twin.TypeConfidence >= prov.TypeConfidence ? twin.TypeReasonKey : prov.TypeReasonKey,
                TypeReasonArg = twin.TypeConfidence >= prov.TypeConfidence ? twin.TypeReasonArg : prov.TypeReasonArg,
                FirstSeen = twin.FirstSeen < prov.FirstSeen ? twin.FirstSeen : prov.FirstSeen,
            };
            devices.Remove(prov.Id);
            newIds.Remove(prov.Id);
        }

        return new MergeResult(devices.Values.OrderByDescending(d => d.IsGateway).ThenByDescending(d => d.IsThisPc).ThenBy(d => d.IPv4 is null).ThenBy(d => d.IPv4 is null ? 0 : LanScope.ToUInt(IPAddress.Parse(d.IPv4))).ToList(), newIds);
    }

    private sealed record ProxyInfo(string RecordId, string? OwnIp);

    /// <summary>
    /// MAC-translating repeaters answer ARP for the clients behind them with their own MAC, so one MAC shows up at
    /// several IPv4 addresses. Such a MAC stays the relay's identity only for its own address, found from its own
    /// announcements (name it is already known by, or a UPnP router/AP description). The router itself and this PC
    /// are never relays here. Relay records are normalised: client addresses leave its current IP and history.
    /// </summary>
    private static Dictionary<string, ProxyInfo> ResolveProxies(Dictionary<string, DeviceRecord> devices, List<DeviceObservation> obs, List<string> newIds, DateTimeOffset now)
    {
        static bool V4(DeviceObservation o) => o.Address?.AddressFamily == AddressFamily.InterNetwork;
        var excluded = obs.Where(o => o.Source is DeviceSource.DefaultGateway or DeviceSource.ThisPc).Select(o => NormalizeMac(o.Mac))
            .Concat(devices.Values.Where(d => d.IsGateway || d.IsThisPc).Select(d => d.Mac))
            .OfType<string>().ToHashSet();
        var ipsByMac = obs.Where(V4).Select(o => (Mac: NormalizeMac(o.Mac), Ip: o.Address!.ToString()))
            .Where(x => x.Mac is not null && !excluded.Contains(x.Mac))
            .GroupBy(x => x.Mac!).ToDictionary(g => g.Key, g => g.Select(x => x.Ip).Distinct().ToList());
        // Only addresses that are alive right now count: a device whose DHCP address changed can leave a stale
        // cache entry for its old address under the same MAC, which must not look like a relay.
        var live = obs.Where(o => V4(o) && (o.Reachable || o.NeighborState is NeighborState.Reachable or NeighborState.Delay or NeighborState.Probe))
            .Select(o => o.Address!.ToString()).ToHashSet();
        var macs = ipsByMac.Where(kv => kv.Value.Count(live.Contains) >= 2).Select(kv => kv.Key)
            .Concat(devices.Values.Where(d => d.ProxiesOtherDevices && d.Mac is not null && !excluded.Contains(d.Mac)).Select(d => d.Mac!))
            .ToHashSet();

        var result = new Dictionary<string, ProxyInfo>();
        foreach (var mac in macs)
        {
            var ips = ipsByMac.TryGetValue(mac, out var l) ? l : [];
            var rec = devices.Values.FirstOrDefault(d => d.Mac == mac);
            var known = rec?.Names.Where(n => n.Source is DeviceSource.Mdns or DeviceSource.Ssdp).Select(n => n.Value).ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];
            string? own = ips.FirstOrDefault(ip => obs.Any(o => o.Mac is null && o.Address?.ToString() == ip && o.Name is { } n && known.Contains(n.Trim())));
            if (own is null)
            {
                // First contact: the address whose own announcement looks like a repeater/AP (UPnP router type or a
                // name such as "wifirepeater"). Only when exactly one address qualifies.
                var relayLike = ips.Where(ip => obs.Any(o => o.Mac is null && o.Address?.ToString() == ip && (o.TypeHint == DeviceType.Router || LooksLikeRelay(o.Name)))).ToList();
                if (relayLike.Count == 1) own = relayLike[0];
            }
            // A known relay keeps the address it already holds while that address is still among its addresses
            // (background refreshes carry no names). Name evidence above still wins, so a moved relay is corrected.
            if (own is null && rec is { ProxiesOtherDevices: true, IPv4: { } held } && ips.Contains(held)) own = held;

            var clients = ips.Where(ip => ip != own).ToHashSet();
            if (rec is null)
            {
                rec = new DeviceRecord { Id = "mac:" + mac, Mac = mac, MacRandomized = IsRandomizedMac(mac), FirstSeen = now, LastSeen = now };
                newIds.Add(rec.Id);
            }
            rec = rec with
            {
                ProxiesOtherDevices = true,
                IPv4 = own ?? (rec.IPv4 is { } cur && clients.Contains(cur) ? null : rec.IPv4),
                IPv4History = rec.IPv4History.Where(h => !clients.Contains(h) && h != own).ToList(),
            };
            // The relay may have been listed earlier as an IP-only entry at its own address: fold that entry in.
            if (own is not null)
                foreach (var stray in devices.Values.Where(d => d.Id != rec.Id && d.Mac is null && d.IPv4 == own).ToList())
                {
                    bool strayType = stray.TypeConfidence > rec.TypeConfidence;
                    rec = rec with
                    {
                        Names = rec.Names.Concat(stray.Names).DistinctBy(n => (n.Value, n.Source)).ToList(),
                        Sources = rec.Sources.Union(stray.Sources).ToList(),
                        UserLabel = rec.UserLabel ?? stray.UserLabel,
                        IsMine = rec.IsMine || stray.IsMine,
                        Favorite = rec.Favorite || stray.Favorite,
                        Type = strayType ? stray.Type : rec.Type,
                        TypeConfidence = strayType ? stray.TypeConfidence : rec.TypeConfidence,
                        TypeReasonKey = strayType ? stray.TypeReasonKey : rec.TypeReasonKey,
                        TypeReasonArg = strayType ? stray.TypeReasonArg : rec.TypeReasonArg,
                        FirstSeen = stray.FirstSeen < rec.FirstSeen ? stray.FirstSeen : rec.FirstSeen,
                        LastReachable = Max(rec.LastReachable, stray.LastReachable),
                    };
                    devices.Remove(stray.Id);
                    newIds.Remove(stray.Id);
                }
            devices[rec.Id] = rec;
            result[mac] = new ProxyInfo(rec.Id, rec.IPv4);
        }
        return result;
    }

    private static readonly string[] RelayWords = ["repeater", "extender", "rptr", "mesh"];

    /// <summary>Announced names that identify a range extender or mesh node (e.g. "wifirepeater-C1A1").</summary>
    public static bool LooksLikeRelay(string? name) =>
        !string.IsNullOrWhiteSpace(name) && RelayWords.Any(w => name.Contains(w, StringComparison.OrdinalIgnoreCase));

    private static DateTimeOffset? Max(DateTimeOffset? a, DateTimeOffset? b) => a is null ? b : b is null ? a : a > b ? a : b;

    private static List<string> Push(List<string> list, string ip) => list.Contains(ip) ? list : list.Prepend(ip).Take(MaxIpHistory).ToList();

    private static DeviceRecord Apply(DeviceRecord r, DeviceObservation o, string? ip, bool v6)
    {
        var names = r.Names;
        if (!string.IsNullOrWhiteSpace(o.Name) && !IPAddress.TryParse(o.Name, out _) && !names.Any(n => n.Value.Equals(o.Name, StringComparison.OrdinalIgnoreCase) && n.Source == o.Source))
            names = [.. names, new DeviceName(o.Name.Trim(), o.Source)];

        var ipv4 = r.IPv4;
        var hist = r.IPv4History;
        var ipv6 = r.IPv6;
        if (ip is not null && !v6 && ipv4 != ip)
        {
            if (ipv4 is not null) hist = Push(hist, ipv4);
            ipv4 = ip;
        }
        // "Earlier IPs" never lists the address the device holds now (it may return to an old one).
        if (ipv4 is not null && hist.Contains(ipv4)) hist = hist.Where(h => h != ipv4).ToList();
        if (ip is not null && v6 && !ipv6.Contains(ip)) ipv6 = [.. ipv6.Append(ip).TakeLast(MaxIPv6PerDevice)];

        var (type, conf, key, arg) = (r.Type, r.TypeConfidence, r.TypeReasonKey, r.TypeReasonArg);
        var hintConf = HintConfidence(o);
        if (o.TypeHint != DeviceType.Unknown && (type == DeviceType.Unknown || hintConf > conf))
            (type, conf, key, arg) = (o.TypeHint, hintConf, o.TypeReasonKey, o.TypeReasonArg);

        return r with
        {
            Names = names,
            IPv4 = ipv4,
            IPv4History = hist,
            IPv6 = ipv6,
            Type = type,
            TypeConfidence = conf,
            TypeReasonKey = key,
            TypeReasonArg = arg,
            Model = r.Model ?? o.Model,
            Manufacturer = r.Manufacturer ?? o.Manufacturer,
            Sources = r.Sources.Contains(o.Source) ? r.Sources : [.. r.Sources, o.Source],
            LastSeen = o.Time > r.LastSeen ? o.Time : r.LastSeen,
            FirstSeen = o.Time < r.FirstSeen ? o.Time : r.FirstSeen,
            LastReachable = o.Reachable || o.NeighborState == NeighborState.Reachable ? Max(r.LastReachable, o.Time) : r.LastReachable,
            LastNeighborState = o.NeighborState ?? r.LastNeighborState,
            IsGateway = r.IsGateway || o.Source == DeviceSource.DefaultGateway,
            IsThisPc = r.IsThisPc || o.Source == DeviceSource.ThisPc,
        };
    }

    private static Metrics.Confidence HintConfidence(DeviceObservation o) => o.Source switch
    {
        DeviceSource.ThisPc or DeviceSource.DefaultGateway => Metrics.Confidence.High,
        DeviceSource.Mdns or DeviceSource.Ssdp => Metrics.Confidence.Medium,
        _ => Metrics.Confidence.Low,
    };

    /// <summary>Applies a local user label/flags. Labels are the user's words, never verified identity.</summary>
    public static DeviceRecord Label(DeviceRecord r, string? label, bool? isMine = null, bool? favorite = null)
        => r with { UserLabel = string.IsNullOrWhiteSpace(label) ? null : label.Trim(), IsMine = isMine ?? r.IsMine, Favorite = favorite ?? r.Favorite };

    /// <summary>Drops records not seen within the retention window unless the user labelled or starred them.</summary>
    public static IReadOnlyList<DeviceRecord> Purge(IEnumerable<DeviceRecord> devices, DateTimeOffset now, int retentionDays)
        => devices.Where(d => now - d.LastSeen <= TimeSpan.FromDays(retentionDays) || d.UserLabel is not null || d.Favorite || d.IsMine).ToList();

    // ---------------- Type inference from names / announcements (always "likely") ----------------

    private static readonly (string Pattern, DeviceType Type)[] HostHints =
    [
        ("iphone", DeviceType.Phone), ("android", DeviceType.Phone), ("galaxy", DeviceType.Phone), ("pixel", DeviceType.Phone), ("redmi", DeviceType.Phone), ("xiaomi", DeviceType.Phone), ("huawei", DeviceType.Phone), ("oneplus", DeviceType.Phone),
        ("ipad", DeviceType.Tablet), ("tab-", DeviceType.Tablet),
        ("macbook", DeviceType.Laptop), ("laptop", DeviceType.Laptop), ("notebook", DeviceType.Laptop),
        ("desktop-", DeviceType.Computer), ("imac", DeviceType.Computer), ("-pc", DeviceType.Computer),
        ("chromecast", DeviceType.Streamer), ("appletv", DeviceType.Streamer), ("apple-tv", DeviceType.Streamer), ("firetv", DeviceType.Streamer), ("roku", DeviceType.Streamer),
        ("tv", DeviceType.Tv), ("bravia", DeviceType.Tv), ("webos", DeviceType.Tv), ("tizen", DeviceType.Tv),
        ("playstation", DeviceType.Console), ("ps4", DeviceType.Console), ("ps5", DeviceType.Console), ("xbox", DeviceType.Console), ("nintendo", DeviceType.Console),
        ("printer", DeviceType.Printer), ("epson", DeviceType.Printer), ("canon", DeviceType.Printer), ("brother", DeviceType.Printer), ("hp-", DeviceType.Printer),
        ("echo", DeviceType.Speaker), ("homepod", DeviceType.Speaker), ("sonos", DeviceType.Speaker),
        ("nest", DeviceType.SmartHome), ("hue", DeviceType.SmartHome), ("tuya", DeviceType.SmartHome), ("esp", DeviceType.SmartHome), ("shelly", DeviceType.SmartHome),
        ("nas", DeviceType.Storage), ("synology", DeviceType.Storage), ("qnap", DeviceType.Storage),
    ];

    public static (DeviceType Type, string Pattern)? GuessFromHostName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var n = name.ToLowerInvariant();
        foreach (var (p, t) in HostHints)
            if (n.Contains(p)) return (t, p);
        return null;
    }

    /// <summary>DNS-SD service type → likely device type. A service is evidence, not proof.</summary>
    public static DeviceType FromServiceType(string service) => service.ToLowerInvariant() switch
    {
        var s when s.StartsWith("_googlecast.") => DeviceType.Streamer,
        var s when s.StartsWith("_airplay.") => DeviceType.Streamer,
        var s when s.StartsWith("_raop.") || s.StartsWith("_spotify-connect.") || s.StartsWith("_sonos.") => DeviceType.Speaker,
        var s when s.StartsWith("_ipp.") || s.StartsWith("_ipps.") || s.StartsWith("_printer.") || s.StartsWith("_pdl-datastream.") || s.StartsWith("_scanner.") => DeviceType.Printer,
        var s when s.StartsWith("_hap.") || s.StartsWith("_matter.") || s.StartsWith("_hue.") => DeviceType.SmartHome,
        var s when s.StartsWith("_smb.") || s.StartsWith("_afpovertcp.") || s.StartsWith("_nfs.") => DeviceType.Storage,
        var s when s.StartsWith("_companion-link.") => DeviceType.Phone,
        var s when s.StartsWith("_workstation.") || s.StartsWith("_rdp.") || s.StartsWith("_ssh.") => DeviceType.Computer,
        _ => DeviceType.Unknown,
    };

    /// <summary>UPnP deviceType URN → likely device type.</summary>
    public static DeviceType FromUpnpDeviceType(string? urn) => (urn ?? "").ToLowerInvariant() switch
    {
        var s when s.Contains("internetgatewaydevice") => DeviceType.Router,
        var s when s.Contains("mediarenderer") => DeviceType.Tv,
        var s when s.Contains("printer") => DeviceType.Printer,
        var s when s.Contains("mediaserver") => DeviceType.Storage,
        var s when s.Contains("zoneplayer") => DeviceType.Speaker,
        _ => DeviceType.Unknown,
    };
}
