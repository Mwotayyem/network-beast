namespace NetworkBeast.Core.Metrics;

/// <summary>
/// Documented guidance bands (not promises). Sources: common engineering heuristics for interactive traffic
/// (ITU-T G.114 one-way delay guidance, typical VoIP/video jitter and loss tolerances, competitive-gaming
/// community practice). Bands are deliberately per-profile and per-destination: a test target abroad can
/// legitimately be slower than a nearby server.
/// </summary>
public static class MetricPolicy
{
    private static QualityBand[] Low(double excellent, double good, double fair, double poor) =>
    [
        new(QualityLevel.Excellent, excellent),
        new(QualityLevel.Good, good),
        new(QualityLevel.Fair, fair),
        new(QualityLevel.Poor, poor),
    ];

    private static QualityBand[] High(double excellent, double good, double fair, double poor) =>
    [
        new(QualityLevel.Excellent, excellent),
        new(QualityLevel.Good, good),
        new(QualityLevel.Fair, fair),
        new(QualityLevel.Poor, poor),
    ];

    /// <summary>Minimum successful replies before any RTT grade is given.</summary>
    public const int MinRttReplies = 3;
    /// <summary>Minimum replies before RTT variation (jitter) is graded.</summary>
    public const int MinJitterReplies = 5;
    /// <summary>Minimum probes before packet loss is graded.</summary>
    public const int MinLossProbes = 10;

    public static MetricDirection DirectionOf(MetricKind kind) => kind switch
    {
        MetricKind.LinkSpeed or MetricKind.SpeedTestDown or MetricKind.SpeedTestUp => MetricDirection.HigherIsBetter,
        MetricKind.CurrentUsage => MetricDirection.Contextual,
        _ => MetricDirection.LowerIsBetter,
    };

    public static string UnitOf(MetricKind kind) => kind switch
    {
        MetricKind.PacketLoss => "%",
        MetricKind.LinkSpeed or MetricKind.SpeedTestDown or MetricKind.SpeedTestUp or MetricKind.CurrentUsage => "Mbps",
        _ => "ms",
    };

    /// <summary>Bands for a metric under a profile. Empty = not graded (informational).</summary>
    public static IReadOnlyList<QualityBand> Bands(MetricKind kind, UseProfile profile, bool wireless = false) => kind switch
    {
        // Local link: should be tiny on Ethernet, a bit higher on Wi-Fi. Profile-independent.
        MetricKind.GatewayRtt => wireless ? Low(5, 15, 30, 80) : Low(2, 5, 15, 50),
        // To a public test target: depends on distance; stricter for gaming.
        MetricKind.TargetRtt => profile switch
        {
            UseProfile.Gaming => Low(25, 50, 80, 150),
            UseProfile.VideoCalls => Low(50, 100, 150, 250),
            _ => Low(60, 120, 250, 500),
        },
        MetricKind.Jitter => profile switch
        {
            UseProfile.Gaming => Low(3, 7, 15, 30),
            UseProfile.VideoCalls => Low(5, 15, 30, 50),
            _ => Low(10, 25, 50, 100),
        },
        // value < limit; 0 % lands in Excellent.
        MetricKind.PacketLoss => profile switch
        {
            UseProfile.Gaming => Low(0.1, 0.5, 1.5, 4),
            UseProfile.VideoCalls => Low(0.1, 1, 2, 5),
            _ => Low(0.1, 1, 3, 8),
        },
        MetricKind.DnsLookup => Low(30, 80, 200, 800),
        MetricKind.LinkSpeed => High(1000, 300, 100, 10),
        MetricKind.SpeedTestDown => High(100, 25, 10, 3),
        MetricKind.SpeedTestUp => High(50, 10, 3, 1),
        _ => [],
    };

    /// <summary>Bands relative to a user-entered plan (ratio of plan, higher is better).</summary>
    public static IReadOnlyList<QualityBand> PlanRatioBands { get; } = High(0.9, 0.75, 0.5, 0.25);

    public static QualityLevel Grade(double value, IReadOnlyList<QualityBand> bands, MetricDirection direction)
    {
        if (bands.Count == 0) return QualityLevel.Informational;
        foreach (var b in bands)
        {
            bool inBand = direction == MetricDirection.HigherIsBetter ? value >= b.Limit : value < b.Limit;
            if (inBand) return b.Level;
        }
        return QualityLevel.Critical;
    }

    public static Confidence ConfidenceFromSamples(int samples, int medium, int high) =>
        samples >= high ? Confidence.High : samples >= medium ? Confidence.Medium : Confidence.Low;

    public static QualityLevel Worse(QualityLevel a, QualityLevel b) => (int)a >= (int)b ? a : b;
}
