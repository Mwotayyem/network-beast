namespace NetworkBeast.Core.Models;

/// <summary>The ordered phases of a network scan. Order matters for UI and tests.</summary>
public enum ScanPhase
{
    DiscoverInterfaces = 1,
    VerifyAdapter = 2,
    CheckGateway = 3,
    CheckDns = 4,
    ProbeTarget = 5,
    Aggregate = 6,
}

public enum ScanEventKind
{
    ScanStarted,
    PhaseStarted,
    ProbeSent,
    ProbeReply,
    PhaseCompleted,
    ScanCompleted,
    ScanCancelled,
}

/// <summary>Outcome of one phase. Each value maps to a distinct visual state on the map.</summary>
public enum PhaseOutcome
{
    Pending,
    Success,
    Attention,
    Failed,
    Inconclusive,
    Skipped,
    Cancelled,
}

/// <summary>A real event from the scan pipeline. The map animation is driven only by these.</summary>
public sealed record ScanEvent
{
    public required ScanEventKind Kind { get; init; }
    public required DateTimeOffset Time { get; init; }
    public ScanPhase? Phase { get; init; }
    public PhaseOutcome Outcome { get; init; } = PhaseOutcome.Pending;
    /// <summary>Localization key of the message; args are pre-formatted, culture-invariant strings.</summary>
    public string MessageKey { get; init; } = "";
    public string[] MessageArgs { get; init; } = [];
    public ProbeResult? Probe { get; init; }
    /// <summary>Which logical hop this probe/phase concerns, for path highlighting.</summary>
    public ProbeLeg Leg { get; init; } = ProbeLeg.None;
    public int ProbeSequence { get; init; }
    public bool IsSimulated { get; init; }
}

public enum ProbeLeg
{
    None,
    Local,
    Gateway,
    Dns,
    Target,
}

public enum HealthVerdict
{
    Healthy,
    Attention,
    Inconclusive,
}

public enum FindingSeverity
{
    Info,
    Attention,
    Critical,
}

/// <summary>A deterministic, explainable finding produced by a rule. Text is localized at display time.</summary>
public sealed record Finding
{
    public required string RuleId { get; init; }
    public required FindingSeverity Severity { get; init; }
    public required string TitleKey { get; init; }
    public string[] TitleArgs { get; init; } = [];
    public string EvidenceKey { get; init; } = "";
    public string[] EvidenceArgs { get; init; } = [];
    public string CaveatKey { get; init; } = "";
    public string ActionKey { get; init; } = "";
}

public sealed record PhaseResult(ScanPhase Phase, PhaseOutcome Outcome, string MessageKey, string[] MessageArgs, DateTimeOffset Time);

/// <summary>Complete result of one scan run; persisted to history (unless simulated).</summary>
public sealed record ScanReport
{
    public required Guid Id { get; init; }
    public required DateTimeOffset Started { get; init; }
    public DateTimeOffset Finished { get; init; }
    public bool Cancelled { get; init; }
    public bool IsSimulated { get; init; }
    public HealthVerdict Verdict { get; init; }
    public string? AdapterName { get; init; }
    public string? AdapterDescription { get; init; }
    public long LinkSpeedBps { get; init; }
    public string? Gateway { get; init; }
    public string TargetName { get; init; } = "";
    public string TargetHost { get; init; } = "";
    public string? TargetResolvedAddress { get; init; }
    public RttStats? GatewayStats { get; init; }
    public RttStats? TargetStats { get; init; }
    public double? TcpFallbackRttMs { get; init; }
    public DnsCheckResult? Dns { get; init; }
    public bool GatewayIcmpBlockedButForwarding { get; init; }
    public bool RouteChangedDuringScan { get; init; }
    public IReadOnlyList<PhaseResult> Phases { get; init; } = [];
    public IReadOnlyList<Finding> Findings { get; init; } = [];
}

/// <summary>Summary statistics over a set of RTT probes.</summary>
public sealed record RttStats
{
    public int Sent { get; init; }
    public int Received { get; init; }
    public double LossPercent { get; init; }
    public double? MinMs { get; init; }
    public double? MaxMs { get; init; }
    public double? AvgMs { get; init; }
    public double? MedianMs { get; init; }
    public double? P95Ms { get; init; }
    /// <summary>Mean absolute difference of consecutive successful RTTs. A proxy, not RFC 3550 RTP jitter.</summary>
    public double? JitterProxyMs { get; init; }
    public DateTimeOffset? WindowStart { get; init; }
    public DateTimeOffset? WindowEnd { get; init; }
    public bool HasData => Received > 0;
    public static RttStats Empty { get; } = new();
}
