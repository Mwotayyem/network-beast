using NetworkBeast.Core.Abstractions;
using NetworkBeast.Core.Topology;
using NetworkBeast.Infrastructure.Windows;

namespace NetworkBeast.Tests;

public class InfrastructureTests
{
    [Theory]
    [InlineData("Ethernet-QoS Packet Scheduler-0000", "Test NIC-QoS Packet Scheduler-0000", true)]
    [InlineData("Ethernet-WFP Native MAC Layer LightWeight Filter-0000", "Test NIC-WFP Native MAC Layer LightWeight Filter-0000", true)]
    [InlineData("Ethernet", "Test 2.5GbE Controller", false)]
    [InlineData("Wi-Fi", "Test Wireless 160MHz", false)]
    [InlineData("Office-0001", "Test Adapter", false)]
    public void Ndis_filter_bindings_are_not_adapters(string name, string description, bool expected)
        => Assert.Equal(expected, WindowsNetworkInfoProvider.IsNdisFilterBinding(name, description));

    /// <summary>Live smoke test on the machine running the tests: reads real routes without sending packets.</summary>
    [Fact]
    public void Live_snapshot_is_consistent_with_routing_table()
    {
        var provider = new WindowsNetworkInfoProvider(SystemClock.Instance, NullLog.Instance);
        var snap = provider.GetSnapshot("auto", "");
        Assert.DoesNotContain(snap.Adapters, a => WindowsNetworkInfoProvider.IsNdisFilterBinding(a.Name, a.Description));
        if (snap.ActiveAdapter is { } active && snap.Gateway is { } gw)
        {
            Assert.True(active.IsUp);
            // The chosen gateway must come from a default route on the active interface or from the adapter itself.
            bool fromRoute = snap.DefaultRoutes.Any(r => r.NextHop.Equals(gw));
            bool fromAdapter = active.Gateways.Any(g => g.Equals(gw));
            Assert.True(fromRoute || fromAdapter);
            Assert.NotNull(provider.ReadCounters(active.Id));
        }
    }

    [Fact]
    public void Layout_mirrors_for_rtl_without_changing_order_of_edges()
    {
        var t = TopologyBuilder.Build(FakeNetwork.Connected().GetSnapshot("auto", ""), Sample.TestTarget, null, DateTimeOffset.Now);
        var ltr = MapLayout.Compute(t, 1000, 500, rightToLeft: false);
        var rtl = MapLayout.Compute(t, 1000, 500, rightToLeft: true);
        Assert.True(ltr.Positions[NodeIds.Computer].X < ltr.Positions[NodeIds.Target].X);
        Assert.True(rtl.Positions[NodeIds.Computer].X > rtl.Positions[NodeIds.Target].X);
        Assert.Equal(1000 - ltr.Positions[NodeIds.Gateway].X, rtl.Positions[NodeIds.Gateway].X, 6);
        Assert.False(ltr.Vertical);
        Assert.True(MapLayout.Compute(t, 500, 900, false).Vertical);
        Assert.Empty(MapLayout.Compute(t, 0, 0, false).Positions);
    }

    [Fact]
    public void Devices_behind_a_relay_link_to_the_relay_only_when_it_is_on_the_map()
    {
        var now = DateTimeOffset.Now;
        var t = TopologyBuilder.Build(FakeNetwork.Connected().GetSnapshot("auto", ""), Sample.TestTarget, null, now);
        var relay = new NetworkBeast.Core.Devices.DeviceRecord { Id = "mac:relay", Mac = "02-00-00-00-00-01", IPv4 = "10.20.30.11", ProxiesOtherDevices = true, LastSeen = now, LastReachable = now };
        var phone = new NetworkBeast.Core.Devices.DeviceRecord { Id = "ip:phone", IPv4 = "10.20.30.16", ViaDeviceId = relay.Id, LastSeen = now, LastReachable = now };

        var both = TopologyBuilder.WithDevices(t, [relay, phone], now);
        Assert.Contains(both.Edges, e => e.From == NodeIds.Device(relay.Id) && e.To == NodeIds.Device(phone.Id));
        Assert.Contains(both.Edges, e => e.From == NodeIds.Gateway && e.To == NodeIds.Device(relay.Id));

        var alone = TopologyBuilder.WithDevices(t, [phone], now);
        Assert.Contains(alone.Edges, e => e.From == NodeIds.Gateway && e.To == NodeIds.Device(phone.Id));
    }

    [Theory]
    [InlineData(8, 1000, 520)]
    [InlineData(14, 1000, 520)]
    [InlineData(20, 800, 460)]
    public void Many_hops_never_overlap_on_the_same_row(int hopCount, double w, double h)
    {
        var snap = FakeNetwork.Connected().GetSnapshot("auto", "");
        var hops = Enumerable.Range(2, hopCount).Select(i => new NetworkBeast.Core.Models.TraceHop(i, System.Net.IPAddress.Parse($"198.51.100.{i}"), i, NetworkBeast.Core.Models.ProbeStatus.TtlExpired)).ToList();
        var t = TopologyBuilder.Build(snap, Sample.TestTarget, hops, DateTimeOffset.Now);
        var layout = MapLayout.Compute(t, w, h, false);
        var pts = t.Nodes.Where(n => n.Kind == NodeKind.Hop).Select(n => layout.Positions[n.Id]).ToList();
        Assert.Equal(hopCount, pts.Count);
        foreach (var row in pts.GroupBy(p => Math.Round(p.Y, 3)))
        {
            var xs = row.Select(p => p.X).OrderBy(x => x).ToList();
            for (int i = 1; i < xs.Count; i++) Assert.True(xs[i] - xs[i - 1] >= MapLayout.MinHopSpacing - 0.001, $"spacing {xs[i] - xs[i - 1]}");
        }
        Assert.All(pts, p => Assert.InRange(p.X, 0, w));
    }
}