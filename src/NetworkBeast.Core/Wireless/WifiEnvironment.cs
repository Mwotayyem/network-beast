using System.Globalization;

namespace NetworkBeast.Core.Wireless;

public enum WifiBand
{
    Band24,
    Band5,
    Band6,
}

/// <summary>Why a scan produced no list. Nothing here is fixed by the app: radio and location stay the user's choice.</summary>
public enum WifiScanState
{
    Ok,
    NoAdapter,
    RadioOff,
    LocationDenied,
    Failed,
}

/// <summary>One access point (BSSID) heard by this PC's Wi-Fi card.</summary>
public sealed record WifiBss(string Ssid, string Bssid, int FrequencyMhz, int RssiDbm)
{
    public WifiBand Band => FrequencyMhz < 3000 ? WifiBand.Band24 : FrequencyMhz < 5925 ? WifiBand.Band5 : WifiBand.Band6;

    public int Channel => Band switch
    {
        WifiBand.Band24 => FrequencyMhz == 2484 ? 14 : (FrequencyMhz - 2407) / 5,
        WifiBand.Band5 => (FrequencyMhz - 5000) / 5,
        _ => (FrequencyMhz - 5950) / 5,
    };
}

public sealed record WifiScanResult(WifiScanState State, IReadOnlyList<WifiBss> Networks, DateTimeOffset Time, string? AdapterName = null);

public interface IWifiScanner
{
    /// <summary>Triggers a scan on the first Wi-Fi interface and returns what it heard. Never changes radio or settings.</summary>
    Task<WifiScanResult> ScanAsync(CancellationToken ct);
}

public sealed record WifiNetworkView(WifiBss Bss, bool IsOwn);

public sealed record ChannelScore(int Channel, double Load, int Networks);

/// <summary>Advice for one band, measured from this PC's position.</summary>
public sealed record BandAdvice(WifiBand Band, int? OwnChannel, int Recommended, bool KeepCurrent, IReadOnlyList<ChannelScore> Scores);

public sealed record WifiEnvironmentReport(
    WifiScanResult Scan,
    IReadOnlyList<WifiNetworkView> Networks,
    IReadOnlyList<BandAdvice> Bands,
    int? SharedRelayChannel,
    bool OwnNetworkHeard);

/// <summary>
/// Pure channel analysis. Load = sum over other networks of signal weight × channel overlap. 2.4 GHz channels
/// overlap unless 5+ apart, so only 1/6/11 are recommended; 5 GHz uses the non-DFS channels most routers offer.
/// "Own" networks (the router's and repeater's) are recognised from MAC addresses already known on the LAN and are
/// not counted as interference. A small difference never triggers a change suggestion.
/// </summary>
public static class WifiChannelAdvisor
{
    public static readonly int[] Candidates24 = [1, 6, 11];
    public static readonly int[] Candidates5 = [36, 40, 44, 48, 149, 153, 157, 161];
    /// <summary>Switching is suggested only when the best channel is clearly quieter than the current one.</summary>
    public const double MinGain = 0.25;

    /// <summary>Signal weight 0.05…1: −95 dBm barely matters, −50 dBm and stronger fully.</summary>
    public static double Weight(int rssiDbm) => Math.Clamp((rssiDbm + 95) / 45.0, 0.05, 1.0);

    public static double Overlap24(int a, int b) => Math.Max(0, 1 - Math.Abs(a - b) / 5.0);

    /// <summary>Same 20 MHz channel counts fully; another channel inside the same 80 MHz block counts half.</summary>
    public static double Overlap5(int a, int b) => a == b ? 1 : Block80(a) == Block80(b) ? 0.5 : 0;

    private static int Block80(int ch) => ch switch { >= 36 and <= 48 => 0, >= 52 and <= 64 => 1, >= 100 and <= 112 => 2, >= 116 and <= 128 => 3, >= 132 and <= 144 => 4, >= 149 and <= 161 => 5, _ => 100 + ch };

    /// <summary>MACs as 48-bit numbers; access points usually use the LAN MAC ± a few for each radio.</summary>
    public static ulong? MacValue(string? mac)
    {
        if (string.IsNullOrWhiteSpace(mac)) return null;
        var hex = new string(mac.Where(Uri.IsHexDigit).ToArray());
        return hex.Length == 12 && ulong.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v) ? v : null;
    }

    public static bool NearMac(string bssid, IEnumerable<string> knownMacs)
    {
        if (MacValue(bssid) is not ulong b) return false;
        foreach (var m in knownMacs)
        {
            if (MacValue(m) is not ulong k) continue;
            ulong diff = b > k ? b - k : k - b;
            if (diff <= 16 || (b >> 8) == (k >> 8)) return true;
        }
        return false;
    }

    public static WifiEnvironmentReport Analyze(WifiScanResult scan, IReadOnlyCollection<string> ownMacs)
    {
        var nets = scan.Networks;
        // An SSID broadcast by one of our own access points is ours on every band and BSSID (router and repeater).
        var ownSsids = nets.Where(n => n.Ssid.Length > 0 && NearMac(n.Bssid, ownMacs)).Select(n => n.Ssid).ToHashSet(StringComparer.Ordinal);
        bool IsOwn(WifiBss n) => NearMac(n.Bssid, ownMacs) || (n.Ssid.Length > 0 && ownSsids.Contains(n.Ssid));
        var views = nets.Select(n => new WifiNetworkView(n, IsOwn(n)))
            .OrderBy(v => v.Bss.Band).ThenByDescending(v => v.IsOwn).ThenByDescending(v => v.Bss.RssiDbm).ToList();

        var bands = new List<BandAdvice>();
        foreach (var band in new[] { WifiBand.Band24, WifiBand.Band5 })
        {
            var inBand = views.Where(v => v.Bss.Band == band).ToList();
            if (inBand.Count == 0) continue;
            var own = inBand.Where(v => v.IsOwn).OrderByDescending(v => v.Bss.RssiDbm).FirstOrDefault();
            var others = inBand.Where(v => !v.IsOwn).Select(v => v.Bss).ToList();
            var candidates = band == WifiBand.Band24 ? Candidates24 : Candidates5;
            var scores = candidates.Select(c =>
            {
                double load = 0; int count = 0;
                foreach (var o in others)
                {
                    double ov = band == WifiBand.Band24 ? Overlap24(c, o.Channel) : Overlap5(c, o.Channel);
                    if (ov <= 0) continue;
                    load += ov * Weight(o.RssiDbm);
                    count++;
                }
                return new ChannelScore(c, Math.Round(load, 3), count);
            }).ToList();
            var best = scores.OrderBy(s => s.Load).ThenBy(s => s.Networks).First();
            int? ownCh = own?.Bss.Channel;
            double current = ownCh is int oc
                ? others.Sum(o => (band == WifiBand.Band24 ? Overlap24(oc, o.Channel) : Overlap5(oc, o.Channel)) * Weight(o.RssiDbm))
                : double.NaN;
            bool keep = ownCh is int ch && (ch == best.Channel || current - best.Load < MinGain);
            bands.Add(new BandAdvice(band, ownCh, keep && ownCh is int k ? k : best.Channel, keep, scores));
        }

        // Two of our own access points with the same SSID on one 5 GHz channel: a repeater re-broadcasting on its
        // uplink channel, which usually costs clients behind it airtime. Reported as likely, not certain.
        int? shared = views.Where(v => v.IsOwn && v.Bss.Band == WifiBand.Band5 && v.Bss.Ssid.Length > 0)
            .GroupBy(v => (v.Bss.Ssid, v.Bss.Channel)).FirstOrDefault(g => g.Select(v => v.Bss.Bssid).Distinct().Count() >= 2)?.Key.Channel;

        return new WifiEnvironmentReport(scan, views, bands, shared, views.Any(v => v.IsOwn));
    }
}

/// <summary>Demo/unsupported environments: reports no Wi-Fi adapter instead of inventing networks.</summary>
public sealed class UnavailableWifiScanner(Abstractions.IClock clock) : IWifiScanner
{
    public Task<WifiScanResult> ScanAsync(CancellationToken ct) => Task.FromResult(new WifiScanResult(WifiScanState.NoAdapter, [], clock.Now));
}
