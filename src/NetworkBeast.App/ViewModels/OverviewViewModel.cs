using System.Collections.ObjectModel;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NetworkBeast.App.Services;
using NetworkBeast.Core.Diagnostics;
using NetworkBeast.Core.History;
using NetworkBeast.Core.Localization;
using NetworkBeast.Core.Metrics;
using NetworkBeast.Core.Models;
using NetworkBeast.Core.Monitoring;
using static NetworkBeast.App.Localization.Strings;

namespace NetworkBeast.App.ViewModels;

public sealed record EventItem(string Time, string Text, Brush Brush);

/// <summary>
/// Overview: a plain-language health banner and explained metric cards, all built by <see cref="LiveMetrics"/>
/// (one policy, one window, one target). Updated by the coalesced UI tick.
/// </summary>
public sealed partial class OverviewViewModel : ViewModelBase
{
    private readonly MonitoringEngine _engine;
    private readonly SettingsService _settings;
    private readonly IHistoryStore _history;
    private readonly LiveMetrics _metrics;
    private bool _syncing;

    public OverviewViewModel(MonitoringEngine engine, SettingsService settings, IHistoryStore history, NetworkMapViewModel map, ScanSessionViewModel scan, LiveMetrics metrics)
    {
        _engine = engine; _settings = settings; _history = history; Map = map; Scan = scan; _metrics = metrics;
        Targets = new ObservableCollection<DiagnosticTarget>(settings.Current.Targets);
        _selectedTarget = settings.Current.SelectedTarget;
        Profiles = Choices.OfEnum<UseProfile>();
        _selectedProfile = Profiles.First(p => p.Value == settings.Current.Profile);
        LoadEvents();
    }

    public NetworkMapViewModel Map { get; }
    public ScanSessionViewModel Scan { get; }
    public ObservableCollection<EventItem> RecentEvents { get; } = [];
    public ObservableCollection<DiagnosticTarget> Targets { get; }
    public ObservableCollection<MetricViewModel> Cards { get; } = [];

    public MetricViewModel GatewayCard { get; } = new();
    public MetricViewModel TargetCard { get; } = new();
    public MetricViewModel LossCard { get; } = new();
    public MetricViewModel JitterCard { get; } = new();
    public MetricViewModel DnsCard { get; } = new();
    public MetricViewModel LinkCard { get; } = new();
    public MetricViewModel UsageCard { get; } = new();
    public MetricViewModel SpeedCard { get; } = new();

    [ObservableProperty] private DiagnosticTarget _selectedTarget;
    [ObservableProperty] private List<Choice<UseProfile>> _profiles;
    [ObservableProperty] private Choice<UseProfile> _selectedProfile;
    [ObservableProperty] private string _overallText = "";
    [ObservableProperty] private Brush _overallBrush = Brushes.Gray;
    [ObservableProperty] private Geometry _overallIcon = Geometry.Empty;
    [ObservableProperty] private string _lead = "";
    [ObservableProperty] private string _sentence = "";
    [ObservableProperty] private string _basis = "";
    [ObservableProperty] private string _confidence = "";
    [ObservableProperty] private string _connectionLine = "";
    [ObservableProperty] private Brush _connectionBrush = Brushes.Gray;
    [ObservableProperty] private bool _simpleMode;

    partial void OnSelectedTargetChanged(DiagnosticTarget value)
    {
        if (_syncing || value is null || value.Id == _settings.Current.SelectedTargetId) return;
        _settings.Update(s => s.SelectedTargetId = value.Id);
    }

    partial void OnSelectedProfileChanged(Choice<UseProfile> value)
    {
        if (_syncing || value is null || value.Value == _settings.Current.Profile) return;
        _settings.Update(s => s.Profile = value.Value);
        Tick();
    }

    [RelayCommand]
    private void ToggleMode() => _settings.Update(s => s.SimpleMode = !s.SimpleMode);

    /// <summary>Called when settings change elsewhere (targets list edited, etc.).</summary>
    public void SyncTargets()
    {
        _syncing = true;
        try
        {
            var s = _settings.Current;
            if (!Targets.Select(t => t.Id).SequenceEqual(s.Targets.Select(t => t.Id)))
            {
                Targets.Clear();
                foreach (var t in s.Targets) Targets.Add(t);
            }
            if (SelectedTarget?.Id != s.SelectedTargetId) SelectedTarget = s.SelectedTarget;
            if (SelectedProfile?.Value != s.Profile) SelectedProfile = Profiles.First(p => p.Value == s.Profile);
        }
        finally { _syncing = false; }
    }

    public void Tick()
    {
        var a = _metrics.Compute();
        var snap = _engine.Snapshot;
        SimpleMode = _settings.Current.SimpleMode;

        GatewayCard.Update(a.Gateway).Spark = _engine.GatewayProbes.Snapshot().TakeLast(40).Select(p => p.RttMs ?? double.NaN).ToArray();
        TargetCard.Update(a.Target).Spark = _engine.TargetProbes.Snapshot().TakeLast(40).Select(p => p.RttMs ?? double.NaN).ToArray();
        LossCard.Update(a.Loss);
        JitterCard.Update(a.Jitter);
        DnsCard.Update(a.Dns);
        LinkCard.Update(a.Link);
        UsageCard.Update(a.Usage, a.Usage.Value is null ? "—" : $"↓ {Map.DownText}  ↑ {Map.UpText}").Spark = _engine.Rates.Snapshot().TakeLast(60).Select(r => r.DownBitsPerSec).ToArray();
        SpeedCard.Update(a.SpeedDown, a.SpeedDown.Value is null ? L("Kpi.NotMeasured") : null);

        var wanted = SimpleMode
            ? new[] { GatewayCard, TargetCard, LossCard, JitterCard }
            : new[] { GatewayCard, TargetCard, LossCard, JitterCard, DnsCard, LinkCard, UsageCard, SpeedCard };
        if (!Cards.SequenceEqual(wanted)) { Cards.Clear(); foreach (var c in wanted) Cards.Add(c); }

        var sum = a.Summary;
        OverallText = Localizer.Enum(sum.Overall);
        OverallBrush = ThemeService.Brush(MetricViewModel.BrushKeyFor(sum.Overall));
        OverallIcon = StateBrushes.Icon(MetricViewModel.IconKeyFor(sum.Overall));
        Lead = L(sum.LeadKey);
        Sentence = string.Join(" ", sum.Parts.Select(p => LF(p.Key, p.Args)));
        Confidence = LF("Health.Confidence", Localizer.Enum(sum.Confidence));
        Basis = LF("Health.Basis", Localizer.Ltr(snap.Gateway?.ToString() ?? L("Common.Unknown")), Localizer.Ltr(a.TargetName), "60");

        var ad = snap.ActiveAdapter;
        ConnectionLine = ad is null ? L("Kpi.NoConnection")
            : $"{ad.Name} · {Localizer.Enum(ad.Media)} · {L("Kpi.Link")} {(ad.LinkSpeedBps > 0 ? ScanOrchestrator.FormatLink(ad.LinkSpeedBps) : L("Common.Unknown"))}";
        ConnectionBrush = ThemeService.Brush(ad is null ? "State.Bad" : ad.HasUsableAddress ? "State.Ok" : "State.Warn");
    }

    public void LoadEvents()
    {
        RecentEvents.Clear();
        try
        {
            foreach (var e in _history.GetEvents(DateTimeOffset.Now.AddDays(-7), DateTimeOffset.Now.AddMinutes(1), 6))
                RecentEvents.Add(ToItem(e));
        }
        catch { /* history unavailable */ }
    }

    public void AddEvent(NetworkEvent e)
    {
        RecentEvents.Insert(0, ToItem(e));
        while (RecentEvents.Count > 6) RecentEvents.RemoveAt(RecentEvents.Count - 1);
    }

    public static EventItem ToItem(NetworkEvent e)
    {
        string key = e.Kind switch
        {
            NetworkEventKinds.NetworkLost or NetworkEventKinds.AlertLoss => "State.Bad",
            NetworkEventKinds.AlertLatency or NetworkEventKinds.CpuBackoff or NetworkEventKinds.AdapterChanged or NetworkEventKinds.GatewayChanged => "State.Warn",
            NetworkEventKinds.NetworkRestored => "State.Ok",
            NetworkEventKinds.DeviceNew => "Accent2",
            NetworkEventKinds.FixApplied or NetworkEventKinds.AutoHeal => "Accent",
            _ => "State.Info",
        };
        string text = e.Kind == NetworkEventKinds.ScanCompleted && e.Args.Length > 0 && Enum.TryParse<HealthVerdict>(e.Args[0], out var v)
            ? LF(e.DetailKey, Localizer.Enum(v))
            : LF(e.DetailKey, e.Args);
        return new EventItem(Localizer.DateTime(e.Time), text, ThemeService.Brush(key));
    }

    /// <summary>Kept for callers that refresh after a speed test was recorded.</summary>
    public void LoadSpeedTest() { _metrics.InvalidateSpeedTest(); Tick(); }

    protected override void OnLanguageChanged()
    {
        _syncing = true;
        try
        {
            var p = SelectedProfile?.Value ?? _settings.Current.Profile;
            Profiles = Choices.OfEnum<UseProfile>();
            SelectedProfile = Profiles.First(x => x.Value == p);
        }
        finally { _syncing = false; }
        LoadEvents();
        Tick();
    }

    protected override void OnThemeChanged() => Tick();
}
