using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using NetworkBeast.Core.Abstractions;
using NetworkBeast.Core.Remediation;

namespace NetworkBeast.Infrastructure.Windows;

/// <summary>
/// Runs only an explicit allowlist of documented Windows tools with validated arguments:
///   ipconfig /flushdns              (user level)
///   ipconfig /renew "&lt;adapter&gt;" (administrator; a UAC prompt is shown for this command only)
/// Anything else is refused. The GUI itself never runs elevated.
/// </summary>
public sealed class AllowlistedCommandRunner(IAppLog log, Func<IReadOnlyList<string>>? protectedGames = null) : ICommandRunner
{
    private static string ToolPath(string tool) => tool switch
    {
        "ipconfig" => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "ipconfig.exe"),
        "powershell" => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe"),
        _ => throw new InvalidOperationException("Tool not allowlisted: " + tool),
    };

    public static bool IsAllowed(string tool, IReadOnlyList<string> args, bool elevated)
    {
        if (tool == "restart-adapter") return elevated && args.Count == 1 && Guid.TryParse(args[0], out var id) && id != Guid.Empty;
        if (tool != "ipconfig" || args.Count == 0) return false;
        return args[0] switch
        {
            "/flushdns" => args.Count == 1 && !elevated,
            "/renew" => args.Count == 2 && elevated && IsSafeAdapterName(args[1]),
            _ => false,
        };
    }

    private static bool IsSafeAdapterName(string s) =>
        s.Length is > 0 and <= 256 && !string.IsNullOrWhiteSpace(s) && !s.Any(c => char.IsControl(c) || c is '"' or '&' or '|' or '<' or '>' or '^' or '%' or '*' or '?' or '[' or ']');

    private static string Quote(string value) => "'" + value.Replace("'", "''") + "'";

    // Encoded fixed scripts: no shell text, paths or PowerShell supplied by the user can be executed.
    private string ElevatedScript(string tool, IReadOnlyList<string> args)
    {
        string games = string.Join(',', (protectedGames?.Invoke() ?? []).Select(Quote));
        string guard = "$games=@(" + games + "); if ($games.Count -gt 0 -and @(Get-Process | Where-Object { $games -contains $_.ProcessName }).Count -gt 0) { exit 73 }; ";
        string select = tool == "restart-adapter"
            ? "[guid]$_.InterfaceGuid -eq [guid]" + Quote(Guid.Parse(args[0]).ToString("D"))
            : "$_.Name -eq " + Quote(args[1]);
        string prefix = "$ErrorActionPreference='Stop'; " + guard +
            "$adapter=@(Get-NetAdapter -Physical | Where-Object { " + select + " }); " +
            "if ($adapter.Count -ne 1 -or $adapter[0].Status -ne 'Up') { exit 74 }; " +
            "if ((Get-NetIPInterface -InterfaceIndex $adapter[0].ifIndex -AddressFamily IPv4).Dhcp -ne 'Enabled') { exit 74 }; " + guard;
        if (tool == "restart-adapter")
            return prefix + "try { $adapter[0] | Restart-NetAdapter -Confirm:$false -ErrorAction Stop } finally { $adapter[0] | Enable-NetAdapter -Confirm:$false -ErrorAction Stop }; exit 0";
        return prefix + "& " + Quote(ToolPath("ipconfig")) + " '/renew' " + Quote(args[1]) + "; exit $LASTEXITCODE";
    }

    public async Task<CommandResult> RunAsync(string tool, IReadOnlyList<string> args, bool elevated, TimeSpan timeout, CancellationToken ct)
    {
        if (!IsAllowed(tool, args, elevated)) throw new InvalidOperationException("Command not allowlisted.");
        ct.ThrowIfCancellationRequested();
        var psi = new ProcessStartInfo(ToolPath(elevated ? "powershell" : tool))
        {
            UseShellExecute = elevated,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardOutput = !elevated,
        };
        if (elevated)
        {
            psi.Verb = "runas";
            var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(ElevatedScript(tool, args)));
            psi.Arguments = "-NoProfile -NonInteractive -EncodedCommand " + encoded;
        }
        else foreach (var a in args) psi.ArgumentList.Add(a);

        log.Info($"Running allowlisted command: {tool} {args[0]} (elevated={elevated})");
        Process? p;
        try { p = Process.Start(psi); }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { return new CommandResult(false, -1, true, ""); } // user declined UAC
        catch (Win32Exception ex) { log.Error("Command could not start", ex); return new CommandResult(false, -1, false, ""); }
        if (p is null) return new CommandResult(false, -1, false, "");
        using (p)
        {
            var output = elevated ? Task.FromResult("") : p.StandardOutput.ReadToEndAsync(ct);
            // Let an elevated reconnect finish its enable step even when the UI cancels.
            // Never kill it between disable and enable. The script checks for games again after UAC.
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(elevated ? CancellationToken.None : ct);
            cts.CancelAfter(timeout);
            try { await p.WaitForExitAsync(cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                if (!elevated) { try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } }
                if (ct.IsCancellationRequested) throw;
                return new CommandResult(true, -2, false, "timeout");
            }
            string text = "";
            try { text = await output.ConfigureAwait(false); } catch { }
            return new CommandResult(true, p.ExitCode, false, text.Length > 2000 ? text[..2000] : text);
        }
    }
}
