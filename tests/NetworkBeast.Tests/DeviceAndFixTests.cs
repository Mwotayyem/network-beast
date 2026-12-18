using System.Net;
using NetworkBeast.Core.Abstractions;
using NetworkBeast.Core.Devices;
using NetworkBeast.Core.History;
using NetworkBeast.Core.Models;
using NetworkBeast.Core.Remediation;
using NetworkBeast.Infrastructure.Devices;
using NetworkBeast.Infrastructure.Windows;

namespace NetworkBeast.Tests;

public class DeviceInventoryTests
{
    private static readonly LanScope Scope = new(7, 8, IPAddress.Parse("10.20.30.40"), 24, IPAddress.Parse("10.20.30.1"));
    private static readonly DateTimeOffset T0 = new(2026, 2, 1, 12, 0, 0, TimeSpan.Zero);

    private static DeviceObservation Obs(string ip, string? mac, DeviceSource src = DeviceSource.NeighborCache, string? name = null, DateTimeOffset? t = null, bool reachable = false)
        => new() { Source = src, Time = t ?? T0, Address = IPAddress.Parse(ip), Mac = mac, Name = name, Reachable = reachable };

    [Fact]
    public void Scope_math_and_sweep_limits()
    {
        Assert.Equal(254, Scope.HostCount);
        Assert.True(Scope.SweepAllowed);
        Assert.True(Scope.Contains(IPAddress.Parse("10.20.30.200")));
        Assert.False(Scope.Contains(IPAddress.Parse("10.20.31.5")));
        Assert.False(Scope.Contains(IPAddress.Parse("10.20.30.255"))); // broadcast
        Assert.False(new LanScope(7, 8, IPAddress.Parse("10.0.0.5"), 16, null).SweepAllowed); // too large to sweep
        Assert.Equal(254, Scope.Hosts().Count());
    }

    [Fact]
    public void Scope_requires_private_lan()
    {
        var a = Sample.Adapter(addresses: [new IpAddressEntry(IPAddress.Parse("198.51.100.7"), 24)]);
        var snap = new NetworkSnapshot { Adapters = [a], ActiveAdapterId = a.Id, Timestamp = DateTimeOffset.Now };
        Assert.Null(LanScope.From(snap));
        Assert.NotNull(LanScope.From(FakeNetwork.Connected().GetSnapshot("auto", "")));
    }

    [Fact]
    public void Mac_normalization_rejects_multicast_and_broadcast_and_flags_randomized()
    {
        Assert.Null(DeviceInventory.NormalizeMac("01-00-5E-00-00-FB"));
        Assert.Null(DeviceInventory.NormalizeMac("FF-FF-FF-FF-FF-FF"));
        Assert.Equal("AA-BB-CC-00-11-22", DeviceInventory.NormalizeMac("aabbcc001122"));
        Assert.True(DeviceInventory.IsRandomizedMac("DA-11-22-33-44-55"));
        Assert.False(DeviceInventory.IsRandomizedMac("00-11-22-33-44-55"));
    }

    [Fact]
    public void Neighbor_rows_are_scoped_to_interface_and_subnet()
    {
        var rows = new[]
        {
            new NeighborEntry(IPAddress.Parse("10.20.30.50"), "001122334455", 7, NeighborState.Reachable),
            new NeighborEntry(IPAddress.Parse("10.20.30.51"), "001122334456", 9, NeighborState.Reachable),   // other NIC
            new NeighborEntry(IPAddress.Parse("192.0.2.9"), "001122334457", 7, NeighborState.Stale),        // other subnet
            new NeighborEntry(IPAddress.Parse("10.20.30.52"), "000000000000", 7, NeighborState.Incomplete),  // no MAC
            new NeighborEntry(IPAddress.Parse("224.0.0.251"), "01005E0000FB", 7, NeighborState.Permanent),   // multicast
        };
        var kept = DeviceInventory.Scoped(rows, Scope).ToList();
        Assert.Single(kept);
        Assert.Equal("10.20.30.50", kept[0].Address.ToString());
    }

    [Fact]
    public void Empty_network_produces_no_devices()
    {
        var r = DeviceInventory.Merge([], [], Scope, T0);
        Assert.Empty(r.Devices);
        Assert.Empty(r.NewDeviceIds);
    }

    [Fact]
    public void Dhcp_ip_change_keeps_one_device_with_history()
    {
        var first = DeviceInventory.Merge([], [Obs("10.20.30.50", "001122334455")], Scope, T0).Devices;
        var second = DeviceInventory.Merge(first, [Obs("10.20.30.77", "001122334455", t: T0.AddHours(2))], Scope, T0.AddHours(2));
        var d = Assert.Single(second.Devices);
        Assert.Equal("10.20.30.77", d.IPv4);
        Assert.Contains("10.20.30.50", d.IPv4History);
        Assert.Empty(second.NewDeviceIds);

        // Returning to an old address: the current IP is never listed as an earlier one.
        var third = DeviceInventory.Merge(second.Devices, [Obs("10.20.30.50", "001122334455", t: T0.AddHours(4))], Scope, T0.AddHours(4));
        var back = Assert.Single(third.Devices);
        Assert.Equal("10.20.30.50", back.IPv4);
        Assert.DoesNotContain("10.20.30.50", back.IPv4History);
        Assert.Contains("10.20.30.77", back.IPv4History);
    }

    [Fact]
    public void Repeater_answering_with_its_own_mac_for_clients_does_not_swallow_them()
    {
        const string R = "001122AAAAA1";
        // Before the fix the relay record had absorbed a client's address and others in its history.
        var polluted = new DeviceRecord
        {
            Id = "mac:00-11-22-AA-AA-A1", Mac = "00-11-22-AA-AA-A1", IPv4 = "10.20.30.45", IPv4History = ["10.20.30.16", "10.20.30.43"],
            Names = [new DeviceName("wifirepeater", DeviceSource.Mdns)], FirstSeen = T0, LastSeen = T0,
        };
        var t = T0.AddMinutes(5);
        var obs = new[]
        {
            Obs("10.20.30.43", R, t: t, reachable: true),
            Obs("10.20.30.45", R, t: t, reachable: true),
            Obs("10.20.30.16", R, t: t, reachable: true),
            Obs("10.20.30.43", null, DeviceSource.Mdns, "wifirepeater", t),
            Obs("10.20.30.16", null, DeviceSource.Mdns, "iPhone", t),
        };
        var r = DeviceInventory.Merge([polluted], obs, Scope, t);

        var relay = Assert.Single(r.Devices, d => d.Mac == "00-11-22-AA-AA-A1");
        Assert.True(relay.ProxiesOtherDevices);
        Assert.Equal("10.20.30.43", relay.IPv4);
        Assert.DoesNotContain("10.20.30.45", relay.IPv4History);
        Assert.DoesNotContain("10.20.30.16", relay.IPv4History);
        Assert.Null(relay.ViaDeviceId);

        var behind = r.Devices.Where(d => d.ViaDeviceId == relay.Id).OrderBy(d => d.IPv4).ToList();
        Assert.Equal(["10.20.30.16", "10.20.30.45"], behind.Select(d => d.IPv4!).ToArray());
        Assert.All(behind, d => Assert.Null(d.Mac));
        Assert.Equal("iPhone", behind[0].DisplayName);
        Assert.Equal(3, r.Devices.Count);

        // Next refresh sees only one client through the relay: still a separate device, never folded back in.
        var later = DeviceInventory.Merge(r.Devices, [Obs("10.20.30.16", R, t: t.AddMinutes(2), reachable: true)], Scope, t.AddMinutes(2));
        Assert.Equal("10.20.30.43", later.Devices.Single(d => d.Mac == "00-11-22-AA-AA-A1").IPv4);
        Assert.Equal(relay.Id, later.Devices.Single(d => d.IPv4 == "10.20.30.16").ViaDeviceId);
        Assert.Equal(3, later.Devices.Count);
    }

    [Fact]
    public void First_contact_finds_the_relay_by_its_name_and_ipv6_via_relay_never_marks_a_device_with_its_own_mac()
    {
        const string R = "001122AAAAA1";
        var t = T0;
        // A phone with its own MAC whose IPv6 was folded in earlier; the repeater now answers NDP for that IPv6.
        var phone = new DeviceRecord { Id = "mac:D2-00-00-00-00-01", Mac = "D2-00-00-00-00-01", IPv4 = "10.20.30.12", IPv6 = ["fd00::12"], FirstSeen = t, LastSeen = t };
        var obs = new[]
        {
            Obs("10.20.30.11", R, t: t, reachable: true),
            Obs("10.20.30.16", R, t: t, reachable: true),
            Obs("10.20.30.12", "D20000000001", t: t, reachable: true),
            Obs("fd00::12", R, t: t),
            Obs("10.20.30.11", null, DeviceSource.Mdns, "wifirepeater-C1A1", t),
        };
        var r = DeviceInventory.Merge([phone], obs, Scope, t);
        var relay = r.Devices.Single(d => d.ProxiesOtherDevices);
        Assert.Equal("10.20.30.11", relay.IPv4);
        Assert.Equal("wifirepeater-C1A1", relay.DisplayName);
        Assert.Null(r.Devices.Single(d => d.Mac == "D2-00-00-00-00-01").ViaDeviceId);
        Assert.Equal(relay.Id, r.Devices.Single(d => d.IPv4 == "10.20.30.16").ViaDeviceId);
        Assert.DoesNotContain(r.Devices, d => d.Mac is null && d.IPv4 == "10.20.30.11");
    }

    [Fact]
    public void Passive_refresh_without_names_keeps_a_known_relay_at_its_own_address()
    {
        const string R = "001122AAAAA1";
        var t = T0;
        var relay = new DeviceRecord { Id = "mac:00-11-22-AA-AA-A1", Mac = "00-11-22-AA-AA-A1", IPv4 = "10.20.30.11", ProxiesOtherDevices = true, Names = [new DeviceName("wifirepeater", DeviceSource.Mdns)], FirstSeen = t, LastSeen = t };
        var phone = new DeviceRecord { Id = "ip:10.20.30.16:aaaaaa", IPv4 = "10.20.30.16", ViaDeviceId = relay.Id, FirstSeen = t, LastSeen = t };
        var later = t.AddMinutes(2);
        // Background refresh: neighbor cache only (stale states), no pings, no announcements.
        var r = DeviceInventory.Merge([relay, phone], [Obs("10.20.30.11", R, t: later), Obs("10.20.30.16", R, t: later), Obs("10.20.30.45", R, t: later)], Scope, later);
        Assert.Equal("10.20.30.11", r.Devices.Single(d => d.Id == relay.Id).IPv4);
        Assert.DoesNotContain(r.Devices, d => d.Mac is null && d.IPv4 == "10.20.30.11");
        Assert.Equal(relay.Id, r.Devices.Single(d => d.IPv4 == "10.20.30.16").ViaDeviceId);
        Assert.DoesNotContain(r.NewDeviceIds, id => id.StartsWith("ip:10.20.30.11", StringComparison.Ordinal));
    }

    [Fact]
    public void Relay_listed_earlier_as_an_ip_only_entry_is_folded_into_the_relay_record()
    {
        const string R = "001122AAAAA1";
        var t = T0;
        var relay = new DeviceRecord { Id = "mac:00-11-22-AA-AA-A1", Mac = "00-11-22-AA-AA-A1", ProxiesOtherDevices = true, FirstSeen = t, LastSeen = t };
        var stray = new DeviceRecord { Id = "ip:10.20.30.11:abc123", IPv4 = "10.20.30.11", ViaDeviceId = relay.Id, Names = [new DeviceName("wifirepeater", DeviceSource.Mdns)], UserLabel = "Repeater", FirstSeen = t.AddDays(-1), LastSeen = t };
        var later = t.AddMinutes(3);
        var r = DeviceInventory.Merge([relay, stray], [Obs("10.20.30.11", R, t: later, reachable: true), Obs("10.20.30.16", R, t: later, reachable: true), Obs("10.20.30.11", null, DeviceSource.Mdns, "wifirepeater", later)], Scope, later);
        var merged = r.Devices.Single(d => d.Id == relay.Id);
        Assert.Equal("10.20.30.11", merged.IPv4);
        Assert.Equal("Repeater", merged.UserLabel);           // the user's label survives the fold
        Assert.Equal(t.AddDays(-1), merged.FirstSeen);
        Assert.DoesNotContain(r.Devices, d => d.Id == stray.Id);
    }

    [Fact]
    public void Stale_cache_entry_after_a_dhcp_change_is_not_mistaken_for_a_relay()
    {
        var t = T0.AddMinutes(1);
        // The old address is still cached under the same MAC but does not answer; only the new one is alive.
        var r = DeviceInventory.Merge([], [Obs("10.20.30.50", "001122334455", t: t), Obs("10.20.30.77", "001122334455", t: t, reachable: true)], Scope, t);
        var d = Assert.Single(r.Devices);
        Assert.False(d.ProxiesOtherDevices);
        Assert.Equal("00-11-22-33-44-55", d.Mac);
    }

    [Fact]
    public void Ip_moving_to_another_mac_is_released_from_the_old_record()
    {
        var a = DeviceInventory.Merge([], [Obs("10.20.30.50", "001122334455")], Scope, T0).Devices;
        var b = DeviceInventory.Merge(a, [Obs("10.20.30.50", "00AABBCCDDEE", t: T0.AddDays(1))], Scope, T0.AddDays(1)).Devices;
        Assert.Equal(2, b.Count);
        Assert.Null(b.Single(x => x.Mac == "00-11-22-33-44-55").IPv4);
        Assert.Equal("10.20.30.50", b.Single(x => x.Mac == "00-AA-BB-CC-DD-EE").IPv4);
    }

    [Fact]
    public void Ipv6_privacy_addresses_fold_into_the_same_device()
    {
        var obs = new[]
        {
            Obs("10.20.30.50", "001122334455"),
            Obs("fe80::1234:5678:9abc:def0", "001122334455"),
            Obs("fd00::aaaa:1", "001122334455"),
            Obs("fd00::bbbb:2", null), // bare IPv6 without MAC is never a new device
        };
        var r = DeviceInventory.Merge([], obs, Scope, T0);
        var d = Assert.Single(r.Devices);
        Assert.Equal(2, d.IPv6.Count);
    }

    [Fact]
    public void Ip_only_observation_merges_into_mac_record_and_names_keep_provenance()
    {
        var obs = new[]
        {
            Obs("10.20.30.60", "001122334499"),
            Obs("10.20.30.60", null, DeviceSource.Mdns, "Living Room TV") with { TypeHint = DeviceType.Streamer, TypeReasonKey = "Dev.Why.Mdns", TypeReasonArg = "_googlecast._tcp" },
            Obs("10.20.30.60", null, DeviceSource.ReverseDns, "tv-living"),
        };
        var d = Assert.Single(DeviceInventory.Merge([], obs, Scope, T0).Devices);
        Assert.Equal("Living Room TV", d.DisplayName); // announced name preferred over reverse DNS
        Assert.Equal(2, d.Names.Count);
        Assert.Equal(DeviceType.Streamer, d.Type);
        Assert.Equal(NetworkBeast.Core.Metrics.Confidence.Medium, d.TypeConfidence);
    }

    [Fact]
    public void Hostname_conflicts_are_kept_and_user_label_wins()
    {
        var d = DeviceInventory.Merge([], [Obs("10.20.30.61", "001122334466", DeviceSource.ReverseDns, "host-a"), Obs("10.20.30.61", "001122334466", DeviceSource.Mdns, "Host B")], Scope, T0).Devices.Single();
        Assert.Equal(2, d.Names.Count);
        var labelled = DeviceInventory.Label(d, "Family phone", isMine: true);
        Assert.Equal("Family phone", labelled.DisplayName);
        Assert.True(labelled.IsMine);
    }

    [Fact]
    public void Presence_is_honest_about_stale_neighbor_entries()
    {
        var d = DeviceInventory.Merge([], [Obs("10.20.30.62", "001122334477") with { NeighborState = NeighborState.Stale }], Scope, T0).Devices.Single();
        Assert.Equal(PresenceState.RecentlySeen, d.Presence(T0.AddMinutes(1)));     // in cache ≠ reachable
        Assert.Equal(PresenceState.SeenEarlier, d.Presence(T0.AddDays(3)));
        var pinged = DeviceInventory.Merge([d], [Obs("10.20.30.62", null, DeviceSource.PingReply, reachable: true, t: T0.AddMinutes(2))], Scope, T0.AddMinutes(2)).Devices.Single();
        Assert.Equal(PresenceState.ReachableNow, pinged.Presence(T0.AddMinutes(3)));
        Assert.Equal(PresenceState.RecentlySeen, pinged.Presence(T0.AddMinutes(30)));
    }

    [Fact]
    public void Out_of_scope_observations_are_dropped_and_new_devices_reported()
    {
        var first = DeviceInventory.Merge([], [Obs("10.20.30.70", "001122330001")], Scope, T0);
        Assert.Single(first.NewDeviceIds);
        var r = DeviceInventory.Merge(first.Devices, [Obs("192.0.2.70", "001122330002"), Obs("10.20.30.71", "001122330003")], Scope, T0);
        Assert.Equal(2, r.Devices.Count);
        Assert.Single(r.NewDeviceIds);
    }

    [Fact]
    public void Retention_keeps_labelled_devices()
    {
        var devices = DeviceInventory.Merge([], [Obs("10.20.30.80", "001122330010"), Obs("10.20.30.81", "001122330011")], Scope, T0).Devices.ToList();
        devices[0] = DeviceInventory.Label(devices[0], "Printer upstairs");
        var kept = DeviceInventory.Purge(devices, T0.AddDays(200), 90);
        Assert.Single(kept);
        Assert.Equal("Printer upstairs", kept[0].UserLabel);
    }

    [Theory]
    [InlineData("Galaxy-S23", DeviceType.Phone)]
    [InlineData("DESKTOP-AB12CD", DeviceType.Computer)]
    [InlineData("android-5f3a", DeviceType.Phone)]
    [InlineData("router", null)]
    public void Hostname_guesses_are_hints_only(string name, DeviceType? expected)
        => Assert.Equal(expected, DeviceInventory.GuessFromHostName(name)?.Type);

    [Fact]
    public void Service_and_upnp_types_map_to_likely_devices()
    {
        Assert.Equal(DeviceType.Printer, DeviceInventory.FromServiceType("_ipp._tcp"));
        Assert.Equal(DeviceType.Unknown, DeviceInventory.FromServiceType("_weird._tcp"));
        Assert.Equal(DeviceType.Tv, DeviceInventory.FromUpnpDeviceType("urn:schemas-upnp-org:device:MediaRenderer:1"));
        Assert.Equal(DeviceType.Router, DeviceInventory.FromUpnpDeviceType("urn:schemas-upnp-org:device:InternetGatewayDevice:1"));
    }
}

public class DnsMessageTests
{
    private static byte[] Name(params string[] labels)
    {
        var ms = new MemoryStream();
        foreach (var l in labels) { var b = System.Text.Encoding.ASCII.GetBytes(l); ms.WriteByte((byte)b.Length); ms.Write(b); }
        ms.WriteByte(0);
        return ms.ToArray();
    }

    [Fact]
    public void Builds_query_and_parses_ptr_txt_and_a_records_with_compression()
    {
        var q = DnsMessage.BuildQuery(["_googlecast._tcp.local"]);
        Assert.Equal(1, q[5]); // one question
        // Hand-built response: PTR _googlecast._tcp.local → "Living Room._googlecast._tcp.local", TXT fn=, A.
        var ms = new MemoryStream();
        ms.Write([0, 0, 0x84, 0, 0, 0, 0, 3, 0, 0, 0, 0]);
        int svcOffset = (int)ms.Position;
        ms.Write(Name("_googlecast", "_tcp", "local"));
        ms.Write([0, 12, 0, 1, 0, 0, 0, 120]);
        var inst = new MemoryStream(); var l = System.Text.Encoding.ASCII.GetBytes("Living Room"); inst.WriteByte((byte)l.Length); inst.Write(l); inst.Write([0xC0, (byte)svcOffset]);
        ms.Write([0, (byte)inst.Length]); ms.Write(inst.ToArray());
        ms.Write([0xC0, (byte)svcOffset]); // TXT owner (compressed)
        var txt = System.Text.Encoding.ASCII.GetBytes("fn=Salon TV");
        ms.Write([0, 16, 0, 1, 0, 0, 0, 120, 0, (byte)(txt.Length + 1), (byte)txt.Length]); ms.Write(txt);
        ms.Write(Name("tv", "local"));
        ms.Write([0, 1, 0, 1, 0, 0, 0, 120, 0, 4, 10, 20, 30, 60]);
        var records = DnsMessage.Parse(ms.ToArray());
        Assert.Contains(records, r => r.Type == DnsRecordType.Ptr && r.Target == "Living Room._googlecast._tcp.local");
        Assert.Contains(records, r => r.Type == DnsRecordType.Txt && r.Texts!.Contains("fn=Salon TV"));
        Assert.Contains(records, r => r.Type == DnsRecordType.A && r.Address!.ToString() == "10.20.30.60");

        var obs = LanAnnouncementBrowser.Interpret(records.Select(r => (IPAddress.Parse("10.20.30.60"), r)).ToList(), DateTimeOffset.Now);
        var o = Assert.Single(obs);
        Assert.Equal("Salon TV", o.Name);
        Assert.Equal(DeviceType.Streamer, o.TypeHint);
    }

    [Fact]
    public void Malformed_and_looping_packets_do_not_throw()
    {
        Assert.Empty(DnsMessage.Parse(new byte[5]));
        var loop = new byte[] { 0, 0, 0x84, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0xC0, 12, 0, 12, 0, 1, 0, 0, 0, 1, 0, 0 };
        Assert.Empty(DnsMessage.Parse(loop));
        Assert.Equal("Living Room", DnsMessage.InstanceLabel(@"Living\032Room._googlecast._tcp.local"));
        Assert.Equal("_ipp._tcp", DnsMessage.ServiceOf("Office Printer._ipp._tcp.local"));
    }
}

public class DiscoveryServiceTests
{
    private sealed class FakeNeighbors(params NeighborEntry[] rows) : INeighborTable { public IReadOnlyList<NeighborEntry> Read() => rows; }

    [Fact]
    public async Task Gaming_forces_passive_and_offline_skips()
    {
        var clock = new FakeClock();
        var ping = new ScriptedPing(clock);
        var store = new InMemoryHistoryStore();
        var adapter = Sample.Adapter(gateway: Sample.Gateway);
        var neighbors = new FakeNeighbors(new NeighborEntry(IPAddress.Parse("10.20.30.50"), "001122334455", adapter.IPv4InterfaceIndex, NeighborState.Reachable));
        var svc = new DeviceDiscoveryService(neighbors, ping, null, null, store, clock);
        var snap = FakeNetwork.Connected(adapter).GetSnapshot("auto", "");

        var r = await svc.RefreshAsync(snap, new DiscoveryOptions { SubnetSweep = true }, gaming: true, null, CancellationToken.None);
        Assert.Empty(ping.Calls); // no probes at all while gaming
        Assert.DoesNotContain(DiscoveryStage.Sweep, r.StagesRun);
        Assert.Contains(r.Devices, d => d.IsGateway && d.Type == DeviceType.Router);
        Assert.Contains(r.Devices, d => d.IsThisPc);
        Assert.Contains(r.Devices, d => d.IPv4 == "10.20.30.50");

        var offline = await svc.RefreshAsync(NetworkSnapshot.Empty(DateTimeOffset.Now), new DiscoveryOptions(), false, null, CancellationToken.None);
        Assert.Equal("Dev.Skip.NoAdapter", offline.SkipReasonKey);
    }

    [Fact]
    public async Task Sweep_is_bounded_to_scope_and_cancellable()
    {
        var clock = new FakeClock();
        var ping = new ScriptedPing(clock) { Status = (a, _) => a.ToString().EndsWith(".9") ? ProbeStatus.Success : ProbeStatus.Timeout };
        var store = new InMemoryHistoryStore();
        var adapter = Sample.Adapter(gateway: Sample.Gateway);
        var svc = new DeviceDiscoveryService(new FakeNeighbors(), ping, null, null, store, clock);
        var snap = FakeNetwork.Connected(adapter).GetSnapshot("auto", "");
        var r = await svc.RefreshAsync(snap, new DiscoveryOptions { SubnetSweep = true, SweepSpacingMs = 0, ReverseDns = false, Announcements = false }, false, null, CancellationToken.None);
        Assert.Equal(253, ping.Calls.Count); // 254 hosts minus this PC; no neighbours known yet, so no extra reachability pings
        Assert.All(ping.Calls, c => Assert.StartsWith("10.20.30.", c.ToString()));
        Assert.Contains(r.Devices, d => d.IPv4 == "10.20.30.9" && d.LastReachable is not null);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var c2 = await svc.RefreshAsync(snap, new DiscoveryOptions { SubnetSweep = true }, false, null, cts.Token).ContinueWith(t => t.IsCanceled);
        Assert.True(c2);
    }
}

public class RemediationTests
{
    private sealed class FakeEnv : IFixEnvironment
    {
        public FakeEnv(FakeClock clock, FakeNetwork net)
        {
            Clock = clock; Net = net; Snapshot = net.GetSnapshot("auto", "");
            Ping = new ScriptedPing(clock); Tcp = new FakeTcp(clock);
        }
        public FakeClock Clock { get; }
        public FakeNetwork Net { get; }
        public DateTimeOffset Now => Clock.Now;
        public NetworkSnapshot Snapshot { get; set; }
        public void RefreshSnapshot() => Snapshot = Net.GetSnapshot(Settings.PreferredAdapterId, Settings.ManualGateway);
        public AppSettings Settings { get; set; } = new();
        public void UpdateSettings(Action<AppSettings> m) { var s = Settings.Clone(); m(s); s.Normalize(); Settings = s; }
        public bool IsGaming { get; set; }
        public bool MonitoringRunning { get; set; } = true;
        public DateTimeOffset? LastLiveSample { get; set; }
        public int Restarts { get; private set; }
        public Task RestartMonitoringAsync() { Restarts++; LastLiveSample = Clock.Now; return Task.CompletedTask; }
        public ScanReport? LastScan { get; set; }
        public IPingClient Ping { get; set; }
        public IDnsProbe Dns { get; set; } = new FakeDns();
        public ITcpProbe Tcp { get; set; }
        public ICommandRunner Commands { get; set; } = new FakeCommands();
    }

    private sealed class FakeCommands : ICommandRunner
    {
        public List<string> Ran { get; } = [];
        public bool DenyElevation { get; set; }
        public int ExitCode { get; set; }
        public Func<IReadOnlyList<string>, Task>? OnRun { get; set; }
        public async Task<CommandResult> RunAsync(string tool, IReadOnlyList<string> args, bool elevated, TimeSpan timeout, CancellationToken ct)
        {
            if (elevated && DenyElevation) return new CommandResult(false, -1, true, "");
            Ran.Add(tool + " " + string.Join(" ", args));
            if (OnRun is not null) await OnRun(args);
            return new CommandResult(true, ExitCode, false, "ok");
        }
    }

    private sealed class SwitchDns : IDnsProbe
    {
        public bool Works { get; set; }
        public Task<DnsCheckResult> ResolveAsync(string host, int timeoutMs, CancellationToken ct)
            => Task.FromResult(Works ? new DnsCheckResult(host, true, 10, [Sample.Target], null) : new DnsCheckResult(host, false, 5, [], "fail"));
    }

    private static (RemediationRunner Runner, InMemoryHistoryStore Journal, FixCircuitBreaker Breaker, FakeEnv Env) Make()
    {
        var clock = new FakeClock();
        var env = new FakeEnv(clock, FakeNetwork.Connected());
        var journal = new InMemoryHistoryStore();
        var breaker = new FixCircuitBreaker(clock);
        return (new RemediationRunner(FixCatalog.CreateAll(), journal, breaker, clock), journal, breaker, env);
    }

    [Fact]
    public async Task Stalled_monitoring_is_restarted_and_verified()
    {
        var (runner, journal, _, env) = Make();
        env.LastLiveSample = env.Now.AddMinutes(-5);
        var steps = new List<FixStep>();
        var r = await runner.RunAsync(["restart-monitoring"], env, false, e => steps.Add(e.Step), CancellationToken.None);
        Assert.Equal(FixOutcome.Improved, r.Single().Outcome);
        Assert.Equal(1, env.Restarts);
        Assert.Equal([FixStep.Identify, FixStep.Validate, FixStep.Backup, FixStep.Apply, FixStep.Verify, FixStep.KeepOrRollback, FixStep.Done], steps);
        Assert.Single(journal.GetFixAttempts(10));
    }

    [Fact]
    public async Task Fix_is_not_applied_when_problem_is_absent()
    {
        var (runner, _, _, env) = Make();
        env.LastLiveSample = env.Now;
        var r = await runner.RunAsync(["restart-monitoring"], env, false, null, CancellationToken.None);
        Assert.Equal(FixOutcome.NoLongerNeeded, r.Single().Outcome);
        Assert.Equal(0, env.Restarts);
    }

    [Fact]
    public async Task Resume_then_user_undo_restores_prior_state()
    {
        var (runner, _, _, env) = Make();
        env.UpdateSettings(s => s.LiveMonitoringEnabled = false);
        var kept = (await runner.RunAsync(["resume-monitoring"], env, false, null, CancellationToken.None)).Single();
        Assert.Equal(FixOutcome.Improved, kept.Outcome);
        Assert.True(kept.UndoAvailable);
        Assert.True(env.Settings.LiveMonitoringEnabled);
        var undo = await runner.UndoAsync(kept, env);
        Assert.Equal(FixOutcome.Undone, undo.Outcome);
        Assert.False(env.Settings.LiveMonitoringEnabled);
    }

    [Fact]
    public async Task Unreachable_target_switches_to_reachable_builtin_and_can_be_undone()
    {
        var (runner, _, _, env) = Make();
        env.UpdateSettings(s => { s.Targets = [.. s.Targets, new DiagnosticTarget("dead", "Dead target", "192.0.2.99")]; s.SelectedTargetId = "dead"; });
        ((ScriptedPing)env.Ping).Status = (a, _) => a.ToString() == "192.0.2.99" ? ProbeStatus.Timeout : ProbeStatus.Success;
        var a = (await runner.RunAsync(["switch-unreachable-target"], env, false, null, CancellationToken.None)).Single();
        Assert.Equal(FixOutcome.Improved, a.Outcome);
        Assert.NotEqual("dead", env.Settings.SelectedTargetId);
        await runner.UndoAsync(a, env);
        Assert.Equal("dead", env.Settings.SelectedTargetId);
    }

    [Fact]
    public async Task Broken_dns_test_name_is_reset_and_comparison_is_honest()
    {
        var (runner, _, _, env) = Make();
        env.Dns = new DelegatingDns(h => h == "example.com"); // only the reference name resolves
        env.UpdateSettings(s => s.DnsTestHost = "broken.test");
        var r = (await runner.RunAsync(["reset-dns-test-host"], env, false, null, CancellationToken.None)).Single();
        Assert.Equal(FixOutcome.Improved, r.Outcome);
        Assert.Equal("example.com", env.Settings.DnsTestHost);

        Assert.Equal(FixOutcome.NoMeasurableChange, RemediationRunner.Compare(new FixMeasurement(true, 900, "", []), new FixMeasurement(true, 850, "", [])));
        Assert.Equal(FixOutcome.Worse, RemediationRunner.Compare(new FixMeasurement(false, 10, "", []), new FixMeasurement(true, 10, "", [])));
        Assert.Equal(FixOutcome.Worse, RemediationRunner.Compare(new FixMeasurement(true, 100, "", []), new FixMeasurement(true, 400, "", [])));
    }

    private sealed class DelegatingDns(Func<string, bool> works) : IDnsProbe
    {
        public Task<DnsCheckResult> ResolveAsync(string host, int timeoutMs, CancellationToken ct)
            => Task.FromResult(works(host) ? new DnsCheckResult(host, true, 10, [Sample.Target], null) : new DnsCheckResult(host, false, 5, [], "fail"));
    }

    [Fact]
    public async Task Flush_dns_requires_dns_specific_evidence_and_never_claims_undo()
    {
        var (runner, _, _, env) = Make();
        var dns = new SwitchDns { Works = false };
        env.Dns = dns;
        var commands = new FakeCommands { OnRun = _ => { dns.Works = true; return Task.CompletedTask; } };
        env.Commands = commands;
        var flush = FixCatalog.CreateAll().Single(a => a.Id == "flush-dns-cache");
        var cand = await flush.DetectAsync(env, CancellationToken.None);
        Assert.NotNull(cand);
        Assert.Equal(FixPlanGroup.NeedsConfirmation, cand!.Group);
        Assert.False(cand.PreSelected);
        Assert.False(cand.CanUndo);
        var r = (await runner.RunAsync(["flush-dns-cache"], env, false, null, CancellationToken.None)).Single();
        Assert.Equal(FixOutcome.Improved, r.Outcome);
        Assert.Equal(["ipconfig /flushdns"], commands.Ran);
        Assert.False(r.UndoAvailable);

        // Internet also down by IP → not a DNS-specific problem → no candidate.
        dns.Works = false;
        ((ScriptedPing)env.Ping).Status = (_, _) => ProbeStatus.Timeout;
        Assert.Null(await flush.DetectAsync(env, CancellationToken.None));
    }

    [Fact]
    public async Task Elevated_dhcp_renew_is_disruptive_postponed_while_gaming_and_reports_denied_uac()
    {
        var (runner, _, _, env) = Make();
        var apipa = Sample.Adapter(addresses: [new IpAddressEntry(IPAddress.Parse("169.254.10.20"), 16)]) with { DhcpEnabled = true };
        env.Snapshot = new NetworkSnapshot { Adapters = [apipa], ActiveAdapterId = apipa.Id, Timestamp = DateTimeOffset.Now };
        env.Net.SnapshotFactory = () => env.Snapshot;
        var renew = FixCatalog.CreateAll().Single(a => a.Id == "renew-dhcp");
        var cand = await renew.DetectAsync(env, CancellationToken.None);
        Assert.True(cand!.MayDisrupt);
        Assert.True(cand.RequiresElevation);
        Assert.Equal(FixPlanGroup.NeedsConfirmation, cand.Group);

        env.IsGaming = true;
        Assert.Equal(FixOutcome.PostponedGaming, (await runner.RunAsync(["renew-dhcp"], env, false, null, CancellationToken.None)).Single().Outcome);
        env.IsGaming = false;
        env.Commands = new FakeCommands { DenyElevation = true };
        Assert.Equal(FixOutcome.ElevationDenied, (await runner.RunAsync(["renew-dhcp"], env, false, null, CancellationToken.None)).Single().Outcome);
    }

    [Fact]
    public async Task Apply_failure_rolls_back_and_breaker_opens_after_repeated_unhelpful_attempts()
    {
        var clock = new FakeClock();
        var env = new FakeEnv(clock, FakeNetwork.Connected());
        var journal = new InMemoryHistoryStore();
        var breaker = new FixCircuitBreaker(clock);
        var throwing = new ThrowingFix();
        var runner = new RemediationRunner([throwing], journal, breaker, clock);
        var r1 = (await runner.RunAsync(["throwing"], env, true, null, CancellationToken.None)).Single();
        Assert.Equal(FixOutcome.Failed, r1.Outcome);
        Assert.Equal(1, throwing.Undos);
        await runner.RunAsync(["throwing"], env, true, null, CancellationToken.None);
        Assert.True(breaker.IsOpen("throwing"));
        Assert.Equal(FixOutcome.CircuitOpen, (await runner.RunAsync(["throwing"], env, true, null, CancellationToken.None)).Single().Outcome);
        Assert.False(breaker.AutoAllowed("throwing", out var why));
        Assert.Equal("Heal.Block.Breaker", why);
    }

    private sealed class ThrowingFix : FixActionBase
    {
        public int Undos;
        public override string Id => "throwing";
        public override Task<FixCandidate?> DetectAsync(IFixEnvironment env, CancellationToken ct) => Task.FromResult<FixCandidate?>(Candidate("x"));
        public override Task<FixMeasurement> MeasureAsync(IFixEnvironment env, CancellationToken ct) => Task.FromResult(new FixMeasurement(true, null, "", []));
        public override Task<string> BackupAsync(IFixEnvironment env, CancellationToken ct) => Task.FromResult("b");
        public override Task<CommandResult?> ExecuteAsync(IFixEnvironment env, CancellationToken ct) => throw new InvalidOperationException("boom");
        public override Task UndoAsync(string backup, IFixEnvironment env, CancellationToken ct) { Undos++; return Task.CompletedTask; }
    }

    [Fact]
    public async Task Auto_heal_is_off_by_default_needs_confirmation_streak_and_cooldown()
    {
        var (runner, _, breaker, env) = Make();
        var heal = new AutoHealController(FixCatalog.CreateAll(), runner, breaker);
        env.LastLiveSample = env.Now.AddMinutes(-10);
        Assert.Empty(await heal.CheckAsync(env, CancellationToken.None)); // disabled by default
        Assert.Equal(0, env.Restarts);

        env.UpdateSettings(s => s.AutoHealEnabled = true);
        Assert.Empty(await heal.CheckAsync(env, CancellationToken.None));
        Assert.Empty(await heal.CheckAsync(env, CancellationToken.None));
        var third = await heal.CheckAsync(env, CancellationToken.None);   // 3rd consecutive detection → acts
        Assert.Equal(FixOutcome.Improved, third.Single().Outcome);
        Assert.True(third.Single().Automatic);

        // Same problem again soon → cooldown blocks it.
        env.LastLiveSample = env.Now.AddMinutes(-10);
        for (int i = 0; i < 3; i++) await heal.CheckAsync(env, CancellationToken.None);
        Assert.Equal(1, env.Restarts);
    }

    [Fact]
    public async Task Auto_heal_never_runs_windows_level_fixes_even_if_allowlisted()
    {
        var (runner, _, breaker, env) = Make();
        var commands = new FakeCommands();
        env.Commands = commands;
        env.Dns = new SwitchDns { Works = false };
        env.UpdateSettings(s => { s.AutoHealEnabled = true; s.AutoHealAllowlist = ["flush-dns-cache", "renew-dhcp"]; });
        var heal = new AutoHealController(FixCatalog.CreateAll(), runner, breaker);
        for (int i = 0; i < 5; i++) await heal.CheckAsync(env, CancellationToken.None);
        Assert.Empty(commands.Ran);
    }

    [Fact]
    public async Task Planner_groups_fixes_and_advisories_honestly()
    {
        var (_, _, _, env) = Make();
        env.UpdateSettings(s => s.LiveMonitoringEnabled = false);
        var scan = new ScanReport
        {
            Id = Guid.NewGuid(), Started = DateTimeOffset.Now,
            Findings =
            [
                new Finding { RuleId = "wifi", Severity = FindingSeverity.Info, TitleKey = "F.Wifi.Title" },
                new Finding { RuleId = "target-icmp-blocked", Severity = FindingSeverity.Info, TitleKey = "F.TargetIcmpBlocked.Title" },
                new Finding { RuleId = "loaded-latency", Severity = FindingSeverity.Attention, TitleKey = "F.Bufferbloat.Title" },
            ],
        };
        env.LastLiveSample = env.Now;
        var plan = await new RemediationPlanner(FixCatalog.CreateAll()).BuildAsync(env, scan, CancellationToken.None);
        Assert.Contains(plan.Group(FixPlanGroup.SafeToApply), c => c.ActionId == "resume-monitoring" && c.PreSelected);
        Assert.Contains(plan.Group(FixPlanGroup.NotLocallyFixable), c => c.ActionId == "advice:wifi");
        Assert.Contains(plan.Group(FixPlanGroup.NotLocallyFixable), c => c.ActionId == "advice:loaded-latency" && c.WhyKey == "Adv.Bufferbloat");
        Assert.Contains(plan.Group(FixPlanGroup.Inconclusive), c => c.ActionId == "advice:target-icmp-blocked");
        Assert.All(plan.Items.Where(i => i.IsAdvisory), i => Assert.False(i.PreSelected));
    }

    [Fact]
    public void Command_allowlist_refuses_anything_else()
    {
        Assert.True(AllowlistedCommandRunner.IsAllowed("ipconfig", ["/flushdns"], false));
        Assert.False(AllowlistedCommandRunner.IsAllowed("ipconfig", ["/flushdns"], true));
        Assert.True(AllowlistedCommandRunner.IsAllowed("ipconfig", ["/renew", "Ethernet"], true));
        Assert.False(AllowlistedCommandRunner.IsAllowed("ipconfig", ["/renew", "Ethernet"], false));
        Assert.False(AllowlistedCommandRunner.IsAllowed("ipconfig", ["/renew", "x\" & del"], true));
        Assert.False(AllowlistedCommandRunner.IsAllowed("ipconfig", ["/release"], true));
        Assert.False(AllowlistedCommandRunner.IsAllowed("netsh", ["winsock", "reset"], true));
        foreach (var name in new[] { "*", "Ether*", "Wi?Fi", "[Ethernet]", " " })
            Assert.False(AllowlistedCommandRunner.IsAllowed("ipconfig", ["/renew", name], true));
        Assert.True(AllowlistedCommandRunner.IsAllowed("restart-adapter", [Guid.NewGuid().ToString()], true));
        Assert.False(AllowlistedCommandRunner.IsAllowed("restart-adapter", [Guid.NewGuid().ToString()], false));
        Assert.False(AllowlistedCommandRunner.IsAllowed("restart-adapter", [Guid.Empty.ToString()], true));
        Assert.False(AllowlistedCommandRunner.IsAllowed("restart-adapter", ["Ethernet;whoami"], true));
    }

    [Fact]
    public async Task Gaming_blocks_all_repairs_and_automatic_detection_without_network_probes()
    {
        var (runner, _, breaker, env) = Make();
        env.IsGaming = true;
        env.UpdateSettings(s => { s.AutoHealEnabled = true; s.LiveMonitoringEnabled = false; });
        Assert.Equal(FixOutcome.PostponedGaming, (await runner.RunAsync(["resume-monitoring"], env, false, null, CancellationToken.None)).Single().Outcome);
        var heal = new AutoHealController(FixCatalog.CreateAll(), runner, breaker);
        for (int i = 0; i < 4; i++) Assert.Empty(await heal.CheckAsync(env, CancellationToken.None));
        Assert.Empty(((ScriptedPing)env.Ping).Calls);
        Assert.Empty(heal.Streaks);
        Assert.False(env.Settings.LiveMonitoringEnabled);
        await Assert.ThrowsAsync<OperationCanceledException>(() => new RemediationPlanner(FixCatalog.CreateAll()).BuildAsync(env, null, CancellationToken.None));
    }

    [Fact]
    public async Task Runner_itself_refuses_automatic_windows_repairs()
    {
        var (runner, _, _, env) = Make();
        env.Dns = new SwitchDns { Works = false };
        var result = (await runner.RunAsync(["flush-dns-cache"], env, true, null, CancellationToken.None)).Single();
        Assert.Equal(FixOutcome.PreconditionFailed, result.Outcome);
        Assert.Empty(((FakeCommands)env.Commands).Ran);
    }

    private sealed class CancellableFix : FixActionBase
    {
        public bool Applied;
        public int Undos;
        public Action? DuringBackup;
        public Action? DuringApply;
        public bool FailVerification;
        public override string Id => "test-cancel";
        public override Task<FixCandidate?> DetectAsync(IFixEnvironment env, CancellationToken ct) => Task.FromResult<FixCandidate?>(Candidate("x"));
        public override Task<FixMeasurement> MeasureAsync(IFixEnvironment env, CancellationToken ct)
        {
            if (Applied && FailVerification) throw new InvalidOperationException("verification failed");
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new FixMeasurement(!Applied, null, "", []));
        }
        public override Task<string> BackupAsync(IFixEnvironment env, CancellationToken ct) { DuringBackup?.Invoke(); return Task.FromResult("prior"); }
        public override Task<CommandResult?> ExecuteAsync(IFixEnvironment env, CancellationToken ct) { Applied = true; DuringApply?.Invoke(); ct.ThrowIfCancellationRequested(); return Task.FromResult<CommandResult?>(null); }
        public override Task UndoAsync(string backup, IFixEnvironment env, CancellationToken ct) { Applied = false; Undos++; return Task.CompletedTask; }
    }

    [Fact]
    public async Task Game_start_between_backup_and_apply_prevents_the_change()
    {
        var (_, journal, breaker, env) = Make();
        var action = new CancellableFix { DuringBackup = () => env.IsGaming = true };
        var runner = new RemediationRunner([action], journal, breaker, env.Clock);
        var r = (await runner.RunAsync([action.Id], env, false, null, CancellationToken.None)).Single();
        Assert.Equal(FixOutcome.PostponedGaming, r.Outcome);
        Assert.False(action.Applied);
    }

    [Fact]
    public async Task Cancellation_after_apply_restores_the_backup_and_journals_it()
    {
        var (_, journal, breaker, env) = Make();
        using var cts = new CancellationTokenSource();
        var action = new CancellableFix { DuringApply = cts.Cancel };
        var runner = new RemediationRunner([action], journal, breaker, env.Clock);
        var r = (await runner.RunAsync([action.Id], env, false, null, cts.Token)).Single();
        Assert.Equal(FixOutcome.RolledBack, r.Outcome);
        Assert.Equal("prior", r.Backup);
        Assert.Equal(1, action.Undos);
        Assert.False(action.Applied);
        Assert.Single(journal.GetFixAttempts(10));
    }

    [Fact]
    public async Task Verification_exception_restores_the_backup()
    {
        var (_, journal, breaker, env) = Make();
        var action = new CancellableFix { FailVerification = true };
        var runner = new RemediationRunner([action], journal, breaker, env.Clock);
        Assert.Equal(FixOutcome.Failed, (await runner.RunAsync([action.Id], env, false, null, CancellationToken.None)).Single().Outcome);
        Assert.Equal(1, action.Undos);
        Assert.False(action.Applied);
    }

    [Fact]
    public async Task Nonzero_command_exit_is_never_reported_as_improved()
    {
        var (runner, _, _, env) = Make();
        var dns = new SwitchDns { Works = false };
        env.Dns = dns;
        env.Commands = new FakeCommands { ExitCode = 5, OnRun = _ => { dns.Works = true; return Task.CompletedTask; } };
        var result = (await runner.RunAsync(["flush-dns-cache"], env, false, null, CancellationToken.None)).Single();
        Assert.Equal(FixOutcome.Failed, result.Outcome);
        Assert.Equal("Fix.Reason.CommandFailed", result.ReasonKey);
    }

    [Fact]
    public async Task Game_detected_after_UAC_is_reported_as_postponed()
    {
        var (runner, _, _, env) = Make();
        env.Dns = new SwitchDns { Works = false };
        env.Commands = new FakeCommands { ExitCode = 73 };
        Assert.Equal(FixOutcome.PostponedGaming, (await runner.RunAsync(["flush-dns-cache"], env, false, null, CancellationToken.None)).Single().Outcome);
    }

    [Fact]
    public async Task Adapter_refused_by_the_elevated_recheck_is_a_precondition_not_a_command_failure()
    {
        var (runner, _, _, env) = Make();
        env.Dns = new SwitchDns { Works = false };
        env.Commands = new FakeCommands { ExitCode = 74 };
        var result = (await runner.RunAsync(["flush-dns-cache"], env, false, null, CancellationToken.None)).Single();
        Assert.Equal(FixOutcome.PreconditionFailed, result.Outcome);
        Assert.Equal("Fix.Pre.AdapterChanged", result.ReasonKey);
    }

    [Fact]
    public async Task Undo_is_postponed_while_gaming_and_remains_available()
    {
        var (runner, _, _, env) = Make();
        env.UpdateSettings(s => s.LiveMonitoringEnabled = false);
        var kept = (await runner.RunAsync(["resume-monitoring"], env, false, null, CancellationToken.None)).Single();
        env.IsGaming = true;
        var deferred = await runner.UndoAsync(kept, env);
        Assert.Equal(FixOutcome.PostponedGaming, deferred.Outcome);
        Assert.True(deferred.UndoAvailable);
        Assert.True(env.Settings.LiveMonitoringEnabled);
    }

    [Fact]
    public async Task DHCP_repair_is_limited_to_the_active_physical_adapter_without_working_IPv6()
    {
        var (_, _, _, env) = Make();
        var renew = new RenewDhcpLeaseFix();
        var healthy = env.Snapshot.ActiveAdapter!;
        var bad = Sample.Adapter(id: Guid.NewGuid().ToString(), addresses: [new IpAddressEntry(IPAddress.Parse("169.254.1.2"), 16)]) with { DhcpEnabled = true };
        env.Snapshot = env.Snapshot with { Adapters = [healthy, bad] };
        Assert.Null(await renew.DetectAsync(env, CancellationToken.None));
        env.Snapshot = env.Snapshot with { ActiveAdapterId = bad.Id };
        Assert.NotNull(await renew.DetectAsync(env, CancellationToken.None));
        env.Snapshot = env.Snapshot with { Adapters = [bad with { Addresses = [.. bad.Addresses, new IpAddressEntry(IPAddress.Parse("2001:db8::2"), 64)] }] };
        Assert.Null(await renew.DetectAsync(env, CancellationToken.None));
        env.Snapshot = env.Snapshot with { Adapters = [bad with { DhcpEnabled = false }] };
        Assert.Null(await renew.DetectAsync(env, CancellationToken.None));
        env.Snapshot = env.Snapshot with { Adapters = [bad with { Addresses = [] }] };
        Assert.NotNull(await renew.DetectAsync(env, CancellationToken.None));
    }

    [Fact]
    public async Task Restart_is_second_line_manual_and_verifies_the_same_adapter()
    {
        var (_, journal, breaker, env) = Make();
        var bad = Sample.Adapter(id: Guid.NewGuid().ToString(), addresses: [new IpAddressEntry(IPAddress.Parse("169.254.1.2"), 16)]) with { DhcpEnabled = true };
        env.Snapshot = new NetworkSnapshot { Adapters = [bad], ActiveAdapterId = bad.Id, Timestamp = env.Now };
        env.Net.SnapshotFactory = () => env.Snapshot;
        var restart = new RestartAdapterFix(journal);
        Assert.Null(await restart.DetectAsync(env, CancellationToken.None));
        journal.AddFixAttempt(new FixAttempt { Id = Guid.NewGuid(), ActionId = "renew-dhcp", TargetAdapterId = bad.Id, Started = env.Now, Finished = env.Now,
            Outcome = FixOutcome.NoMeasurableChange, Before = new FixMeasurement(true, null, "", [bad.Name]) });
        var candidate = await restart.DetectAsync(env, CancellationToken.None);
        Assert.NotNull(candidate);
        Assert.False(candidate.PreSelected);
        Assert.False(candidate.CanUndo);
        Assert.True(candidate.MayDisrupt);
        env.Commands = new FakeCommands { OnRun = _ => {
            env.Snapshot = env.Snapshot with { Adapters = [bad with { Addresses = [new IpAddressEntry(Sample.Host, 24)], Gateways = [Sample.Gateway] }] };
            return Task.CompletedTask;
        } };
        var runner = new RemediationRunner([restart], journal, breaker, env.Clock);
        Assert.Equal(FixOutcome.Improved, (await runner.RunAsync([restart.Id], env, false, null, CancellationToken.None)).Single().Outcome);
        Assert.Equal(["restart-adapter " + bad.Id], ((FakeCommands)env.Commands).Ran);
        Assert.DoesNotContain(restart.Id, FixCatalog.AutoHealEligible);
    }

    private sealed class IntermittentDns : IDnsProbe
    {
        private int _calls;
        public Task<DnsCheckResult> ResolveAsync(string host, int timeoutMs, CancellationToken ct) =>
            Task.FromResult(new DnsCheckResult(host, true, ++_calls == 1 ? 1000 : 10, [Sample.Target], null));
    }

    [Fact]
    public async Task DNS_repair_requires_repeated_evidence_and_supports_TCP_when_ICMP_is_blocked()
    {
        var (_, _, _, env) = Make();
        var flush = new FlushDnsCacheFix();
        env.Dns = new IntermittentDns();
        Assert.Null(await flush.DetectAsync(env, CancellationToken.None));
        env.Dns = new SwitchDns { Works = false };
        ((ScriptedPing)env.Ping).Status = (_, _) => ProbeStatus.Timeout;
        ((FakeTcp)env.Tcp).Succeed = true;
        Assert.NotNull(await flush.DetectAsync(env, CancellationToken.None));
    }
}
