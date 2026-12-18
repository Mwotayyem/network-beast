using System.Collections.ObjectModel;
using System.Globalization;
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
using static NetworkBeast.App.Localization.Strings;

namespace NetworkBeast.App.ViewModels;

public sealed record AdapterCard(string Title, string Subtitle, bool IsActive, bool IsUp, Brush StatusBrush, IReadOnlyList<DetailRow> Rows);

public sealed record CapabilityRow(string Feature, string Status, Brush Brush, string Evidence);

public sealed record RouteRow(string Interface, string NextHop, string Metric);

/// <summary>Network &amp; Device Profile + Router Center. Everything is read from Windows on refresh or user-supplied.</summary>
public sealed partial class ProfileViewModel : ViewModelBase
{
    private readonly MonitoringEngine _engine;
    private readonly SettingsService _settings;
    private readonly IRouterDiscovery _router;
    private readonly DialogService _dialogs;
    private readonly IAppLog _log;
    private UpnpDeviceDescription? _upnp;
    private string _upnpState = "NotChecked";

    public ProfileViewModel(MonitoringEngine engine, SettingsService settings, IRouterDiscovery router, DialogService dialogs, IAppLog log, WifiEnvironmentViewModel wifi)
    {
        _engine = engine; _settings = settings; _router = router; _dialogs = dialogs; _log = log; Wifi = wifi;
        LoadProfileFields();
        BuildAdapterChoices();
    }

    public WifiEnvironmentViewModel Wifi { get; }
    public ObservableCollection<AdapterCard> Adapters { get; } = [];
    public ObservableCollection<DetailRow> ActiveRoute { get; } = [];
    public ObservableCollection<RouteRow> Routes { get; } = [];
    public ObservableCollection<DetailRow> Identity { get; } = [];
    public ObservableCollection<CapabilityRow> Capabilities { get; } = [];
    public ObservableCollection<DetailRow> SpeedConcepts { get; } = [];

    [ObservableProperty] private List<Choice<string>> _adapterChoices = [];
    [ObservableProperty] private Choice<string>? _selectedAdapter;
    [ObservableProperty] private bool _showSensitive;
    [ObservableProperty] private bool _hideInactive = true;
    [ObservableProperty] private bool _showVirtual;
    [ObservableProperty] private string _hiddenAdaptersText = "";
    [ObservableProperty] private string _snapshotInfo = "";
    [ObservableProperty] private bool _upnpRunning;
    [ObservableProperty] private string _upnpStatus = "";

    // User-supplied profile fields (never auto-filled)
    [ObservableProperty] private string _routerBrand = "";
    [ObservableProperty] private string _routerModel = "";
    [ObservableProperty] private string _routerFirmware = "";
    [ObservableProperty] private string _ispName = "";
    [ObservableProperty] private string _planDown = "";
    [ObservableProperty] private string _planUp = "";
    [ObservableProperty] private string _manualGateway = "";
    [ObservableProperty] private string _profileStatus = "";

    private void LoadProfileFields()
    {
        var s = _settings.Current;
        RouterBrand = s.RouterBrand; RouterModel = s.RouterModel; RouterFirmware = s.RouterFirmware; IspName = s.IspName;
        PlanDown = s.PlanDownMbps?.ToString(CultureInfo.InvariantCulture) ?? "";
        PlanUp = s.PlanUpMbps?.ToString(CultureInfo.InvariantCulture) ?? "";
        ManualGateway = s.ManualGateway;
        ShowSensitive = s.ShowSensitiveIdentifiers;
        ShowVirtual = s.ShowVirtualAdapters;
    }

    partial void OnShowSensitiveChanged(bool value)
    {
        if (_settings.Current.ShowSensitiveIdentifiers != value) _settings.Update(s => s.ShowSensitiveIdentifiers = value);
        Refresh();
    }

    partial void OnHideInactiveChanged(bool value) => Refresh();

    partial void OnShowVirtualChanged(bool value)
    {
        if (_settings.Current.ShowVirtualAdapters != value) _settings.Update(s => s.ShowVirtualAdapters = value);
        Refresh();
    }

    partial void OnSelectedAdapterChanged(Choice<string>? value)
    {
        if (value is null || value.Value == _settings.Current.PreferredAdapterId) return;
        _settings.Update(s => s.PreferredAdapterId = value.Value);
    }

    private void BuildAdapterChoices()
    {
        var snap = _engine.Snapshot;
        var list = new List<Choice<string>> { new("auto", L("Profile.AdapterAuto")) };
        list.AddRange(snap.Adapters.Where(a => a.IsUp).Select(a => new Choice<string>(a.Id, $"{a.Name} — {Localizer.Enum(a.Media)}")));
        var pref = _settings.Current.PreferredAdapterId;
        if (list.All(c => c.Value != pref)) list.Add(new Choice<string>(pref, L("Profile.AdapterUnavailable")));
        AdapterChoices = list;
        SelectedAdapter = list.First(c => c.Value == pref); // handler ignores the already-saved preference
    }

    [RelayCommand]
    private void RefreshNow()
    {
        _engine.RefreshSnapshotNow();
        Refresh();
    }

    public void Refresh()
    {
        var snap = _engine.Snapshot;
        var s = _settings.Current;
        bool show = s.ShowSensitiveIdentifiers;
        SnapshotInfo = LF("Profile.SnapshotInfo", Localizer.DateTime(snap.Timestamp), snap.IsSimulated ? L("Provenance.Simulated") : L("Provenance.WindowsApi"));

        Adapters.Clear();
        bool Visible(AdapterInfo a) => (!HideInactive || a.IsUp) && (ShowVirtual || a.Class == AdapterClass.Physical || a.Id == snap.ActiveAdapterId);
        int hidden = snap.Adapters.Count(a => !Visible(a));
        HiddenAdaptersText = hidden == 0 ? "" : LF("Profile.HiddenAdapters", hidden.ToString(CultureInfo.InvariantCulture));
        foreach (var a in snap.Adapters.Where(Visible).OrderByDescending(a => a.Id == snap.ActiveAdapterId).ThenBy(a => a.Class))
        {
            var rows = new List<DetailRow>
            {
                new(L("Detail.Driver"), a.Description, null, false),
                new(L("Detail.Media"), Localizer.Enum(a.Media), null, false),
                new(L("Detail.Class"), Localizer.Enum(a.Class), a.Class == AdapterClass.Physical ? null : L("Profile.ClassNote"), false),
                new(L("Detail.Status"), a.OperationalStatus),
                new(L("Detail.LinkSpeed"), a.LinkSpeedBps > 0 ? ScanOrchestrator.FormatLink(a.LinkSpeedBps) : L("Common.Unknown")),
            };
            foreach (var ip in a.Addresses)
                rows.Add(new(ip.IsIPv6 ? "IPv6" : "IPv4", show ? ip.ToString() : $"{Redactor.MaskOwnAddress(ip.Address)}/{ip.PrefixLength}"));
            rows.Add(new(L("Detail.Gateway"), a.Gateways.Count == 0 ? "—" : string.Join(", ", a.Gateways)));
            rows.Add(new(L("Detail.DnsServers"), a.DnsServers.Count == 0 ? "—" : string.Join(", ", a.DnsServers)));
            rows.Add(new("DHCP", a.DhcpEnabled switch { true => L("Common.Enabled"), false => L("Common.Disabled"), _ => L("Common.NotExposed") }
                + (a.DhcpServers.Count > 0 ? $" ({string.Join(", ", a.DhcpServers)})" : ""), null, false));
            rows.Add(new(L("Detail.Mac"), show ? Redactor.FormatMac(a.PhysicalAddress) : Redactor.MaskMac(a.PhysicalAddress)));
            rows.Add(new(L("Detail.Bytes"), $"↓ {Localizer.Bytes(a.BytesReceived)}   ↑ {Localizer.Bytes(a.BytesSent)}"));
            bool active = a.Id == snap.ActiveAdapterId;
            Adapters.Add(new AdapterCard(a.Name, active ? L("Profile.ActiveRoute") : a.IsUp ? (a.Class == AdapterClass.Physical ? L("Profile.UpNotRoute") : L("Profile.UpVirtual")) : L("Profile.NotConnected"),
                active, a.IsUp, ThemeService.Brush(active ? "Accent" : a.IsUp ? "State.Ok" : "State.Unknown"), rows));
        }

        ActiveRoute.Clear();
        var act = snap.ActiveAdapter;
        ActiveRoute.Add(new DetailRow(L("Detail.Adapter"), act?.Name ?? L("Common.None"), L("Provenance.WindowsApi"), false));
        ActiveRoute.Add(new DetailRow(L("Detail.RouteReason"), Localizer.Enum(snap.SelectionReason), null, false));
        ActiveRoute.Add(new DetailRow(L("Detail.Gateway"), snap.Gateway?.ToString() ?? L("Common.Unknown"), Localizer.Enum(snap.GatewayProvenance)));
        ActiveRoute.Add(new DetailRow(L("Detail.PublicIp"), L("Profile.PublicIpNotCollected"), null, false));

        Routes.Clear();
        foreach (var r in snap.DefaultRoutes.OrderBy(r => r.RouteMetric))
        {
            var ad = snap.Adapters.FirstOrDefault(a => r.IsIPv6 ? a.IPv6InterfaceIndex == r.InterfaceIndex : a.IPv4InterfaceIndex == r.InterfaceIndex);
            Routes.Add(new RouteRow($"{ad?.Name ?? "#" + r.InterfaceIndex.ToString(CultureInfo.InvariantCulture)}", r.NextHop.ToString(), r.RouteMetric.ToString(CultureInfo.InvariantCulture)));
        }

        BuildIdentity();
        BuildCapabilities();
        BuildSpeedConcepts();
        BuildAdapterChoices();
    }

    private void BuildIdentity()
    {
        var s = _settings.Current;
        Identity.Clear();
        void Add(string label, string userValue, string? deviceValue)
        {
            if (!string.IsNullOrWhiteSpace(userValue)) Identity.Add(new DetailRow(label, userValue, L("Provenance.UserSupplied"), false));
            else if (!string.IsNullOrWhiteSpace(deviceValue)) Identity.Add(new DetailRow(label, deviceValue!, L("Provenance.DeviceReported"), false));
            else Identity.Add(new DetailRow(label, L("Common.UnknownIdentity"), null, false));
        }
        Add(L("Router.Brand"), s.RouterBrand, _upnp?.Manufacturer);
        Add(L("Router.Model"), s.RouterModel, string.Join(" ", new[] { _upnp?.ModelName, _upnp?.ModelNumber }.Where(x => !string.IsNullOrWhiteSpace(x))));
        Add(L("Router.Firmware"), s.RouterFirmware, null);
        Add(L("Router.FriendlyName"), "", _upnp?.FriendlyName);
        Add(L("Router.Isp"), s.IspName, null);
    }

    private void BuildCapabilities()
    {
        Capabilities.Clear();
        var gw = _engine.GatewayStats(TimeSpan.FromMinutes(5));
        Capabilities.Add(new CapabilityRow(L("Cap.Reachability"),
            gw.Sent == 0 ? L("Cap.Status.NotTested") : gw.Received > 0 ? L("Cap.Status.Available") : L("Cap.Status.Inconclusive"),
            ThemeService.Brush(gw.Sent == 0 ? "State.Unknown" : gw.Received > 0 ? "State.Ok" : "State.Inconclusive"), L("Cap.Reachability.Evidence")));
        Capabilities.Add(new CapabilityRow(L("Cap.Upnp"),
            _upnpState switch { "Found" => L("Cap.Status.Available"), "None" => L("Cap.Status.NoResponse"), "Error" => L("Cap.Status.Error"), _ => L("Cap.Status.NotChecked") },
            ThemeService.Brush(_upnpState == "Found" ? "State.Ok" : "State.Unknown"), L("Cap.Upnp.Evidence")));
        Capabilities.Add(new CapabilityRow(L("Cap.Qos"), L("Cap.Status.Unsupported"), ThemeService.Brush("State.Unknown"), L("Cap.Qos.Evidence")));
        Capabilities.Add(new CapabilityRow(L("Cap.PerDevice"), L("Cap.Status.Unsupported"), ThemeService.Brush("State.Unknown"), L("Cap.PerDevice.Evidence")));
        Capabilities.Add(new CapabilityRow(L("Cap.Login"), L("Cap.Status.NotImplemented"), ThemeService.Brush("State.Unknown"), L("Cap.Login.Evidence")));
        Capabilities.Add(new CapabilityRow(L("Cap.Changes"), L("Cap.Status.Disabled"), ThemeService.Brush("State.Unknown"), L("Cap.Changes.Evidence")));
    }

    private void BuildSpeedConcepts()
    {
        var s = _settings.Current;
        var snap = _engine.Snapshot;
        SpeedConcepts.Clear();
        SpeedConcepts.Add(new DetailRow(L("Concept.Plan"), s.PlanDownMbps is double p ? $"{p:0.#} Mbps" + (s.PlanUpMbps is double u ? $" / {u:0.#} Mbps" : "") : L("Common.NotSet"), L("Provenance.UserSupplied")));
        SpeedConcepts.Add(new DetailRow(L("Concept.Link"), snap.ActiveAdapter is { LinkSpeedBps: > 0 } a ? ScanOrchestrator.FormatLink(a.LinkSpeedBps) : L("Common.Unknown"), L("Provenance.WindowsApi")));
        var rate = _engine.LatestRate;
        SpeedConcepts.Add(new DetailRow(L("Concept.Throughput"), rate is null ? "—" : $"↓ {Localizer.Bitrate(rate.DownBitsPerSec)}  ↑ {Localizer.Bitrate(rate.UpBitsPerSec)}", L("Provenance.Measured")));
        SpeedConcepts.Add(new DetailRow(L("Concept.SpeedTest"), L("Concept.SpeedTestWhere"), null, false));
    }

    [RelayCommand]
    private void SaveProfile()
    {
        double? Parse(string v) => double.TryParse(v.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d > 0 && d < 1_000_000 ? d : null;
        if (ManualGateway.Trim().Length > 0 && !System.Net.IPAddress.TryParse(ManualGateway.Trim(), out _)) { ProfileStatus = L("Profile.InvalidGateway"); return; }
        if ((PlanDown.Trim().Length > 0 && Parse(PlanDown) is null) || (PlanUp.Trim().Length > 0 && Parse(PlanUp) is null)) { ProfileStatus = L("Profile.InvalidPlan"); return; }
        _settings.Update(s =>
        {
            s.RouterBrand = RouterBrand.Trim(); s.RouterModel = RouterModel.Trim(); s.RouterFirmware = RouterFirmware.Trim(); s.IspName = IspName.Trim();
            s.PlanDownMbps = Parse(PlanDown); s.PlanUpMbps = Parse(PlanUp); s.ManualGateway = ManualGateway.Trim();
        });
        ProfileStatus = L("Profile.Saved");
        _engine.RefreshSnapshotNow();
        Refresh();
    }

    [RelayCommand]
    private async Task QueryUpnpAsync()
    {
        var gw = _engine.Snapshot.Gateway;
        if (gw is null) { UpnpStatus = L("Upnp.NoGateway"); return; }
        bool ok = await _dialogs.ConfirmAsync(L("Upnp.ConfirmTitle"), LF("Upnp.ConfirmBody", gw.ToString()), L("Upnp.Ask"));
        if (!ok) return;
        UpnpRunning = true;
        UpnpStatus = L("Upnp.Running");
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            _upnp = await _router.QueryUpnpAsync(gw, cts.Token);
            _upnpState = _upnp is null ? "None" : "Found";
            UpnpStatus = _upnp is null ? L("Upnp.None") : LF("Upnp.Found", Localizer.Time(_upnp.Time));
        }
        catch (Exception ex)
        {
            _log.Warn("UPnP query failed: " + ex.GetType().Name);
            _upnpState = "Error";
            UpnpStatus = L("Upnp.Error");
        }
        finally { UpnpRunning = false; BuildIdentity(); BuildCapabilities(); }
    }

    protected override void OnLanguageChanged() => Refresh();
    protected override void OnThemeChanged() => Refresh();
}
