using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NetworkBeast.App.Services;
using NetworkBeast.Core.Abstractions;
using NetworkBeast.Core.Actions;
using NetworkBeast.Core.Export;
using NetworkBeast.Core.History;
using NetworkBeast.Core.Localization;
using NetworkBeast.Core.Models;
using NetworkBeast.Core.Monitoring;
using static NetworkBeast.App.Localization.Strings;

namespace NetworkBeast.App.ViewModels;

/// <summary>A dropdown-backed setting. Keeps an existing non-preset value as an option so nothing is lost.</summary>
public sealed partial class OptionSetting<T> : ObservableObject where T : notnull
{
    private readonly Action<T> _apply;
    private bool _suppress;

    public OptionSetting(Action<T> apply) => _apply = apply;

    [ObservableProperty] private List<Choice<T>> _options = [];
    [ObservableProperty] private Choice<T>? _selected;

    partial void OnSelectedChanged(Choice<T>? value)
    {
        if (!_suppress && value is not null) _apply(value.Value);
    }

    public void Reset(IEnumerable<T> presets, Func<T, string> display, T current)
    {
        var values = presets.ToList();
        if (!values.Contains(current)) values.Add(current);
        _suppress = true;
        try
        {
            Options = values.Select(v => new Choice<T>(v, display(v))).ToList();
            Selected = Options.First(o => EqualityComparer<T>.Default.Equals(o.Value, current));
        }
        finally { _suppress = false; }
    }
}

public sealed record LicenseRow(string Component, string License, string Use);

public sealed partial class SettingsViewModel : ViewModelBase
{
    private readonly SettingsService _settings;
    private readonly MonitoringEngine _engine;
    private readonly IHistoryStore _history;
    private readonly DialogService _dialogs;
    private readonly ToastService _toasts;
    private readonly ISafeAction _startup;
    private readonly IAppLog _log;
    private readonly string _logPath;
    private readonly string _dataRoot;

    public SettingsViewModel(SettingsService settings, MonitoringEngine engine, IHistoryStore history, DialogService dialogs, ToastService toasts,
        ISafeAction startupAction, IAppLog log, string dataRoot, string logPath)
    {
        _settings = settings; _engine = engine; _history = history; _dialogs = dialogs; _toasts = toasts; _startup = startupAction; _log = log;
        _dataRoot = dataRoot; _logPath = logPath;

        Language = new(v => { _settings.Update(s => s.Language = v); Localizer.SetLanguage(v); });
        Theme = new(v => { _settings.Update(s => s.Theme = v); ThemeService.Apply(v); });
        Motion = new(v => _settings.Update(s => s.Motion = v));
        PingInterval = new(v => _settings.Update(s => s.PingIntervalSeconds = v));
        ThroughputInterval = new(v => _settings.Update(s => s.ThroughputIntervalMs = v));
        ProbeTimeout = new(v => _settings.Update(s => s.ProbeTimeoutMs = v));
        ScanProbes = new(v => _settings.Update(s => s.ScanProbeCount = v));
        GamingPing = new(v => _settings.Update(s => s.GamingPingIntervalSeconds = v));
        GamingThroughput = new(v => _settings.Update(s => s.GamingThroughputIntervalMs = v));
        Profile = new(v => _settings.Update(s => s.Profile = v));
        DeviceRetention = new(v => _settings.Update(s => s.DeviceRetentionDays = v));
        CpuBackoff = new(v => _settings.Update(s => s.CpuBackoffPercent = v));
        Retention = new(v => { _settings.Update(s => s.RetentionDays = v); try { _history.Purge(DateTimeOffset.Now.AddDays(-v)); } catch { } });
        SpeedMaxMb = new(v => _settings.Update(s => s.SpeedTestMaxMegabytes = v));
        SpeedMaxSec = new(v => _settings.Update(s => s.SpeedTestMaxSeconds = v));
        Licenses = AppInfo.Licenses();
        Reload();
    }

    public OptionSetting<AppLanguage> Language { get; }
    public OptionSetting<AppTheme> Theme { get; }
    public OptionSetting<MotionPreference> Motion { get; }
    public OptionSetting<int> PingInterval { get; }
    public OptionSetting<int> ThroughputInterval { get; }
    public OptionSetting<int> ProbeTimeout { get; }
    public OptionSetting<int> ScanProbes { get; }
    public OptionSetting<int> GamingPing { get; }
    public OptionSetting<int> GamingThroughput { get; }
    public OptionSetting<Core.Metrics.UseProfile> Profile { get; }
    public OptionSetting<int> DeviceRetention { get; }
    public OptionSetting<double> CpuBackoff { get; }
    public OptionSetting<int> Retention { get; }
    public OptionSetting<int> SpeedMaxMb { get; }
    public OptionSetting<int> SpeedMaxSec { get; }
    public ObservableCollection<DiagnosticTarget> Targets { get; } = [];
    public IReadOnlyList<LicenseRow> Licenses { get; }

    [ObservableProperty] private bool _notifications;
    [ObservableProperty] private bool _simpleMode;
    [ObservableProperty] private bool _explainSimply;
    [ObservableProperty] private bool _deviceAutoRefresh;
    [ObservableProperty] private bool _deviceAnnouncements;
    [ObservableProperty] private bool _deviceReachability;
    [ObservableProperty] private bool _deviceNotifyNew;
    [ObservableProperty] private bool _showDevicesOnMap;
    [ObservableProperty] private bool _deviceConsent;
    private bool _loading;
    [ObservableProperty] private bool _liveMonitoring;
    [ObservableProperty] private bool _minimizeToTray;
    [ObservableProperty] private bool _startWithWindows;
    [ObservableProperty] private bool _demoMode;
    [ObservableProperty] private bool _demoRestartNeeded;
    [ObservableProperty] private string _dnsTestHost = "";
    [ObservableProperty] private string _speedUrl = "";
    [ObservableProperty] private string _newTargetName = "";
    [ObservableProperty] private string _newTargetHost = "";
    [ObservableProperty] private string _targetStatus = "";
    [ObservableProperty] private string _startupStatus = "";
    [ObservableProperty] private string _resourceText = "";
    [ObservableProperty] private string _versionText = "";

    public string DataFolder => _dataRoot;
    public string SettingsFile => _settings.Path;

    public void Reload()
    {
        var s = _settings.Current;
        string ms(int v) => v.ToString(CultureInfo.InvariantCulture) + " ms";
        string sec(int v) => v.ToString(CultureInfo.InvariantCulture) + " s";
        Language.Reset(Enum.GetValues<AppLanguage>(), v => Localizer.Enum(v), s.Language);
        Theme.Reset(Enum.GetValues<AppTheme>(), v => Localizer.Enum(v), s.Theme);
        Motion.Reset(Enum.GetValues<MotionPreference>(), v => Localizer.Enum(v), s.Motion);
        PingInterval.Reset([1, 2, 5, 10, 30], sec, s.PingIntervalSeconds);
        ThroughputInterval.Reset([500, 1000, 2000, 5000], v => (v / 1000.0).ToString("0.#", CultureInfo.InvariantCulture) + " s", s.ThroughputIntervalMs);
        ProbeTimeout.Reset([500, 1000, 2000, 3000], ms, s.ProbeTimeoutMs);
        ScanProbes.Reset([5, 10, 20, 30], v => LF("Settings.Probes", v.ToString(CultureInfo.InvariantCulture)), s.ScanProbeCount);
        GamingPing.Reset([3, 5, 10, 30], sec, s.GamingPingIntervalSeconds);
        GamingThroughput.Reset([2000, 3000, 5000, 10000], v => (v / 1000.0).ToString("0.#", CultureInfo.InvariantCulture) + " s", s.GamingThroughputIntervalMs);
        Profile.Reset(Enum.GetValues<Core.Metrics.UseProfile>(), v => Localizer.Enum(v), s.Profile);
        DeviceRetention.Reset([7, 30, 90, 180, 365], v => LF("Settings.Days", v.ToString(CultureInfo.InvariantCulture)), s.DeviceRetentionDays);
        CpuBackoff.Reset([1, 2, 3, 5, 10], v => v.ToString("0.#", CultureInfo.InvariantCulture) + "%", s.CpuBackoffPercent);
        Retention.Reset([7, 14, 30, 90, 180, 365], v => LF("Settings.Days", v.ToString(CultureInfo.InvariantCulture)), s.RetentionDays);
        SpeedMaxMb.Reset([5, 10, 25, 50, 100], v => v.ToString(CultureInfo.InvariantCulture) + " MB", s.SpeedTestMaxMegabytes);
        SpeedMaxSec.Reset([5, 10, 15, 30], sec, s.SpeedTestMaxSeconds);
        _loading = true;
        try
        {
            Notifications = s.NotificationsEnabled;
            LiveMonitoring = s.LiveMonitoringEnabled;
            MinimizeToTray = s.MinimizeToTray;
            DemoMode = s.DemoMode;
            SimpleMode = s.SimpleMode;
            ExplainSimply = s.ExplainSimply;
            DeviceAutoRefresh = s.DeviceAutoRefresh;
            DeviceAnnouncements = s.DeviceUseAnnouncements;
            DeviceReachability = s.DeviceCheckReachability;
            DeviceNotifyNew = s.DeviceNotifyNew;
            ShowDevicesOnMap = s.ShowDevicesOnMap;
            DeviceConsent = s.DeviceDiscoveryConsent;
        }
        finally { _loading = false; }
        DemoRestartNeeded = s.DemoMode != _engine.IsSimulated;
        StartWithWindows = SafeVerifyStartup();
        DnsTestHost = s.DnsTestHost;
        SpeedUrl = s.SpeedTestUrl;
        Targets.Clear();
        foreach (var t in s.Targets) Targets.Add(t);
        VersionText = LF("About.Version", AppInfo.Version, Environment.Version.ToString(), RuntimeEnvironment());
    }

    private static string RuntimeEnvironment() => System.Runtime.InteropServices.RuntimeInformation.OSDescription;

    private bool SafeVerifyStartup()
    {
        try { return _startup.Verify(true); } catch { return false; }
    }

    private void Set(Action<AppSettings> a) { if (!_loading) _settings.Update(a); }
    partial void OnNotificationsChanged(bool value) => Set(s => s.NotificationsEnabled = value);
    partial void OnLiveMonitoringChanged(bool value) => Set(s => s.LiveMonitoringEnabled = value);
    partial void OnMinimizeToTrayChanged(bool value) => Set(s => s.MinimizeToTray = value);
    partial void OnSimpleModeChanged(bool value) => Set(s => s.SimpleMode = value);
    partial void OnExplainSimplyChanged(bool value) => Set(s => s.ExplainSimply = value);
    partial void OnDeviceAutoRefreshChanged(bool value) => Set(s => s.DeviceAutoRefresh = value);
    partial void OnDeviceAnnouncementsChanged(bool value) => Set(s => s.DeviceUseAnnouncements = value);
    partial void OnDeviceReachabilityChanged(bool value) => Set(s => s.DeviceCheckReachability = value);
    partial void OnDeviceNotifyNewChanged(bool value) => Set(s => s.DeviceNotifyNew = value);
    partial void OnShowDevicesOnMapChanged(bool value) => Set(s => s.ShowDevicesOnMap = value);
    partial void OnDemoModeChanged(bool value)
    {
        Set(s => s.DemoMode = value);
        DemoRestartNeeded = value != _engine.IsSimulated;
    }

    [RelayCommand]
    private void SaveDnsHost()
    {
        var h = DnsTestHost.Trim();
        if (Uri.CheckHostName(h) is UriHostNameType.Unknown) { TargetStatus = L("Settings.InvalidHost"); return; }
        _settings.Update(s => s.DnsTestHost = h);
        TargetStatus = L("Settings.Saved");
    }

    [RelayCommand]
    private void SaveSpeedUrl()
    {
        var u = SpeedUrl.Trim();
        if (u.Length > 0 && !(Uri.TryCreate(u, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)))
        { TargetStatus = L("Settings.InvalidUrl"); return; }
        _settings.Update(s => s.SpeedTestUrl = u);
        TargetStatus = L("Settings.Saved");
    }

    [RelayCommand]
    private void AddTarget()
    {
        var host = NewTargetHost.Trim();
        var name = NewTargetName.Trim();
        if (Uri.CheckHostName(host) is UriHostNameType.Unknown) { TargetStatus = L("Settings.InvalidHost"); return; }
        if (name.Length == 0) name = host;
        var t = new DiagnosticTarget("custom-" + Guid.NewGuid().ToString("N")[..8], name, host);
        _settings.Update(s => s.Targets = [.. s.Targets, t]);
        NewTargetHost = NewTargetName = "";
        TargetStatus = L("Settings.TargetAdded");
        Reload();
    }

    [RelayCommand]
    private void RemoveTarget(DiagnosticTarget? t)
    {
        if (t is null || t.BuiltIn) return;
        _settings.Update(s => s.Targets = s.Targets.Where(x => x.Id != t.Id).ToList());
        Reload();
    }

    [RelayCommand]
    private async Task ToggleStartupAsync()
    {
        bool desired = !SafeVerifyStartup();
        var d = _startup.Describe(desired);
        bool ok = await _dialogs.ConfirmAsync(L(d.TitleKey), desired ? L("Startup.EnableBody") : L("Startup.DisableBody"), L("Common.Apply"), false,
        [
            new DetailRow(L("Action.Changes"), LF(d.ModificationsKey, d.ModificationArgs), null, false),
            new DetailRow(L("Action.Impact"), L(d.ExpectedImpactKey), null, false),
            new DetailRow(L("Action.Risk"), Localizer.Enum(d.Risk), null, false),
            new DetailRow(L("Action.Admin"), d.RequiresAdmin ? L("Common.Yes") : L("Common.No"), null, false),
            new DetailRow(L("Action.Rollback"), d.CanRollback ? L("Action.RollbackAuto") : L("Common.No"), null, false),
        ]);
        if (ok)
        {
            var result = SafeActionRunner.Run(_startup, desired);
            StartupStatus = Localizer.Enum(result.Status) + (result.Detail is { Length: > 0 } det && Localizer.Has(det) ? " — " + L(det) : "");
            if (result.Status is ActionRunStatus.Applied or ActionRunStatus.AlreadyInDesiredState)
                _settings.Update(s => s.StartWithWindows = desired);
        }
        StartWithWindows = SafeVerifyStartup();
    }

    [RelayCommand] private void OpenDataFolder() => Open(_dataRoot);
    [RelayCommand] private void OpenLog() => Open(File.Exists(_logPath) ? _logPath : Path.GetDirectoryName(_logPath)!);

    private void Open(string path)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = false }); }
        catch (Exception ex) { _log.Warn("Open folder failed: " + ex.GetType().Name); }
    }

    [RelayCommand]
    private void ExportDiagnostics()
    {
        var dlg = new Microsoft.Win32.SaveFileDialog { FileName = $"networkbeast-diagnostics-{DateTime.Now:yyyyMMdd-HHmm}.json", Filter = "JSON|*.json" };
        if (dlg.ShowDialog() != true) return;
        try
        {
            var s = _settings.Current;
            var bundle = new
            {
                generator = "NETWORK BEAST diagnostics", version = AppInfo.Version, os = RuntimeEnvironment(), runtime = Environment.Version.ToString(),
                note = "No credentials are stored by this app. MAC/own IP masked.",
                settings = new { s.Language, s.Theme, s.ThroughputIntervalMs, s.PingIntervalSeconds, s.ProbeTimeoutMs, s.ScanProbeCount, s.GamingMode, s.GameProcessNames, s.Motion,
                    s.Profile, s.SimpleMode, s.RetentionDays, s.DemoMode, s.DeviceDiscoveryConsent, s.AutoHealEnabled, s.AutoHealAllowlist, targets = s.Targets.Select(t => t.Host) },
                adapters = _engine.Snapshot.Adapters.Select(a => ReportExporter.ToExport(a, false)),
                selection = _engine.Snapshot.SelectionReason.ToString(),
                resources = _engine.LastResource,
                isGaming = _engine.IsGaming, cpuBackoff = _engine.CpuBackoff,
                recentEvents = _history.GetEvents(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now, 100),
            };
            File.WriteAllText(dlg.FileName, System.Text.Json.JsonSerializer.Serialize(bundle, ReportExporter.Json), new System.Text.UTF8Encoding(true));
            _toasts.Show(L("Toast.Exported"), dlg.FileName, "State.Ok", true);
        }
        catch (Exception ex) { _log.Error("Diagnostics export failed", ex); _toasts.Show(L("Toast.ExportFailed"), ex.Message, "State.Bad", true); }
    }

    [RelayCommand]
    private void RestartApp()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (exe is null) return;
            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false, Arguments = "--restarted" });
            System.Windows.Application.Current.Shutdown();
        }
        catch (Exception ex) { _log.Error("Restart failed", ex); }
    }

    public void Tick()
    {
        if (_engine.LastResource is { } r)
            ResourceText = LF("About.Resources", r.CpuPercent.ToString("0.00", CultureInfo.InvariantCulture), Localizer.Bytes(r.WorkingSetBytes),
                Localizer.Bytes(r.ManagedHeapBytes), r.ThreadCount.ToString(CultureInfo.InvariantCulture)) + (_engine.CpuBackoff ? " · " + L("About.Backoff") : "");
    }

    protected override void OnLanguageChanged() => Reload();
}
