using NetworkBeast.Core.Diagnostics;
using NetworkBeast.Core.History;
using NetworkBeast.Core.Models;

namespace NetworkBeast.Core.Gaming;

public enum GameModeTransition
{
    None,
    Entered,
    Exited,
}

/// <summary>
/// Decides Gaming Mode from a read-only list of running process names. Uses a small hysteresis on exit
/// so a brief process restart does not flap the mode. Never touches the game process.
/// </summary>
public sealed class GameModeController
{
    public const int ExitConfirmations = 2;
    private int _missingCount;

    public bool IsGaming { get; private set; }
    public string? ActiveGame { get; private set; }
    public bool ForcedOn { get; private set; }

    public GameModeTransition Update(IReadOnlySet<string> runningProcessNames, IReadOnlyList<string> configuredGames, GamingModePreference pref)
    {
        string? detected = configuredGames.FirstOrDefault(g => runningProcessNames.Contains(g));

        bool shouldBeGaming;
        switch (pref)
        {
            case GamingModePreference.Off:
                shouldBeGaming = false; _missingCount = ExitConfirmations; ForcedOn = false;
                break;
            case GamingModePreference.AlwaysOn:
                shouldBeGaming = true; ForcedOn = true;
                break;
            default:
                ForcedOn = false;
                if (detected is not null) { _missingCount = 0; shouldBeGaming = true; }
                else if (IsGaming && ++_missingCount < ExitConfirmations) shouldBeGaming = true;
                else shouldBeGaming = false;
                break;
        }

        var prevGame = ActiveGame;
        ActiveGame = shouldBeGaming ? detected ?? (pref == GamingModePreference.AlwaysOn ? null : prevGame) : null;

        if (shouldBeGaming && !IsGaming) { IsGaming = true; return GameModeTransition.Entered; }
        if (!shouldBeGaming && IsGaming) { IsGaming = false; return GameModeTransition.Exited; }
        return GameModeTransition.None;
    }
}

/// <summary>Accumulates light-weight telemetry during a game session and produces a summary.</summary>
public sealed class GameSessionTracker
{
    public const int MaxProbesPerSeries = 20_000;
    public const int MaxSpikes = 200;
    private readonly List<ProbeResult> _gateway = [];
    private readonly List<ProbeResult> _target = [];
    private readonly List<LatencySpike> _spikes = [];
    private double _maxDown, _maxUp;
    private int _events;

    public Guid Id { get; private set; }
    public string? Game { get; private set; }
    public DateTimeOffset Start { get; private set; }
    public string TargetLabel { get; private set; } = "";
    public bool Active => Game is not null;
    public bool IsSimulated { get; private set; }

    public void Begin(string game, DateTimeOffset now, string targetLabel, bool simulated)
    {
        Reset();
        Id = Guid.NewGuid();
        Game = game; Start = now; TargetLabel = targetLabel; IsSimulated = simulated;
    }

    public void AddProbe(LatencySeriesKind kind, ProbeResult p)
    {
        if (!Active) return;
        var list = kind == LatencySeriesKind.Gateway ? _gateway : _target;
        if (list.Count >= MaxProbesPerSeries) list.RemoveAt(0);
        list.Add(p);
        if (p.Ok && IsSpike(list, p.RttMs!.Value) && _spikes.Count < MaxSpikes)
            _spikes.Add(new LatencySpike((p.Time - Start).TotalSeconds, kind, p.RttMs.Value));
    }

    public void AddRate(RateSample s)
    {
        if (!Active) return;
        _maxDown = Math.Max(_maxDown, s.DownBitsPerSec);
        _maxUp = Math.Max(_maxUp, s.UpBitsPerSec);
    }

    public void AddNetworkEvent() { if (Active) _events++; }

    /// <summary>A spike is an RTT both ≥ 30 ms and ≥ 2× the session median (after 10 samples).</summary>
    public static bool IsSpike(IReadOnlyList<ProbeResult> history, double rtt)
    {
        var ok = history.Where(h => h.Ok).Select(h => h.RttMs!.Value).ToList();
        if (ok.Count < 10) return false;
        ok.Sort();
        double median = RttStatistics.Median(ok);
        return rtt >= 30 && rtt >= 2 * Math.Max(median, 1);
    }

    public GameSessionSummary? End(DateTimeOffset now)
    {
        if (!Active) return null;
        var summary = new GameSessionSummary
        {
            Id = Id,
            Game = Game!,
            Start = Start,
            End = now,
            TargetLabel = TargetLabel,
            Gateway = _gateway.Count > 0 ? RttStatistics.Compute(_gateway) : null,
            Target = _target.Count > 0 ? RttStatistics.Compute(_target) : null,
            Spikes = [.. _spikes],
            NetworkEventsDuringSession = _events,
            MaxDownBps = _maxDown,
            MaxUpBps = _maxUp,
            IsSimulated = IsSimulated,
        };
        Reset();
        return summary;
    }

    private void Reset()
    {
        _gateway.Clear(); _target.Clear(); _spikes.Clear();
        _maxDown = _maxUp = 0; _events = 0; Game = null; TargetLabel = "";
    }
}
