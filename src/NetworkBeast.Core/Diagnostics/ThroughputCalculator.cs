using NetworkBeast.Core.Abstractions;
using NetworkBeast.Core.Models;

namespace NetworkBeast.Core.Diagnostics;

public enum RateRejectReason
{
    None,
    FirstSample,
    AdapterChanged,
    CounterDecreased,
    NonPositiveInterval,
    ImplausibleRate,
}

/// <summary>
/// Turns monotonic adapter byte counters into down/up bit rates. Handles first sample,
/// adapter switches, counter resets/wraps (driver reset, sleep/resume) and implausible spikes.
/// Not thread-safe; owned by one sampling loop.
/// </summary>
public sealed class ThroughputCalculator
{
    /// <summary>Upper bound used when the link speed is unknown (10 Gbit/s).</summary>
    public const double UnknownLinkCeilingBps = 10_000_000_000d;

    private readonly IClock _clock;
    private AdapterCounters? _last;

    public ThroughputCalculator(IClock clock) => _clock = clock;

    public RateRejectReason LastRejectReason { get; private set; }

    public void Reset() => _last = null;

    public RateSample? Push(AdapterCounters current)
    {
        var prev = _last;
        _last = current;

        if (prev is null) { LastRejectReason = RateRejectReason.FirstSample; return null; }
        var p = prev.Value;
        if (p.AdapterId != current.AdapterId) { LastRejectReason = RateRejectReason.AdapterChanged; return null; }

        long dRx = current.BytesReceived - p.BytesReceived;
        long dTx = current.BytesSent - p.BytesSent;
        if (dRx < 0 || dTx < 0) { LastRejectReason = RateRejectReason.CounterDecreased; return null; }

        double seconds = (current.TimestampTicks - p.TimestampTicks) / (double)_clock.TicksPerSecond;
        if (seconds <= 0.05) { LastRejectReason = RateRejectReason.NonPositiveInterval; return null; }

        double down = dRx * 8 / seconds;
        double up = dTx * 8 / seconds;
        double ceiling = current.LinkSpeedBps > 0 ? current.LinkSpeedBps * 1.10 : UnknownLinkCeilingBps;
        if (down > ceiling || up > ceiling) { LastRejectReason = RateRejectReason.ImplausibleRate; return null; }

        LastRejectReason = RateRejectReason.None;
        return new RateSample(_clock.Now, current.AdapterId, down, up, seconds);
    }
}
