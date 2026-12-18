using NetworkBeast.Core.Models;

namespace NetworkBeast.Core.Topology;

public enum MotionMode
{
    /// <summary>Particles and travelling probe pulses.</summary>
    Full,
    /// <summary>No particles; step highlighting only (Windows "animation effects" off, or user choice).</summary>
    Reduced,
    /// <summary>No per-frame rendering at all (hidden, minimized, gaming, paused).</summary>
    Static,
}

public sealed record MotionInputs
{
    public MotionPreference Preference { get; init; } = MotionPreference.FollowSystem;
    public bool SystemAnimationsEnabled { get; init; } = true;
    public bool UserPaused { get; init; }
    public bool GamingActive { get; init; }
    public bool WindowMinimized { get; init; }
    public bool MapVisible { get; init; } = true;
    public bool CpuBackoff { get; init; }
}

public static class MotionPolicy
{
    public static MotionMode Decide(MotionInputs i)
    {
        if (i.WindowMinimized || !i.MapVisible) return MotionMode.Static;
        if (i.GamingActive) return MotionMode.Static;
        if (i.UserPaused) return MotionMode.Static;
        if (i.Preference == MotionPreference.Reduced) return MotionMode.Reduced;
        if (i.Preference == MotionPreference.FollowSystem && !i.SystemAnimationsEnabled) return MotionMode.Reduced;
        if (i.CpuBackoff) return MotionMode.Reduced;
        return MotionMode.Full;
    }
}

/// <summary>Visual parameters for one direction of aggregate adapter traffic.</summary>
public readonly record struct FlowVisual(int ParticleCount, double SpeedPxPerSec, double Radius, double Intensity)
{
    public static FlowVisual None { get; } = new(0, 0, 0, 0);
}

/// <summary>
/// Maps aggregate adapter bit rates to particle parameters on a log scale. These particles represent
/// sampled adapter activity, never individual observed packets.
/// </summary>
public static class EdgeTrafficAnimationState
{
    public const double ActivityFloorBps = 2_000;
    public const int MaxParticlesPerDirection = 12;

    public static FlowVisual For(double bitsPerSecond, long linkSpeedBps)
    {
        if (double.IsNaN(bitsPerSecond) || bitsPerSecond < ActivityFloorBps) return FlowVisual.None;
        double ceiling = linkSpeedBps > 0 ? linkSpeedBps : 1_000_000_000d;
        double intensity = Math.Log10(bitsPerSecond / 1_000d) / Math.Log10(Math.Max(ceiling / 1_000d, 10));
        intensity = Math.Clamp(intensity, 0.05, 1.0);
        int count = Math.Clamp(2 + (int)Math.Round(intensity * (MaxParticlesPerDirection - 2)), 2, MaxParticlesPerDirection);
        return new FlowVisual(count, 40 + 200 * intensity, 2 + 2.5 * intensity, intensity);
    }
}

public enum PulseOutcome
{
    Pending,
    Success,
    Failure,
}

public sealed record ProbePulse(string Key, ProbeLeg Leg, IReadOnlyList<string> PathEdgeIds, double SentAtSeconds)
{
    public PulseOutcome Outcome { get; init; } = PulseOutcome.Pending;
    public double? ResolvedAtSeconds { get; init; }
}

/// <summary>Tracks in-flight probe pulses from real ProbeSent/ProbeReply events. Bounded.</summary>
public sealed class PulseTracker
{
    public const int MaxPulses = 8;
    public const double ResolvedLingerSeconds = 1.2;
    private readonly List<ProbePulse> _pulses = [];
    private readonly object _gate = new();

    public IReadOnlyList<ProbePulse> Snapshot() { lock (_gate) return [.. _pulses]; }

    public int Count { get { lock (_gate) return _pulses.Count; } }

    public void Apply(ScanEvent e, double nowSeconds)
    {
        lock (_gate)
        {
            switch (e.Kind)
            {
                case ScanEventKind.ProbeSent:
                    {
                        var path = TopologyBuilder.PathFor(e.Leg);
                        if (path.Count == 0) return;
                        _pulses.Add(new ProbePulse($"{e.Leg}:{e.ProbeSequence}", e.Leg, path, nowSeconds));
                        while (_pulses.Count > MaxPulses) _pulses.RemoveAt(0);
                        break;
                    }
                case ScanEventKind.ProbeReply:
                    {
                        var key = $"{e.Leg}:{e.ProbeSequence}";
                        int i = _pulses.FindLastIndex(p => p.Key == key && p.Outcome == PulseOutcome.Pending);
                        if (i >= 0)
                            _pulses[i] = _pulses[i] with { Outcome = e.Probe?.Ok == true ? PulseOutcome.Success : PulseOutcome.Failure, ResolvedAtSeconds = nowSeconds };
                        break;
                    }
                case ScanEventKind.ScanCancelled:
                    _pulses.Clear();
                    break;
                case ScanEventKind.ScanCompleted:
                    _pulses.RemoveAll(p => p.Outcome == PulseOutcome.Pending);
                    break;
            }
        }
    }

    public void Prune(double nowSeconds)
    {
        lock (_gate) _pulses.RemoveAll(p => p.ResolvedAtSeconds is double r && nowSeconds - r > ResolvedLingerSeconds);
    }

    public void Clear() { lock (_gate) _pulses.Clear(); }
}
