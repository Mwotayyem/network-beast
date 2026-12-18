using System.Net;
using NetworkBeast.Core.Diagnostics;
using NetworkBeast.Core.Models;

namespace NetworkBeast.Tests;

public class RttStatisticsTests
{
    private static ProbeResult P(int i, double? rtt, ProbeStatus st = ProbeStatus.Success)
        => new(new DateTimeOffset(2026, 1, 1, 0, 0, i, TimeSpan.Zero), "t", ProbeMethod.Icmp, rtt is null && st == ProbeStatus.Success ? ProbeStatus.Timeout : st, rtt);

    [Fact]
    public void Computes_loss_min_max_avg_median_p95_and_jitter()
    {
        var probes = new[] { P(1, 10), P(2, 20), P(3, null), P(4, 30), P(5, 40) };
        var s = RttStatistics.Compute(probes);
        Assert.Equal(5, s.Sent);
        Assert.Equal(4, s.Received);
        Assert.Equal(20, s.LossPercent);
        Assert.Equal(10, s.MinMs);
        Assert.Equal(40, s.MaxMs);
        Assert.Equal(25, s.AvgMs);
        Assert.Equal(25, s.MedianMs);           // even count → mean of middle two
        Assert.Equal(40, s.P95Ms);              // nearest rank: ceil(0.95*4)=4
        Assert.Equal(10, s.JitterProxyMs);      // |20-10|,|30-20|,|40-30| → 10
    }

    [Fact]
    public void Cancelled_probes_are_not_counted_as_loss()
    {
        var s = RttStatistics.Compute([P(1, 5), P(2, null, ProbeStatus.Cancelled)]);
        Assert.Equal(1, s.Sent);
        Assert.Equal(0, s.LossPercent);
    }

    [Fact]
    public void All_lost_has_no_rtt_values()
    {
        var s = RttStatistics.Compute([P(1, null), P(2, null)]);
        Assert.Equal(100, s.LossPercent);
        Assert.Null(s.AvgMs);
        Assert.False(s.HasData);
    }

    [Fact]
    public void Empty_input_is_empty_stats()
    {
        Assert.Same(RttStats.Empty, RttStatistics.Compute([]));
    }

    [Fact]
    public void Single_sample_has_no_jitter()
    {
        Assert.Null(RttStatistics.Compute([P(1, 7)]).JitterProxyMs);
    }

    [Fact]
    public void Odd_median_and_p95_nearest_rank()
    {
        var sorted = Enumerable.Range(1, 20).Select(i => (double)i).ToList();
        Assert.Equal(19, RttStatistics.NearestRank(sorted, 95));
        Assert.Equal(2, RttStatistics.Median([1, 2, 3]));
    }
}

public class ThroughputCalculatorTests
{
    [Fact]
    public void First_sample_returns_null_then_computes_bits_per_second()
    {
        var clock = new FakeClock();
        var calc = new ThroughputCalculator(clock);
        Assert.Null(calc.Push(new AdapterCounters("a", 1000, 500, 1_000_000_000, clock.MonotonicTicks)));
        Assert.Equal(RateRejectReason.FirstSample, calc.LastRejectReason);
        clock.Advance(TimeSpan.FromSeconds(2));
        var s = calc.Push(new AdapterCounters("a", 1000 + 250_000, 500 + 125_000, 1_000_000_000, clock.MonotonicTicks));
        Assert.NotNull(s);
        Assert.Equal(1_000_000, s!.DownBitsPerSec, 3);   // 250000 B * 8 / 2 s
        Assert.Equal(500_000, s.UpBitsPerSec, 3);
    }

    [Fact]
    public void Counter_reset_is_rejected_and_rebased()
    {
        var clock = new FakeClock();
        var calc = new ThroughputCalculator(clock);
        calc.Push(new AdapterCounters("a", 5_000_000, 5_000_000, 0, clock.MonotonicTicks));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(calc.Push(new AdapterCounters("a", 100, 100, 0, clock.MonotonicTicks)));
        Assert.Equal(RateRejectReason.CounterDecreased, calc.LastRejectReason);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.NotNull(calc.Push(new AdapterCounters("a", 1100, 100, 0, clock.MonotonicTicks)));
    }

    [Fact]
    public void Adapter_switch_is_rejected()
    {
        var clock = new FakeClock();
        var calc = new ThroughputCalculator(clock);
        calc.Push(new AdapterCounters("a", 0, 0, 0, clock.MonotonicTicks));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(calc.Push(new AdapterCounters("b", 10, 10, 0, clock.MonotonicTicks)));
        Assert.Equal(RateRejectReason.AdapterChanged, calc.LastRejectReason);
    }

    [Fact]
    public void Rate_above_link_speed_is_implausible()
    {
        var clock = new FakeClock();
        var calc = new ThroughputCalculator(clock);
        calc.Push(new AdapterCounters("a", 0, 0, 100_000_000, clock.MonotonicTicks));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(calc.Push(new AdapterCounters("a", 100_000_000, 0, 100_000_000, clock.MonotonicTicks))); // 800 Mbps on 100 Mbps link
        Assert.Equal(RateRejectReason.ImplausibleRate, calc.LastRejectReason);
    }

    [Fact]
    public void Zero_interval_is_rejected()
    {
        var clock = new FakeClock();
        var calc = new ThroughputCalculator(clock);
        calc.Push(new AdapterCounters("a", 0, 0, 0, clock.MonotonicTicks));
        Assert.Null(calc.Push(new AdapterCounters("a", 10, 10, 0, clock.MonotonicTicks)));
        Assert.Equal(RateRejectReason.NonPositiveInterval, calc.LastRejectReason);
    }
}

public class ActiveRouteSelectorTests
{
    [Fact]
    public void Uses_windows_best_interface_and_route_next_hop()
    {
        var eth = Sample.Adapter(id: "eth", v4: 7, gateway: Sample.Gateway);
        var wifi = Sample.Adapter(id: "wifi", name: "Test Wi-Fi", v4: 9, media: AdapterMedia.WiFi, gateway: IPAddress.Parse("172.16.5.1"));
        var routes = new[] { new DefaultRoute(7, Sample.Gateway, 25, 0), new DefaultRoute(9, IPAddress.Parse("172.16.5.1"), 35, 0) };
        var sel = ActiveRouteSelector.Select([wifi, eth], routes, 7, "auto", "");
        Assert.Equal("eth", sel.Adapter!.Id);
        Assert.Equal(Sample.Gateway, sel.Gateway);
        Assert.Equal(ActiveSelectionReason.WindowsBestRoute, sel.Reason);
        Assert.Equal(Provenance.WindowsApi, sel.GatewayProvenance);
    }

    [Fact]
    public void Falls_back_to_lowest_metric_route()
    {
        var a = Sample.Adapter(id: "a", v4: 3, gateway: IPAddress.Parse("10.1.1.1"));
        var b = Sample.Adapter(id: "b", v4: 4, gateway: IPAddress.Parse("10.2.2.1"));
        var sel = ActiveRouteSelector.Select([a, b], [new DefaultRoute(3, IPAddress.Parse("10.1.1.1"), 50, 0), new DefaultRoute(4, IPAddress.Parse("10.2.2.1"), 10, 0)], null, "auto", "");
        Assert.Equal("b", sel.Adapter!.Id);
        Assert.Equal(ActiveSelectionReason.LowestMetricDefaultRoute, sel.Reason);
    }

    [Fact]
    public void Preferred_adapter_wins_when_up()
    {
        var a = Sample.Adapter(id: "a", v4: 3, gateway: Sample.Gateway);
        var b = Sample.Adapter(id: "b", v4: 4, gateway: Sample.Gateway);
        Assert.Equal("b", ActiveRouteSelector.Select([a, b], [], 3, "b", "").Adapter!.Id);
        Assert.Equal("a", ActiveRouteSelector.Select([a, b with { IsUp = false }], [], 3, "b", "").Adapter!.Id);
    }

    [Fact]
    public void Manual_gateway_is_labelled_user_supplied()
    {
        var a = Sample.Adapter(gateway: Sample.Gateway);
        var sel = ActiveRouteSelector.Select([a], [], a.IPv4InterfaceIndex, "auto", "10.99.0.254");
        Assert.Equal(IPAddress.Parse("10.99.0.254"), sel.Gateway);
        Assert.Equal(Provenance.UserSupplied, sel.GatewayProvenance);
    }

    [Fact]
    public void No_adapters_means_no_selection_and_no_gateway()
    {
        var sel = ActiveRouteSelector.Select([], [], null, "auto", "");
        Assert.Null(sel.Adapter);
        Assert.Null(sel.Gateway);
        Assert.Equal(Provenance.Unknown, sel.GatewayProvenance);
    }

    [Fact]
    public void Prefers_physical_over_virtual_in_fallback()
    {
        var vpn = Sample.Adapter(id: "vpn", name: "Test VPN", v4: 20, gateway: IPAddress.Parse("10.8.0.1"), virt: true);
        var eth = Sample.Adapter(id: "eth", v4: 21, gateway: Sample.Gateway);
        Assert.Equal("eth", ActiveRouteSelector.Select([vpn, eth], [], null, "auto", "").Adapter!.Id);
    }
}
