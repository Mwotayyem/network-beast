using NetworkBeast.Core.Models;

namespace NetworkBeast.Core.History;

public enum LatencySeriesKind
{
    Gateway,
    Target,
}

/// <summary>One-minute aggregate of live latency probes. Raw probes are not persisted (bounded disk use).</summary>
public sealed record LatencyAggregate(
    DateTimeOffset MinuteStart,
    LatencySeriesKind Kind,
    string TargetLabel,
    int Sent,
    int Received,
    double? MinMs,
    double? AvgMs,
    double? P95Ms,
    double? MaxMs,
    double? JitterMs,
    bool IsSimulated = false)
{
    public double LossPercent => Sent == 0 ? 0 : 100.0 * (Sent - Received) / Sent;
}

public sealed record ThroughputAggregate(
    DateTimeOffset MinuteStart,
    string AdapterName,
    double AvgDownBps,
    double MaxDownBps,
    double AvgUpBps,
    double MaxUpBps,
    int Samples,
    bool IsSimulated = false);

public static class NetworkEventKinds
{
    public const string AdapterChanged = "adapter-changed";
    public const string GatewayChanged = "gateway-changed";
    public const string NetworkLost = "network-lost";
    public const string NetworkRestored = "network-restored";
    public const string LinkSpeedChanged = "link-speed-changed";
    public const string GameStarted = "game-started";
    public const string GameEnded = "game-ended";
    public const string AlertLatency = "alert-latency";
    public const string AlertLoss = "alert-loss";
    public const string ScanCompleted = "scan-completed";
    public const string ResumedFromSleep = "resumed";
    public const string SpeedTest = "speed-test";
    public const string CpuBackoff = "cpu-backoff";
    public const string DeviceNew = "device-new";
    public const string DeviceScan = "device-scan";
    public const string FixApplied = "fix";
    public const string AutoHeal = "auto-heal";
}

/// <summary>Timeline event. Detail is a localization key + invariant args.</summary>
public sealed record NetworkEvent(DateTimeOffset Time, string Kind, string DetailKey, string[] Args, bool IsSimulated = false);

public sealed record LatencySpike(double OffsetSeconds, LatencySeriesKind Kind, double RttMs);

public sealed record GameSessionSummary
{
    public required Guid Id { get; init; }
    public required string Game { get; init; }
    public required DateTimeOffset Start { get; init; }
    public DateTimeOffset End { get; init; }
    public string TargetLabel { get; init; } = "";
    public RttStats? Gateway { get; init; }
    public RttStats? Target { get; init; }
    public IReadOnlyList<LatencySpike> Spikes { get; init; } = [];
    public int NetworkEventsDuringSession { get; init; }
    public double MaxDownBps { get; init; }
    public double MaxUpBps { get; init; }
    public bool IsSimulated { get; init; }
    public TimeSpan Duration => End > Start ? End - Start : TimeSpan.Zero;
}

public interface IHistoryStore : IDisposable, Remediation.IFixJournal, Devices.IDeviceStore
{
    void AddLatency(IEnumerable<LatencyAggregate> rows);
    void AddThroughput(IEnumerable<ThroughputAggregate> rows);
    void AddScan(ScanReport report);
    void AddEvent(NetworkEvent e);
    void AddGameSession(GameSessionSummary s);
    void AddSpeedTest(SpeedTestResult r);

    IReadOnlyList<LatencyAggregate> GetLatency(DateTimeOffset from, DateTimeOffset to);
    IReadOnlyList<ThroughputAggregate> GetThroughput(DateTimeOffset from, DateTimeOffset to);
    IReadOnlyList<ScanReport> GetScans(int limit);
    IReadOnlyList<NetworkEvent> GetEvents(DateTimeOffset from, DateTimeOffset to, int limit);
    IReadOnlyList<GameSessionSummary> GetGameSessions(int limit);
    IReadOnlyList<SpeedTestResult> GetSpeedTests(int limit);

    int Purge(DateTimeOffset olderThan);
    void ClearAll();
    string Location { get; }
}

/// <summary>
/// Decorator that guarantees simulated/demo data never reaches persisted history or live reports.
/// </summary>
public sealed class GuardedHistoryStore(IHistoryStore inner, Func<bool> demoModeActive) : IHistoryStore
{
    public int DroppedSimulatedWrites { get; private set; }
    private bool Block(bool isSimulated)
    {
        if (isSimulated || demoModeActive()) { DroppedSimulatedWrites++; return true; }
        return false;
    }

    public void AddLatency(IEnumerable<LatencyAggregate> rows)
    {
        var list = rows.ToList();
        if (demoModeActive()) { DroppedSimulatedWrites += list.Count; return; }
        var real = list.Where(r => !r.IsSimulated).ToList();
        DroppedSimulatedWrites += list.Count - real.Count;
        if (real.Count > 0) inner.AddLatency(real);
    }

    public void AddThroughput(IEnumerable<ThroughputAggregate> rows)
    {
        var list = rows.ToList();
        if (demoModeActive()) { DroppedSimulatedWrites += list.Count; return; }
        var real = list.Where(r => !r.IsSimulated).ToList();
        DroppedSimulatedWrites += list.Count - real.Count;
        if (real.Count > 0) inner.AddThroughput(real);
    }

    public void AddScan(ScanReport report) { if (!Block(report.IsSimulated)) inner.AddScan(report); }
    public void AddEvent(NetworkEvent e) { if (!Block(e.IsSimulated)) inner.AddEvent(e); }
    public void AddGameSession(GameSessionSummary s) { if (!Block(s.IsSimulated)) inner.AddGameSession(s); }
    public void AddSpeedTest(SpeedTestResult r) { if (!Block(false)) inner.AddSpeedTest(r); }

    public IReadOnlyList<LatencyAggregate> GetLatency(DateTimeOffset from, DateTimeOffset to) => inner.GetLatency(from, to);
    public IReadOnlyList<ThroughputAggregate> GetThroughput(DateTimeOffset from, DateTimeOffset to) => inner.GetThroughput(from, to);
    public IReadOnlyList<ScanReport> GetScans(int limit) => inner.GetScans(limit);
    public IReadOnlyList<NetworkEvent> GetEvents(DateTimeOffset from, DateTimeOffset to, int limit) => inner.GetEvents(from, to, limit);
    public IReadOnlyList<GameSessionSummary> GetGameSessions(int limit) => inner.GetGameSessions(limit);
    public IReadOnlyList<SpeedTestResult> GetSpeedTests(int limit) => inner.GetSpeedTests(limit);
    public int Purge(DateTimeOffset olderThan) => inner.Purge(olderThan);
    public void ClearAll() => inner.ClearAll();
    public string Location => inner.Location;
    public void Dispose() => inner.Dispose();

    public void AddFixAttempt(Remediation.FixAttempt attempt) { if (!Block(false)) inner.AddFixAttempt(attempt); }
    public IReadOnlyList<Remediation.FixAttempt> GetFixAttempts(int limit) => inner.GetFixAttempts(limit);
    public IReadOnlyList<Devices.DeviceRecord> LoadDevices() => demoModeActive() ? [] : inner.LoadDevices();
    public void SaveDevices(IReadOnlyList<Devices.DeviceRecord> devices) { if (!Block(false)) inner.SaveDevices(devices); }
    public void ClearDevices() => inner.ClearDevices();
}

/// <summary>In-memory store, used for tests and as a fallback if the database cannot be opened.</summary>
public sealed class InMemoryHistoryStore : IHistoryStore
{
    private readonly object _g = new();
    private readonly List<LatencyAggregate> _lat = [];
    private readonly List<ThroughputAggregate> _tp = [];
    private readonly List<ScanReport> _scans = [];
    private readonly List<NetworkEvent> _events = [];
    private readonly List<GameSessionSummary> _games = [];
    private readonly List<SpeedTestResult> _speed = [];

    public string Location => "memory";
    public void AddLatency(IEnumerable<LatencyAggregate> rows) { lock (_g) _lat.AddRange(rows); }
    public void AddThroughput(IEnumerable<ThroughputAggregate> rows) { lock (_g) _tp.AddRange(rows); }
    public void AddScan(ScanReport report) { lock (_g) _scans.Add(report); }
    public void AddEvent(NetworkEvent e) { lock (_g) _events.Add(e); }
    public void AddGameSession(GameSessionSummary s) { lock (_g) _games.Add(s); }
    public void AddSpeedTest(SpeedTestResult r) { lock (_g) _speed.Add(r); }
    public IReadOnlyList<LatencyAggregate> GetLatency(DateTimeOffset from, DateTimeOffset to) { lock (_g) return _lat.Where(x => x.MinuteStart >= from && x.MinuteStart <= to).OrderBy(x => x.MinuteStart).ToList(); }
    public IReadOnlyList<ThroughputAggregate> GetThroughput(DateTimeOffset from, DateTimeOffset to) { lock (_g) return _tp.Where(x => x.MinuteStart >= from && x.MinuteStart <= to).OrderBy(x => x.MinuteStart).ToList(); }
    public IReadOnlyList<ScanReport> GetScans(int limit) { lock (_g) return _scans.OrderByDescending(s => s.Started).Take(limit).ToList(); }
    public IReadOnlyList<NetworkEvent> GetEvents(DateTimeOffset from, DateTimeOffset to, int limit) { lock (_g) return _events.Where(e => e.Time >= from && e.Time <= to).OrderByDescending(e => e.Time).Take(limit).ToList(); }
    public IReadOnlyList<GameSessionSummary> GetGameSessions(int limit) { lock (_g) return _games.OrderByDescending(s => s.Start).Take(limit).ToList(); }
    public IReadOnlyList<SpeedTestResult> GetSpeedTests(int limit) { lock (_g) return _speed.OrderByDescending(s => s.Time).Take(limit).ToList(); }
    public int Purge(DateTimeOffset olderThan)
    {
        lock (_g)
        {
            return _lat.RemoveAll(x => x.MinuteStart < olderThan) + _tp.RemoveAll(x => x.MinuteStart < olderThan)
                 + _scans.RemoveAll(x => x.Started < olderThan) + _events.RemoveAll(x => x.Time < olderThan)
                 + _games.RemoveAll(x => x.Start < olderThan) + _speed.RemoveAll(x => x.Time < olderThan);
        }
    }
    public void ClearAll() { lock (_g) { _lat.Clear(); _tp.Clear(); _scans.Clear(); _events.Clear(); _games.Clear(); _speed.Clear(); _fixes.Clear(); } }
    public void Dispose() { }

    private readonly List<Remediation.FixAttempt> _fixes = [];
    private List<Devices.DeviceRecord> _devices = [];
    public void AddFixAttempt(Remediation.FixAttempt attempt) { lock (_g) _fixes.Add(attempt); }
    public IReadOnlyList<Remediation.FixAttempt> GetFixAttempts(int limit) { lock (_g) return _fixes.OrderByDescending(f => f.Started).Take(limit).ToList(); }
    public IReadOnlyList<Devices.DeviceRecord> LoadDevices() { lock (_g) return [.. _devices]; }
    public void SaveDevices(IReadOnlyList<Devices.DeviceRecord> devices) { lock (_g) _devices = [.. devices]; }
    public void ClearDevices() { lock (_g) _devices.Clear(); }
}
