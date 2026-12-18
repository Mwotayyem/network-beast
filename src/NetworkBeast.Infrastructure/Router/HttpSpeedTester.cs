using System.Diagnostics;
using NetworkBeast.Core.Abstractions;
using NetworkBeast.Core.Models;

namespace NetworkBeast.Infrastructure.Router;

/// <summary>
/// Manual, bounded download from a URL the user supplied. Stops at the byte cap or time cap,
/// whichever comes first. Data is discarded. No third-party service is assumed.
/// </summary>
public sealed class HttpSpeedTester(IClock clock) : ISpeedTester
{
    public async Task<SpeedTestResult> RunDownloadAsync(Uri url, long maxBytes, TimeSpan maxDuration, IProgress<double>? progressMbps, CancellationToken ct)
    {
        if (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps)
            throw new ArgumentException("Only http/https URLs are allowed.", nameof(url));

        using var handler = new SocketsHttpHandler { AutomaticDecompression = System.Net.DecompressionMethods.None, MaxAutomaticRedirections = 3 };
        using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true, NoStore = true };
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(maxDuration + TimeSpan.FromSeconds(5));

        using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);

        var buffer = new byte[64 * 1024];
        long total = 0;
        var sw = Stopwatch.StartNew();
        var lastReport = TimeSpan.Zero;
        try
        {
            while (total < maxBytes && sw.Elapsed < maxDuration)
            {
                int toRead = (int)Math.Min(buffer.Length, maxBytes - total);
                int n = await stream.ReadAsync(buffer.AsMemory(0, toRead), cts.Token).ConfigureAwait(false);
                if (n == 0) break;
                total += n;
                if (sw.Elapsed - lastReport > TimeSpan.FromMilliseconds(250))
                {
                    lastReport = sw.Elapsed;
                    progressMbps?.Report(total * 8 / sw.Elapsed.TotalSeconds / 1_000_000);
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { /* time cap hit while waiting */ }
        sw.Stop();

        double secs = Math.Max(sw.Elapsed.TotalSeconds, 0.001);
        return new SpeedTestResult
        {
            Time = clock.Now,
            Source = SpeedTestSource.BoundedHttpDownload,
            DownMbps = total > 0 ? Math.Round(total * 8 / secs / 1_000_000, 1) : null,
            BytesTransferred = total,
            DurationSeconds = Math.Round(secs, 2),
            Note = url.Host,
        };
    }
}
