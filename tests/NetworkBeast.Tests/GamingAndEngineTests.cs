using NetworkBeast.Core.Gaming;
using NetworkBeast.Core.History;
using NetworkBeast.Core.Models;
using NetworkBeast.Core.Monitoring;

namespace NetworkBeast.Tests;

public class GameModeTests
{
    private static readonly string[] Games = ["cs2", "testgame"];

    [Fact]
    public void Enters_on_detection_and_exits_after_hysteresis()
    {
        var c = new GameModeController();
        var running = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "explorer", "CS2" };
        Assert.Equal(GameModeTransition.Entered, c.Update(running, Games, GamingModePreference.Automatic));
        Assert.Equal("cs2", c.ActiveGame);
        running.Remove("CS2");
        Assert.Equal(GameModeTransition.None, c.Update(running, Games, GamingModePreference.Automatic)); // first miss
        Assert.True(c.IsGaming);
        Assert.Equal(GameModeTransition.Exited, c.Update(running, Games, GamingModePreference.Automatic));
        Assert.False(c.IsGaming);
    }

    [Fact]
    public void Always_on_and_off_preferences()
    {
        var c = new GameModeController();
        var none = new HashSet<string>();
        Assert.Equal(GameModeTransition.Entered, c.Update(none, Games, GamingModePreference.AlwaysOn));
        Assert.Equal(GameModeTransition.Exited, c.Update(new HashSet<string> { "cs2" }, Games, GamingModePreference.Off));
        Assert.Equal(GameModeTransition.None, c.Update(new HashSet<string> { "cs2" }, Games, GamingModePreference.Off));
    }

    [Fact]
    public void Session_tracker_detects_spikes_relative_to_median()
    {
        var tracker = new GameSessionTracker();
        var start = DateTimeOffset.Now;
        tracker.Begin("cs2", start, "Test target", false);
        for (int i = 0; i < 12; i++)
            tracker.AddProbe(LatencySeriesKind.Target, new ProbeResult(start.AddSeconds(i * 5), "t", ProbeMethod.Icmp, ProbeStatus.Success, 20));
        tracker.AddProbe(LatencySeriesKind.Target, new ProbeResult(start.AddSeconds(70), "t", ProbeMethod.Icmp, ProbeStatus.Success, 95));
        tracker.AddProbe(LatencySeriesKind.Target, new ProbeResult(start.AddSeconds(75), "t", ProbeMethod.Icmp, ProbeStatus.Success, 25)); // not a spike
        var s = tracker.End(start.AddMinutes(2))!;
        var spike = Assert.Single(s.Spikes);
        Assert.Equal(95, spike.RttMs);
        Assert.Equal(70, spike.OffsetSeconds);
        Assert.Equal(TimeSpan.FromMinutes(2), s.Duration);
        Assert.False(tracker.Active);
    }
}

public class MonitoringEngineTests
{
    [Fact]
    public void Protected_work_detects_a_game_before_start_and_never_resumes()
    {
        var (engine, _, procs, _, _, _) = Make();
        procs.Running.Add("cs2");
        using var work = new GamingWorkLease(engine, CancellationToken.None);
        Assert.True(work.Token.IsCancellationRequested);
        procs.Running.Clear();
        engine.PollGameOnce(); engine.PollGameOnce();
        Assert.False(engine.IsGaming);
        Assert.True(work.Token.IsCancellationRequested);
    }

    [Fact]
    public void Protected_work_cancels_on_game_entry_and_respects_manual_cancellation()
    {
        var (engine, _, procs, _, _, _) = Make();
        using var cts = new CancellationTokenSource();
        using var work = new GamingWorkLease(engine, cts.Token);
        Assert.False(work.Token.IsCancellationRequested);
        procs.Running.Add("cs2"); engine.PollGameOnce();
        Assert.True(work.Token.IsCancellationRequested);
        procs.Running.Clear(); engine.PollGameOnce(); engine.PollGameOnce();
        using var next = new GamingWorkLease(engine, cts.Token);
        cts.Cancel();
        Assert.True(next.Token.IsCancellationRequested);
    }

    private static (MonitoringEngine Engine, FakeNetwork Net, FakeProcesses Procs, InMemoryHistoryStore Store, FakeClock Clock, AppSettings Settings) Make()
    {
        var clock = new FakeClock();
        var net = FakeNetwork.Connected();
        var procs = new FakeProcesses();
        var store = new InMemoryHistoryStore();
        var settings = new AppSettings();
        var engine = new MonitoringEngine(net, new ScriptedPing(clock), new FakeDns(), procs, store, clock, () => settings);
        return (engine, net, procs, store, clock, settings);
    }

    [Fact]
    public void Game_start_and_stop_switch_modes_and_record_session()
    {
        var (engine, _, procs, store, clock, settings) = Make();
        bool? lastMode = null;
        engine.GameModeChanged += m => lastMode = m;
        int normalInterval = engine.EffectivePingIntervalMs;

        procs.Running.Add("cs2");
        engine.PollGameOnce();
        Assert.True(engine.IsGaming);
        Assert.True(lastMode);
        Assert.False(engine.HeavyTestsAllowed);
        Assert.True(engine.EffectivePingIntervalMs > normalInterval);

        procs.Running.Clear();
        clock.Advance(TimeSpan.FromMinutes(10));
        engine.PollGameOnce();
        engine.PollGameOnce();
        Assert.False(engine.IsGaming);
        Assert.False(lastMode);
        Assert.Equal(normalInterval, engine.EffectivePingIntervalMs);
        Assert.Single(store.GetGameSessions(10));
        var kinds = store.GetEvents(DateTimeOffset.MinValue, DateTimeOffset.MaxValue, 10).Select(e => e.Kind).ToList();
        Assert.Contains(NetworkEventKinds.GameStarted, kinds);
        Assert.Contains(NetworkEventKinds.GameEnded, kinds);
        _ = settings;
    }

    [Fact]
    public void Adapter_switch_raises_event_but_first_snapshot_does_not()
    {
        var (engine, net, _, store, _, _) = Make();
        engine.RefreshSnapshotNow();
        Assert.Empty(store.GetEvents(DateTimeOffset.MinValue, DateTimeOffset.MaxValue, 10));

        var other = Sample.Adapter(id: "wifi-2", name: "Test Wi-Fi", media: AdapterMedia.WiFi, gateway: Sample.Gateway);
        net.SnapshotFactory = () => new NetworkSnapshot { Adapters = [other], ActiveAdapterId = other.Id, Gateway = Sample.Gateway, Timestamp = DateTimeOffset.Now };
        engine.RefreshSnapshotNow();
        var e = Assert.Single(store.GetEvents(DateTimeOffset.MinValue, DateTimeOffset.MaxValue, 10));
        Assert.Equal(NetworkEventKinds.AdapterChanged, e.Kind);

        net.SnapshotFactory = () => new NetworkSnapshot { Adapters = [], Timestamp = DateTimeOffset.Now };
        engine.RefreshSnapshotNow();
        Assert.Contains(store.GetEvents(DateTimeOffset.MinValue, DateTimeOffset.MaxValue, 10), x => x.Kind == NetworkEventKinds.NetworkLost);
    }

    [Fact]
    public async Task Start_and_stop_are_clean_and_flush_history()
    {
        var (engine, net, _, store, _, _) = Make();
        long rx = 0;
        net.Counters = id => new AdapterCounters(id, rx += 125_000, rx / 4, 1_000_000_000, System.Diagnostics.Stopwatch.GetTimestamp());
        engine.Start();
        await Task.Delay(1500);
        await engine.StopAsync();
        Assert.False(engine.IsRunning);
        Assert.True(engine.TargetProbes.Count > 0);
        Assert.NotEmpty(store.GetLatency(DateTimeOffset.MinValue, DateTimeOffset.MaxValue));
    }

    [Fact]
    public void Minute_aggregation_writes_completed_minutes_only()
    {
        var clock = new FakeClock();
        var store = new InMemoryHistoryStore();
        var settings = new AppSettings();
        var ping = new ScriptedPing(clock);
        var engine = new MonitoringEngine(FakeNetwork.Connected(), ping, new FakeDns(), new FakeProcesses(), store, clock, () => settings);
        engine.FlushAggregates(force: false);
        Assert.Empty(store.GetLatency(DateTimeOffset.MinValue, DateTimeOffset.MaxValue));
        Assert.Equal(new DateTimeOffset(2026, 1, 15, 10, 0, 0, TimeSpan.FromHours(3)), MonitoringEngine.MinuteStart(clock.Now.AddSeconds(42)));
    }
}
