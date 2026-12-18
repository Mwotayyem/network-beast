namespace NetworkBeast.Core.Actions;

public enum ActionRisk
{
    None,
    Low,
    Medium,
    High,
}

/// <summary>Everything a user must know before approving an action. Shown verbatim in the preview.</summary>
public sealed record ActionDescriptor
{
    public required string Id { get; init; }
    public required string TitleKey { get; init; }
    public required string ModificationsKey { get; init; }
    public string[] ModificationArgs { get; init; } = [];
    public required string ExpectedImpactKey { get; init; }
    public ActionRisk Risk { get; init; }
    public bool RequiresAdmin { get; init; }
    public bool CanRollback { get; init; }
    /// <summary>True only when the action is a plausible improvement; refresh/restart actions must say false.</summary>
    public bool ClaimsOptimization { get; init; }
}

public enum ActionRunStatus
{
    Applied,
    AlreadyInDesiredState,
    PrerequisiteFailed,
    VerificationFailedRolledBack,
    VerificationFailedRollbackFailed,
    Failed,
    RolledBack,
}

public sealed record ActionRunResult(ActionRunStatus Status, string? PriorState, string? Detail);

/// <summary>An opt-in, reversible local change. Implementations must be idempotent.</summary>
public interface ISafeAction
{
    ActionDescriptor Describe(bool desiredOn);
    bool PrerequisitesMet(out string reasonKey);
    /// <summary>Opaque string representing the prior state, captured before applying.</summary>
    string CaptureState();
    void Apply(bool desiredOn);
    bool Verify(bool desiredOn);
    void Restore(string capturedState);
}

/// <summary>Runs an action through capture → apply → verify → (rollback on failure).</summary>
public static class SafeActionRunner
{
    public static ActionRunResult Run(ISafeAction action, bool desiredOn)
    {
        if (!action.PrerequisitesMet(out var reason)) return new(ActionRunStatus.PrerequisiteFailed, null, reason);
        string prior;
        try { prior = action.CaptureState(); }
        catch (Exception ex) { return new(ActionRunStatus.Failed, null, ex.GetType().Name); }

        if (action.Verify(desiredOn)) return new(ActionRunStatus.AlreadyInDesiredState, prior, null);

        try { action.Apply(desiredOn); }
        catch (Exception ex)
        {
            TryRestore(action, prior);
            return new(ActionRunStatus.Failed, prior, ex.GetType().Name);
        }

        if (action.Verify(desiredOn)) return new(ActionRunStatus.Applied, prior, null);

        return TryRestore(action, prior)
            ? new(ActionRunStatus.VerificationFailedRolledBack, prior, null)
            : new(ActionRunStatus.VerificationFailedRollbackFailed, prior, null);
    }

    public static ActionRunResult Rollback(ISafeAction action, string priorState)
        => TryRestore(action, priorState) ? new(ActionRunStatus.RolledBack, priorState, null) : new(ActionRunStatus.Failed, priorState, "restore");

    private static bool TryRestore(ISafeAction action, string prior)
    {
        try { action.Restore(prior); return action.CaptureState() == prior; }
        catch { return false; }
    }
}
