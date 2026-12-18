using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NetworkBeast.App.Services;
using NetworkBeast.Core.Abstractions;
using NetworkBeast.Core.Devices;
using NetworkBeast.Core.History;
using NetworkBeast.Core.Localization;
using NetworkBeast.Core.Monitoring;
using NetworkBeast.Core.Wireless;
using static NetworkBeast.App.Localization.Strings;

namespace NetworkBeast.App.ViewModels;

public sealed record WifiNetworkRow(string Name, string Detail, string Signal, bool IsOwn, Brush SignalBrush);

/// <summary>
/// "Wi-Fi around you": a user-started, read-only scan of nearby networks with channel advice.
/// Never turns the radio or location on; postponed during games; results are not stored.
/// </summary>
public sealed partial class WifiEnvironmentViewModel : ViewModelBase
{
    private readonly IWifiScanner _scanner;
    private readonly MonitoringEngine _engine;
    private readonly IHistoryStore _history;
    private readonly INeighborTable _neighbors;
    private readonly IAppLog _log;
    private WifiEnvironmentReport? _report;
    private string _stateKey = "";

    public WifiEnvironmentViewModel(IWifiScanner scanner, MonitoringEngine engine, IHistoryStore history, INeighborTable neighbors, IAppLog log)
    {
        _scanner = scanner; _engine = engine; _history = history; _neighbors = neighbors; _log = log;
    }

    public ObservableCollection<WifiNetworkRow> Networks { get; } = [];
    public ObservableCollection<string> Advice { get; } = [];

    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(ScanCommand))] private bool _isBusy;
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private string _summary = "";
    [ObservableProperty] private string _sharedNote = "";
    [ObservableProperty] private bool _hasResults;
    [ObservableProperty] private bool _showWifiSettings;
    [ObservableProperty] private bool _showLocationSettings;

    private bool CanScan() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanScan))]
    private async Task ScanAsync()
    {
        if (_engine.IsGaming) { SetState("Wifi.State.Gaming"); return; }
        IsBusy = true;
        SetState("Wifi.Scanning");
        try
        {
            using var lease = new GamingWorkLease(_engine, CancellationToken.None);
            var scan = await Task.Run(() => _scanner.ScanAsync(lease.Token), lease.Token);
            var own = OwnMacs();
            _report = WifiChannelAdvisor.Analyze(scan, own);
            SetState(scan.State == WifiScanState.Ok ? "" : $"Wifi.State.{scan.State}");
            Render();
        }
        catch (OperationCanceledException) { SetState("Wifi.State.Gaming"); }
        catch (Exception ex) { _log.Warn("Wi-Fi scan failed: " + ex.GetType().Name); SetState("Wifi.State.Failed"); }
        finally { IsBusy = false; }
    }

    /// <summary>MACs of our own access points, used only in memory to tell our networks from the neighbours'.</summary>
    private List<string> OwnMacs()
    {
        var macs = new List<string>();
        try { macs.AddRange(_history.LoadDevices().Where(d => d.Mac is not null && (d.IsGateway || d.ProxiesOtherDevices || d.Type == DeviceType.Router)).Select(d => d.Mac!)); }
        catch (Exception ex) { _log.Warn("Device list unavailable for Wi-Fi scan: " + ex.GetType().Name); }
        if (_engine.Snapshot.Gateway is { } gw)
        {
            try { macs.AddRange(_neighbors.Read().Where(n => n.Address.Equals(gw) && n.Mac is not null).Select(n => n.Mac!)); }
            catch (Exception ex) { _log.Warn("Neighbor table unavailable for Wi-Fi scan: " + ex.GetType().Name); }
        }
        return macs.Distinct().ToList();
    }

    private void SetState(string key)
    {
        _stateKey = key;
        Status = key.Length > 0 ? L(key) : "";
        ShowWifiSettings = key == "Wifi.State.RadioOff";
        ShowLocationSettings = key == "Wifi.State.LocationDenied";
    }

    private void Render()
    {
        Networks.Clear();
        Advice.Clear();
        SharedNote = "";
        Summary = "";
        HasResults = _report is { Scan.State: WifiScanState.Ok };
        if (_report is not { Scan.State: WifiScanState.Ok } r) return;

        Summary = LF("Wifi.Summary", r.Networks.Count.ToString(CultureInfo.InvariantCulture), Localizer.Time(r.Scan.Time));
        foreach (var n in r.Networks)
        {
            var b = n.Bss;
            string name = b.Ssid.Length > 0 ? b.Ssid : L("Wifi.Hidden");
            string detail = LF("Wifi.Row", BandName(b.Band), b.Channel.ToString(CultureInfo.InvariantCulture));
            string brushKey = b.RssiDbm >= -60 ? "State.Ok" : b.RssiDbm >= -75 ? "State.Warn" : "State.Bad";
            Networks.Add(new WifiNetworkRow(name, detail, Localizer.Ltr($"{b.RssiDbm}{Localizer.Nbsp}dBm"), n.IsOwn, ThemeService.Brush(brushKey)));
        }
        foreach (var band in r.Bands)
        {
            string bn = BandName(band.Band), rec = band.Recommended.ToString(CultureInfo.InvariantCulture);
            Advice.Add(band.OwnChannel is not int oc ? LF("Wifi.Advice.NoOwn", bn, rec)
                : band.KeepCurrent ? LF("Wifi.Advice.Keep", bn, oc.ToString(CultureInfo.InvariantCulture))
                : LF("Wifi.Advice.Move", bn, rec, oc.ToString(CultureInfo.InvariantCulture)));
            Advice.Add(LF("Wifi.Loads", string.Join(" · ", band.Scores.Select(s => Localizer.Ltr($"{s.Channel}: {s.Load.ToString("0.0", CultureInfo.InvariantCulture)}")))));
        }
        if (!r.OwnNetworkHeard) Advice.Add(L("Wifi.OwnNotHeard"));
        Advice.Add(L("Wifi.Vantage"));
        if (r.SharedRelayChannel is int sc) SharedNote = LF("Wifi.Shared", sc.ToString(CultureInfo.InvariantCulture));
    }

    private static string BandName(WifiBand b) => L($"Wifi.Band.{b}");

    [RelayCommand] private void OpenWifiSettings() => OpenSettings("ms-settings:network-wifi");
    [RelayCommand] private void OpenLocationSettings() => OpenSettings("ms-settings:privacy-location");

    private void OpenSettings(string uri)
    {
        try { Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true }); }
        catch (Exception ex) { _log.Warn("Could not open Windows settings: " + ex.GetType().Name); }
    }

    protected override void OnLanguageChanged()
    {
        if (_stateKey.Length > 0) Status = L(_stateKey);
        Render();
    }
}
