using System.Globalization;
using NetworkBeast.Core.Diagnostics;
using NetworkBeast.Core.History;
using NetworkBeast.Core.Metrics;
using NetworkBeast.Core.Models;
using NetworkBeast.Core.Monitoring;

namespace NetworkBeast.App.Services;

public sealed record LiveAssessments(
    MetricAssessment Gateway, MetricAssessment Target, MetricAssessment Loss, MetricAssessment Jitter,
    MetricAssessment Dns, MetricAssessment Link, MetricAssessment Usage, MetricAssessment SpeedDown, MetricAssessment SpeedUp,
    HealthSummary Summary, string TargetName);

/// <summary>
/// Single source of live verdicts for every screen: same window, same target, same policy, so a badge, a map
/// node and a card can never disagree about the same evidence.
/// </summary>
public sealed class LiveMetrics(MonitoringEngine engine, SettingsService settings, IHistoryStore history)
{
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(60);
    private SpeedTestResult? _speed;
    private DateTimeOffset _speedLoaded = DateTimeOffset.MinValue;

    public ScanReport? LastScan { get; set; }

    public MetricContext Context(MetricSource source, string? target, string window, DateTimeOffset? at, TimeSpan? staleAfter = null)
    {
        var s = settings.Current;
        return new MetricContext
        {
            Profile = s.Profile,
            WirelessLink = engine.Snapshot.ActiveAdapter?.Media == AdapterMedia.WiFi,
            PlanDownMbps = s.PlanDownMbps,
            PlanUpMbps = s.PlanUpMbps,
            Source = source,
            Target = target,
            Window = window,
            MeasuredAt = at,
            Now = DateTimeOffset.Now,
            StaleAfter = staleAfter ?? TimeSpan.FromMilliseconds(Math.Max(15_000, engine.EffectivePingIntervalMs * 4)),
        };
    }

    public void InvalidateSpeedTest() => _speedLoaded = DateTimeOffset.MinValue;

    public LiveAssessments Compute()
    {
        var s = settings.Current;
        var snap = engine.Snapshot;
        string win = ((int)Window.TotalSeconds).ToString(CultureInfo.InvariantCulture) + " s";
        var g = engine.GatewayStats(Window);
        var t = engine.TargetStats(Window);
        var gLast = engine.GatewayProbes.Snapshot().LastOrDefault()?.Time;
        var tLast = engine.TargetProbes.Snapshot().LastOrDefault()?.Time;
        bool live = s.LiveMonitoringEnabled;

        var gw = MetricClassifier.Rtt(MetricKind.GatewayRtt, g.Sent > 0 ? g : null, Context(MetricSource.LiveProbe, snap.Gateway?.ToString(), win, gLast));
        var tgtCtx = Context(MetricSource.LiveProbe, s.SelectedTarget.Host, win, tLast);
        var tg = MetricClassifier.Rtt(MetricKind.TargetRtt, t.Sent > 0 ? t : null, tgtCtx);
        var loss = MetricClassifier.Loss(t.Sent > 0 ? t : null, tgtCtx);
        var jit = MetricClassifier.Jitter(t.Sent > 0 ? t : null, tgtCtx);

        var scan = LastScan;
        var dns = scan?.Dns is { } d && !scan.IsSimulated
            ? MetricClassifier.Dns(d, Context(MetricSource.ScanProbe, d.HostName, "1", scan.Started, TimeSpan.FromHours(1)))
            : new MetricAssessment { Kind = MetricKind.DnsLookup, Level = QualityLevel.NotMeasured, Profile = s.Profile, ReasonKey = "Q.Reason.DnsNotYet", Unit = "ms" };

        var link = MetricClassifier.LinkSpeed(snap.ActiveAdapter?.LinkSpeedBps ?? 0, Context(MetricSource.OsReported, snap.ActiveAdapter?.Name, "", snap.Timestamp, TimeSpan.FromMinutes(5)));
        var rate = engine.LatestRate;
        var usage = MetricClassifier.Usage(rate?.DownBitsPerSec, rate?.UpBitsPerSec, Context(MetricSource.OsCounters, snap.ActiveAdapter?.Name, "1 s", rate?.Time));

        if (DateTimeOffset.Now - _speedLoaded > TimeSpan.FromMinutes(1))
        {
            try { _speed = history.GetSpeedTests(1).FirstOrDefault(); } catch { _speed = null; }
            _speedLoaded = DateTimeOffset.Now;
        }
        var src = _speed?.Source == SpeedTestSource.ManualImport ? MetricSource.Imported : MetricSource.MeasuredTest;
        var sd = MetricClassifier.SpeedTest(MetricKind.SpeedTestDown, _speed?.DownMbps, Context(src, _speed?.Note, "", _speed?.Time));
        var su = MetricClassifier.SpeedTest(MetricKind.SpeedTestUp, _speed?.UpMbps, Context(src, _speed?.Note, "", _speed?.Time));

        // Live monitoring paused: say so rather than presenting old numbers as current.
        if (!live)
        {
            gw = gw with { Level = gw.IsGraded ? gw.Level : QualityLevel.NotMeasured, ReasonKey = gw.IsGraded ? gw.ReasonKey : "Q.Reason.Paused" };
            if (!tg.IsGraded) tg = tg with { ReasonKey = "Q.Reason.Paused" };
        }

        var summary = HealthSummaryBuilder.Build(snap.ActiveAdapter is not null, gw, tg, loss, jit, scan?.Dns is null ? null : dns, s.SelectedTarget.DisplayName);
        return new LiveAssessments(gw, tg, loss, jit, dns, link, usage, sd, su, summary, s.SelectedTarget.DisplayName);
    }
}
