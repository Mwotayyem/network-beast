using NetworkBeast.Core.Abstractions;

namespace NetworkBeast.Core.Remediation;

public sealed record AutoHealDecision(string ActionId, bool Run, string ReasonKey);

/// <summary>
/// Conservative unattended repair. Runs only when enabled, only allowlisted Auto-Heal-eligible (app-local,
/// non-disruptive) actions, only after the same problem was detected on <see cref="ConfirmChecks"/> consecutive
/// checks, and within the circuit breaker's cooldown/daily limits. Windows/router changes are never automatic.
/// </summary>
public sealed class AutoHealController(IReadOnlyList<IFixAction> actions, RemediationRunner runner, FixCircuitBreaker breaker, IAppLog? log = null)
{
    public const int ConfirmChecks = 3;
    private readonly Dictionary<string, int> _streak = [];

    public event Action<FixAttempt>? Healed;
    public event Action<AutoHealDecision>? Decided;

    public IReadOnlyDictionary<string, int> Streaks => _streak;

    /// <summary>One evaluation pass. Call periodically (e.g. every 60 s).</summary>
    public async Task<IReadOnlyList<FixAttempt>> CheckAsync(IFixEnvironment env, CancellationToken ct)
    {
        var s = env.Settings;
        if (!s.AutoHealEnabled) { _streak.Clear(); return []; }
        if (env.IsGaming) { _streak.Clear(); return []; }
        var done = new List<FixAttempt>();
        foreach (var a in actions)
        {
            ct.ThrowIfCancellationRequested();
            if (!env.Settings.AutoHealEnabled || env.IsGaming) { _streak.Clear(); break; }
            if (!FixCatalog.AutoHealEligible.Contains(a.Id) || !s.AutoHealAllowlist.Contains(a.Id)) continue;
            if (a.Scope != FixScope.AppLocal || a.MayDisrupt || a.RequiresElevation) continue; // defence in depth

            FixCandidate? c = null;
            try { c = await a.DetectAsync(env, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { log?.Warn($"Auto-Heal detect {a.Id} failed: {ex.GetType().Name}"); }

            if (c is null) { _streak.Remove(a.Id); continue; }
            int n = _streak[a.Id] = _streak.GetValueOrDefault(a.Id) + 1;
            if (n < ConfirmChecks) { Decided?.Invoke(new AutoHealDecision(a.Id, false, "Heal.Wait.Confirm")); continue; }
            if (!breaker.AutoAllowed(a.Id, out var why)) { Decided?.Invoke(new AutoHealDecision(a.Id, false, why)); continue; }

            Decided?.Invoke(new AutoHealDecision(a.Id, true, "Heal.Run"));
            var r = await runner.RunAsync([a.Id], env, automatic: true, null, ct).ConfigureAwait(false);
            _streak.Remove(a.Id);
            foreach (var att in r) { done.Add(att); Healed?.Invoke(att); }
        }
        return done;
    }
}
