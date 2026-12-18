using System.Collections.ObjectModel;
using System.Globalization;
using System.Reflection;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NetworkBeast.App.Services;
using NetworkBeast.Core.History;
using NetworkBeast.Core.Localization;
using NetworkBeast.Core.Models;
using NetworkBeast.Core.Monitoring;
using static NetworkBeast.App.Localization.Strings;

namespace NetworkBeast.App.ViewModels;

public enum Page
{
    Overview,
    Diagnosis,
    Monitor,
    Gaming,
    Devices,
    Profile,
    History,
    Settings,
}

public static class AppInfo
{
    public static string Version => Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0] ?? "0.0.0";

    public static IReadOnlyList<LicenseRow> Licenses() =>
    [
        new(".NET 10 / WPF (Microsoft)", "MIT", L("License.Runtime")),
        new("CommunityToolkit.Mvvm 8.4.2", "MIT", L("License.Mvvm")),
        new("Microsoft.Extensions.DependencyInjection 10.0.12", "MIT", L("License.DI")),
        new("Microsoft.Data.Sqlite 10.0.12", "MIT", L("License.Sqlite")),
        new("SQLitePCLRaw (bundled SQLite)", "Apache-2.0 / SQLite: Public Domain", L("License.SqliteNative")),
        new(L("License.IconsName"), L("License.IconsLicense"), L("License.Icons")),
    ];
}

public sealed partial class OnboardingViewModel : ObservableObject
{
    [ObservableProperty] private int _step;
    public int StepCount => 5;
    public bool IsFirst => Step == 0;
    public bool IsLast => Step == StepCount - 1;
    public string StepLabel => $"{Step + 1} / {StepCount}";
    partial void OnStepChanged(int value) { OnPropertyChanged(nameof(IsFirst)); OnPropertyChanged(nameof(IsLast)); OnPropertyChanged(nameof(StepLabel)); }
    [RelayCommand] private void Next() { if (Step < StepCount - 1) Step++; }
    [RelayCommand] private void Back() { if (Step > 0) Step--; }
}

/// <summary>Shell: navigation, language/theme, gaming/demo badges, toasts, dialogs, the coalesced UI tick.</summary>
public sealed partial class MainViewModel : ViewModelBase
{
    private readonly MonitoringEngine _engine;
    private readonly SettingsService _settings;
    private readonly DispatcherTimer _tick;

    public MainViewModel(MonitoringEngine engine, SettingsService settings, NetworkMapViewModel map, ScanSessionViewModel scan, OverviewViewModel overview,
        MonitorViewModel monitor, GamingViewModel gaming, ProfileViewModel profile, HistoryViewModel history, SettingsViewModel settingsVm,
        DevicesViewModel devices, RemediationViewModel fix, LiveMetrics metrics, DialogService dialogs, ToastService toasts)
    {
        _engine = engine; _settings = settings;
        Map = map; Scan = scan; Overview = overview; Monitor = monitor; Gaming = gaming; Profile = profile; History = history; Settings = settingsVm;
        Devices = devices; Fix = fix;
        metrics.LastScan = scan.Report;
        ShowOneLiners = settings.Current.ExplainSimply;
        fix.NavigateToDiagnosis += () => CurrentPage = Page.Diagnosis;
        devices.InventoryChanged += list => Map.SetDevices(list);
        Map.SetDevices(devices.All);
        Dialogs = dialogs; Toasts = toasts;
        Onboarding = new OnboardingViewModel();
        ShowOnboarding = !settings.Current.OnboardingCompleted;
        _languages = Choices.OfEnum<AppLanguage>();
        _selectedLanguage = _languages.First(l => l.Value == settings.Current.Language);
        UpdateFlow();

        _tick = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(500) };
        _tick.Tick += (_, _) => Tick();

        engine.SnapshotChanged += _ => Ui(() => { Map.Rebuild(); if (CurrentPage == Page.Profile) Profile.Refresh(); if (CurrentPage == Page.Devices) Devices.OnSnapshotChanged(); Map.UpdateMotion(); });
        engine.NetworkEventRaised += e => Ui(() => { Overview.AddEvent(e); });
        engine.AlertRaised += e => Ui(() =>
        {
            if (_settings.Current.NotificationsEnabled) toasts.Show(L("Toast.Alert"), LF(e.DetailKey, e.Args), "State.Warn");
        });
        engine.GameModeChanged += on => Ui(() =>
        {
            Map.UpdateMotion();
            _tick.Interval = TimeSpan.FromMilliseconds(on ? 2000 : 500);
            toasts.Show(on ? L("Toast.GamingOn") : L("Toast.GamingOff"), on ? L("Toast.GamingOnBody") : L("Toast.GamingOffBody"), "Accent2", evenWhileGaming: true);
            Gaming.Tick();
        });
        engine.GameSessionEnded += _ => Ui(() => Gaming.LoadSessions());
        settings.Changed += OnSettingsChanged;
        history.OpenScanRequested += () => CurrentPage = Page.Diagnosis;
        monitor.SpeedTestRecorded += () => { Overview.LoadSpeedTest(); };
        fix.EmergencyStopRequested += () =>
        {
            scan.CancelCommand.Execute(null);
            monitor.CancelWork();
            map.CancelWork();
            devices.CancelCommand.Execute(null);
        };
        scan.Completed += r => { metrics.LastScan = r; Overview.Tick(); if (CurrentPage == Page.History) History.Load(); };
        toasts.IsGaming = () => _engine.IsGaming;
        Onboarding.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(OnboardingViewModel.Step)) Profile.Refresh(); };
    }

    public NetworkMapViewModel Map { get; }
    public ScanSessionViewModel Scan { get; }
    public OverviewViewModel Overview { get; }
    public MonitorViewModel Monitor { get; }
    public GamingViewModel Gaming { get; }
    public ProfileViewModel Profile { get; }
    public HistoryViewModel History { get; }
    public SettingsViewModel Settings { get; }
    public DevicesViewModel Devices { get; }
    public RemediationViewModel Fix { get; }
    public DialogService Dialogs { get; }
    public ToastService Toasts { get; }
    public OnboardingViewModel Onboarding { get; }
    public ObservableCollection<ToastItem> ToastItems => Toasts.Items;

    [ObservableProperty] private Page _currentPage = Page.Overview;
    [ObservableProperty] private string _pageTitle = "";
    [ObservableProperty] private string _pageSubtitle = "";
    [ObservableProperty] private FlowDirection _flowDirection = FlowDirection.LeftToRight;
    [ObservableProperty] private List<Choice<AppLanguage>> _languages;
    [ObservableProperty] private Choice<AppLanguage> _selectedLanguage;
    [ObservableProperty] private bool _showOnboarding;
    [ObservableProperty] private bool _isGaming;
    [ObservableProperty] private string _gamingBadge = "";
    [ObservableProperty] private bool _isDemo;
    [ObservableProperty] private string _statusLeft = "";
    [ObservableProperty] private string _statusRight = "";
    [ObservableProperty] private bool _isMinimized;
    [ObservableProperty] private bool _compactRail;
    /// <summary>"Explain like I'm new": one-line explanations under every metric.</summary>
    [ObservableProperty] private bool _showOneLiners = true;

    private static void Ui(Action a)
    {
        var d = Application.Current?.Dispatcher;
        if (d is null) return;
        if (d.CheckAccess()) a(); else d.BeginInvoke(a, DispatcherPriority.Background);
    }

    public void Start()
    {
        IsDemo = _engine.IsSimulated;
        Map.Rebuild();
        Map.UpdateMotion();
        Profile.Refresh();
        History.Load();
        UpdatePageTitle();
        Tick();
        _tick.Start();
    }

    partial void OnCurrentPageChanged(Page value)
    {
        UpdatePageTitle();
        switch (value)
        {
            case Page.Profile: Profile.Refresh(); break;
            case Page.History: History.Load(); break;
            case Page.Gaming: Gaming.LoadSessions(); Gaming.Tick(); break;
            case Page.Settings: Settings.Reload(); Settings.Tick(); break;
            case Page.Monitor: Monitor.Tick(true); break;
            case Page.Devices: Devices.OnSnapshotChanged(); break;
            case Page.Diagnosis: Fix.LoadJournal(); break;
        }
    }

    partial void OnIsMinimizedChanged(bool value)
    {
        Map.WindowMinimized = value;
        _tick.Interval = TimeSpan.FromMilliseconds(value ? 5000 : _engine.IsGaming ? 2000 : 500);
    }

    partial void OnSelectedLanguageChanged(Choice<AppLanguage> value)
    {
        if (value is null || value.Value == _settings.Current.Language) return;
        _settings.Update(s => s.Language = value.Value);
        Localizer.SetLanguage(value.Value);
    }

    [RelayCommand] private void Navigate(Page page) => CurrentPage = page;
    [RelayCommand] private void OpenDevices() => CurrentPage = Page.Devices;

    [RelayCommand]
    private void ToggleTheme()
    {
        var next = ThemeService.Current == AppTheme.Dark ? AppTheme.Light : AppTheme.Dark;
        _settings.Update(s => s.Theme = next);
        ThemeService.Apply(next);
    }

    [RelayCommand]
    private void FinishOnboarding()
    {
        ShowOnboarding = false;
        _settings.Update(s => s.OnboardingCompleted = true);
    }

    [RelayCommand]
    private void ShowIntro() { Onboarding.Step = 0; ShowOnboarding = true; }

    private void OnSettingsChanged(AppSettings old, AppSettings now)
    {
        bool targetChanged = old.SelectedTargetId != now.SelectedTargetId || old.SelectedTarget.Host != now.SelectedTarget.Host;
        bool adapterChanged = old.PreferredAdapterId != now.PreferredAdapterId || old.ManualGateway != now.ManualGateway;
        if (targetChanged || adapterChanged) _engine.OnSettingsChanged(targetChanged, adapterChanged);
        if (adapterChanged) _engine.RefreshSnapshotNow();
        if (targetChanged || adapterChanged || old.RouterBrand != now.RouterBrand || old.RouterModel != now.RouterModel) Map.Rebuild();
        if (old.Motion != now.Motion || old.AnimationsPaused != now.AnimationsPaused) Map.UpdateMotion();
        if (old.SpeedTestUrl != now.SpeedTestUrl || old.SpeedTestMaxMegabytes != now.SpeedTestMaxMegabytes || old.SpeedTestMaxSeconds != now.SpeedTestMaxSeconds) Monitor.RefreshSpeedSection();
        if (old.GamingMode != now.GamingMode || !old.GameProcessNames.SequenceEqual(now.GameProcessNames)) _engine.PollGameOnce();
        if (old.Language != now.Language && SelectedLanguage?.Value != now.Language) SelectedLanguage = Languages.First(l => l.Value == now.Language); // handler ignores values equal to settings
        Overview.SyncTargets();
        ShowOneLiners = now.ExplainSimply;
        if (old.ShowDevicesOnMap != now.ShowDevicesOnMap || old.ShowTraceHopsOnMap != now.ShowTraceHopsOnMap) Map.Rebuild();
        if (old.Profile != now.Profile || old.SimpleMode != now.SimpleMode) { Overview.Tick(); Map.ApplyLive(); }
        if (old.LiveMonitoringEnabled != now.LiveMonitoringEnabled || old.DnsTestHost != now.DnsTestHost) Overview.Tick();
    }

    private void Tick()
    {
        IsGaming = _engine.IsGaming;
        GamingBadge = IsGaming ? (_engine.ActiveGame is { } g ? LF("Badge.Gaming", g) : L("Badge.GamingForced")) : "";
        if (IsMinimized) return; // nothing visible to update
        Map.ApplyLive();
        if (CurrentPage == Page.Overview) Overview.Tick();
        Monitor.Tick(CurrentPage == Page.Monitor);
        if (CurrentPage == Page.Gaming) Gaming.Tick();
        if (CurrentPage == Page.Settings) Settings.Tick();

        var snap = _engine.Snapshot;
        StatusLeft = (IsDemo ? L("Demo.Badge") + " · " : L("Status.Live") + " · ") +
                     (snap.ActiveAdapter is { } a ? $"{a.Name} · {Localizer.Time(snap.Timestamp)}" : L("Kpi.NoConnection")) +
                     (_settings.Current.LiveMonitoringEnabled ? "" : " · " + L("Kpi.MonitoringPaused"));
        StatusRight = LF("Status.Sampling", (_engine.EffectivePingIntervalMs / 1000).ToString(CultureInfo.InvariantCulture),
                          (_engine.EffectiveThroughputIntervalMs / 1000.0).ToString("0.#", CultureInfo.InvariantCulture))
                      + (_engine.LastResource is { } r ? " · " + LF("Status.AppCost", r.CpuPercent.ToString("0.0", CultureInfo.InvariantCulture), Localizer.Bytes(r.WorkingSetBytes)) : "")
                      + (_engine.CpuBackoff ? " · " + L("About.Backoff") : "");
    }

    private void UpdatePageTitle()
    {
        PageTitle = L($"Nav.{CurrentPage}");
        PageSubtitle = L($"Page.{CurrentPage}.Sub");
    }

    private void UpdateFlow() => FlowDirection = Flow;

    protected override void OnLanguageChanged()
    {
        UpdateFlow();
        var cur = SelectedLanguage?.Value ?? _settings.Current.Language;
        Languages = Choices.OfEnum<AppLanguage>();
        SelectedLanguage = Languages.First(l => l.Value == cur);
        UpdatePageTitle();
        Tick();
    }
}
