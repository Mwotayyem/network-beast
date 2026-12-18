using System.Net;
using NetworkBeast.Core.Abstractions;
using NetworkBeast.Core.Models;

namespace NetworkBeast.Core.Diagnostics;

public sealed record LoadedLatencyOutcome(SpeedTestResult Result, RttStats Idle, RttStats Loaded, Finding? Finding);

/// <summary>
/// Manual, opt-in, bounded test: measures idle RTT, then RTT while a bounded download runs.
/// A large increase suggests queueing (bufferbloat) is possible — it does not prove it.
/// </summary>
public sealed class LoadedLatencyTest(ISpeedTester tester, IPingClient ping)
{
    public const double IncreaseThresholdMs = 30;

    public async Task<LoadedLatencyOutcome> RunAsync(Uri url, long maxBytes, TimeSpan maxDuration, IPAddress? rttTarget, IProgress<double>? progressMbps, CancellationToken ct)
    {
        var idle = new List<ProbeResult>();
        if (rttTarget is not null)
        {
            for (int i = 0; i < 5; i++)
            {
                idle.Add(await ping.PingAsync(rttTarget, 1000, ct).ConfigureAwait(false));
                await Task.Delay(200, ct).ConfigureAwait(false);
            }
        }

        var loaded = new List<ProbeResult>();
        using var pingCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pingLoop = rttTarget is null ? Task.CompletedTask : Task.Run(async () =>
        {
            try
            {
                while (!pingCts.IsCancellationRequested)
                {
                    var r = await ping.PingAsync(rttTarget, 1000, pingCts.Token).ConfigureAwait(false);
                    if (r.Status != ProbeStatus.Cancelled) lock (loaded) loaded.Add(r);
                    await Task.Delay(250, pingCts.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
        }, CancellationToken.None);

        SpeedTestResult result;
        try
        {
            result = await tester.RunDownloadAsync(url, maxBytes, maxDuration, progressMbps, ct).ConfigureAwait(false);
        }
        finally
        {
            pingCts.Cancel();
            await pingLoop.ConfigureAwait(false);
        }

        var idleStats = RttStatistics.Compute(idle);
        RttStats loadedStats;
        lock (loaded) loadedStats = RttStatistics.Compute(loaded);
        result = result with { IdleRttMs = idleStats.MedianMs, LoadedRttMs = loadedStats.MedianMs };

        Finding? finding = null;
        if (idleStats.MedianMs is double i0 && loadedStats.MedianMs is double l0 && l0 - i0 >= IncreaseThresholdMs)
        {
            finding = new Finding
            {
                RuleId = "loaded-latency",
                Severity = FindingSeverity.Attention,
                TitleKey = "F.Bufferbloat.Title",
                EvidenceKey = "F.Bufferbloat.Evidence",
                EvidenceArgs = [i0.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture), l0.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)],
                CaveatKey = "F.Bufferbloat.Caveat",
                ActionKey = "F.Bufferbloat.Action",
            };
        }
        return new LoadedLatencyOutcome(result, idleStats, loadedStats, finding);
    }
}
