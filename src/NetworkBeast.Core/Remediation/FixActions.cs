using System.Globalization;
using System.Net;
using NetworkBeast.Core.Diagnostics;
using NetworkBeast.Core.Models;

namespace NetworkBeast.Core.Remediation;

public abstract class FixActionBase : IFixAction
{
    public abstract string Id { get; }
    public virtual FixScope Scope => FixScope.AppLocal;
    public virtual FixRisk Risk => FixRisk.None;
    public virtual bool MayDisrupt => false;
    public virtual bool RequiresElevation => false;
    public virtual bool CanUndo => true;

    public abstract Task<FixCandidate?> DetectAsync(IFixEnvironment env, CancellationToken ct);
    public virtual Task<string?> CheckPreconditionsAsync(IFixEnvironment env, CancellationToken ct) => Task.FromResult<string?>(null);
    public abstract Task<FixMeasurement> MeasureAsync(IFixEnvironment env, CancellationToken ct);
    public abstract Task<string> BackupAsync(IFixEnvironment env, CancellationToken ct);
    public abstract Task<CommandResult?> ExecuteAsync(IFixEnvironment env, CancellationToken ct);
    public virtual Task UndoAsync(string backup, IFixEnvironment env, CancellationToken ct) => Task.CompletedTask;

    protected FixCandidate Candidate(string evidenceKey, params string[] evidenceArgs) => new()
    {
        ActionId = Id,
        Group = Scope == FixScope.AppLocal && !MayDisrupt ? FixPlanGroup.SafeToApply : FixPlanGroup.NeedsConfirmation,
        TitleKey = $"Fix.{Id}.Title",
        EvidenceKey = evidenceKey,
        EvidenceArgs = evidenceArgs,
        WhyKey = $"Fix.{Id}.Why",
        AffectsKey = $"Fix.{Id}.Affects",
        ExpectedKey = $"Fix.{Id}.Expected",
        VerifyKey = $"Fix.{Id}.Verify",
        Scope = Scope,
        Risk = Risk,
        MayDisrupt = MayDisrupt,
        RequiresElevation = RequiresElevation,
        CanUndo = CanUndo,
        PreSelected = Scope == FixScope.AppLocal && !MayDisrupt,
    };

    protected static string I(int v) => v.ToString(CultureInfo.InvariantCulture);
    protected static string F(double v) => v.ToString("0.#", CultureInfo.InvariantCulture);

    protected static async Task<int> RepliesAsync(IFixEnvironment env, IPAddress a, int count, CancellationToken ct)
    {
        int ok = 0;
        for (int i = 0; i < count; i++)
        {
            var r = await env.Ping.PingAsync(a, 1000, ct).ConfigureAwait(false);
            if (r.Ok) ok++;
            if (r.Status == ProbeStatus.Cancelled) ct.ThrowIfCancellationRequested();
        }
        return ok;
    }

    protected static async Task<IPAddress?> ResolveAsync(IFixEnvironment env, string host, CancellationToken ct)
    {
        if (IPAddress.TryParse(host, out var ip)) return ip;
        var r = await env.Dns.ResolveAsync(host, 2500, ct).ConfigureAwait(false);
        return r.Success ? r.Addresses.FirstOrDefault(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork) ?? r.Addresses.FirstOrDefault() : null;
    }
}

/// <summary>App-local: the monitor stopped producing samples although an adapter is up. Restart its loops.</summary>
public sealed class RestartMonitoringFix : FixActionBase
{
    public static readonly TimeSpan StallAfter = TimeSpan.FromSeconds(45);
    public override string Id => "restart-monitoring";
    public override bool CanUndo => false;

    private static bool Stalled(IFixEnvironment env) =>
        env.Snapshot.ActiveAdapter is not null && env.Settings.LiveMonitoringEnabled &&
        (!env.MonitoringRunning || env.LastLiveSample is not DateTimeOffset t || env.Now - t > StallAfter);

    public override Task<FixCandidate?> DetectAsync(IFixEnvironment env, CancellationToken ct)
    {
        if (!Stalled(env)) return Task.FromResult<FixCandidate?>(null);
        var age = env.LastLiveSample is DateTimeOffset t ? I((int)(env.Now - t).TotalSeconds) : "∞";
        return Task.FromResult<FixCandidate?>(Candidate("Fix.restart-monitoring.Evidence", age));
    }

    public override Task<FixMeasurement> MeasureAsync(IFixEnvironment env, CancellationToken ct)
        => Task.FromResult(new FixMeasurement(Stalled(env), env.LastLiveSample is DateTimeOffset t ? (env.Now - t).TotalSeconds : null, "Fix.Measure.SampleAge", [env.LastLiveSample is DateTimeOffset t2 ? I((int)(env.Now - t2).TotalSeconds) : "∞"]));

    public override Task<string> BackupAsync(IFixEnvironment env, CancellationToken ct) => Task.FromResult("");

    public override async Task<CommandResult?> ExecuteAsync(IFixEnvironment env, CancellationToken ct)
    {
        await env.RestartMonitoringAsync().ConfigureAwait(false);
        // Give the loops a moment to produce a fresh sample before verification.
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(Math.Max(4, env.Settings.PingIntervalSeconds * 2 + 1));
        while (DateTime.UtcNow < until && Stalled(env)) await Task.Delay(250, ct).ConfigureAwait(false);
        return null;
    }
}

/// <summary>App-local: live pings are paused. Resume them (undo pauses again).</summary>
public sealed class ResumeMonitoringFix : FixActionBase
{
    public override string Id => "resume-monitoring";

    public override Task<FixCandidate?> DetectAsync(IFixEnvironment env, CancellationToken ct)
        => Task.FromResult(env.Settings.LiveMonitoringEnabled ? null : Candidate("Fix.resume-monitoring.Evidence"));

    public override Task<FixMeasurement> MeasureAsync(IFixEnvironment env, CancellationToken ct)
        => Task.FromResult(new FixMeasurement(!env.Settings.LiveMonitoringEnabled, null, env.Settings.LiveMonitoringEnabled ? "Fix.Measure.MonitoringOn" : "Fix.Measure.MonitoringOff", []));

    public override Task<string> BackupAsync(IFixEnvironment env, CancellationToken ct) => Task.FromResult(env.Settings.LiveMonitoringEnabled ? "on" : "off");

    public override Task<CommandResult?> ExecuteAsync(IFixEnvironment env, CancellationToken ct)
    {
        env.UpdateSettings(s => s.LiveMonitoringEnabled = true);
        return Task.FromResult<CommandResult?>(null);
    }

    public override Task UndoAsync(string backup, IFixEnvironment env, CancellationToken ct)
    {
        env.UpdateSettings(s => s.LiveMonitoringEnabled = backup == "on");
        return Task.CompletedTask;
    }
}

/// <summary>
/// App-local: the selected test target does not answer ping or TCP, while another built-in target does.
/// Switches the app's target (an app setting — not a router or ISP repair). Undo restores the previous target.
/// </summary>
public sealed class SwitchUnreachableTargetFix : FixActionBase
{
    public override string Id => "switch-unreachable-target";

    private static async Task<bool> TargetDeadAsync(IFixEnvironment env, DiagnosticTarget t, CancellationToken ct)
    {
        var ip = await ResolveAsync(env, t.Host, ct).ConfigureAwait(false);
        if (ip is null) return true;
        if (await RepliesAsync(env, ip, 3, ct).ConfigureAwait(false) > 0) return false;
        foreach (var port in new[] { 443, 80 })
            if ((await env.Tcp.ConnectAsync(ip, port, 1000, ct).ConfigureAwait(false)).Ok) return false;
        return true;
    }

    private async Task<DiagnosticTarget?> AlternativeAsync(IFixEnvironment env, CancellationToken ct)
    {
        foreach (var t in env.Settings.Targets.Where(x => x.BuiltIn && x.Id != env.Settings.SelectedTargetId))
        {
            var ip = await ResolveAsync(env, t.Host, ct).ConfigureAwait(false);
            if (ip is not null && await RepliesAsync(env, ip, 3, ct).ConfigureAwait(false) >= 2) return t;
        }
        return null;
    }

    public override async Task<FixCandidate?> DetectAsync(IFixEnvironment env, CancellationToken ct)
    {
        if (env.Snapshot.ActiveAdapter is null) return null;
        var current = env.Settings.SelectedTarget;
        if (!await TargetDeadAsync(env, current, ct).ConfigureAwait(false)) return null;
        var alt = await AlternativeAsync(env, ct).ConfigureAwait(false);
        return alt is null ? null : Candidate("Fix.switch-unreachable-target.Evidence", current.DisplayName, alt.DisplayName) with { AffectsArgs = [current.DisplayName, alt.DisplayName] };
    }

    public override async Task<FixMeasurement> MeasureAsync(IFixEnvironment env, CancellationToken ct)
    {
        var t = env.Settings.SelectedTarget;
        bool dead = await TargetDeadAsync(env, t, ct).ConfigureAwait(false);
        return new FixMeasurement(dead, null, dead ? "Fix.Measure.TargetDead" : "Fix.Measure.TargetAlive", [t.DisplayName]);
    }

    public override Task<string> BackupAsync(IFixEnvironment env, CancellationToken ct) => Task.FromResult(env.Settings.SelectedTargetId);

    public override async Task<CommandResult?> ExecuteAsync(IFixEnvironment env, CancellationToken ct)
    {
        var alt = await AlternativeAsync(env, ct).ConfigureAwait(false) ?? throw new InvalidOperationException("No reachable alternative target");
        env.UpdateSettings(s => s.SelectedTargetId = alt.Id);
        return null;
    }

    public override Task UndoAsync(string backup, IFixEnvironment env, CancellationToken ct)
    {
        env.UpdateSettings(s => s.SelectedTargetId = backup);
        return Task.CompletedTask;
    }
}

/// <summary>App-local: the user pinned an adapter that is no longer connected, so measurements use nothing useful.</summary>
public sealed class ClearStaleAdapterFix : FixActionBase
{
    public override string Id => "clear-stale-adapter";

    private static bool Stale(IFixEnvironment env)
    {
        var pref = env.Settings.PreferredAdapterId;
        if (string.IsNullOrWhiteSpace(pref) || pref == "auto") return false;
        return !env.Snapshot.Adapters.Any(a => a.Id == pref && a.IsUp);
    }

    public override Task<FixCandidate?> DetectAsync(IFixEnvironment env, CancellationToken ct)
        => Task.FromResult(Stale(env) ? Candidate("Fix.clear-stale-adapter.Evidence") : null);

    public override Task<FixMeasurement> MeasureAsync(IFixEnvironment env, CancellationToken ct)
    {
        env.RefreshSnapshot();
        return Task.FromResult(new FixMeasurement(Stale(env), null, Stale(env) ? "Fix.Measure.AdapterMissing" : "Fix.Measure.AdapterOk", [env.Snapshot.ActiveAdapter?.Name ?? "—"]));
    }

    public override Task<string> BackupAsync(IFixEnvironment env, CancellationToken ct) => Task.FromResult(env.Settings.PreferredAdapterId);

    public override Task<CommandResult?> ExecuteAsync(IFixEnvironment env, CancellationToken ct)
    {
        env.UpdateSettings(s => s.PreferredAdapterId = "auto");
        env.RefreshSnapshot();
        return Task.FromResult<CommandResult?>(null);
    }

    public override Task UndoAsync(string backup, IFixEnvironment env, CancellationToken ct)
    {
        env.UpdateSettings(s => s.PreferredAdapterId = backup);
        env.RefreshSnapshot();
        return Task.CompletedTask;
    }
}

/// <summary>App-local: a manual gateway was entered that is outside the active subnet and does not answer, while the Windows route gateway does.</summary>
public sealed class ClearInvalidManualGatewayFix : FixActionBase
{
    public override string Id => "clear-invalid-manual-gateway";

    private static async Task<(bool Bad, IPAddress? Route)> EvaluateAsync(IFixEnvironment env, CancellationToken ct)
    {
        var s = env.Settings;
        if (string.IsNullOrWhiteSpace(s.ManualGateway) || !IPAddress.TryParse(s.ManualGateway, out var manual)) return (false, null);
        var route = env.Snapshot.DefaultRoutes.FirstOrDefault(r => !r.IsIPv6)?.NextHop ?? env.Snapshot.ActiveAdapter?.Gateways.FirstOrDefault();
        if (route is null || route.Equals(manual)) return (false, route);
        bool silent = await RepliesAsync(env, manual, 3, ct).ConfigureAwait(false) == 0;
        bool routeAnswers = await RepliesAsync(env, route, 3, ct).ConfigureAwait(false) > 0;
        // Bad = the manual entry does not answer while the Windows route gateway does.
        return (silent && routeAnswers, route);
    }

    public override async Task<FixCandidate?> DetectAsync(IFixEnvironment env, CancellationToken ct)
    {
        var (bad, route) = await EvaluateAsync(env, ct).ConfigureAwait(false);
        return bad ? Candidate("Fix.clear-invalid-manual-gateway.Evidence", env.Settings.ManualGateway, route?.ToString() ?? "?") : null;
    }

    public override async Task<FixMeasurement> MeasureAsync(IFixEnvironment env, CancellationToken ct)
    {
        var (bad, _) = await EvaluateAsync(env, ct).ConfigureAwait(false);
        return new FixMeasurement(bad, null, bad ? "Fix.Measure.GatewayManualBad" : "Fix.Measure.GatewayOk", [env.Snapshot.Gateway?.ToString() ?? "—"]);
    }

    public override Task<string> BackupAsync(IFixEnvironment env, CancellationToken ct) => Task.FromResult(env.Settings.ManualGateway);

    public override Task<CommandResult?> ExecuteAsync(IFixEnvironment env, CancellationToken ct)
    {
        env.UpdateSettings(s => s.ManualGateway = "");
        env.RefreshSnapshot();
        return Task.FromResult<CommandResult?>(null);
    }

    public override Task UndoAsync(string backup, IFixEnvironment env, CancellationToken ct)
    {
        env.UpdateSettings(s => s.ManualGateway = backup);
        env.RefreshSnapshot();
        return Task.CompletedTask;
    }
}

/// <summary>App-local: the configured DNS test name does not resolve, but the default reference name does.</summary>
public sealed class ResetDnsTestHostFix : FixActionBase
{
    public const string DefaultHost = "example.com";
    public override string Id => "reset-dns-test-host";

    private static async Task<bool> BrokenAsync(IFixEnvironment env, CancellationToken ct)
    {
        var host = env.Settings.DnsTestHost;
        if (string.Equals(host, DefaultHost, StringComparison.OrdinalIgnoreCase)) return false;
        var mine = await env.Dns.ResolveAsync(host, 2500, ct).ConfigureAwait(false);
        if (mine.Success) return false;
        var reference = await env.Dns.ResolveAsync(DefaultHost, 2500, ct).ConfigureAwait(false);
        return reference.Success;
    }

    public override async Task<FixCandidate?> DetectAsync(IFixEnvironment env, CancellationToken ct)
        => await BrokenAsync(env, ct).ConfigureAwait(false) ? Candidate("Fix.reset-dns-test-host.Evidence", env.Settings.DnsTestHost, DefaultHost) : null;

    public override async Task<FixMeasurement> MeasureAsync(IFixEnvironment env, CancellationToken ct)
    {
        var r = await env.Dns.ResolveAsync(env.Settings.DnsTestHost, 2500, ct).ConfigureAwait(false);
        return new FixMeasurement(!r.Success, r.Success ? r.ElapsedMs : null, r.Success ? "Fix.Measure.DnsOk" : "Fix.Measure.DnsFail", [env.Settings.DnsTestHost, F(r.ElapsedMs)]);
    }

    public override Task<string> BackupAsync(IFixEnvironment env, CancellationToken ct) => Task.FromResult(env.Settings.DnsTestHost);

    public override Task<CommandResult?> ExecuteAsync(IFixEnvironment env, CancellationToken ct)
    {
        env.UpdateSettings(s => s.DnsTestHost = DefaultHost);
        return Task.FromResult<CommandResult?>(null);
    }

    public override Task UndoAsync(string backup, IFixEnvironment env, CancellationToken ct)
    {
        env.UpdateSettings(s => s.DnsTestHost = backup);
        return Task.CompletedTask;
    }
}

/// <summary>
/// Windows (user level, no admin): name resolution fails or is very slow while the internet target answers by IP,
/// so the problem is DNS-specific. Clears the Windows DNS client cache with "ipconfig /flushdns". Not an optimizer;
/// cannot be undone (the cache refills by itself), so it always needs explicit approval.
/// </summary>
public sealed class FlushDnsCacheFix : FixActionBase
{
    public const double SlowMs = 800;
    public override string Id => "flush-dns-cache";
    public override FixScope Scope => FixScope.WindowsUser;
    public override FixRisk Risk => FixRisk.Low;
    public override bool CanUndo => false;

    private static async Task<(bool Problem, DnsCheckResult R)> ProbeAsync(IFixEnvironment env, CancellationToken ct)
    {
        var samples = new List<DnsCheckResult>();
        for (int i = 0; i < 3; i++)
        {
            ct.ThrowIfCancellationRequested();
            samples.Add(await env.Dns.ResolveAsync(env.Settings.DnsTestHost, 3000, ct).ConfigureAwait(false));
        }
        var r = samples.OrderBy(x => x.Success ? x.ElapsedMs : double.MaxValue).ElementAt(1);
        return (samples.All(x => !x.Success || x.ElapsedMs >= SlowMs), r);
    }

    public override async Task<FixCandidate?> DetectAsync(IFixEnvironment env, CancellationToken ct)
    {
        if (env.Snapshot.ActiveAdapter is null) return null;
        var (problem, r) = await ProbeAsync(env, ct).ConfigureAwait(false);
        if (!problem) return null;
        // DNS-specific only if the internet answers by IP.
        var ip = IPAddress.TryParse(env.Settings.SelectedTarget.Host, out var t) ? t : env.Settings.Targets.Select(x => IPAddress.TryParse(x.Host, out var a) ? a : null).FirstOrDefault(a => a is not null);
        if (ip is null) return null;
        if (await RepliesAsync(env, ip, 3, ct).ConfigureAwait(false) == 0 &&
            !(await env.Tcp.ConnectAsync(ip, 443, 1500, ct).ConfigureAwait(false)).Ok) return null;
        return Candidate(r.Success ? "Fix.flush-dns-cache.EvidenceSlow" : "Fix.flush-dns-cache.EvidenceFail", r.HostName, F(r.ElapsedMs), ip.ToString());
    }

    public override async Task<FixMeasurement> MeasureAsync(IFixEnvironment env, CancellationToken ct)
    {
        var (problem, r) = await ProbeAsync(env, ct).ConfigureAwait(false);
        return new FixMeasurement(problem, r.Success ? r.ElapsedMs : null, r.Success ? "Fix.Measure.DnsOk" : "Fix.Measure.DnsFail", [r.HostName, F(r.ElapsedMs)]);
    }

    public override Task<string> BackupAsync(IFixEnvironment env, CancellationToken ct) => Task.FromResult("");

    public override async Task<CommandResult?> ExecuteAsync(IFixEnvironment env, CancellationToken ct)
        => await env.Commands.RunAsync("ipconfig", ["/flushdns"], elevated: false, TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
}

/// <summary>
/// Windows (administrator, may briefly disconnect): the active adapter has only a self-assigned 169.254.x.x address
/// while DHCP is enabled. Requests a new lease with "ipconfig /renew &lt;adapter&gt;" after a UAC prompt.
/// </summary>
public sealed class RenewDhcpLeaseFix : FixActionBase
{
    public override string Id => "renew-dhcp";
    public override FixScope Scope => FixScope.WindowsAdmin;
    public override FixRisk Risk => FixRisk.Medium;
    public override bool MayDisrupt => true;
    public override bool RequiresElevation => true;
    public override bool CanUndo => false;

    private static AdapterInfo? Apipa(IFixEnvironment env) =>
        DhcpRepairEvidence.NeedsRepair(env.Snapshot.ActiveAdapter) ? env.Snapshot.ActiveAdapter : null;

    public override Task<FixCandidate?> DetectAsync(IFixEnvironment env, CancellationToken ct)
    {
        var a = Apipa(env);
        return Task.FromResult(a is null ? null : Candidate("Fix.renew-dhcp.Evidence", a.Name) with { AffectsArgs = [a.Name] });
    }

    public override Task<string?> CheckPreconditionsAsync(IFixEnvironment env, CancellationToken ct)
    {
        env.RefreshSnapshot();
        return Task.FromResult(env.IsGaming ? "Fix.Pre.Gaming" : Apipa(env) is null ? "Fix.Pre.NoLongerNeeded" : null);
    }

    public override Task<FixMeasurement> MeasureAsync(IFixEnvironment env, CancellationToken ct)
    {
        env.RefreshSnapshot();
        var a = env.Snapshot.ActiveAdapter;
        bool healthy = a is { IsUp: true } && a.HasGateway && a.Addresses.Any(x => !x.IsIPv6 && !x.IsApipa);
        return Task.FromResult(new FixMeasurement(!healthy, null, healthy ? "Fix.Measure.AddressOk" : "Fix.Measure.AddressApipa", [a?.Name ?? "—"]));
    }

    public override Task<string> BackupAsync(IFixEnvironment env, CancellationToken ct) => Task.FromResult(Apipa(env)?.Name ?? "");

    public override async Task<CommandResult?> ExecuteAsync(IFixEnvironment env, CancellationToken ct)
    {
        var a = Apipa(env) ?? throw new InvalidOperationException("No APIPA adapter");
        var r = await env.Commands.RunAsync("ipconfig", ["/renew", a.Name], elevated: true, TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
        if (r.Started && !r.ElevationDenied) await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false); // let Windows apply the lease
        return r;
    }
}

public static class FixCatalog
{
    public static IReadOnlyList<IFixAction> CreateAll(IFixJournal? journal = null) =>
    [
        new RestartMonitoringFix(),
        new ResumeMonitoringFix(),
        new ClearStaleAdapterFix(),
        new ClearInvalidManualGatewayFix(),
        new ResetDnsTestHostFix(),
        new SwitchUnreachableTargetFix(),
        new FlushDnsCacheFix(),
        new RenewDhcpLeaseFix(),
        new RestartAdapterFix(journal),
    ];

    /// <summary>Only these may ever run unattended (Auto-Heal), and only when the user allowlists them.</summary>
    public static readonly IReadOnlySet<string> AutoHealEligible = new HashSet<string>
    {
        "restart-monitoring", "clear-stale-adapter", "switch-unreachable-target", "reset-dns-test-host", "clear-invalid-manual-gateway",
    };
}
