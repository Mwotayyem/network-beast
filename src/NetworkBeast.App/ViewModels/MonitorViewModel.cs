using System.Collections.ObjectModel;
using System.Globalization;
using System.Net;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NetworkBeast.App.Controls;
using NetworkBeast.App.Services;
using NetworkBeast.Core.Abstractions;
using NetworkBeast.Core.Diagnostics;
using NetworkBeast.Core.History;
using NetworkBeast.Core.Localization;
using NetworkBeast.Core.Models;
using NetworkBeast.Core.Monitoring;
using static NetworkBeast.App.Localization.Strings;

namespace NetworkBeast.App.ViewModels;

public sealed record StatsRow(string Series, string Samples, string Loss, string Min, string Median, string Avg, string P95, string Max, string Jitter, string Verdict = "", System.Windows.Media.Brush? VerdictBrush = null, string VerdictWhy = "");

public sealed record HopRow(string Ttl, string Address, string Rtt, string Status);

/// <summary>Pro view: live charts, stats table with sample counts, traceroute, bounded speed test, manual import.</summary>
public sealed partial class MonitorViewModel : ViewModelBase
{
    private readonly MonitoringEngine _engine;
    private readonly SettingsService _settings;
    private readonly IHistoryStore _history;
    private readonly LoadedLatencyTest _loadedTest;
    private readonly IDnsProbe _dns;
    private readonly DialogService _dialogs;
    private readonly ToastService _toasts;
    private readonly IAppLog _log;
    private readonly LiveMetrics _metrics;
    private CancellationTokenSource? _speedCts;

    public MonitorViewModel(MonitoringEngine engine, SettingsService settings, IHistoryStore history, LoadedLatencyTest loadedTest, IDnsProbe dns,
        DialogService dialogs, ToastService toasts, NetworkMapViewModel map, IAppLog log, LiveMetrics metrics)
    {
        _metrics = metrics;
        _engine = engine; _settings = settings; _history = history; _loadedTest = loadedTest; _dns = dns; _dialogs = dialogs; _toasts = toasts; _log = log;
        Map = map;
        Windows = BuildWindows();
        _selectedWindow = Windows[0];
        map.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(NetworkMapViewModel.Hops)) RefreshHops(); };
        RefreshSpeedSection();
    }

    public NetworkMapViewModel Map { get; }
    public ObservableCollection<StatsRow> Stats { get; } = [];
    public ObservableCollection<HopRow> HopRows { get; } = [];
    [ObservableProperty] private List<Choice<int>> _windows;
    [ObservableProperty] private Choice<int> _selectedWindow;
    [ObservableProperty] private ChartData _rttChart = ChartData.Empty;
    [ObservableProperty] private ChartData _rateChart = ChartData.Empty;
    [ObservableProperty] private string _quality = "";
    [ObservableProperty] private bool _isPaused;
    [ObservableProperty] private string _pausedText = "";
    [ObservableProperty] private bool _speedRunning;
    [ObservableProperty] private string _speedStatus = "";
    [ObservableProperty] private string _speedResult = "";
    [ObservableProperty] private string _speedFinding = "";
    [ObservableProperty] private bool _speedConfigured;
    [ObservableProperty] private string _speedConfigText = "";
    [ObservableProperty] private string _importDown = "";
    [ObservableProperty] private string _importUp = "";
    [ObservableProperty] private string _importSource = "";
    [ObservableProperty] private string _importStatus = "";
    [ObservableProperty] private bool _heavyAllowed = true;

    private static List<Choice<int>> BuildWindows() =>
    [
        new(1, LF("Monitor.WindowMinutes", "1")),
        new(5, LF("Monitor.WindowMinutes", "5")),
        new(15, LF("Monitor.WindowMinutes", "15")),
    ];

    public void Tick(bool visible)
    {
        IsPaused = !_settings.Current.LiveMonitoringEnabled;
        PausedText = IsPaused ? L("Monitor.PausedNote") : "";
        HeavyAllowed = _engine.HeavyTestsAllowed;
        if (!visible) return;
        var window = TimeSpan.FromMinutes(SelectedWindow?.Value ?? 1);
        var from = DateTimeOffset.Now - window;
        var gw = _engine.GatewayProbes.Snapshot().Where(p => p.Time >= from).ToList();
        var tg = _engine.TargetProbes.Snapshot().Where(p => p.Time >= from).ToList();
        var rates = _engine.Rates.Snapshot().Where(r => r.Time >= from).ToList();

        var gwLabel = L("Monitor.Series.Gateway");
        var tLabel = LF("Monitor.Series.Target", _settings.Current.SelectedTarget.DisplayName);
        RttChart = new ChartData(
        [
            new ChartSeries(gwLabel, "Accent2", gw.Select(p => p.RttMs ?? double.NaN).ToArray(), MarkGaps: true),
            new ChartSeries(tLabel, "Accent", tg.Select(p => p.RttMs ?? double.NaN).ToArray(), MarkGaps: true),
        ], v => v.ToString("0.#", CultureInfo.InvariantCulture) + " ms", LF("Monitor.XCaption", (SelectedWindow?.Value ?? 1).ToString(CultureInfo.InvariantCulture)), 10);
        RateChart = new ChartData(
        [
            new ChartSeries(L("Map.Legend.Down"), "Flow.Down", rates.Select(r => r.DownBitsPerSec).ToArray()),
            new ChartSeries(L("Map.Legend.Up"), "Flow.Up", rates.Select(r => r.UpBitsPerSec).ToArray()),
        ], v => Localizer.Bitrate(v), LF("Monitor.XCaption", (SelectedWindow?.Value ?? 1).ToString(CultureInfo.InvariantCulture)), 100_000);

        Stats.Clear();
        string win = LF("Monitor.WindowMinutes", (SelectedWindow?.Value ?? 1).ToString(CultureInfo.InvariantCulture));
        var gs = RttStatistics.Compute(gw);
        var ts = RttStatistics.Compute(tg);
        Stats.Add(WithVerdict(Row(gwLabel, gs), Core.Metrics.MetricClassifier.Rtt(Core.Metrics.MetricKind.GatewayRtt, gs, _metrics.Context(Core.Metrics.MetricSource.LiveProbe, _engine.Snapshot.Gateway?.ToString(), win, gw.LastOrDefault()?.Time, TimeSpan.FromMinutes(20)))));
        var tctx = _metrics.Context(Core.Metrics.MetricSource.LiveProbe, _settings.Current.SelectedTarget.Host, win, tg.LastOrDefault()?.Time, TimeSpan.FromMinutes(20));
        var tr = Core.Metrics.MetricClassifier.Rtt(Core.Metrics.MetricKind.TargetRtt, ts, tctx);
        var tl = Core.Metrics.MetricClassifier.Loss(ts, tctx);
        var tj = Core.Metrics.MetricClassifier.Jitter(ts, tctx);
        var worst = new[] { tr, tl, tj }.Where(a => a.IsGraded).OrderByDescending(a => a.Level).FirstOrDefault() ?? tr;
        Stats.Add(WithVerdict(Row(tLabel, ts), worst));
        Quality = LF("Monitor.Quality", (_engine.EffectivePingIntervalMs / 1000).ToString(CultureInfo.InvariantCulture),
            (_engine.EffectiveThroughputIntervalMs / 1000.0).ToString("0.#", CultureInfo.InvariantCulture),
            rates.Count.ToString(CultureInfo.InvariantCulture), _settings.Current.ProbeTimeoutMs.ToString(CultureInfo.InvariantCulture));
    }

    private static StatsRow Row(string label, RttStats s) => new(label, s.Sent.ToString(CultureInfo.InvariantCulture),
        s.Sent == 0 ? "—" : s.LossPercent.ToString("0.#", CultureInfo.InvariantCulture) + "%",
        Localizer.Ms(s.MinMs), Localizer.Ms(s.MedianMs), Localizer.Ms(s.AvgMs), Localizer.Ms(s.P95Ms), Localizer.Ms(s.MaxMs), Localizer.Ms(s.JitterProxyMs));

    private static StatsRow WithVerdict(StatsRow r, Core.Metrics.MetricAssessment a)
    {
        var vm = new MetricViewModel().Update(a);
        return r with { Verdict = vm.VerdictText, VerdictBrush = vm.VerdictBrush, VerdictWhy = $"{vm.Title}: {vm.OneLiner}" };
    }

    [RelayCommand]
    private void TogglePause() => _settings.Update(s => s.LiveMonitoringEnabled = !s.LiveMonitoringEnabled);

    private void RefreshHops()
    {
        HopRows.Clear();
        foreach (var h in Map.Hops)
            HopRows.Add(new HopRow(h.Ttl.ToString(CultureInfo.InvariantCulture), h.Address?.ToString() ?? "*", Localizer.Ms(h.RttMs),
                h.Responded ? Localizer.Enum(h.Status) : L("Trace.NoReply")));
    }

    public void RefreshSpeedSection()
    {
        var url = _settings.Current.SpeedTestUrl;
        SpeedConfigured = Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps);
        SpeedConfigText = SpeedConfigured
            ? LF("Speed.Configured", u!.Host, _settings.Current.SpeedTestMaxMegabytes.ToString(CultureInfo.InvariantCulture), _settings.Current.SpeedTestMaxSeconds.ToString(CultureInfo.InvariantCulture))
            : L("Speed.NotConfigured");
    }

    [RelayCommand]
    private async Task RunSpeedTestAsync()
    {
        if (SpeedRunning) { _speedCts?.Cancel(); return; }
        if (!_engine.HeavyTestsAllowed) { SpeedStatus = L("Speed.BlockedGaming"); return; }
        var s = _settings.Current;
        if (!Uri.TryCreate(s.SpeedTestUrl, UriKind.Absolute, out var url)) { SpeedStatus = L("Speed.NotConfigured"); return; }
        bool ok = await _dialogs.ConfirmAsync(L("Speed.ConfirmTitle"), L("Speed.ConfirmBody"), L("Speed.Start"), false,
        [
            new DetailRow(L("Speed.Url"), url.ToString()),
            new DetailRow(L("Speed.MaxData"), $"{s.SpeedTestMaxMegabytes} MB"),
            new DetailRow(L("Speed.MaxTime"), $"{s.SpeedTestMaxSeconds} s"),
        ]);
        if (!ok) return;

        _speedCts = new CancellationTokenSource();
        using var protection = new GamingWorkLease(_engine, _speedCts.Token);
        SpeedRunning = true;
        SpeedResult = ""; SpeedFinding = "";
        SpeedStatus = L("Speed.Running");
        try
        {
            protection.Token.ThrowIfCancellationRequested();
            IPAddress? rttTarget = _engine.Snapshot.Gateway;
            if (IPAddress.TryParse(s.SelectedTarget.Host, out var t)) rttTarget = t;
            var progress = new Progress<double>(m => SpeedStatus = LF("Speed.Progress", m.ToString("0.0", CultureInfo.InvariantCulture)));
            var outcome = await _loadedTest.RunAsync(url, s.SpeedTestMaxMegabytes * 1024L * 1024L, TimeSpan.FromSeconds(s.SpeedTestMaxSeconds), rttTarget, progress, protection.Token);
            protection.Token.ThrowIfCancellationRequested();
            var r = outcome.Result;
            _history.AddSpeedTest(r);
            _history.AddEvent(new NetworkEvent(DateTimeOffset.Now, NetworkEventKinds.SpeedTest, "Ev.SpeedTest", [$"{Localizer.Number(r.DownMbps)} Mbps"]));
            SpeedResult = LF("Speed.Result", Localizer.Number(r.DownMbps), Localizer.Bytes(r.BytesTransferred), r.DurationSeconds.ToString("0.0", CultureInfo.InvariantCulture),
                Localizer.Ms(outcome.Idle.MedianMs), Localizer.Ms(outcome.Loaded.MedianMs));
            SpeedFinding = outcome.Finding is { } f ? LF(f.TitleKey) + " — " + LF(f.EvidenceKey, f.EvidenceArgs) + " " + L(f.CaveatKey) : L("Speed.NoBloat");
            SpeedStatus = L("Speed.Done");
            SpeedTestRecorded?.Invoke();
        }
        catch (OperationCanceledException) { SpeedStatus = L(_engine.IsGaming ? "Protection.Gaming" : "Speed.Cancelled"); }
        catch (Exception ex) { _log.Error("Speed test failed", ex); SpeedStatus = LF("Speed.Failed", ex.GetType().Name); }
        finally { SpeedRunning = false; _speedCts?.Dispose(); _speedCts = null; }
    }

    public event Action? SpeedTestRecorded;
    public void CancelWork() => _speedCts?.Cancel();

    [RelayCommand]
    private void ImportSpeed()
    {
        double? Parse(string s) => double.TryParse(s.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v > 0 && v < 100_000 ? v : null;
        var down = Parse(ImportDown);
        var up = Parse(ImportUp);
        if (down is null && up is null) { ImportStatus = L("Import.Invalid"); return; }
        var r = new SpeedTestResult
        {
            Time = DateTimeOffset.Now, Source = SpeedTestSource.ManualImport, DownMbps = down, UpMbps = up,
            Note = string.IsNullOrWhiteSpace(ImportSource) ? L("Import.DefaultSource") : ImportSource.Trim(),
        };
        try
        {
            _history.AddSpeedTest(r);
            ImportStatus = L("Import.Saved");
            ImportDown = ImportUp = ImportSource = "";
            SpeedTestRecorded?.Invoke();
        }
        catch (Exception ex) { _log.Error("Import failed", ex); ImportStatus = L("Import.Failed"); }
    }

    protected override void OnLanguageChanged()
    {
        var sel = SelectedWindow?.Value ?? 1;
        Windows = BuildWindows();
        SelectedWindow = Windows.First(w => w.Value == sel);
        RefreshHops();
        RefreshSpeedSection();
        Tick(true);
    }
}
