using NetworkBeast.Core.Abstractions;
using NetworkBeast.Core.Models;

namespace NetworkBeast.Core.Remediation;

public sealed record FixPlan(DateTimeOffset Created, IReadOnlyList<FixCandidate> Items)
{
    public IEnumerable<FixCandidate> Group(FixPlanGroup g) => Items.Where(i => i.Group == g);
}

/// <summary>
/// Builds an honest plan: real fixes whose evidence exists right now, plus advisories for problems that a
/// Windows app cannot fix (ISP route, cabling, Wi-Fi, router QoS) and inconclusive items that need more data.
/// </summary>
public sealed class RemediationPlanner(IReadOnlyList<IFixAction> actions, IAppLog? log = null)
{
    public async Task<FixPlan> BuildAsync(IFixEnvironment env, ScanReport? scan, CancellationToken ct)
    {
        var items = new List<FixCandidate>();
        foreach (var a in actions)
        {
            ct.ThrowIfCancellationRequested();
            if (env.IsGaming) throw new OperationCanceledException("Gaming protection", ct);
            try
            {
                if (await a.DetectAsync(env, ct).ConfigureAwait(false) is { } c) items.Add(c);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { log?.Warn($"Detect {a.Id} failed: {ex.GetType().Name}"); }
        }
        if (scan is not null) items.AddRange(Advisories(scan));
        return new FixPlan(env.Now, items.OrderBy(i => i.Group).ThenByDescending(i => i.PreSelected).ToList());
    }

    /// <summary>Maps findings to advisory rows. Each says what cannot be fixed here and the supported next step.</summary>
    public static IEnumerable<FixCandidate> Advisories(ScanReport scan)
    {
        foreach (var f in scan.Findings)
        {
            var (group, key) = f.RuleId switch
            {
                "wifi" => (FixPlanGroup.NotLocallyFixable, "Adv.Wifi"),
                "ethernet-100" or "link-below-plan" => (FixPlanGroup.NotLocallyFixable, "Adv.Cable"),
                "gateway-loss" or "gateway-rtt" => (FixPlanGroup.NotLocallyFixable, "Adv.LocalLink"),
                "target-loss" or "target-rtt" or "target-jitter" => (FixPlanGroup.NotLocallyFixable, "Adv.BeyondRouter"),
                "target-unreachable" => (FixPlanGroup.NotLocallyFixable, "Adv.TargetDown"),
                "gateway-silent" => (FixPlanGroup.NotLocallyFixable, "Adv.RouterDown"),
                "dns-slow" => (FixPlanGroup.NotLocallyFixable, "Adv.DnsSlow"),
                "virtual" => (FixPlanGroup.NotLocallyFixable, "Adv.Vpn"),
                "no-gateway" => (FixPlanGroup.NotLocallyFixable, "Adv.NoGateway"),
                "offline" => (FixPlanGroup.NotLocallyFixable, "Adv.Offline"),
                "loaded-latency" => (FixPlanGroup.NotLocallyFixable, "Adv.Bufferbloat"),
                "gateway-icmp-blocked" or "target-icmp-blocked" => (FixPlanGroup.Inconclusive, "Adv.IcmpBlocked"),
                "route-changed" => (FixPlanGroup.Inconclusive, "Adv.RouteChanged"),
                _ => (FixPlanGroup.Inconclusive, (string?)null),
            };
            if (key is null) continue;
            yield return new FixCandidate
            {
                ActionId = "advice:" + f.RuleId,
                Group = group,
                TitleKey = f.TitleKey,
                EvidenceKey = f.EvidenceKey,
                EvidenceArgs = f.EvidenceArgs,
                WhyKey = key,
                ExpectedKey = f.ActionKey,
            };
        }
        if (scan.Cancelled)
            yield return new FixCandidate { ActionId = "advice:cancelled", Group = FixPlanGroup.Inconclusive, TitleKey = "Adv.Cancelled.Title", WhyKey = "Adv.Cancelled" };
    }
}

/// <summary>
/// Per-action limits: cooldown between unattended runs, daily cap, and a breaker that opens after repeated
/// attempts that did not help — so nothing is retried in a loop.
/// </summary>
public sealed class FixCircuitBreaker(IClock clock)
{
    public static readonly TimeSpan AutoCooldown = TimeSpan.FromMinutes(30);
    public const int MaxAutoPerDayPerAction = 3;
    public const int MaxAutoPerDayTotal = 6;
    public const int TripAfterUnhelpful = 2;
    public static readonly TimeSpan OpenFor = TimeSpan.FromHours(24);

    private readonly List<FixAttempt> _history = [];
    private readonly object _gate = new();

    public void Seed(IEnumerable<FixAttempt> attempts) { lock (_gate) _history.AddRange(attempts.Where(a => clock.Now - a.Started < OpenFor)); }

    public void Record(FixAttempt a) { lock (_gate) _history.Add(a); }

    private static bool Unhelpful(FixOutcome o) => o is FixOutcome.NoMeasurableChange or FixOutcome.Worse or FixOutcome.Failed or FixOutcome.RolledBack;

    public bool IsOpen(string actionId)
    {
        lock (_gate)
        {
            var recent = _history.Where(a => a.ActionId == actionId && clock.Now - a.Started < OpenFor).OrderByDescending(a => a.Started).ToList();
            return recent.Take(TripAfterUnhelpful).Count(a => Unhelpful(a.Outcome)) >= TripAfterUnhelpful;
        }
    }

    public bool AutoAllowed(string actionId, out string reasonKey)
    {
        reasonKey = "";
        lock (_gate)
        {
            var now = clock.Now;
            if (IsOpen(actionId)) { reasonKey = "Heal.Block.Breaker"; return false; }
            var auto = _history.Where(a => a.Automatic && now - a.Started < TimeSpan.FromDays(1)).ToList();
            if (auto.Count >= MaxAutoPerDayTotal) { reasonKey = "Heal.Block.DailyTotal"; return false; }
            if (auto.Count(a => a.ActionId == actionId) >= MaxAutoPerDayPerAction) { reasonKey = "Heal.Block.DailyAction"; return false; }
            if (auto.Any(a => a.ActionId == actionId && now - a.Started < AutoCooldown)) { reasonKey = "Heal.Block.Cooldown"; return false; }
            return true;
        }
    }

    public void Reset(string actionId) { lock (_gate) _history.RemoveAll(a => a.ActionId == actionId); }
}

/// <summary>
/// Executes approved fixes one at a time with a truthful journal. Only claims "Improved" when the same
/// measurement taken before and after shows the problem is gone; otherwise rolls back where possible.
/// </summary>
public sealed class RemediationRunner(IReadOnlyList<IFixAction> actions, IFixJournal journal, FixCircuitBreaker breaker, IClock clock, IAppLog? log = null)
{
    private readonly SemaphoreSlim _single = new(1, 1);

    public IFixAction? Find(string id) => actions.FirstOrDefault(a => a.Id == id);

    public async Task<IReadOnlyList<FixAttempt>> RunAsync(IEnumerable<string> approvedIds, IFixEnvironment env, bool automatic, Action<FixStepEvent>? onStep, CancellationToken ct)
    {
        var results = new List<FixAttempt>();
        await _single.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            foreach (var id in approvedIds.Distinct())
            {
                if (ct.IsCancellationRequested) break;
                var action = Find(id);
                if (action is null) continue;
                var attempt = await RunOneAsync(action, env, automatic, onStep, ct).ConfigureAwait(false);
                results.Add(attempt);
                journal.AddFixAttempt(attempt);
                breaker.Record(attempt);
                if (attempt.Outcome == FixOutcome.Cancelled) break;
            }
        }
        finally { _single.Release(); }
        return results;
    }

    private async Task<FixAttempt> RunOneAsync(IFixAction a, IFixEnvironment env, bool automatic, Action<FixStepEvent>? onStep, CancellationToken ct)
    {
        var started = clock.Now;
        var originalAdapter = env.Snapshot.ActiveAdapterId;
        void Step(FixStep s, bool ok, string key, params string[] args) { try { onStep?.Invoke(new FixStepEvent(a.Id, s, ok, key, args, clock.Now)); } catch { } }
        FixAttempt Done(FixOutcome o, string reason, string? backup = null, FixMeasurement? before = null, FixMeasurement? after = null, bool undo = false, params string[] args)
        {
            Step(FixStep.Done, o is FixOutcome.Improved or FixOutcome.NoLongerNeeded, $"FixOutcome.{o}");
            return new FixAttempt
            {
                Id = Guid.NewGuid(), ActionId = a.Id, Started = started, Finished = clock.Now, Outcome = o, Automatic = automatic,
                Backup = backup, Before = before, After = after, UndoAvailable = undo, ReasonKey = reason, ReasonArgs = args, TargetAdapterId = originalAdapter,
            };
        }

        string? saved = null;
        FixMeasurement? baseline = null;
        bool applied = false;
        try
        {
            Step(FixStep.Identify, true, "Fix.Step.Identify");
            if (breaker.IsOpen(a.Id)) return Done(FixOutcome.CircuitOpen, "Heal.Block.Breaker");
            if (env.IsGaming) return Done(FixOutcome.PostponedGaming, "Fix.Pre.Gaming");
            if (automatic && (a.Scope != FixScope.AppLocal || a.MayDisrupt || a.RequiresElevation))
                return Done(FixOutcome.PreconditionFailed, "Fix.Pre.ManualOnly");
            if (await a.DetectAsync(env, ct).ConfigureAwait(false) is null) return Done(FixOutcome.NoLongerNeeded, "Fix.Pre.NoLongerNeeded");

            Step(FixStep.Validate, true, "Fix.Step.Validate");
            if (await a.CheckPreconditionsAsync(env, ct).ConfigureAwait(false) is { } pre) return Done(pre == "Fix.Pre.Gaming" ? FixOutcome.PostponedGaming : FixOutcome.PreconditionFailed, pre);
            var before = await a.MeasureAsync(env, ct).ConfigureAwait(false);
            baseline = before;
            if (!before.ProblemPresent) return Done(FixOutcome.NoLongerNeeded, "Fix.Pre.NoLongerNeeded", before: before);
            var adapterId = env.Snapshot.ActiveAdapterId;

            Step(FixStep.Backup, true, a.CanUndo ? "Fix.Step.Backup" : "Fix.Step.NoBackup");
            var backup = await a.BackupAsync(env, ct).ConfigureAwait(false);
            saved = backup;

            Step(FixStep.Apply, true, "Fix.Step.Apply");
            ct.ThrowIfCancellationRequested();
            if (env.IsGaming) return Done(FixOutcome.PostponedGaming, "Fix.Pre.Gaming", backup, before);
            if (await a.CheckPreconditionsAsync(env, ct).ConfigureAwait(false) is { } finalPre)
                return Done(finalPre == "Fix.Pre.Gaming" ? FixOutcome.PostponedGaming : FixOutcome.PreconditionFailed, finalPre, backup, before);
            if (a.Scope != FixScope.AppLocal && (env.Snapshot.ActiveAdapterId != adapterId || adapterId != originalAdapter))
                return Done(FixOutcome.PreconditionFailed, "Fix.Pre.AdapterChanged", backup, before);
            ct.ThrowIfCancellationRequested();
            if (env.IsGaming) return Done(FixOutcome.PostponedGaming, "Fix.Pre.Gaming", backup, before);
            CommandResult? cmd;
            try { applied = true; cmd = await a.ExecuteAsync(env, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                log?.Error($"Fix {a.Id} failed while applying", ex);
                if (a.CanUndo) await SafeUndoAsync(a, backup, env).ConfigureAwait(false);
                return Done(FixOutcome.Failed, "Fix.Reason.ApplyError", backup, before, args: [ex.GetType().Name]);
            }
            if (cmd is { ElevationDenied: true }) return Done(FixOutcome.ElevationDenied, "Fix.Reason.ElevationDenied", backup, before);
            if (cmd is { Started: false }) return Done(FixOutcome.Failed, "Fix.Reason.ToolNotStarted", backup, before);
            if (cmd is { ExitCode: 73 }) return Done(FixOutcome.PostponedGaming, "Fix.Pre.Gaming", backup, before);
            // 74 = the elevated script re-checked the adapter after UAC and refused (no longer the single up DHCP NIC).
            if (cmd is { ExitCode: 74 }) return Done(FixOutcome.PreconditionFailed, "Fix.Pre.AdapterChanged", backup, before);            if (cmd is { ExitCode: not 0 })
            {
                if (a.CanUndo) await SafeUndoAsync(a, backup, env).ConfigureAwait(false);
                return Done(FixOutcome.Failed, "Fix.Reason.CommandFailed", backup, before, args: [cmd.ExitCode.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
            }

            Step(FixStep.Verify, true, "Fix.Step.Verify");
            var after = await a.MeasureAsync(env, ct).ConfigureAwait(false);
            if (a.Scope != FixScope.AppLocal && env.Snapshot.ActiveAdapterId != adapterId)
                return Done(FixOutcome.PreconditionFailed, "Fix.Pre.AdapterChanged", backup, before, after);
            var verdict = Compare(before, after);

            Step(FixStep.KeepOrRollback, verdict == FixOutcome.Improved, verdict == FixOutcome.Improved ? "Fix.Step.Keep" : a.CanUndo ? "Fix.Step.Rollback" : "Fix.Step.CannotRollback");
            if (verdict != FixOutcome.Improved && a.CanUndo)
            {
                bool undone = await SafeUndoAsync(a, backup, env).ConfigureAwait(false);
                return Done(undone ? FixOutcome.RolledBack : FixOutcome.Failed, undone ? $"Fix.Reason.{verdict}" : "Fix.Reason.RollbackFailed", backup, before, after);
            }
            return Done(verdict, $"Fix.Reason.{verdict}", backup, before, after, undo: verdict == FixOutcome.Improved && a.CanUndo);
        }
        catch (OperationCanceledException)
        {
            if (applied && a.CanUndo && saved is not null)
            {
                bool undone = await SafeUndoAsync(a, saved, env).ConfigureAwait(false);
                return Done(undone ? FixOutcome.RolledBack : FixOutcome.Failed,
                    undone ? "Fix.Reason.CancelledRestored" : "Fix.Reason.RollbackFailed", saved, baseline);
            }
            return Done(env.IsGaming ? FixOutcome.PostponedGaming : FixOutcome.Cancelled,
                env.IsGaming ? "Fix.Pre.Gaming" : "Fix.Reason.Cancelled", saved, baseline);
        }
        catch (Exception ex)
        {
            log?.Error($"Fix {a.Id} failed", ex);
            bool restored = !applied || !a.CanUndo || saved is null || await SafeUndoAsync(a, saved, env).ConfigureAwait(false);
            return Done(FixOutcome.Failed, restored ? "Fix.Reason.ApplyError" : "Fix.Reason.RollbackFailed", saved, baseline, args: [ex.GetType().Name]);
        }
    }

    /// <summary>Same-method comparison. "Improved" requires the problem to be gone, not just a number to move.</summary>
    public static FixOutcome Compare(FixMeasurement before, FixMeasurement after)
    {
        if (before.ProblemPresent && !after.ProblemPresent) return FixOutcome.Improved;
        if (!before.ProblemPresent && after.ProblemPresent) return FixOutcome.Worse;
        if (before.Value is double b && after.Value is double v && b > 0 && v > b * 1.5) return FixOutcome.Worse;
        return FixOutcome.NoMeasurableChange;
    }

    private async Task<bool> SafeUndoAsync(IFixAction a, string backup, IFixEnvironment env)
    {
        try { await a.UndoAsync(backup, env, CancellationToken.None).ConfigureAwait(false); return true; }
        catch (Exception ex) { log?.Error($"Undo {a.Id} failed", ex); return false; }
    }

    /// <summary>User-requested undo of a kept fix.</summary>
    public async Task<FixAttempt> UndoAsync(FixAttempt kept, IFixEnvironment env)
    {
        await _single.WaitAsync().ConfigureAwait(false);
        try
        {
        if (env.IsGaming)
            return kept with { Id = Guid.NewGuid(), Started = clock.Now, Finished = clock.Now, Outcome = FixOutcome.PostponedGaming, ReasonKey = "Fix.Pre.Gaming" };
        var a = Find(kept.ActionId);
        bool ok = kept.UndoAvailable && !kept.Undone && a is not null && a.CanUndo && kept.Backup is not null && await SafeUndoAsync(a, kept.Backup, env).ConfigureAwait(false);
        var r = kept with { Id = Guid.NewGuid(), Started = clock.Now, Finished = clock.Now, Outcome = ok ? FixOutcome.Undone : FixOutcome.Failed, ReasonKey = ok ? "Fix.Reason.Undone" : "Fix.Reason.RollbackFailed", UndoAvailable = false, Undone = ok };
        journal.AddFixAttempt(r);
        return r;
        }
        finally { _single.Release(); }
    }
}
