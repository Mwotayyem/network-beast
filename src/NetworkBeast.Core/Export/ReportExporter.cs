using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using NetworkBeast.Core.History;
using NetworkBeast.Core.Models;
using NetworkBeast.Core.Privacy;

namespace NetworkBeast.Core.Export;

public sealed record ExportOptions(bool IncludeIdentifiers, string AppVersion);

public sealed record ExportedAdapter(string Name, string Description, string Media, string Status, long LinkSpeedBps, string[] Addresses, string[] Gateways, string[] DnsServers, bool? Dhcp, string Mac);

/// <summary>Local-only CSV/JSON export. MAC addresses are masked unless explicitly included. No credentials exist to export.</summary>
public static class ReportExporter
{
    public static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(), new IpAddressJsonConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static ExportedAdapter ToExport(AdapterInfo a, bool includeIdentifiers) => new(
        a.Name, a.Description, a.Media.ToString(), a.OperationalStatus, a.LinkSpeedBps,
        a.Addresses.Select(x => includeIdentifiers ? x.ToString() : MaskEntry(x)).ToArray(),
        a.Gateways.Select(g => g.ToString()).ToArray(),
        a.DnsServers.Select(d => d.ToString()).ToArray(),
        a.DhcpEnabled,
        includeIdentifiers ? Redactor.FormatMac(a.PhysicalAddress) : Redactor.MaskMac(a.PhysicalAddress));

    private static string MaskEntry(IpAddressEntry e) => $"{Redactor.MaskOwnAddress(e.Address)}/{e.PrefixLength}";

    public static string BuildJson(ExportOptions o, NetworkSnapshot? snapshot, IReadOnlyList<LatencyAggregate> latency, IReadOnlyList<ThroughputAggregate> throughput,
        IReadOnlyList<ScanReport> scans, IReadOnlyList<NetworkEvent> events, IReadOnlyList<GameSessionSummary> games, IReadOnlyList<SpeedTestResult> speed)
    {
        var bundle = new
        {
            generator = "NETWORK BEAST",
            version = o.AppVersion,
            generatedAt = DateTimeOffset.Now,
            includesIdentifiers = o.IncludeIdentifiers,
            note = "Local export. Ping/RTT to test targets is not in-game ping. Particles/throughput are aggregate adapter counters.",
            adapters = snapshot?.Adapters.Select(a => ToExport(a, o.IncludeIdentifiers)).ToArray() ?? [],
            activeAdapter = snapshot?.ActiveAdapter?.Name,
            gateway = snapshot?.Gateway?.ToString(),
            latencyMinutes = latency,
            throughputMinutes = throughput,
            scans,
            events,
            gameSessions = games,
            speedTests = speed,
        };
        return JsonSerializer.Serialize(bundle, Json);
    }

    public static string ScanToJson(ScanReport r) => JsonSerializer.Serialize(r, Json);

    public static string LatencyCsv(IEnumerable<LatencyAggregate> rows)
    {
        var sb = new StringBuilder("minute_start,series,target,sent,received,loss_percent,min_ms,avg_ms,p95_ms,max_ms,jitter_proxy_ms\n");
        foreach (var r in rows)
            sb.AppendLine(string.Join(",", r.MinuteStart.ToString("o", CultureInfo.InvariantCulture), r.Kind, Csv(r.TargetLabel), r.Sent, r.Received,
                N(r.LossPercent), N(r.MinMs), N(r.AvgMs), N(r.P95Ms), N(r.MaxMs), N(r.JitterMs)));
        return sb.ToString();
    }

    public static string ThroughputCsv(IEnumerable<ThroughputAggregate> rows)
    {
        var sb = new StringBuilder("minute_start,adapter,avg_down_bps,max_down_bps,avg_up_bps,max_up_bps,samples\n");
        foreach (var r in rows)
            sb.AppendLine(string.Join(",", r.MinuteStart.ToString("o", CultureInfo.InvariantCulture), Csv(r.AdapterName), N(r.AvgDownBps), N(r.MaxDownBps), N(r.AvgUpBps), N(r.MaxUpBps), r.Samples));
        return sb.ToString();
    }

    public static string ScansCsv(IEnumerable<ScanReport> rows)
    {
        var sb = new StringBuilder("started,verdict,cancelled,adapter,link_bps,gateway,target,gw_avg_ms,gw_loss,target_avg_ms,target_p95_ms,target_jitter_ms,target_loss,tcp_fallback_ms,dns_ms,findings\n");
        foreach (var r in rows)
            sb.AppendLine(string.Join(",", r.Started.ToString("o", CultureInfo.InvariantCulture), r.Verdict, r.Cancelled, Csv(r.AdapterName), r.LinkSpeedBps, Csv(r.Gateway), Csv(r.TargetHost),
                N(r.GatewayStats?.AvgMs), N(r.GatewayStats?.LossPercent), N(r.TargetStats?.AvgMs), N(r.TargetStats?.P95Ms), N(r.TargetStats?.JitterProxyMs), N(r.TargetStats?.LossPercent),
                N(r.TcpFallbackRttMs), N(r.Dns?.ElapsedMs), Csv(string.Join(";", r.Findings.Select(f => f.RuleId)))));
        return sb.ToString();
    }

    public static string EventsCsv(IEnumerable<NetworkEvent> rows)
    {
        var sb = new StringBuilder("time,kind,detail_key,args\n");
        foreach (var e in rows)
            sb.AppendLine(string.Join(",", e.Time.ToString("o", CultureInfo.InvariantCulture), e.Kind, e.DetailKey, Csv(string.Join(" | ", e.Args))));
        return sb.ToString();
    }

    private static string N(double? v) => v is double d ? d.ToString("0.###", CultureInfo.InvariantCulture) : "";

    public static string Csv(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        // Neutralise spreadsheet formula injection and quote when needed.
        if ("=+-@".Contains(s[0])) s = "'" + s;
        return s.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
    }
}

public sealed class IpAddressJsonConverter : JsonConverter<System.Net.IPAddress>
{
    public override System.Net.IPAddress? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => reader.GetString() is { } s && System.Net.IPAddress.TryParse(s, out var a) ? a : null;

    public override void Write(Utf8JsonWriter writer, System.Net.IPAddress value, JsonSerializerOptions options) => writer.WriteStringValue(value.ToString());
}
