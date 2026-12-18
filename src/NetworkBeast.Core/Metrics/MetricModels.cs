namespace NetworkBeast.Core.Metrics;

/// <summary>Every user-visible measurement kind. Gateway, test target and a verified game server are different things.</summary>
public enum MetricKind
{
    GatewayRtt,
    TargetRtt,
    Jitter,
    PacketLoss,
    DnsLookup,
    LinkSpeed,
    CurrentUsage,
    SpeedTestDown,
    SpeedTestUp,
    HopRtt,
}

/// <summary>Quality verdict. The last five are "no grade" states and must never be shown as a colour alone.</summary>
public enum QualityLevel
{
    Excellent,
    Good,
    Fair,
    Poor,
    Critical,
    Unknown,
    Testing,
    NotMeasured,
    Inconclusive,
    InsufficientData,
    /// <summary>A reading that describes usage or context, not quality (e.g. current traffic).</summary>
    Informational,
}

public enum Confidence
{
    Low,
    Medium,
    High,
}

public enum UseProfile
{
    Browsing,
    VideoCalls,
    Gaming,
}

public enum MetricDirection
{
    LowerIsBetter,
    HigherIsBetter,
    Contextual,
}

public enum MetricSource
{
    LiveProbe,
    ScanProbe,
    OsCounters,
    OsReported,
    UserSupplied,
    History,
    MeasuredTest,
    Imported,
    Traceroute,
}

/// <summary>For lower-is-better: value &lt; Limit ⇒ Level. For higher-is-better: value ≥ Limit ⇒ Level.</summary>
public sealed record QualityBand(QualityLevel Level, double Limit);

/// <summary>Where and how a measurement was taken; drives the "measured how?" line in every explanation.</summary>
public sealed record MetricContext
{
    public UseProfile Profile { get; init; } = UseProfile.Browsing;
    public string? Target { get; init; }
    /// <summary>Human description of the window, invariant (e.g. "60 s", "10 probes").</summary>
    public string Window { get; init; } = "";
    public MetricSource Source { get; init; } = MetricSource.LiveProbe;
    public DateTimeOffset? MeasuredAt { get; init; }
    public DateTimeOffset Now { get; init; } = DateTimeOffset.Now;
    /// <summary>Older than this ⇒ stale.</summary>
    public TimeSpan StaleAfter { get; init; } = TimeSpan.FromMinutes(2);
    public bool WirelessLink { get; init; }
    public double? PlanDownMbps { get; init; }
    public double? PlanUpMbps { get; init; }
}

/// <summary>Result of classifying one measurement. Text is produced by the UI from keys + invariant args.</summary>
public sealed record MetricAssessment
{
    public required MetricKind Kind { get; init; }
    public required QualityLevel Level { get; init; }
    public Confidence Confidence { get; init; } = Confidence.Low;
    public double? Value { get; init; }
    public string Unit { get; init; } = "";
    public int Samples { get; init; }
    public MetricDirection Direction { get; init; }
    public IReadOnlyList<QualityBand> Bands { get; init; } = [];
    public UseProfile Profile { get; init; }
    public string? Target { get; init; }
    public string Window { get; init; } = "";
    public MetricSource Source { get; init; }
    public DateTimeOffset? MeasuredAt { get; init; }
    public bool Stale { get; init; }
    /// <summary>Why this level (localization key + invariant args).</summary>
    public string ReasonKey { get; init; } = "";
    public string[] ReasonArgs { get; init; } = [];

    public bool IsGraded => Level <= QualityLevel.Critical;
    public bool IsTrustworthy => IsGraded && Confidence >= Confidence.Medium && !Stale;

    /// <summary>0 (best) … 4 (worst) for graded levels; null otherwise.</summary>
    public int? Severity => IsGraded ? (int)Level : null;
}
