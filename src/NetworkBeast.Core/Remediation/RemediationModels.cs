using NetworkBeast.Core.Abstractions;
using NetworkBeast.Core.Models;

namespace NetworkBeast.Core.Remediation;

/// <summary>What a fix touches. App-local fixes only change NETWORK BEAST's own settings/services.</summary>
public enum FixScope
{
    AppLocal,
    WindowsUser,
    WindowsAdmin,
}

public enum FixRisk
{
    None,
    Low,
    Medium,
    High,
}

/// <summary>The four honest groups of a Diagnose &amp; Fix plan.</summary>
public enum FixPlanGroup
{
    SafeToApply,
    NeedsConfirmation,
    NotLocallyFixable,
    Inconclusive,
}

public enum FixOutcome
{
    Improved,
    NoMeasurableChange,
    Worse,
    Failed,
    PreconditionFailed,
    NoLongerNeeded,
    RolledBack,
    Cancelled,
    PostponedGaming,
    CircuitOpen,
    ElevationDenied,
    Undone,
}

public enum FixStep
{
    Identify,
    Validate,
    Backup,
    Apply,
    Verify,
    KeepOrRollback,
    Done,
}

/// <summary>A before/after reading taken with the same method so that the comparison is fair.</summary>
public sealed record FixMeasurement(bool ProblemPresent, double? Value, string DescriptionKey, string[] Args);

/// <summary>One row of the plan. Text is localized from keys; args are invariant.</summary>
public sealed record FixCandidate
{
    public required string ActionId { get; init; }
    public required FixPlanGroup Group { get; init; }
    public required string TitleKey { get; init; }
    public string EvidenceKey { get; init; } = "";
    public string[] EvidenceArgs { get; init; } = [];
    public string WhyKey { get; init; } = "";
    public string AffectsKey { get; init; } = "";
    public string[] AffectsArgs { get; init; } = [];
    public string ExpectedKey { get; init; } = "";
    public string VerifyKey { get; init; } = "";
    public FixScope Scope { get; init; }
    public FixRisk Risk { get; init; }
    public bool MayDisrupt { get; init; }
    public bool RequiresElevation { get; init; }
    public bool CanUndo { get; init; }
    /// <summary>Pre-ticked in the plan (only app-local, non-disruptive fixes).</summary>
    public bool PreSelected { get; init; }
    /// <summary>Advisory rows have no action behind them.</summary>
    public bool IsAdvisory => Group is FixPlanGroup.NotLocallyFixable or FixPlanGroup.Inconclusive;
}

public sealed record FixStepEvent(string ActionId, FixStep Step, bool Ok, string MessageKey, string[] Args, DateTimeOffset Time);

/// <summary>Journaled attempt (persisted). Contains the prior state needed for undo.</summary>
public sealed record FixAttempt
{
    public required Guid Id { get; init; }
    public required string ActionId { get; init; }
    public required DateTimeOffset Started { get; init; }
    public DateTimeOffset Finished { get; init; }
    public FixOutcome Outcome { get; init; }
    public bool Automatic { get; init; }
    public string? TargetAdapterId { get; init; }
    public string? Backup { get; init; }
    public FixMeasurement? Before { get; init; }
    public FixMeasurement? After { get; init; }
    public bool UndoAvailable { get; init; }
    public bool Undone { get; init; }
    public string ReasonKey { get; init; } = "";
    public string[] ReasonArgs { get; init; } = [];
}

public sealed record CommandResult(bool Started, int ExitCode, bool ElevationDenied, string Output);

/// <summary>Runs one of a fixed allowlist of Windows tools. Elevated runs show a UAC prompt for that command only.</summary>
public interface ICommandRunner
{
    Task<CommandResult> RunAsync(string tool, IReadOnlyList<string> args, bool elevated, TimeSpan timeout, CancellationToken ct);
}

/// <summary>Everything a fix may read or change. Implemented by the app over the real engine/settings.</summary>
public interface IFixEnvironment
{
    DateTimeOffset Now { get; }
    NetworkSnapshot Snapshot { get; }
    void RefreshSnapshot();
    AppSettings Settings { get; }
    void UpdateSettings(Action<AppSettings> mutate);
    bool IsGaming { get; }
    bool MonitoringRunning { get; }
    /// <summary>Time of the newest live sample (probe or adapter counter), if any.</summary>
    DateTimeOffset? LastLiveSample { get; }
    Task RestartMonitoringAsync();
    ScanReport? LastScan { get; }
    IPingClient Ping { get; }
    IDnsProbe Dns { get; }
    ITcpProbe Tcp { get; }
    ICommandRunner Commands { get; }
}

/// <summary>A real, evidence-gated, verifiable repair.</summary>
public interface IFixAction
{
    string Id { get; }
    FixScope Scope { get; }
    FixRisk Risk { get; }
    bool MayDisrupt { get; }
    bool RequiresElevation { get; }
    bool CanUndo { get; }

    /// <summary>Returns a candidate only when real evidence of the problem exists now.</summary>
    Task<FixCandidate?> DetectAsync(IFixEnvironment env, CancellationToken ct);
    /// <summary>Null when it is safe to proceed; otherwise a localization key describing why not.</summary>
    Task<string?> CheckPreconditionsAsync(IFixEnvironment env, CancellationToken ct);
    Task<FixMeasurement> MeasureAsync(IFixEnvironment env, CancellationToken ct);
    Task<string> BackupAsync(IFixEnvironment env, CancellationToken ct);
    Task<CommandResult?> ExecuteAsync(IFixEnvironment env, CancellationToken ct);
    Task UndoAsync(string backup, IFixEnvironment env, CancellationToken ct);
}

/// <summary>Persists attempts (audit trail) — implemented by the history store.</summary>
public interface IFixJournal
{
    void AddFixAttempt(FixAttempt attempt);
    IReadOnlyList<FixAttempt> GetFixAttempts(int limit);
}
