using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NetworkBeast.App.Services;
using NetworkBeast.Core.Abstractions;
using NetworkBeast.Core.Devices;
using NetworkBeast.Core.Export;
using NetworkBeast.Core.History;
using NetworkBeast.Core.Localization;
using NetworkBeast.Core.Monitoring;
using NetworkBeast.Core.Privacy;
using static NetworkBeast.App.Localization.Strings;

namespace NetworkBeast.App.ViewModels;

public enum DeviceFilter
{
    All,
    ActiveNow,
    RecentlySeen,
    Known,
    UnknownType,
}

public sealed partial class DeviceRowViewModel(DeviceRecord r, bool showIds, string? viaName = null) : ObservableObject
{
    [ObservableProperty] private DeviceRecord _record = r;
    public bool ShowIds { get; set; } = showIds;

    public string Name => Record.DisplayName ?? L("Dev.Unnamed");
    public string NameSource => Record.UserLabel is not null ? L("DeviceSource.UserLabel")
        : Record.Names.Count == 0 ? L("Dev.NoName") : Localizer.Enum(Record.Names.OrderBy(n => n.Source switch { DeviceSource.Mdns => 0, DeviceSource.Ssdp => 1, DeviceSource.ThisPc => 2, DeviceSource.ReverseDns => 3, _ => 4 }).First().Source);
    public string Ip => Record.IPv4 ?? (Record.IPv4History.FirstOrDefault() is { } h ? LF("Dev.LastIp", h) : "—");
    public string Mac => Record.Mac is null ? "—" : ShowIds ? Record.Mac : Redactor.MaskMac(Record.Mac);
    public string TypeText => TypeLabel(Record);
    public Geometry TypeIcon => StateBrushes.Icon(IconFor(Record.Type));
    public PresenceState Presence => Record.Presence(DateTimeOffset.Now);
    public string PresenceText => Localizer.Enum(Presence);
    public Brush PresenceBrush => ThemeService.Brush(Presence switch { PresenceState.ReachableNow => "State.Ok", PresenceState.RecentlySeen => "State.Info", _ => "State.Unknown" });
    public string LastSeen => Localizer.DateTime(Record.LastSeen);
    public string Sources => string.Join(", ", Record.Sources.Select(s => Localizer.Enum(s)));
    public bool IsMine => Record.IsMine;
    public bool Favorite => Record.Favorite;
    public string? ViaName { get; } = viaName;
    public string Badges => string.Join(" ", new[] { Record.IsGateway ? L("Dev.Badge.Router") : null, Record.IsThisPc ? L("Dev.Badge.ThisPc") : null, Record.ProxiesOtherDevices ? L("Dev.Badge.Relay") : null, Record.ViaDeviceId is not null ? LF("Dev.Badge.Via", ViaName ?? L("Dev.Relay")) : null, Record.IsMine ? L("Dev.Badge.Mine") : null, Record.Favorite ? "★" : null }.Where(x => x is not null));

    public static string TypeLabel(DeviceRecord r)
    {
        if (r.Type == DeviceType.Unknown) return L("DeviceType.Unknown");
        var t = Localizer.Enum(r.Type);
        return r.TypeConfidence switch
        {
            Core.Metrics.Confidence.High => t,
            Core.Metrics.Confidence.Medium => LF("Dev.Likely", t),
            _ => LF("Dev.Maybe", t),
        };
    }

    public static string IconFor(DeviceType t) => t switch
    {
        DeviceType.Computer => "Icon.Pc",
        DeviceType.Laptop => "Icon.Laptop",
        DeviceType.Phone => "Icon.Phone",
        DeviceType.Tablet => "Icon.Tablet",
        DeviceType.Tv => "Icon.Tv",
        DeviceType.Streamer => "Icon.Streamer",
        DeviceType.Console => "Icon.Console",
        DeviceType.Printer => "Icon.Printer",
        DeviceType.Speaker => "Icon.Speaker",
        DeviceType.Router => "Icon.Router",
        DeviceType.SmartHome => "Icon.SmartHome",
        DeviceType.Storage => "Icon.Storage",
        _ => "Icon.Unknown",
    };

    public void Refresh() => OnPropertyChanged(string.Empty);
}

/// <summary>Connected Devices: consented, bounded, local-only inventory of the user's own LAN.</summary>
public sealed partial class DevicesViewModel : ViewModelBase
{
    private readonly DeviceDiscoveryService _discovery;
    private readonly MonitoringEngine _engine;
    private readonly SettingsService _settings;
    private readonly IHistoryStore _history;
    private readonly DialogService _dialogs;
    private readonly ToastService _toasts;
    private readonly IPingClient _ping;
    private readonly IAppLog _log;
    private readonly System.Windows.Threading.DispatcherTimer _auto;
    private CancellationTokenSource? _cts;
    private List<DeviceRecord> _all = [];
    private bool _syncing;

    public DevicesViewModel(DeviceDiscoveryService discovery, MonitoringEngine engine, SettingsService settings, IHistoryStore history, DialogService dialogs, ToastService toasts, IPingClient ping, IAppLog log)
    {
        _discovery = discovery; _engine = engine; _settings = settings; _history = history; _dialogs = dialogs; _toasts = toasts; _ping = ping; _log = log;
        Filters = Choices.OfEnum<DeviceFilter>();
        _selectedFilter = Filters[0];
        try { _all = [.. history.LoadDevices()]; } catch (Exception ex) { log.Error("Loading devices failed", ex); }
        ApplyFilter();
        _auto = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMinutes(2) };
        _auto.Tick += async (_, _) =>
        {
            if (HasConsent && _settings.Current.DeviceAutoRefresh && !IsBusy) await RunAsync(sweep: false, passiveOnly: true);
        };
        _auto.Start();
    }

    public event Action<IReadOnlyList<DeviceRecord>>? InventoryChanged;
    public IReadOnlyList<DeviceRecord> All => _all;

    public ObservableCollection<DeviceRowViewModel> Rows { get; } = [];
    [ObservableProperty] private List<Choice<DeviceFilter>> _filters;
    [ObservableProperty] private Choice<DeviceFilter> _selectedFilter;
    [ObservableProperty] private string _search = "";
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(RefreshCommand), nameof(DeepScanCommand))] private bool _isBusy;
    [ObservableProperty] private string _progress = "";
    // Status lines are kept as producers so a language switch re-renders them instead of freezing the old language.
    private Func<string>? _progressText, _lastRefreshText;
    private void SetProgress(Func<string> text) { _progressText = text; Progress = text(); }
    [ObservableProperty] private string _lastRefresh = "";
    [ObservableProperty] private string _scopeText = "";
    [ObservableProperty] private int _reachableNow;
    [ObservableProperty] private int _recentlySeen;
    [ObservableProperty] private int _seenEarlier;
    [ObservableProperty] private int _unknownType;
    [ObservableProperty] private int _total;
    [ObservableProperty] private DeviceRowViewModel? _selected;
    [ObservableProperty] private string _editLabel = "";
    [ObservableProperty] private bool _editMine;
    [ObservableProperty] private bool _editFavorite;
    [ObservableProperty] private string _checkResult = "";
    [ObservableProperty] private bool _includeIdentifiersInExport;
    [ObservableProperty] private bool _consentAnnouncements = true;
    [ObservableProperty] private bool _consentReachability = true;
    public ObservableCollection<DetailRow> SelectedDetails { get; } = [];

    public bool HasConsent => _settings.Current.DeviceDiscoveryConsent;
    public bool NeedsConsent => !HasConsent;
    public bool IsEmpty => HasConsent && _all.Count == 0;

    partial void OnSelectedFilterChanged(Choice<DeviceFilter> value) { if (!_syncing) ApplyFilter(); }
    partial void OnSearchChanged(string value) => ApplyFilter();

    partial void OnSelectedChanged(DeviceRowViewModel? value)
    {
        CheckResult = "";
        if (value is null) { SelectedDetails.Clear(); return; }
        EditLabel = value.Record.UserLabel ?? "";
        EditMine = value.Record.IsMine;
        EditFavorite = value.Record.Favorite;
        BuildDetails(value.Record);
    }

    private void ApplyFilter()
    {
        var now = DateTimeOffset.Now;
        bool show = _settings.Current.ShowSensitiveIdentifiers;
        var f = SelectedFilter?.Value ?? DeviceFilter.All;
        var q = Search.Trim();
        var list = _all.Where(d => f switch
        {
            DeviceFilter.ActiveNow => d.Presence(now) == PresenceState.ReachableNow,
            DeviceFilter.RecentlySeen => d.Presence(now) is PresenceState.ReachableNow or PresenceState.RecentlySeen,
            DeviceFilter.Known => d.UserLabel is not null || d.IsMine || d.Favorite,
            DeviceFilter.UnknownType => d.Type == DeviceType.Unknown,
            _ => true,
        }).Where(d => q.Length == 0
            || (d.DisplayName ?? "").Contains(q, StringComparison.CurrentCultureIgnoreCase)
            || (d.IPv4 ?? "").Contains(q, StringComparison.OrdinalIgnoreCase)
            || (show && (d.Mac ?? "").Contains(q, StringComparison.OrdinalIgnoreCase))).ToList();

        var selectedId = Selected?.Record.Id;
        Rows.Clear();
        foreach (var d in list) Rows.Add(new DeviceRowViewModel(d, show, ViaName(d)));
        if (selectedId is not null) Selected = Rows.FirstOrDefault(r => r.Record.Id == selectedId);

        ReachableNow = _all.Count(d => d.Presence(now) == PresenceState.ReachableNow);
        RecentlySeen = _all.Count(d => d.Presence(now) == PresenceState.RecentlySeen);
        SeenEarlier = _all.Count(d => d.Presence(now) == PresenceState.SeenEarlier);
        UnknownType = _all.Count(d => d.Type == DeviceType.Unknown);
        Total = _all.Count;
        var scope = LanScope.From(_engine.Snapshot);
        ScopeText = scope is null ? L("Dev.Skip.NoPrivateLan")
            : LF("Dev.Scope", _engine.Snapshot.ActiveAdapter?.Name ?? "?", Localizer.Ltr($"{LanScope.FromUInt(scope.Network)}/{scope.PrefixLength}"), scope.HostCount.ToString(CultureInfo.InvariantCulture));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(HasConsent));
        OnPropertyChanged(nameof(NeedsConsent));
    }

    [RelayCommand]
    private async Task GrantConsentAsync()
    {
        _settings.Update(s => { s.DeviceDiscoveryConsent = true; s.DeviceUseAnnouncements = ConsentAnnouncements; s.DeviceCheckReachability = ConsentReachability; });
        ApplyFilter();
        await RunAsync(sweep: false, passiveOnly: false);
    }

    [RelayCommand]
    private async Task RevokeConsentAsync()
    {
        if (!await _dialogs.ConfirmAsync(L("Dev.RevokeTitle"), L("Dev.RevokeBody"), L("Dev.Revoke"), danger: true)) return;
        _cts?.Cancel();
        _settings.Update(s => s.DeviceDiscoveryConsent = false);
        _history.ClearDevices();
        _all = [];
        Selected = null;
        ApplyFilter();
        InventoryChanged?.Invoke(_all);
    }

    private bool CanRun() => !IsBusy && HasConsent;

    [RelayCommand(CanExecute = nameof(CanRun))]
    private Task RefreshAsync() => RunAsync(sweep: false, passiveOnly: false);

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task DeepScanAsync()
    {
        if (_engine.IsGaming) { SetProgress(() => L("Dev.Skip.Gaming")); return; }
        var scope = LanScope.From(_engine.Snapshot);
        if (scope is null || !scope.SweepAllowed) { SetProgress(() => L("Dev.Skip.TooLarge")); return; }
        bool ok = await _dialogs.ConfirmAsync(L("Dev.SweepTitle"), L("Dev.SweepBody"), L("Dev.SweepStart"), false,
        [
            new DetailRow(L("Dev.SweepRange"), $"{LanScope.FromUInt(scope.Network)}/{scope.PrefixLength}"),
            new DetailRow(L("Dev.SweepHosts"), scope.HostCount.ToString(CultureInfo.InvariantCulture)),
            new DetailRow(L("Dev.SweepMethod"), L("Dev.SweepMethodValue"), null, false),
        ]);
        if (ok) await RunAsync(sweep: true, passiveOnly: false);
    }

    [RelayCommand]
    private void Cancel() => _cts?.Cancel();

    private async Task RunAsync(bool sweep, bool passiveOnly)
    {
        if (IsBusy) return;
        // During play even a manual refresh stays passive (no announcements, DNS or reachability probes).
        if (_engine.IsGaming) { sweep = false; passiveOnly = true; }
        IsBusy = true;
        _cts = new CancellationTokenSource();
        using var protection = passiveOnly ? null : new Core.Monitoring.GamingWorkLease(_engine, _cts.Token);
        var token = protection?.Token ?? _cts.Token;
        var s = _settings.Current;
        var options = new DiscoveryOptions
        {
            SubnetSweep = sweep,
            Announcements = !passiveOnly && s.DeviceUseAnnouncements,
            ReverseDns = !passiveOnly,
            CheckReachability = !passiveOnly && s.DeviceCheckReachability,
        };
        var dispatcher = Application.Current.Dispatcher;
        var progress = new Progress<DiscoveryProgress>(p => SetProgress(() => LF($"Dev.Stage.{p.Stage}", p.Done.ToString(CultureInfo.InvariantCulture), p.Total.ToString(CultureInfo.InvariantCulture))));
        SetProgress(() => L("Dev.Stage.Scope"));
        try
        {
            var before = _all.Select(d => d.Id).ToHashSet();
            var r = await Task.Run(() => _discovery.RefreshAsync(_engine.Snapshot, options, _engine.IsGaming, progress, token));
            if (r.SkipReasonKey is { } skip) { SetProgress(() => L(skip)); return; }
            _all = DeviceInventory.Purge(r.Devices, DateTimeOffset.Now, s.DeviceRetentionDays).ToList();
            if (_all.Count != r.Devices.Count) _history.SaveDevices(_all);
            var (when, obs) = (r.Time, r.ObservationCount);
            _lastRefreshText = () => LF("Dev.LastRefresh", Localizer.DateTime(when), obs.ToString(CultureInfo.InvariantCulture));
            LastRefresh = _lastRefreshText();
            SetProgress(() => r.Cancelled ? L("Dev.Cancelled") : L("Dev.Done"));
            ApplyFilter();
            InventoryChanged?.Invoke(_all);
            if (!passiveOnly) _history.AddEvent(new NetworkEvent(DateTimeOffset.Now, NetworkEventKinds.DeviceScan, "Ev.DeviceScan", [_all.Count.ToString(CultureInfo.InvariantCulture), sweep ? "sweep" : "standard"]));
            foreach (var id in r.NewDeviceIds.Where(i => !before.Contains(i)))
            {
                var d = _all.FirstOrDefault(x => x.Id == id);
                if (d is null) continue;
                string label = d.DisplayName ?? d.IPv4 ?? "?";
                _history.AddEvent(new NetworkEvent(DateTimeOffset.Now, NetworkEventKinds.DeviceNew, "Ev.DeviceNew", [label]));
                if (s.DeviceNotifyNew) _toasts.Show(L("Dev.NewTitle"), LF("Dev.NewBody", label), "Accent2");
            }
        }
        catch (OperationCanceledException) { SetProgress(() => L(_engine.IsGaming ? "Protection.Gaming" : "Dev.Cancelled")); }
        catch (Exception ex) { _log.Error("Device discovery failed", ex); SetProgress(() => L("Dev.Failed")); }
        finally { IsBusy = false; _cts?.Dispose(); _cts = null; }
    }

    private string? ViaName(DeviceRecord d) => d.ViaDeviceId is { } id ? _all.FirstOrDefault(x => x.Id == id)?.DisplayName : null;

    private void BuildDetails(DeviceRecord d)
    {
        bool show = _settings.Current.ShowSensitiveIdentifiers;
        SelectedDetails.Clear();
        void Add(string label, string? value, string? source = null, bool ltr = true) { if (!string.IsNullOrWhiteSpace(value)) SelectedDetails.Add(new DetailRow(label, value, source, ltr)); }
        Add(L("Dev.D.Type"), DeviceRowViewModel.TypeLabel(d), d.TypeReasonKey is null ? null : LF(d.TypeReasonKey, d.TypeReasonArg ?? ""), false);
        Add(L("Dev.D.Presence"), Localizer.Enum(d.Presence(DateTimeOffset.Now)), L($"Dev.PresenceWhy.{d.Presence(DateTimeOffset.Now)}"), false);
        if (d.ViaDeviceId is not null)
        {
            var via = ViaName(d) ?? L("Dev.Relay");
            Add(L("Dev.D.Via"), via, LF("Dev.D.ViaWhy", via), false);
        }
        if (d.ProxiesOtherDevices) Add(L("Dev.D.Relay"), L("Common.Yes"), L("Dev.D.RelayWhy"), false);
        Add("IPv4", d.IPv4 ?? "—");
        if (d.IPv4History.Count > 0) Add(L("Dev.D.PreviousIps"), string.Join(", ", d.IPv4History.Take(5)));
        if (d.IPv6.Count > 0) Add("IPv6", show ? string.Join(", ", d.IPv6.Take(3)) : LF("Dev.D.Ipv6Hidden", d.IPv6.Count.ToString(CultureInfo.InvariantCulture)));
        Add("MAC", d.Mac is null ? "—" : show ? d.Mac : Redactor.MaskMac(d.Mac), d.MacRandomized ? L("Dev.D.Randomized") : null);
        foreach (var n in d.Names) Add(L("Dev.D.Name"), n.Value, Localizer.Enum(n.Source), false);
        Add(L("Dev.D.Model"), d.Model, L("Dev.D.Announced"), false);
        Add(L("Dev.D.Maker"), d.Manufacturer, L("Dev.D.Announced"), false);
        Add(L("Dev.D.Vendor"), L("Dev.D.VendorUnavailable"), null, false);
        Add(L("Dev.D.Sources"), string.Join(", ", d.Sources.Select(s => Localizer.Enum(s))), null, false);
        Add(L("Dev.D.FirstSeen"), Localizer.DateTime(d.FirstSeen));
        Add(L("Dev.D.LastSeen"), Localizer.DateTime(d.LastSeen));
        Add(L("Dev.D.LastReachable"), d.LastReachable is null ? L("Dev.D.NeverReplied") : Localizer.DateTime(d.LastReachable), null, d.LastReachable is not null);
        Add(L("Dev.D.Link"), L("Dev.D.LinkUnknown"), null, false);
        Add(L("Dev.D.Bandwidth"), L("Dev.D.BandwidthUnavailable"), null, false);
    }

    [RelayCommand]
    private void SaveLabel()
    {
        if (Selected is null) return;
        var updated = DeviceInventory.Label(Selected.Record, EditLabel, EditMine, EditFavorite);
        _all = _all.Select(d => d.Id == updated.Id ? updated : d).ToList();
        _history.SaveDevices(_all);
        Selected.Record = updated;
        Selected.Refresh();
        BuildDetails(updated);
        InventoryChanged?.Invoke(_all);
    }

    [RelayCommand]
    private async Task CheckSelectedAsync()
    {
        if (IsBusy) return;
        if (Selected?.Record.IPv4 is not { } ip || _engine.IsGaming) { CheckResult = _engine.IsGaming ? L("Dev.Skip.Gaming") : L("Dev.D.NoIp"); return; }
        var selected = Selected;
        IsBusy = true;
        _cts = new CancellationTokenSource();
        using var protection = new Core.Monitoring.GamingWorkLease(_engine, _cts.Token);
        try
        {
        CheckResult = L("Dev.Checking");
        int ok = 0;
        double? best = null;
        for (int i = 0; i < 3; i++)
        {
            protection.Token.ThrowIfCancellationRequested();
            var r = await _ping.PingAsync(IPAddress.Parse(ip), 800, protection.Token);
            if (r.Ok) { ok++; best = best is null ? r.RttMs : Math.Min(best.Value, r.RttMs!.Value); }
        }
        protection.Token.ThrowIfCancellationRequested();
        CheckResult = ok > 0 ? LF("Dev.CheckOk", ok.ToString(CultureInfo.InvariantCulture), Localizer.Ms(best)) : L("Dev.CheckNoReply");
        if (ok > 0)
        {
            var updated = selected.Record with { LastReachable = DateTimeOffset.Now, LastSeen = DateTimeOffset.Now };
            _all = _all.Select(d => d.Id == updated.Id ? updated : d).ToList();
            _history.SaveDevices(_all);
            selected.Record = updated;
            selected.Refresh();
            if (Selected == selected) BuildDetails(updated);
        }
        }
        catch (OperationCanceledException) { CheckResult = L(_engine.IsGaming ? "Protection.Gaming" : "Dev.Cancelled"); }
        catch (Exception ex) { _log.Error("Device reachability check failed", ex); CheckResult = L("Dev.Failed"); }
        finally { IsBusy = false; _cts?.Dispose(); _cts = null; }
    }

    [RelayCommand]
    private async Task ClearInventoryAsync()
    {
        if (!await _dialogs.ConfirmAsync(L("Dev.ClearTitle"), L("Dev.ClearBody"), L("History.ClearConfirm"), danger: true)) return;
        _history.ClearDevices();
        _all = [];
        Selected = null;
        ApplyFilter();
        InventoryChanged?.Invoke(_all);
    }

    [RelayCommand]
    private void ExportCsv()
    {
        bool ids = IncludeIdentifiersInExport;
        var sb = new StringBuilder("name,name_source,type,type_confidence,presence,ipv4,mac,mac_randomized,sources,first_seen,last_seen,last_reachable,user_label,is_mine\n");
        foreach (var d in _all)
            sb.AppendLine(string.Join(",", ReportExporter.Csv(d.DisplayName), ReportExporter.Csv(d.Names.FirstOrDefault()?.Source.ToString()), d.Type, d.TypeConfidence, d.Presence(DateTimeOffset.Now),
                ReportExporter.Csv(d.IPv4), ReportExporter.Csv(d.Mac is null ? null : ids ? d.Mac : Redactor.MaskMac(d.Mac)), d.MacRandomized,
                ReportExporter.Csv(string.Join(";", d.Sources)), d.FirstSeen.ToString("o", CultureInfo.InvariantCulture), d.LastSeen.ToString("o", CultureInfo.InvariantCulture),
                d.LastReachable?.ToString("o", CultureInfo.InvariantCulture) ?? "", ReportExporter.Csv(d.UserLabel), d.IsMine));
        Save($"networkbeast-devices-{DateTime.Now:yyyyMMdd-HHmm}.csv", "CSV|*.csv", sb.ToString());
    }

    [RelayCommand]
    private void ExportJson()
    {
        bool ids = IncludeIdentifiersInExport;
        var data = _all.Select(d => d with { Mac = d.Mac is null ? null : ids ? d.Mac : Redactor.MaskMac(d.Mac), IPv6 = ids ? d.IPv6 : [] });
        Save($"networkbeast-devices-{DateTime.Now:yyyyMMdd-HHmm}.json", "JSON|*.json", System.Text.Json.JsonSerializer.Serialize(new { includesIdentifiers = ids, devices = data }, ReportExporter.Json));
    }

    private void Save(string name, string filter, string content)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog { FileName = name, Filter = filter };
        if (dlg.ShowDialog() != true) return;
        try { File.WriteAllText(dlg.FileName, content, new UTF8Encoding(true)); _toasts.Show(L("Toast.Exported"), dlg.FileName, "State.Ok", true); }
        catch (Exception ex) { _log.Error("Device export failed", ex); _toasts.Show(L("Toast.ExportFailed"), ex.Message, "State.Bad", true); }
    }

    public void OnSnapshotChanged() => ApplyFilter();

    protected override void OnLanguageChanged()
    {
        _syncing = true;
        try
        {
            var f = SelectedFilter?.Value ?? DeviceFilter.All;
            Filters = Choices.OfEnum<DeviceFilter>();
            SelectedFilter = Filters.First(x => x.Value == f);
        }
        finally { _syncing = false; }
        ApplyFilter();
        if (Selected is not null) BuildDetails(Selected.Record);
        if (_progressText is not null) Progress = _progressText();
        if (_lastRefreshText is not null) LastRefresh = _lastRefreshText();
    }

    protected override void OnThemeChanged() => ApplyFilter();
}
