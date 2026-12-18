using System.Globalization;
using System.Net;
using NetworkBeast.Core.Abstractions;
using NetworkBeast.Core.Diagnostics;
using NetworkBeast.Core.Gaming;
using NetworkBeast.Core.History;
using NetworkBeast.Core.Models;

namespace NetworkBeast.Core.Monitoring;

/// <summary>
/// Background telemetry: adapter snapshot, passive throughput, low-rate latency probes, game detection,
/// app self-cost and minute aggregation to local history. All loops are cancellable and bounded.
/// </summary>
public sealed class MonitoringEngine : IAsyncDisposable
{
    public const int BufferCapacity = 900;
    private static readonly TimeSpan SnapshotFallbackPeriod = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan AlertCooldown = TimeSpan.FromMinutes(10);

    private readonly INetworkInfoProvider _net;
    private readonly IPingClient _ping;
    private readonly IDnsProbe _dns;
    private readonly IProcessQuery _procs;
    private readonly IHistoryStore _history;
    private readonly IClock _clock;
    private readonly Func<AppSettings> _settings;
    private readonly IAppResourceMonitor? _resources;
    private readonly IAppLog _log;

    private readonly ThroughputCalculator _calc;
    private readonly GameModeController _game = new();
    private readonly GameSessionTracker _session = new();
    private readonly SemaphoreSlim _refreshSignal = new(0, 1);
    private readonly object _accGate = new();
    private readonly object _gameGate = new();
    private readonly List<(LatencySeriesKind Kind, string Label, ProbeResult P)> _probeAcc = [];
    private readonly List<(string Adapter, RateSample S)> _rateAcc = [];
    private readonly RingBuffer<double> _cpuWindow = new(6);
    private readonly Dictionary<string, DateTimeOffset> _lastAlert = [];

    private CancellationTokenSource? _cts;
    private Task[] _loops = [];
    private volatile NetworkSnapshot _snapshot;
    private (string Host, IPAddress? Address, DateTimeOffset At)? _targetCache;
    private DateTimeOffset _lastPurge = DateTimeOffset.MinValue;
    private bool _hasSnapshot;

    public MonitoringEngine(INetworkInfoProvider net, IPingClient ping, IDnsProbe dns, IProcessQuery procs, IHistoryStore history,
        IClock clock, Func<AppSettings> settings, IAppResourceMonitor? resources = null, IAppLog? log = null)
    {
        _net = net; _ping = ping; _dns = dns; _procs = procs; _history = history; _clock = clock; _settings = settings;
        _resources = resources; _log = log ?? NullLog.Instance;
        _calc = new ThroughputCalculator(clock);
        _snapshot = NetworkSnapshot.Empty(clock.Now);
    }

    public NetworkSnapshot Snapshot => _snapshot;
    public RingBuffer<RateSample> Rates { get; } = new(BufferCapacity);
    public RingBuffer<ProbeResult> GatewayProbes { get; } = new(BufferCapacity);
    public RingBuffer<ProbeResult> TargetProbes { get; } = new(BufferCapacity);
    public RateSample? LatestRate { get; private set; }
    /// <summary>Time of the newest live sample (probe or counter); used to detect a stalled monitor.</summary>
    public DateTimeOffset? LastLiveSample { get; private set; }
    public bool IsGaming => _game.IsGaming;
    public string? ActiveGame => _game.ActiveGame;
    public bool CpuBackoff { get; private set; }
    public AppResourceSample? LastResource { get; private set; }
    public bool IsSimulated => _net.IsSimulated;
    public string CurrentTargetLabel => _settings().SelectedTarget.DisplayName;
    public DateTimeOffset? GameSessionStart => _session.Active ? _session.Start : null;
    public bool IsRunning => _cts is not null;

    public event Action<NetworkSnapshot>? SnapshotChanged;
    public event Action<bool>? GameModeChanged;
    public event Action<NetworkEvent>? NetworkEventRaised;
    public event Action<NetworkEvent>? AlertRaised;
    public event Action<GameSessionSummary>? GameSessionEnded;

    public int EffectiveThroughputIntervalMs
    {
        get
        {
            var s = _settings();
            int ms = IsGaming ? s.GamingThroughputIntervalMs : s.ThroughputIntervalMs;
            return CpuBackoff ? ms * 2 : ms;
        }
    }

    public int EffectivePingIntervalMs
    {
        get
        {
            var s = _settings();
            int sec = IsGaming ? s.GamingPingIntervalSeconds : s.PingIntervalSeconds;
            return (CpuBackoff ? sec * 2 : sec) * 1000;
        }
    }

    public void Start()
    {
        if (_cts is not null) return;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        RefreshSnapshotNow();
        _loops =
        [
            Loop("snapshot", SnapshotLoop, ct),
            Loop("throughput", ThroughputLoop, ct),
            Loop("latency", LatencyLoop, ct),
            Loop("game", GameLoop, ct),
            Loop("housekeeping", HousekeepingLoop, ct),
        ];
    }

    private Task Loop(string name, Func<CancellationToken, Task> body, CancellationToken ct) => Task.Run(async () =>
    {
        while (!ct.IsCancellationRequested)
        {
            try { await body(ct).ConfigureAwait(false); return; }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                _log.Error($"Monitoring loop '{name}' failed; restarting in 5 s", ex);
                try { await Task.Delay(5000, ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
            }
        }
    }, CancellationToken.None);

    public async Task StopAsync()
    {
        var cts = _cts;
        if (cts is null) return;
        _cts = null;
        cts.Cancel();
        try { await Task.WhenAll(_loops).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch { /* shutdown best effort */ }
        try { FlushAggregates(force: true); } catch (Exception ex) { _log.Error("Final history flush failed", ex); }
        if (_session.Active && _session.End(_clock.Now) is { } summary) SafeHistory(() => _history.AddGameSession(summary));
        cts.Dispose();
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    /// <summary>Stops and restarts all loops (used by the "restart monitoring" repair). Buffers are kept.</summary>
    public async Task RestartAsync()
    {
        await StopAsync().ConfigureAwait(false);
        lock (_calc) _calc.Reset();
        Start();
    }

    /// <summary>Ask for a snapshot refresh (debounced). Called on Windows network change events.</summary>
    public void RequestRefresh()
    {
        try { if (_refreshSignal.CurrentCount == 0) _refreshSignal.Release(); } catch (SemaphoreFullException) { }
    }

    /// <summary>Called after sleep/resume: counters may have reset; rebase.</summary>
    public void NotifyResumed()
    {
        lock (_calc) _calc.Reset();
        Raise(new NetworkEvent(_clock.Now, NetworkEventKinds.ResumedFromSleep, "Ev.Resumed", [], IsSimulated));
        RequestRefresh();
    }

    /// <summary>Settings changed (target/adapter): clear series that would otherwise mix targets.</summary>
    public void OnSettingsChanged(bool targetChanged, bool adapterChanged)
    {
        if (targetChanged) { TargetProbes.Clear(); _targetCache = null; }
        if (adapterChanged) { lock (_calc) _calc.Reset(); Rates.Clear(); GatewayProbes.Clear(); }
        RequestRefresh();
    }

    public void RefreshSnapshotNow()
    {
        var s = _settings();
        NetworkSnapshot snap;
        try { snap = _net.GetSnapshot(s.PreferredAdapterId, s.ManualGateway); }
        catch (Exception ex) { _log.Error("Snapshot failed", ex); return; }
        var prev = _snapshot;
        _snapshot = snap;
        if (_hasSnapshot) DetectChanges(prev, snap);
        _hasSnapshot = true;
        SnapshotChanged?.Invoke(snap);
    }

    private void DetectChanges(NetworkSnapshot prev, NetworkSnapshot cur)
    {
        var pa = prev.ActiveAdapter; var ca = cur.ActiveAdapter;
        if (pa is not null && ca is null)
            Raise(new NetworkEvent(cur.Timestamp, NetworkEventKinds.NetworkLost, "Ev.NetworkLost", [pa.Name], IsSimulated));
        else if (pa is null && ca is not null)
            Raise(new NetworkEvent(cur.Timestamp, NetworkEventKinds.NetworkRestored, "Ev.NetworkRestored", [ca.Name], IsSimulated));
        else if (pa is not null && ca is not null)
        {
            if (pa.Id != ca.Id)
                Raise(new NetworkEvent(cur.Timestamp, NetworkEventKinds.AdapterChanged, "Ev.AdapterChanged", [pa.Name, ca.Name], IsSimulated));
            else if (pa.LinkSpeedBps != ca.LinkSpeedBps && ca.LinkSpeedBps > 0)
                Raise(new NetworkEvent(cur.Timestamp, NetworkEventKinds.LinkSpeedChanged, "Ev.LinkSpeedChanged", [ca.Name, ScanOrchestrator.FormatLink(pa.LinkSpeedBps), ScanOrchestrator.FormatLink(ca.LinkSpeedBps)], IsSimulated));
        }
        if (!Equals(prev.Gateway, cur.Gateway) && prev.Gateway is not null && cur.Gateway is not null)
        {
            Raise(new NetworkEvent(cur.Timestamp, NetworkEventKinds.GatewayChanged, "Ev.GatewayChanged", [prev.Gateway.ToString(), cur.Gateway.ToString()], IsSimulated));
            GatewayProbes.Clear();
        }
    }

    private void Raise(NetworkEvent e)
    {
        SafeHistory(() => _history.AddEvent(e));
        _session.AddNetworkEvent();
        NetworkEventRaised?.Invoke(e);
    }

    private void SafeHistory(Action a)
    {
        try { a(); } catch (Exception ex) { _log.Error("History write failed", ex); }
    }

    private async Task SnapshotLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            bool signalled = await _refreshSignal.WaitAsync(SnapshotFallbackPeriod, ct).ConfigureAwait(false);
            if (signalled)
            {
                // Debounce bursts of NetworkChange notifications.
                await Task.Delay(800, ct).ConfigureAwait(false);
                while (_refreshSignal.CurrentCount > 0) await _refreshSignal.WaitAsync(ct).ConfigureAwait(false);
            }
            RefreshSnapshotNow();
        }
    }

    private async Task ThroughputLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var adapterId = _snapshot.ActiveAdapterId;
            if (adapterId is null)
            {
                lock (_calc) _calc.Reset();
            }
            else
            {
                var counters = _net.ReadCounters(adapterId);
                RateSample? sample = null;
                if (counters is { } c) lock (_calc) sample = _calc.Push(c);
                else lock (_calc) _calc.Reset();
                if (sample is not null)
                {
                    LatestRate = sample;
                    LastLiveSample = sample.Time;
                    Rates.Add(sample);
                    _session.AddRate(sample);
                    var name = _snapshot.ActiveAdapter?.Name ?? adapterId;
                    lock (_accGate) _rateAcc.Add((name, sample));
                }
            }
            await Task.Delay(EffectiveThroughputIntervalMs, ct).ConfigureAwait(false);
        }
    }

    private async Task<IPAddress?> ResolveTargetAsync(DiagnosticTarget t, int timeoutMs, CancellationToken ct)
    {
        if (IPAddress.TryParse(t.Host, out var ip)) return ip;
        if (_targetCache is { } c && c.Host == t.Host && _clock.Now - c.At < TimeSpan.FromMinutes(5) && c.Address is not null) return c.Address;
        var r = await _dns.ResolveAsync(t.Host, Math.Max(1500, timeoutMs * 2), ct).ConfigureAwait(false);
        var addr = r.Success ? r.Addresses.OrderBy(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6).FirstOrDefault() : null;
        _targetCache = (t.Host, addr, _clock.Now);
        return addr;
    }

    private async Task LatencyLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var s = _settings();
            var snap = _snapshot;
            if (s.LiveMonitoringEnabled && snap.ActiveAdapter is not null)
            {
                var target = s.SelectedTarget;
                Task<ProbeResult?> gwTask = snap.Gateway is { } gw ? PingOrNull(gw, s.ProbeTimeoutMs, ct) : Task.FromResult<ProbeResult?>(null);
                var tAddr = await ResolveTargetAsync(target, s.ProbeTimeoutMs, ct).ConfigureAwait(false);
                Task<ProbeResult?> tTask = tAddr is not null ? PingOrNull(tAddr, s.ProbeTimeoutMs, ct) : Task.FromResult<ProbeResult?>(null);
                await Task.WhenAll(gwTask, tTask).ConfigureAwait(false);

                if (gwTask.Result is { Status: not ProbeStatus.Cancelled } g)
                {
                    GatewayProbes.Add(g);
                    LastLiveSample = g.Time;
                    _session.AddProbe(LatencySeriesKind.Gateway, g);
                    lock (_accGate) _probeAcc.Add((LatencySeriesKind.Gateway, snap.Gateway!.ToString(), g));
                }
                if (tTask.Result is { Status: not ProbeStatus.Cancelled } t)
                {
                    TargetProbes.Add(t);
                    LastLiveSample = t.Time;
                    _session.AddProbe(LatencySeriesKind.Target, t);
                    lock (_accGate) _probeAcc.Add((LatencySeriesKind.Target, target.DisplayName, t));
                    CheckAlerts(s);
                }
            }
            await Task.Delay(EffectivePingIntervalMs, ct).ConfigureAwait(false);
        }
    }

    private async Task<ProbeResult?> PingOrNull(IPAddress a, int timeoutMs, CancellationToken ct) => await _ping.PingAsync(a, timeoutMs, ct).ConfigureAwait(false);

    private void CheckAlerts(AppSettings s)
    {
        var recent = TargetProbes.Snapshot().TakeLast(30).ToList();
        if (recent.Count < 15) return;
        var st = RttStatistics.Compute(recent);
        var now = _clock.Now;
        bool Cool(string k) => !_lastAlert.TryGetValue(k, out var last) || now - last > AlertCooldown;
        // Alerts use the same policy as every badge, and only fire on trustworthy (enough samples) Poor/Critical grades.
        var ctx = RuleThresholds.From(s).Context(_snapshot.ActiveAdapter?.Media == AdapterMedia.WiFi, s.SelectedTarget.Host, "30 probes", Metrics.MetricSource.LiveProbe);
        var loss = Metrics.MetricClassifier.Loss(st, ctx);
        var rtt = Metrics.MetricClassifier.Rtt(Metrics.MetricKind.TargetRtt, st, ctx);
        static bool Bad(Metrics.MetricAssessment a) => a.IsTrustworthy && a.Level >= Metrics.QualityLevel.Poor;
        if (Bad(loss) && Cool(NetworkEventKinds.AlertLoss))
        {
            _lastAlert[NetworkEventKinds.AlertLoss] = now;
            var e = new NetworkEvent(now, NetworkEventKinds.AlertLoss, "Ev.AlertLoss", [st.LossPercent.ToString("0.#", CultureInfo.InvariantCulture), s.SelectedTarget.DisplayName], IsSimulated);
            Raise(e); AlertRaised?.Invoke(e);
        }
        if (Bad(rtt) && Cool(NetworkEventKinds.AlertLatency))
        {
            _lastAlert[NetworkEventKinds.AlertLatency] = now;
            var e = new NetworkEvent(now, NetworkEventKinds.AlertLatency, "Ev.AlertLatency", [(st.MedianMs ?? 0).ToString("0.#", CultureInfo.InvariantCulture), s.SelectedTarget.DisplayName], IsSimulated);
            Raise(e); AlertRaised?.Invoke(e);
        }
    }

    private async Task GameLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            PollGameOnce();
            await Task.Delay(5000, ct).ConfigureAwait(false);
        }
    }

    /// <summary>One read-only process poll; public for tests and for an immediate check on settings change.</summary>
    public void PollGameOnce()
    {
        lock (_gameGate) PollGameCore();
    }

    private void PollGameCore()
    {
        var s = _settings();
        IReadOnlySet<string> running;
        try { running = _procs.GetRunningProcessNames(); }
        catch (Exception ex) { _log.Warn("Process query failed: " + ex.GetType().Name); return; }
        var transition = _game.Update(running, s.GameProcessNames, s.GamingMode);
        if (transition == GameModeTransition.Entered)
        {
            var game = _game.ActiveGame ?? "manual";
            Raise(new NetworkEvent(_clock.Now, NetworkEventKinds.GameStarted, "Ev.GameStarted", [game], IsSimulated));
            _session.Begin(game, _clock.Now, s.SelectedTarget.DisplayName, IsSimulated); // after Raise: its own start event is not counted
            GameModeChanged?.Invoke(true);
        }
        else if (transition == GameModeTransition.Exited)
        {
            var summary = _session.End(_clock.Now);
            Raise(new NetworkEvent(_clock.Now, NetworkEventKinds.GameEnded, "Ev.GameEnded", [summary?.Game ?? "?"], IsSimulated));
            if (summary is not null)
            {
                SafeHistory(() => _history.AddGameSession(summary));
                GameSessionEnded?.Invoke(summary);
            }
            GameModeChanged?.Invoke(false);
        }
    }

    private async Task HousekeepingLoop(CancellationToken ct)
    {
        int tick = 0;
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(5000, ct).ConfigureAwait(false);
            tick++;
            SampleResources();
            if (tick % 12 == 0) FlushAggregates(force: false);
            if (_clock.Now - _lastPurge > TimeSpan.FromHours(6))
            {
                _lastPurge = _clock.Now;
                SafeHistory(() => _history.Purge(_clock.Now.AddDays(-_settings().RetentionDays)));
            }
        }
    }

    private void SampleResources()
    {
        if (_resources is null) return;
        try
        {
            var r = _resources.Sample();
            LastResource = r;
            _cpuWindow.Add(r.CpuPercent);
            var w = _cpuWindow.Snapshot();
            if (w.Length < 3) return;
            double avg = w.Average();
            double limit = _settings().CpuBackoffPercent;
            if (!CpuBackoff && avg > limit)
            {
                CpuBackoff = true;
                Raise(new NetworkEvent(_clock.Now, NetworkEventKinds.CpuBackoff, "Ev.CpuBackoffOn", [avg.ToString("0.0", CultureInfo.InvariantCulture)], IsSimulated));
            }
            else if (CpuBackoff && avg < limit * 0.6) CpuBackoff = false;
        }
        catch (Exception ex) { _log.Warn("Resource sample failed: " + ex.GetType().Name); }
    }

    /// <summary>Writes one-minute aggregates for completed minutes (or everything when forced).</summary>
    public void FlushAggregates(bool force)
    {
        var nowMinute = MinuteStart(_clock.Now);
        List<(LatencySeriesKind Kind, string Label, ProbeResult P)> probes;
        List<(string Adapter, RateSample S)> rates;
        lock (_accGate)
        {
            probes = _probeAcc.Where(x => force || MinuteStart(x.P.Time) < nowMinute).ToList();
            rates = _rateAcc.Where(x => force || MinuteStart(x.S.Time) < nowMinute).ToList();
            _probeAcc.RemoveAll(x => force || MinuteStart(x.P.Time) < nowMinute);
            _rateAcc.RemoveAll(x => force || MinuteStart(x.S.Time) < nowMinute);
        }
        var lat = probes.GroupBy(x => (Minute: MinuteStart(x.P.Time), x.Kind, x.Label)).Select(g =>
        {
            var st = RttStatistics.Compute(g.Select(x => x.P));
            return new LatencyAggregate(g.Key.Minute, g.Key.Kind, g.Key.Label, st.Sent, st.Received, st.MinMs, st.AvgMs, st.P95Ms, st.MaxMs, st.JitterProxyMs, IsSimulated);
        }).ToList();
        var tp = rates.GroupBy(x => (Minute: MinuteStart(x.S.Time), x.Adapter)).Select(g =>
            new ThroughputAggregate(g.Key.Minute, g.Key.Adapter, g.Average(x => x.S.DownBitsPerSec), g.Max(x => x.S.DownBitsPerSec),
                g.Average(x => x.S.UpBitsPerSec), g.Max(x => x.S.UpBitsPerSec), g.Count(), IsSimulated)).ToList();
        if (lat.Count > 0) SafeHistory(() => _history.AddLatency(lat));
        if (tp.Count > 0) SafeHistory(() => _history.AddThroughput(tp));
    }

    public static DateTimeOffset MinuteStart(DateTimeOffset t) => new(t.Year, t.Month, t.Day, t.Hour, t.Minute, 0, t.Offset);

    public RttStats GatewayStats(TimeSpan window) => Window(GatewayProbes, window);
    public RttStats TargetStats(TimeSpan window) => Window(TargetProbes, window);

    private RttStats Window(RingBuffer<ProbeResult> buf, TimeSpan window)
    {
        var from = _clock.Now - window;
        return RttStatistics.Compute(buf.Snapshot().Where(p => p.Time >= from));
    }

    public bool HeavyTestsAllowed => !IsGaming;
}
