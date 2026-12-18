using System.Net.Sockets;
using NetworkBeast.Core.Models;

namespace NetworkBeast.Core.Remediation;

internal static class DhcpRepairEvidence
{
    public static bool NeedsRepair(AdapterInfo? a) => a is
        { IsUp: true, DhcpEnabled: true, LikelyVirtual: false, Class: AdapterClass.Physical, Media: AdapterMedia.Ethernet or AdapterMedia.WiFi }
        && !a.Addresses.Any(x => x.IsIPv6 && !x.IsLinkLocal && !System.Net.IPAddress.IsLoopback(x.Address))
        && (a.HasApipaOnly || (!a.Addresses.Any(x => x.Address.AddressFamily == AddressFamily.InterNetwork) && !a.HasGateway));
}

/// <summary>Second-line, manual repair: restart one physical NIC only after its DHCP renewal failed recently.</summary>
public sealed class RestartAdapterFix(IFixJournal? journal) : FixActionBase
{
    public override string Id => "restart-adapter";
    public override FixScope Scope => FixScope.WindowsAdmin;
    public override FixRisk Risk => FixRisk.Medium;
    public override bool MayDisrupt => true;
    public override bool RequiresElevation => true;
    // A restart cannot restore a prior lease/session, and must not be advertised as undoable.
    public override bool CanUndo => false;

    private static AdapterInfo? Target(IFixEnvironment env) =>
        DhcpRepairEvidence.NeedsRepair(env.Snapshot.ActiveAdapter) && Guid.TryParse(env.Snapshot.ActiveAdapter?.Id, out _)
            ? env.Snapshot.ActiveAdapter : null;

    private bool RenewalFailed(IFixEnvironment env, AdapterInfo a) => journal?.GetFixAttempts(100)
        .Where(x => x.ActionId == "renew-dhcp" && x.TargetAdapterId == a.Id)
        .OrderByDescending(x => x.Started).FirstOrDefault() is { } last
        && env.Now - last.Finished >= TimeSpan.Zero && env.Now - last.Finished <= TimeSpan.FromMinutes(15)
        && last.Outcome is FixOutcome.NoMeasurableChange or FixOutcome.Worse or FixOutcome.Failed;

    public override Task<FixCandidate?> DetectAsync(IFixEnvironment env, CancellationToken ct)
    {
        var a = Target(env);
        return Task.FromResult(a is null || !RenewalFailed(env, a) ? null :
            Candidate("Fix.restart-adapter.Evidence", a.Name) with { AffectsArgs = [a.Name] });
    }

    public override Task<string?> CheckPreconditionsAsync(IFixEnvironment env, CancellationToken ct)
    {
        env.RefreshSnapshot();
        var a = Target(env);
        return Task.FromResult(env.IsGaming ? "Fix.Pre.Gaming" : a is null || !RenewalFailed(env, a) ? "Fix.Pre.NoLongerNeeded" : null);
    }

    public override Task<FixMeasurement> MeasureAsync(IFixEnvironment env, CancellationToken ct)
    {
        env.RefreshSnapshot();
        var a = env.Snapshot.ActiveAdapter;
        bool healthy = a is { IsUp: true } && a.HasUsableAddress && a.HasGateway;
        return Task.FromResult(new FixMeasurement(!healthy, null, healthy ? "Fix.Measure.AddressOk" : "Fix.Measure.AddressApipa", [a?.Name ?? "—"]));
    }

    public override Task<string> BackupAsync(IFixEnvironment env, CancellationToken ct) => Task.FromResult(Target(env)?.Id ?? "");

    public override async Task<CommandResult?> ExecuteAsync(IFixEnvironment env, CancellationToken ct)
    {
        var a = Target(env) ?? throw new InvalidOperationException("No eligible physical DHCP adapter");
        var result = await env.Commands.RunAsync("restart-adapter", [Guid.Parse(a.Id).ToString("D")], true, TimeSpan.FromSeconds(45), ct).ConfigureAwait(false);
        if (result is { Started: true, ExitCode: 0 })
        {
            // Wait for this same NIC, not for another route that happened to come up.
            for (int i = 0; i < 15; i++)
            {
                ct.ThrowIfCancellationRequested();
                env.RefreshSnapshot();
                var current = env.Snapshot.Adapters.FirstOrDefault(x => x.Id == a.Id);
                if (current is { IsUp: true } && current.HasUsableAddress && current.HasGateway) break;
                await Task.Delay(1000, ct).ConfigureAwait(false);
            }
        }
        return result;
    }
}
