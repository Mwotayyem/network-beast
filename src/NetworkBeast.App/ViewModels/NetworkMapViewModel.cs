using System.Collections.ObjectModel;
using System.Globalization;
using System.Net;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NetworkBeast.App.Services;
using NetworkBeast.Core.Abstractions;
using NetworkBeast.Core.Diagnostics;
using NetworkBeast.Core.Localization;
using NetworkBeast.Core.Models;
using NetworkBeast.Core.Monitoring;
using NetworkBeast.Core.Privacy;
using NetworkBeast.Core.Topology;
using static NetworkBeast.App.Localization.Strings;

namespace NetworkBeast.App.ViewModels;

/// <summary>One clickable node on the map. Plain observable object (no static subscriptions).</summary>
public sealed partial class MapNodeViewModel : ObservableObject
{
    public MapNodeViewModel(MapNode node) => Model = node;

    [ObservableProperty] private MapNode _model;
    [ObservableProperty] private double _x;
    [ObservableProperty] private double _y;
    [ObservableProperty] private double _size = 80;
    [ObservableProperty] private double _boxWidth = 140;
    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private bool _animateTesting;
    [ObservableProperty] private string _role = "";
    [ObservableProperty] private string _stateText = "";
    [ObservableProperty] private string _metricText = "";
    [ObservableProperty] private Brush _stateBrush = Brushes.Gray;

    public string Id => Model.Id;
    public NodeKind Kind => Model.Kind;
    public bool IsHop => Model.Kind == NodeKind.Hop;
    public string? Identifier => Model.Identifier;
    public string? Secondary => Model.Secondary;
    public bool IsPlaceholder => Model.IsPlaceholder;
    public bool IsDevice => Model.Kind == NodeKind.Device;
    /// <summary>Hops show only "#n" on the map; the address is in the tooltip/details (prevents overlap).</summary>
    public bool ShowIdentifier => Model.Kind != NodeKind.Hop;
    public string IconKey => Model.Kind switch
    {
        NodeKind.Device => DevicesIconFor(Model.DeviceType),
        NodeKind.Computer => "Icon.Pc",
        NodeKind.Adapter => "Icon.Adapter",
        NodeKind.Gateway => "Icon.Router",
        NodeKind.Internet => "Icon.Cloud",
        NodeKind.Target => "Icon.Target",
        _ => "Icon.Hop",
    };
    private static string DevicesIconFor(Core.Devices.DeviceType t) => DeviceRowViewModel.IconFor(t);
    public double Left => X - BoxWidth / 2;
    public double Top => Y - Size / 2;
    public string AutomationName => $"{Role}: {Identifier ?? L("Common.Unknown")} — {StateText} {MetricText}".Trim();

    partial void OnXChanged(double value) => OnPropertyChanged(nameof(Left));
    partial void OnYChanged(double value) => OnPropertyChanged(nameof(Top));
    partial void OnSizeChanged(double value) { OnPropertyChanged(nameof(Top)); OnPropertyChanged(nameof(IconSize)); }
    public double IconSize => Math.Round(Size * (IsHop ? 0.55 : 0.46));
    partial void OnBoxWidthChanged(double value) => OnPropertyChanged(nameof(Left));

    partial void OnModelChanged(MapNode value)
    {
        OnPropertyChanged(nameof(Identifier));
        OnPropertyChanged(nameof(Secondary));
        OnPropertyChanged(nameof(IsPlaceholder));
        Refresh();
    }

    public void Refresh()
    {
        Role = Model.Kind switch
        {
            NodeKind.Hop => LF("Map.HopRole", Model.HopTtl.ToString(CultureInfo.InvariantCulture)),
            NodeKind.Device => Model.DeviceType == Core.Devices.DeviceType.Unknown ? L("Map.Node.Device") : Localizer.Enum(Model.DeviceType),
            _ => L(Model.RoleKey),
        };
        StateText = Localizer.Enum(Model.State);
        MetricText = Model.RttMs is double r ? Localizer.Ms(r) : "";
        StateBrush = ThemeService.Brush(StateBrushes.KeyFor(Model.State));
        OnPropertyChanged(nameof(AutomationName));
    }
}

/// <summary>
/// The live network map: real topology, real scan events, aggregate adapter rates, selection and details.
/// Animation is decided by <see cref="MotionPolicy"/>; the renderer reads state from here.
/// </summary>
public sealed partial class NetworkMapViewModel : ViewModelBase
{
    private readonly MonitoringEngine _engine;
    private readonly SettingsService _settings;
    private readonly ITraceRouteService _trace;
    private readonly IDnsProbe _dns;
    private readonly IAppLog _log;
    private readonly LiveMetrics _metrics;
    private IReadOnlyList<Core.Devices.DeviceRecord> _devices = [];
    private readonly Dictionary<string, MapNodeViewModel> _byId = [];
    private CancellationTokenSource? _traceCts;
    private IReadOnlyList<TraceHop>? _hops;
    private string? _hopsForTarget;
    private DateTimeOffset _lastScanEnd = DateTimeOffset.MinValue;
    private bool _systemAnimations = SystemParameters.ClientAreaAnimation;

    public NetworkMapViewModel(MonitoringEngine engine, SettingsService settings, ITraceRouteService trace, IDnsProbe dns, IAppLog log, LiveMetrics metrics)
    {
        _engine = engine; _settings = settings; _trace = trace; _dns = dns; _log = log; _metrics = metrics;
        _userPaused = settings.Current.AnimationsPaused;
        SystemParameters.StaticPropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SystemParameters.ClientAreaAnimation)) { _systemAnimations = SystemParameters.ClientAreaAnimation; UpdateMotion(); }
        };
    }

    public ObservableCollection<MapNodeViewModel> Nodes { get; } = [];
    public ObservableCollection<DetailRow> Details { get; } = [];
    public PulseTracker Pulses { get; } = new();
    public Topology Topology { get; private set; } = Topology.Empty;

    /// <summary>Incremented whenever the renderer must redraw edges (state or structure).</summary>
    [ObservableProperty] private int _renderVersion;
    [ObservableProperty] private int _structureVersion;
    [ObservableProperty] private MapNodeViewModel? _selectedNode;
    [ObservableProperty] private string _detailTitle = "";
    [ObservableProperty] private string _detailState = "";
    [ObservableProperty] private Brush _detailBrush = Brushes.Gray;
    [ObservableProperty] private string _detailExplanation = "";
    [ObservableProperty] private double[] _detailSpark = [];
    [ObservableProperty] private bool _userPaused;
    [ObservableProperty] private MotionMode _motion = MotionMode.Full;
    [ObservableProperty] private string _motionText = "";
    [ObservableProperty] private double _downBps;
    [ObservableProperty] private double _upBps;
    [ObservableProperty] private bool _hasRates;
    [ObservableProperty] private string _downText = "—";
    [ObservableProperty] private string _upText = "—";
    [ObservableProperty] private string _flowNote = "";
    [ObservableProperty] private double _zoom = 1.0;
    [ObservableProperty] private bool _showList;
    [ObservableProperty] private bool _isTracing;
    [ObservableProperty] private string _traceStatus = "";
    [ObservableProperty] private bool _isScanning;
    [ObservableProperty] private string _emptyStateText = "";
    [ObservableProperty] private bool _isSimulated;

    public bool WindowMinimized { get; set { field = value; UpdateMotion(); } }
    public bool MapVisible { get; set { field = value; UpdateMotion(); } } = true;
    public long LinkSpeedBps => _engine.Snapshot.ActiveAdapter?.LinkSpeedBps ?? 0;
    public IReadOnlyList<TraceHop> Hops => _hops ?? [];

    partial void OnUserPausedChanged(bool value)
    {
        UpdateMotion();
        if (_settings.Current.AnimationsPaused != value) _settings.Update(s => s.AnimationsPaused = value);
    }

    public void UpdateMotion()
    {
        var mode = MotionPolicy.Decide(new MotionInputs
        {
            Preference = _settings.Current.Motion,
            SystemAnimationsEnabled = _systemAnimations,
            UserPaused = UserPaused,
            GamingActive = _engine.IsGaming,
            WindowMinimized = WindowMinimized,
            MapVisible = MapVisible,
            CpuBackoff = _engine.CpuBackoff,
        });
        Motion = mode;
        MotionText = _engine.IsGaming ? L("Map.Motion.Gaming")
            : UserPaused ? L("Map.Motion.Paused")
            : mode == MotionMode.Reduced && _settings.Current.Motion == MotionPreference.FollowSystem && !_systemAnimations ? L("Map.Motion.System")
            : mode == MotionMode.Reduced && _engine.CpuBackoff ? L("Map.Motion.Backoff")
            : Localizer.Enum(mode);
        foreach (var n in Nodes) n.AnimateTesting = mode == MotionMode.Full && n.Model.State == NodeState.Testing;
    }

    /// <summary>Rebuild structure from the latest snapshot (adapter/gateway/target changes).</summary>
    public void Rebuild()
    {
        if (IsScanning) return; // structure is frozen during a scan; the orchestrator detects route changes itself
        var s = _settings.Current;
        var snap = _engine.Snapshot;
        if (_hopsForTarget != s.SelectedTarget.Host) { _hops = null; }
        var label = UserRouterLabel(s);
        var built = TopologyBuilder.Build(snap, s.SelectedTarget, s.ShowTraceHopsOnMap ? _hops : null, DateTimeOffset.Now, label);
        if (s.ShowDevicesOnMap && s.DeviceDiscoveryConsent) built = TopologyBuilder.WithDevices(built, _devices, DateTimeOffset.Now);
        Topology = CarryOverStates(Topology, built);
        IsSimulated = Topology.IsSimulated;
        SyncNodes();
        StructureVersion++;
        RenderVersion++;
        EmptyStateText = snap.ActiveAdapter is null ? L("Map.Empty.NoAdapter") : snap.Gateway is null ? L("Map.Empty.NoGateway") : "";
        if (SelectedNode is not null) Select(SelectedNode.Id);
    }

    /// <summary>
    /// A periodic snapshot refresh must not erase measured states: nodes whose identity is unchanged keep
    /// their last state, RTT and probe time; anything that changed starts fresh.
    /// </summary>
    private static Topology CarryOverStates(Topology old, Topology fresh)
    {
        if (old.Nodes.Count == 0 || old.IsSimulated != fresh.IsSimulated) return fresh;
        var nodes = fresh.Nodes.Select(n =>
        {
            var o = old.Node(n.Id);
            bool same = o is not null && o.Identifier == n.Identifier && o.IsPlaceholder == n.IsPlaceholder && !n.IsPlaceholder && n.Kind != NodeKind.Computer;
            return same ? n with { State = o!.State == NodeState.Testing ? NodeState.NotTested : o.State, RttMs = o.RttMs, LastProbe = o.LastProbe } : n;
        }).ToList();
        var changed = nodes.Where(n => old.Node(n.Id) is not { } o || o.Identifier != n.Identifier).Select(n => n.Id).ToHashSet();
        var edges = fresh.Edges.Select(e =>
            old.Edge(e.Id) is { } oe && !changed.Contains(e.From) && !changed.Contains(e.To) && e.State != EdgeState.Failed && e.State != EdgeState.Unknown
                ? e with { State = oe.State == EdgeState.Testing ? EdgeState.Idle : oe.State } : e).ToList();
        return fresh with { Nodes = nodes, Edges = edges };
    }

    /// <summary>Observed LAN devices to show around the router (only when the user enabled it).</summary>
    public void SetDevices(IReadOnlyList<Core.Devices.DeviceRecord> devices)
    {
        _devices = devices;
        if (_settings.Current.ShowDevicesOnMap) Rebuild();
    }

    public bool ShowDevices
    {
        get => _settings.Current.ShowDevicesOnMap;
        set { if (value != _settings.Current.ShowDevicesOnMap) _settings.Update(s => s.ShowDevicesOnMap = value); OnPropertyChanged(); }
    }

    public bool ShowHops
    {
        get => _settings.Current.ShowTraceHopsOnMap;
        set { if (value != _settings.Current.ShowTraceHopsOnMap) _settings.Update(s => s.ShowTraceHopsOnMap = value); OnPropertyChanged(); }
    }

    private static string? UserRouterLabel(AppSettings s)
    {
        var parts = new[] { s.RouterBrand, s.RouterModel }.Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
        return parts.Count == 0 ? null : string.Join(" ", parts) + " · " + L("Provenance.UserSupplied");
    }

    private void SyncNodes()
    {
        var ids = Topology.Nodes.Select(n => n.Id).ToHashSet();
        foreach (var gone in Nodes.Where(n => !ids.Contains(n.Id)).ToList()) { Nodes.Remove(gone); _byId.Remove(gone.Id); }
        foreach (var n in Topology.Nodes)
        {
            if (_byId.TryGetValue(n.Id, out var vm)) vm.Model = n;
            else
            {
                vm = new MapNodeViewModel(n);
                vm.Refresh();
                _byId[n.Id] = vm;
                Nodes.Add(vm);
            }
        }
        foreach (var vm in Nodes) vm.AnimateTesting = Motion == MotionMode.Full && vm.Model.State == NodeState.Testing;
    }

    private void SetTopology(Topology t)
    {
        Topology = t;
        foreach (var n in t.Nodes)
            if (_byId.TryGetValue(n.Id, out var vm) && vm.Model != n)
            {
                vm.Model = n;
                vm.AnimateTesting = Motion == MotionMode.Full && n.State == NodeState.Testing;
            }
        RenderVersion++;
        if (SelectedNode is not null) BuildDetails(SelectedNode);
    }

    public void ApplyScanEvent(ScanEvent e, double nowSeconds)
    {
        if (e.Kind == ScanEventKind.ScanStarted) { IsScanning = true; Pulses.Clear(); }
        Pulses.Apply(e, nowSeconds);
        SetTopology(MapStateReducer.Apply(Topology, e));
        if (e.Kind is ScanEventKind.ScanCompleted or ScanEventKind.ScanCancelled)
        {
            IsScanning = false;
            _lastScanEnd = DateTimeOffset.Now;
            var snap = _engine.Snapshot;
            bool structureChanged = Topology.Node(NodeIds.Adapter)?.Identifier != snap.ActiveAdapter?.Name
                                    || Topology.Node(NodeIds.Gateway)?.Identifier != snap.Gateway?.ToString()
                                    || Topology.Node(NodeIds.Target)?.Identifier != _settings.Current.SelectedTarget.Host;
            if (structureChanged) Rebuild();
        }
    }

    /// <summary>Called by the UI tick: live RTT and aggregate rates (never during a scan's own state display).</summary>
    public void ApplyLive()
    {
        var rate = _engine.LatestRate;
        bool fresh = rate is not null && DateTimeOffset.Now - rate.Time < TimeSpan.FromSeconds(Math.Max(5, _engine.EffectiveThroughputIntervalMs / 1000.0 * 3));
        HasRates = fresh;
        DownBps = fresh ? rate!.DownBitsPerSec : 0;
        UpBps = fresh ? rate!.UpBitsPerSec : 0;
        DownText = fresh ? Localizer.Bitrate(DownBps) : "—";
        UpText = fresh ? Localizer.Bitrate(UpBps) : "—";
        FlowNote = fresh ? L("Map.Flow.Note") : _engine.Snapshot.ActiveAdapter is null ? L("Map.Flow.NoAdapter") : L("Map.Flow.NoSamples");

        if (IsScanning || DateTimeOffset.Now - _lastScanEnd < TimeSpan.FromSeconds(30)) return;
        var window = TimeSpan.FromSeconds(60);
        var g = _engine.GatewayStats(window);
        var t = _engine.TargetStats(window);
        var gLast = _engine.GatewayProbes.Snapshot().LastOrDefault()?.Time;
        var tLast = _engine.TargetProbes.Snapshot().LastOrDefault()?.Time;
        SetTopology(TopologyBuilder.ApplyLive(Topology, g.Sent > 0 ? g : null, t.Sent > 0 ? t : null, RuleThresholds.From(_settings.Current), gLast, tLast));
    }

    [RelayCommand]
    public void Select(string? id)
    {
        foreach (var n in Nodes) n.IsSelected = n.Id == id;
        SelectedNode = id is null ? null : Nodes.FirstOrDefault(n => n.Id == id);
        if (SelectedNode is not null) BuildDetails(SelectedNode);
    }

    [RelayCommand] private void SelectNode(MapNodeViewModel? node) => Select(node?.Id);
    [RelayCommand] private void ClearSelection() => Select(null);
    [RelayCommand] private void ZoomIn() => Zoom = Math.Min(2.0, Zoom + 0.2);
    [RelayCommand] private void ZoomOut() => Zoom = Math.Max(0.6, Zoom - 0.2);
    [RelayCommand] private void ResetView() { Zoom = 1.0; Select(null); }

    private void BuildDetails(MapNodeViewModel vm)
    {
        var n = vm.Model;
        vm.Refresh();
        DetailTitle = vm.Role;
        DetailState = vm.StateText;
        DetailBrush = vm.StateBrush;
        Details.Clear();
        var snap = _engine.Snapshot;
        var s = _settings.Current;
        string src(Provenance p) => Localizer.Enum(p);
        DetailSpark = [];
        switch (n.Kind)
        {
            case NodeKind.Computer:
                DetailExplanation = L("Map.Detail.Computer");
                Details.Add(new DetailRow(L("Detail.Adapters"), snap.Adapters.Count(a => a.IsUp).ToString(CultureInfo.InvariantCulture) + " / " + snap.Adapters.Count.ToString(CultureInfo.InvariantCulture), src(Provenance.WindowsApi)));
                Details.Add(new DetailRow(L("Detail.RouteReason"), Localizer.Enum(snap.SelectionReason), src(Provenance.WindowsApi), false));
                if (_engine.LastResource is { } r)
                    Details.Add(new DetailRow(L("Detail.AppCost"), $"{r.CpuPercent:0.0}% CPU · {Localizer.Bytes(r.WorkingSetBytes)}", src(Provenance.Measured)));
                Details.Add(new DetailRow(L("Detail.Snapshot"), Localizer.Time(snap.Timestamp)));
                break;
            case NodeKind.Adapter:
                var a = snap.ActiveAdapter;
                DetailExplanation = a is null ? L("Map.Detail.NoAdapter") : L("Map.Detail.Adapter");
                if (a is not null)
                {
                    Details.Add(new DetailRow(L("Detail.Name"), a.Name, src(Provenance.WindowsApi), false));
                    Details.Add(new DetailRow(L("Detail.Driver"), a.Description, src(Provenance.WindowsApi), false));
                    Details.Add(new DetailRow(L("Detail.Media"), Localizer.Enum(a.Media), null, false));
                    Details.Add(new DetailRow(L("Detail.LinkSpeed"), a.LinkSpeedBps > 0 ? ScanOrchestrator.FormatLink(a.LinkSpeedBps) : L("Common.Unknown"), src(Provenance.WindowsApi)));
                    foreach (var ip in a.Addresses.Where(x => !x.IsLinkLocal).Take(4))
                        Details.Add(new DetailRow(ip.IsIPv6 ? "IPv6" : "IPv4", s.ShowSensitiveIdentifiers ? ip.ToString() : $"{Redactor.MaskOwnAddress(ip.Address)}/{ip.PrefixLength}"));
                    Details.Add(new DetailRow(L("Detail.Throughput"), $"↓ {DownText}   ↑ {UpText}", src(Provenance.Measured)));
                    Details.Add(new DetailRow(L("Detail.Mac"), s.ShowSensitiveIdentifiers ? Redactor.FormatMac(a.PhysicalAddress) : Redactor.MaskMac(a.PhysicalAddress)));
                    DetailSpark = _engine.Rates.Snapshot().TakeLast(90).Select(x => x.DownBitsPerSec).ToArray();
                }
                break;
            case NodeKind.Gateway:
                DetailExplanation = n.IsPlaceholder ? L("Map.Detail.NoGateway") : L("Map.Detail.Gateway");
                if (!n.IsPlaceholder)
                {
                    Details.Add(new DetailRow(L("Detail.Address"), n.Identifier ?? "—", src(n.Provenance)));
                    var live = _metrics.Compute();
                    AddVerdict(live.Gateway);
                    AddRttRows(_engine.GatewayStats(TimeSpan.FromMinutes(1)));
                    Details.Add(new DetailRow(L("Detail.LastProbe"), Localizer.Time(n.LastProbe)));
                    Details.Add(new DetailRow(L("Detail.Identity"), UserRouterLabel(s) ?? L("Common.UnknownIdentity"), null, false));
                    DetailSpark = _engine.GatewayProbes.Snapshot().TakeLast(60).Select(p => p.RttMs ?? double.NaN).ToArray();
                }
                break;
            case NodeKind.Internet:
                DetailExplanation = L("Map.Detail.Internet");
                if (s.IspName.Length > 0) Details.Add(new DetailRow(L("Detail.Isp"), s.IspName, src(Provenance.UserSupplied), false));
                else Details.Add(new DetailRow(L("Detail.Isp"), L("Common.UnknownIdentity"), null, false));
                var dns = snap.ActiveAdapter?.DnsServers ?? [];
                Details.Add(new DetailRow(L("Detail.DnsServers"), dns.Count == 0 ? "—" : string.Join(", ", dns.Take(3)), src(Provenance.WindowsApi)));
                break;
            case NodeKind.Target:
                DetailExplanation = L("Map.Detail.Target");
                Details.Add(new DetailRow(L("Detail.Target"), s.SelectedTarget.DisplayName, src(Provenance.UserSupplied), false));
                Details.Add(new DetailRow(L("Detail.Host"), s.SelectedTarget.Host));
                var lt = _metrics.Compute();
                AddVerdict(lt.Target);
                AddVerdict(lt.Loss);
                AddVerdict(lt.Jitter);
                Details.Add(new DetailRow(L("Detail.Note"), L("Report.NotGamePing"), null, false));
                AddRttRows(_engine.TargetStats(TimeSpan.FromMinutes(1)));
                Details.Add(new DetailRow(L("Detail.LastProbe"), Localizer.Time(n.LastProbe)));
                DetailSpark = _engine.TargetProbes.Snapshot().TakeLast(60).Select(p => p.RttMs ?? double.NaN).ToArray();
                break;
            case NodeKind.Hop:
                DetailExplanation = n.IsPlaceholder ? L("Map.Detail.HopTimeout") : L("Map.Detail.Hop");
                Details.Add(new DetailRow("TTL", n.HopTtl.ToString(CultureInfo.InvariantCulture)));
                Details.Add(new DetailRow(L("Detail.Address"), n.Identifier ?? "*", src(n.Provenance)));
                Details.Add(new DetailRow("RTT", Localizer.Ms(n.RttMs), src(Provenance.Measured)));
                Details.Add(new DetailRow(L("Detail.Note"), L("Q.Reason.Hop"), null, false));
                break;
            case NodeKind.Device:
                DetailExplanation = L("Map.Detail.Device");
                var d = _devices.FirstOrDefault(x => x.Id == n.DeviceId);
                if (d is not null)
                {
                    Details.Add(new DetailRow(L("Dev.D.Name"), d.DisplayName ?? L("Dev.Unnamed"), d.UserLabel is not null ? L("DeviceSource.UserLabel") : null, false));
                    Details.Add(new DetailRow(L("Dev.D.Type"), DeviceRowViewModel.TypeLabel(d), d.TypeReasonKey is null ? null : LF(d.TypeReasonKey, d.TypeReasonArg ?? ""), false));
                    Details.Add(new DetailRow("IPv4", d.IPv4 ?? "—"));
                    Details.Add(new DetailRow(L("Dev.D.Presence"), Localizer.Enum(d.Presence(DateTimeOffset.Now)), L($"Dev.PresenceWhy.{d.Presence(DateTimeOffset.Now)}"), false));
                    Details.Add(new DetailRow(L("Dev.D.LastSeen"), Localizer.DateTime(d.LastSeen)));
                    Details.Add(new DetailRow(L("Dev.D.Bandwidth"), L("Dev.D.BandwidthUnavailable"), null, false));
                }
                break;
        }
    }

    /// <summary>Verdict row from the shared policy: word + one-line reason (same text as the Overview card).</summary>
    private void AddVerdict(Core.Metrics.MetricAssessment a)
    {
        var vm = new MetricViewModel().Update(a);
        Details.Add(new DetailRow(vm.Title, $"{vm.ValueText} — {vm.VerdictText}", vm.OneLiner, false));
    }

    private void AddRttRows(RttStats st)
    {
        if (st.Sent == 0) { Details.Add(new DetailRow(L("Detail.Live"), L("Common.NotTested"))); return; }
        Details.Add(new DetailRow(L("Detail.Median"), Localizer.Ms(st.MedianMs), L("Detail.Last60s")));
        Details.Add(new DetailRow("p95", Localizer.Ms(st.P95Ms)));
        Details.Add(new DetailRow(L("Detail.Jitter"), Localizer.Ms(st.JitterProxyMs)));
        Details.Add(new DetailRow(L("Detail.Loss"), $"{st.LossPercent:0.#}% ({st.Sent - st.Received}/{st.Sent})"));
        if (st.Received == 0) Details.Add(new DetailRow(L("Detail.Note"), L("Map.Detail.IcmpBlockedNote"), null, false));
    }

    [RelayCommand]
    private async Task TraceRouteAsync()
    {
        if (IsTracing) { _traceCts?.Cancel(); return; }
        if (!_engine.HeavyTestsAllowed) { TraceStatus = L("Trace.BlockedGaming"); return; }
        var target = _settings.Current.SelectedTarget;
        IPAddress? dest = IPAddress.TryParse(target.Host, out var ip) ? ip : null;
        _traceCts = new CancellationTokenSource();
        using var protection = new Core.Monitoring.GamingWorkLease(_engine, _traceCts.Token);
        IsTracing = true;
        TraceStatus = L("Trace.Running");
        var hops = new List<TraceHop>();
        try
        {
            if (dest is null)
            {
                var r = await _dns.ResolveAsync(target.Host, 3000, protection.Token);
                dest = r.Success ? r.Addresses.FirstOrDefault(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork) ?? r.Addresses.FirstOrDefault() : null;
            }
            if (dest is null) { TraceStatus = L("Trace.Unresolved"); return; }
            await foreach (var hop in _trace.TraceAsync(dest, 20, 1000, protection.Token))
            {
                hops.Add(hop);
                _hops = hops.ToList();
                _hopsForTarget = target.Host;
                TraceStatus = LF("Trace.Progress", hop.Ttl.ToString(CultureInfo.InvariantCulture));
                Rebuild();
                OnPropertyChanged(nameof(Hops));
            }
            int responded = hops.Count(h => h.Responded);
            TraceStatus = LF("Trace.Done", hops.Count.ToString(CultureInfo.InvariantCulture), responded.ToString(CultureInfo.InvariantCulture));
        }
        catch (OperationCanceledException) { TraceStatus = L(_engine.IsGaming ? "Protection.Gaming" : "Trace.Cancelled"); }
        catch (Exception ex) { _log.Error("Traceroute failed", ex); TraceStatus = L("Trace.Failed"); }
        finally { IsTracing = false; _traceCts?.Dispose(); _traceCts = null; }
    }

    [RelayCommand]
    private void ClearHops() { _hops = null; Rebuild(); OnPropertyChanged(nameof(Hops)); TraceStatus = ""; }

    public void CancelWork() => _traceCts?.Cancel();

    protected override void OnLanguageChanged()
    {
        foreach (var n in Nodes) n.Refresh();
        UpdateMotion();
        Rebuild();
        if (SelectedNode is not null) BuildDetails(SelectedNode);
        ApplyLive();
    }

    protected override void OnThemeChanged()
    {
        foreach (var n in Nodes) n.Refresh();
        RenderVersion++;
        if (SelectedNode is not null) BuildDetails(SelectedNode);
    }
}
