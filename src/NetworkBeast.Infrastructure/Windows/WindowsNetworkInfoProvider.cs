using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using NetworkBeast.Core.Abstractions;
using NetworkBeast.Core.Diagnostics;
using NetworkBeast.Core.Models;

namespace NetworkBeast.Infrastructure.Windows;

/// <summary>Reads real adapters, addresses, gateways, DNS and counters from Windows on every call.</summary>
public sealed class WindowsNetworkInfoProvider(IClock clock, IAppLog log) : INetworkInfoProvider
{
    private static readonly string[] VirtualHints =
    [
        "virtual", "vpn", "hyper-v", "vmware", "virtualbox", "tap-", "tap ", "tun", "wireguard", "wintun", "zerotier",
        "tailscale", "npcap", "loopback", "pseudo", "vethernet", "teredo", "isatap", "6to4", "kernel debug", "wan miniport",
    ];

    private readonly ConcurrentDictionary<string, NetworkInterface> _cache = new();

    public bool IsSimulated => false;

    public NetworkSnapshot GetSnapshot(string preferredAdapterId, string manualGateway)
    {
        var now = clock.Now;
        NetworkInterface[] all;
        try { all = NetworkInterface.GetAllNetworkInterfaces(); }
        catch (NetworkInformationException ex)
        {
            log.Error("GetAllNetworkInterfaces failed", ex);
            return NetworkSnapshot.Empty(now);
        }

        _cache.Clear();
        var adapters = new List<AdapterInfo>();
        foreach (var ni in all)
        {
            if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            if (IsNdisFilterBinding(ni)) continue;
            try
            {
                adapters.Add(Map(ni, now));
                _cache[ni.Id] = ni;
            }
            catch (Exception ex) { log.Warn($"Adapter read failed: {ex.GetType().Name}"); }
        }

        var routes = IpHelper.DefaultRoutes();
        var best = IpHelper.BestIPv4InterfaceIndex();
        var sel = ActiveRouteSelector.Select(adapters, routes, best, preferredAdapterId, manualGateway);

        return new NetworkSnapshot
        {
            Adapters = adapters.OrderByDescending(a => a.IsUp).ThenBy(a => a.LikelyVirtual).ThenBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToList(),
            DefaultRoutes = routes,
            ActiveAdapterId = sel.Adapter?.Id,
            Gateway = sel.Gateway,
            GatewayProvenance = sel.GatewayProvenance,
            SelectionReason = sel.Reason,
            NetworkAvailable = SafeIsAvailable(),
            Timestamp = now,
        };
    }

    /// <summary>
    /// Windows also lists per-adapter NDIS filter bindings (e.g. "…-QoS Packet Scheduler-0000",
    /// "…-WFP Native MAC Layer LightWeight Filter-0000"). They are not separate adapters.
    /// </summary>
    internal static bool IsNdisFilterBinding(NetworkInterface ni) => IsNdisFilterBinding(ni.Name, ni.Description);

    internal static bool IsNdisFilterBinding(string name, string description)
    {
        string text = name + " " + description;
        bool numberedSuffix = System.Text.RegularExpressions.Regex.IsMatch(name, @"-\d{4}$") || System.Text.RegularExpressions.Regex.IsMatch(description, @"-\d{4}$");
        return numberedSuffix && (text.Contains("Filter", StringComparison.OrdinalIgnoreCase)
                                  || text.Contains("Scheduler", StringComparison.OrdinalIgnoreCase)
                                  || text.Contains("WFP", StringComparison.OrdinalIgnoreCase)
                                  || text.Contains("Miniport", StringComparison.OrdinalIgnoreCase));
    }

    private static readonly string[] SystemHints = ["local area connection*", "wi-fi direct virtual", "wan miniport", "teredo", "isatap", "6to4", "ip-https", "kernel debug", "microsoft kernel"];
    private static readonly string[] VpnHints = ["vpn", "wireguard", "wintun", "tap-", "tap ", "openvpn", "tailscale", "zerotier", "nordlynx", "anyconnect", "fortinet", "forticlient", "globalprotect", "pangp", "softether", "hamachi"];
    private static readonly string[] VmHints = ["hyper-v", "vethernet", "vmware", "virtualbox", "docker", "wsl", "npcap", "loopback", "virtual"];

    /// <summary>Name/description heuristics (documented as such in the UI); physical is the default.</summary>
    internal static AdapterClass Classify(string name, string description, AdapterMedia media)
    {
        string text = (name + " " + description).ToLowerInvariant();
        if (SystemHints.Any(text.Contains)) return AdapterClass.System;
        if (media == AdapterMedia.Tunnel || VpnHints.Any(text.Contains)) return AdapterClass.VpnTunnel;
        if (VmHints.Any(text.Contains)) return AdapterClass.Virtual;
        return AdapterClass.Physical;
    }

    private static bool SafeIsAvailable()
    {
        try { return NetworkInterface.GetIsNetworkAvailable(); } catch { return false; }
    }

    public AdapterCounters? ReadCounters(string adapterId)
    {
        if (!_cache.TryGetValue(adapterId, out var ni))
        {
            ni = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n => n.Id == adapterId);
            if (ni is null) return null;
            _cache[adapterId] = ni;
        }
        try
        {
            if (ni.OperationalStatus != OperationalStatus.Up) return null;
            var st = ni.GetIPStatistics();
            return new AdapterCounters(adapterId, st.BytesReceived, st.BytesSent, SafeSpeed(ni), Stopwatch.GetTimestamp());
        }
        catch (NetworkInformationException) { _cache.TryRemove(adapterId, out _); return null; }
    }

    private static long SafeSpeed(NetworkInterface ni)
    {
        try { var s = ni.Speed; return s is > 0 and < 1_000_000_000_000 ? s : 0; } catch { return 0; }
    }

    private static AdapterInfo Map(NetworkInterface ni, DateTimeOffset now)
    {
        var props = ni.GetIPProperties();
        int v4Index = -1, v6Index = -1;
        bool? dhcp = null;
        try { var v4 = props.GetIPv4Properties(); if (v4 is not null) { v4Index = v4.Index; dhcp = v4.IsDhcpEnabled; } } catch (NetworkInformationException) { }
        try { var v6 = props.GetIPv6Properties(); if (v6 is not null) v6Index = v6.Index; } catch (NetworkInformationException) { }

        long rx = 0, tx = 0;
        try { var st = ni.GetIPStatistics(); rx = st.BytesReceived; tx = st.BytesSent; } catch (NetworkInformationException) { }

        IReadOnlyList<IPAddress> dhcpServers = [];
        try { dhcpServers = props.DhcpServerAddresses.ToList(); } catch (Exception) { }

        string mac = "";
        try { mac = ni.GetPhysicalAddress().ToString(); } catch { }

        string text = (ni.Name + " " + ni.Description).ToLowerInvariant();
        var media = ni.NetworkInterfaceType switch
        {
            NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetFx or NetworkInterfaceType.FastEthernetT or NetworkInterfaceType.Ethernet3Megabit => AdapterMedia.Ethernet,
            NetworkInterfaceType.Wireless80211 => AdapterMedia.WiFi,
            NetworkInterfaceType.Wwanpp or NetworkInterfaceType.Wwanpp2 => AdapterMedia.Cellular,
            NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp => AdapterMedia.Tunnel,
            NetworkInterfaceType.Loopback => AdapterMedia.Loopback,
            NetworkInterfaceType.Unknown => AdapterMedia.Unknown,
            _ => AdapterMedia.Other,
        };

        return new AdapterInfo
        {
            Id = ni.Id,
            Name = ni.Name,
            Description = ni.Description,
            Media = media,
            IsUp = ni.OperationalStatus == OperationalStatus.Up,
            OperationalStatus = ni.OperationalStatus.ToString(),
            LinkSpeedBps = SafeSpeed(ni),
            IPv4InterfaceIndex = v4Index,
            IPv6InterfaceIndex = v6Index,
            Addresses = props.UnicastAddresses.Select(u => new IpAddressEntry(u.Address, u.PrefixLength)).ToList(),
            Gateways = props.GatewayAddresses.Select(g => g.Address).Where(a => !ActiveRouteSelector.IsUnspecified(a)).ToList(),
            DnsServers = props.DnsAddresses.ToList(),
            DhcpServers = dhcpServers,
            DhcpEnabled = dhcp,
            DnsSuffix = string.IsNullOrWhiteSpace(props.DnsSuffix) ? null : props.DnsSuffix,
            PhysicalAddress = string.IsNullOrEmpty(mac) ? null : mac,
            LikelyVirtual = media == AdapterMedia.Tunnel || VirtualHints.Any(text.Contains),
            Class = Classify(ni.Name, ni.Description, media),
            BytesReceived = rx,
            BytesSent = tx,
            Timestamp = now,
        };
    }
}
