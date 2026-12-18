namespace NetworkBeast.Core.Models;

public enum AppLanguage
{
    English,
    Arabic,
}

public enum AppTheme
{
    Dark,
    Light,
}

public enum MotionPreference
{
    FollowSystem,
    Full,
    Reduced,
}

public enum GamingModePreference
{
    Automatic,
    AlwaysOn,
    Off,
}

/// <summary>All persisted user settings. No secrets are ever stored here.</summary>
public sealed class AppSettings
{
    public const int CurrentSchemaVersion = 2;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public AppLanguage Language { get; set; } = AppLanguage.English;
    public AppTheme Theme { get; set; } = AppTheme.Dark;
    public bool OnboardingCompleted { get; set; }

    // Monitoring
    public int ThroughputIntervalMs { get; set; } = 1000;
    public int PingIntervalSeconds { get; set; } = 2;
    public int ProbeTimeoutMs { get; set; } = 1000;
    public int ScanProbeCount { get; set; } = 10;
    public bool LiveMonitoringEnabled { get; set; } = true;

    // Targets
    public List<DiagnosticTarget> Targets { get; set; } = DefaultTargets();
    public string SelectedTargetId { get; set; } = "cf-dns";
    public string DnsTestHost { get; set; } = "example.com";
    /// <summary>"auto" or an adapter id.</summary>
    public string PreferredAdapterId { get; set; } = "auto";
    /// <summary>Explicitly labelled manual router/gateway address; empty = use Windows routes.</summary>
    public string ManualGateway { get; set; } = "";

    // Gaming
    public GamingModePreference GamingMode { get; set; } = GamingModePreference.Automatic;
    public List<string> GameProcessNames { get; set; } = ["cs2"];
    public int GamingThroughputIntervalMs { get; set; } = 3000;
    public int GamingPingIntervalSeconds { get; set; } = 5;

    // Motion / UI
    public MotionPreference Motion { get; set; } = MotionPreference.FollowSystem;
    public bool AnimationsPaused { get; set; }

    // Interpretation: one shared quality policy (Metrics.MetricPolicy) per use profile.
    public Metrics.UseProfile Profile { get; set; } = Metrics.UseProfile.Browsing;
    /// <summary>Simple Mode shows verdicts and plain sentences first; Advanced shows every statistic.</summary>
    public bool SimpleMode { get; set; } = true;
    /// <summary>"Explain like I'm new": show the one-line explanation under every metric.</summary>
    public bool ExplainSimply { get; set; } = true;
    public bool NotificationsEnabled { get; set; } = true;

    // Connected devices (local LAN only, consent required)
    public bool DeviceDiscoveryConsent { get; set; }
    /// <summary>Re-read the Windows neighbor table periodically (passive: sends nothing).</summary>
    public bool DeviceAutoRefresh { get; set; } = true;
    public bool DeviceUseAnnouncements { get; set; } = true;
    public bool DeviceCheckReachability { get; set; } = true;
    public bool DeviceNotifyNew { get; set; }
    public int DeviceRetentionDays { get; set; } = 90;
    public bool ShowDevicesOnMap { get; set; }
    public bool ShowTraceHopsOnMap { get; set; } = true;
    public bool ShowVirtualAdapters { get; set; }

    // Remediation / Auto-Heal (opt-in, allowlist, app-local by default)
    public bool AutoHealEnabled { get; set; }
    public List<string> AutoHealAllowlist { get; set; } = ["restart-monitoring", "clear-stale-adapter", "switch-unreachable-target"];

    // Profile (user-supplied, optional; never auto-filled)
    public double? PlanDownMbps { get; set; }
    public double? PlanUpMbps { get; set; }
    public string RouterBrand { get; set; } = "";
    public string RouterModel { get; set; } = "";
    public string RouterFirmware { get; set; } = "";
    public string IspName { get; set; } = "";

    // Speed test (manual, opt-in, bounded)
    public string SpeedTestUrl { get; set; } = "";
    public int SpeedTestMaxMegabytes { get; set; } = 25;
    public int SpeedTestMaxSeconds { get; set; } = 15;

    // Privacy / storage
    public int RetentionDays { get; set; } = 30;
    public bool ShowSensitiveIdentifiers { get; set; }

    // Windows integration (opt-in)
    public bool StartWithWindows { get; set; }
    public bool MinimizeToTray { get; set; }

    // Performance safeguard
    public double CpuBackoffPercent { get; set; } = 3.0;

    // Demo
    public bool DemoMode { get; set; }

    public static List<DiagnosticTarget> DefaultTargets() =>
    [
        new("cf-dns", "Cloudflare DNS (1.1.1.1)", "1.1.1.1", true),
        new("google-dns", "Google Public DNS (8.8.8.8)", "8.8.8.8", true),
        new("quad9-dns", "Quad9 DNS (9.9.9.9)", "9.9.9.9", true),
    ];

    [System.Text.Json.Serialization.JsonIgnore]
    public DiagnosticTarget SelectedTarget =>
        Targets.FirstOrDefault(t => t.Id == SelectedTargetId) ?? Targets.FirstOrDefault() ?? DefaultTargets()[0];

    /// <summary>Clamp values that may have been edited by hand to safe ranges.</summary>
    public void Normalize()
    {
        ThroughputIntervalMs = Math.Clamp(ThroughputIntervalMs, 500, 10_000);
        PingIntervalSeconds = Math.Clamp(PingIntervalSeconds, 1, 60);
        ProbeTimeoutMs = Math.Clamp(ProbeTimeoutMs, 200, 5000);
        ScanProbeCount = Math.Clamp(ScanProbeCount, 3, 30);
        GamingThroughputIntervalMs = Math.Clamp(GamingThroughputIntervalMs, 1000, 10_000);
        GamingPingIntervalSeconds = Math.Clamp(GamingPingIntervalSeconds, 2, 60);
        RetentionDays = Math.Clamp(RetentionDays, 1, 365);
        SpeedTestMaxMegabytes = Math.Clamp(SpeedTestMaxMegabytes, 1, 500);
        SpeedTestMaxSeconds = Math.Clamp(SpeedTestMaxSeconds, 3, 60);
        DeviceRetentionDays = Math.Clamp(DeviceRetentionDays, 1, 365);
        AutoHealAllowlist = (AutoHealAllowlist ?? []).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
        CpuBackoffPercent = Math.Clamp(CpuBackoffPercent, 0.5, 50);
        if (Targets is null || Targets.Count == 0) Targets = DefaultTargets();
        Targets = Targets.Where(t => t is not null && !string.IsNullOrWhiteSpace(t.Host)).GroupBy(t => t.Id).Select(g => g.First()).ToList();
        if (Targets.Count == 0) Targets = DefaultTargets();
        if (Targets.All(t => t.Id != SelectedTargetId)) SelectedTargetId = Targets[0].Id;
        GameProcessNames = (GameProcessNames ?? []).Select(NormalizeProcessName).Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (string.IsNullOrWhiteSpace(DnsTestHost)) DnsTestHost = "example.com";
        PreferredAdapterId = string.IsNullOrWhiteSpace(PreferredAdapterId) ? "auto" : PreferredAdapterId;
        ManualGateway ??= "";
        RouterBrand ??= ""; RouterModel ??= ""; RouterFirmware ??= ""; IspName ??= ""; SpeedTestUrl ??= "";
        if (PlanDownMbps is <= 0) PlanDownMbps = null;
        if (PlanUpMbps is <= 0) PlanUpMbps = null;
        SchemaVersion = CurrentSchemaVersion;
    }

    public static string NormalizeProcessName(string? name)
    {
        var n = (name ?? "").Trim();
        if (n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) n = n[..^4];
        return n;
    }

    public AppSettings Clone()
    {
        var c = (AppSettings)MemberwiseClone();
        c.Targets = [.. Targets];
        c.GameProcessNames = [.. GameProcessNames];
        c.AutoHealAllowlist = [.. AutoHealAllowlist];
        return c;
    }
}
