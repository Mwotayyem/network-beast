using System.Runtime.InteropServices;
using System.Text;
using NetworkBeast.Core.Wireless;
using NetworkBeast.Infrastructure.Wireless;

namespace NetworkBeast.Tests;

public class WifiAdvisorTests
{
    private static readonly DateTimeOffset T = new(2026, 11, 30, 22, 0, 0, TimeSpan.Zero);
    private const string RouterLan = "02:AA:BB:00:10:01";   // artificial router LAN MAC
    private const string RepeaterLan = "02:CC:DD:00:20:01"; // artificial repeater MAC

    private static WifiBss Ch24(int ch, int rssi, string ssid, string bssid) => new(ssid, bssid, 2407 + 5 * ch, rssi);
    private static WifiBss Ch5(int ch, int rssi, string ssid, string bssid) => new(ssid, bssid, 5000 + 5 * ch, rssi);

    [Fact]
    public void Frequency_maps_to_band_and_channel()
    {
        Assert.Equal((WifiBand.Band24, 6), (new WifiBss("", "", 2437, -60).Band, new WifiBss("", "", 2437, -60).Channel));
        Assert.Equal(14, new WifiBss("", "", 2484, -60).Channel);
        Assert.Equal((WifiBand.Band5, 40), (new WifiBss("", "", 5200, -60).Band, new WifiBss("", "", 5200, -60).Channel));
        Assert.Equal(WifiBand.Band6, new WifiBss("", "", 5955, -60).Band);
    }

    [Fact]
    public void Busy_neighbours_on_1_and_11_make_6_the_advice_and_a_router_on_6_is_kept()
    {
        // Shape of a real scan: repeater + 3 weak networks on 1, one very weak on 6, two strong on 11.
        var nets = new[]
        {
            Ch24(1, -70, "Home", "02:CC:DD:00:20:02"),
            Ch24(1, -90, "N1", "12:00:00:00:00:01"), Ch24(1, -91, "N2", "12:00:00:00:00:02"), Ch24(1, -82, "N3", "12:00:00:00:00:03"),
            Ch24(6, -89, "N4", "12:00:00:00:00:04"),
            Ch24(11, -58, "N5", "12:00:00:00:00:05"), Ch24(11, -69, "N6", "12:00:00:00:00:06"),
            Ch24(6, -40, "Home", "02:AA:BB:00:10:02"), // the router itself
        };
        var r = WifiChannelAdvisor.Analyze(new WifiScanResult(WifiScanState.Ok, nets, T), [RouterLan, RepeaterLan]);
        var b = Assert.Single(r.Bands);
        Assert.Equal(6, b.OwnChannel);
        Assert.True(b.KeepCurrent);
        Assert.Equal(6, b.Recommended);
        Assert.True(r.OwnNetworkHeard);
        Assert.Equal(2, r.Networks.Count(n => n.IsOwn));
        // The repeater (own) is not counted as interference on channel 1.
        Assert.Equal(3, b.Scores.Single(s => s.Channel == 1).Networks);
    }

    [Fact]
    public void A_clearly_quieter_channel_is_recommended_but_a_marginal_one_is_not()
    {
        var busy = new[] { Ch24(11, -40, "Home", "02:AA:BB:00:10:02"), Ch24(11, -50, "N", "12:00:00:00:00:01"), Ch24(10, -55, "M", "12:00:00:00:00:02") };
        var b = WifiChannelAdvisor.Analyze(new WifiScanResult(WifiScanState.Ok, busy, T), [RouterLan]).Bands.Single();
        Assert.False(b.KeepCurrent);
        Assert.NotEqual(11, b.Recommended);

        var marginal = new[] { Ch24(6, -40, "Home", "02:AA:BB:00:10:02"), Ch24(6, -93, "N", "12:00:00:00:00:01") };
        Assert.True(WifiChannelAdvisor.Analyze(new WifiScanResult(WifiScanState.Ok, marginal, T), [RouterLan]).Bands.Single().KeepCurrent);
    }

    [Fact]
    public void Repeater_rebroadcasting_on_the_router_5ghz_channel_is_reported()
    {
        var nets = new[] { Ch5(40, -89, "Home_5G", "02:AA:BB:00:10:03"), Ch5(40, -71, "Home_5G", "02:CC:DD:00:20:02") };
        var r = WifiChannelAdvisor.Analyze(new WifiScanResult(WifiScanState.Ok, nets, T), [RouterLan, RepeaterLan]);
        Assert.Equal(40, r.SharedRelayChannel);
        Assert.True(r.Bands.Single().KeepCurrent); // no neighbours: nothing to gain by moving
    }

    [Fact]
    public void Without_known_own_macs_nothing_is_claimed_as_ours()
    {
        var nets = new[] { Ch24(6, -40, "Home", "02:AA:BB:00:10:02"), Ch24(1, -60, "N", "12:00:00:00:00:01") };
        var r = WifiChannelAdvisor.Analyze(new WifiScanResult(WifiScanState.Ok, nets, T), []);
        Assert.False(r.OwnNetworkHeard);
        Assert.Null(r.Bands.Single().OwnChannel);
        Assert.Null(r.SharedRelayChannel);
    }

    [Fact]
    public void Native_bss_entry_offsets_match_the_windows_layout()
    {
        IntPtr p = Marshal.AllocHGlobal(8 + WlanApiScanner.BssEntrySize);
        try
        {
            for (int i = 0; i < 8 + WlanApiScanner.BssEntrySize; i++) Marshal.WriteByte(p, i, 0);
            Marshal.WriteInt32(p, 0, 8 + WlanApiScanner.BssEntrySize);
            Marshal.WriteInt32(p, 4, 1);
            var e = p + 8;
            var ssid = Encoding.UTF8.GetBytes("Test_5G");
            Marshal.WriteInt32(e, 0, ssid.Length);
            Marshal.Copy(ssid, 0, e + 4, ssid.Length);
            Marshal.Copy(new byte[] { 0x02, 0xAA, 0xBB, 0x00, 0x10, 0x03 }, 0, e + 40, 6);
            Marshal.WriteInt32(e, 56, -67);
            Marshal.WriteInt32(e, 92, 5_200_000);
            var b = Assert.Single(WlanApiScanner.ParseBssList(p));
            Assert.Equal("Test_5G", b.Ssid);
            Assert.Equal("02:AA:BB:00:10:03", b.Bssid);
            Assert.Equal(-67, b.RssiDbm);
            Assert.Equal(40, b.Channel);
        }
        finally { Marshal.FreeHGlobal(p); }
    }
}
