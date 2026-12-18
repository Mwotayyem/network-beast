using System.Windows;
using NetworkBeast.Core.Abstractions;
using NetworkBeast.Core.Models;
using NetworkBeast.Core.Monitoring;
using NetworkBeast.Core.Remediation;

namespace NetworkBeast.App.Services;

/// <summary>Real environment for fixes: the live engine, persisted settings and the allowlisted command runner.</summary>
public sealed class AppFixEnvironment(MonitoringEngine engine, SettingsService settings, IPingClient ping, IDnsProbe dns, ITcpProbe tcp, ICommandRunner commands, LiveMetrics metrics) : IFixEnvironment
{
    public DateTimeOffset Now => DateTimeOffset.Now;
    public NetworkSnapshot Snapshot => engine.Snapshot;
    public void RefreshSnapshot() => engine.RefreshSnapshotNow();
    public AppSettings Settings => settings.Current;

    /// <summary>Settings changes raise UI events, so they are applied on the UI thread.</summary>
    public void UpdateSettings(Action<AppSettings> mutate)
    {
        var d = Application.Current?.Dispatcher;
        if (d is null || d.CheckAccess()) settings.Update(mutate);
        else d.Invoke(() => settings.Update(mutate));
    }

    public bool IsGaming { get { engine.PollGameOnce(); return engine.IsGaming; } }
    public bool MonitoringRunning => engine.IsRunning;
    public DateTimeOffset? LastLiveSample => engine.LastLiveSample;
    public Task RestartMonitoringAsync() => engine.RestartAsync();
    public ScanReport? LastScan => metrics.LastScan;
    public IPingClient Ping => ping;
    public IDnsProbe Dns => dns;
    public ITcpProbe Tcp => tcp;
    public ICommandRunner Commands => commands;
}
