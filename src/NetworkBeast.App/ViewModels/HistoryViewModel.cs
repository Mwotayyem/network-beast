using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NetworkBeast.App.Services;
using NetworkBeast.Core.Abstractions;
using NetworkBeast.Core.Export;
using NetworkBeast.Core.History;
using NetworkBeast.Core.Localization;
using NetworkBeast.Core.Models;
using NetworkBeast.Core.Monitoring;
using static NetworkBeast.App.Localization.Strings;

namespace NetworkBeast.App.ViewModels;

public sealed record DailyRow(string Day, string Series, string Minutes, string Avg, string WorstP95, string Jitter, string Loss);
public sealed record HourCell(string Hour, string Value, double Height, Brush Brush, string Tooltip);
public sealed record ScanRow(string When, string Verdict, Brush Brush, string Target, string Summary, ScanReport Report);
public sealed record SpeedRow(string When, string Source, string Down, string Up, string Note);
public sealed record FixRow(string When, string Title, string Outcome, Brush Brush, string Detail);

public sealed partial class HistoryViewModel : ViewModelBase
{
    private readonly IHistoryStore _history;
    private readonly SettingsService _settings;
    private readonly MonitoringEngine _engine;
    private readonly DialogService _dialogs;
    private readonly ToastService _toasts;
    private readonly ScanSessionViewModel _scan;
    private readonly IAppLog _log;

    public HistoryViewModel(IHistoryStore history, SettingsService settings, MonitoringEngine engine, DialogService dialogs, ToastService toasts, ScanSessionViewModel scan, IAppLog log)
    {
        _history = history; _settings = settings; _engine = engine; _dialogs = dialogs; _toasts = toasts; _scan = scan; _log = log;
        _ranges = BuildRanges();
        _selectedRange = _ranges[1];
    }

    public ObservableCollection<DailyRow> Daily { get; } = [];
    public ObservableCollection<HourCell> Hours { get; } = [];
    public ObservableCollection<ScanRow> Scans { get; } = [];
    public ObservableCollection<SpeedRow> SpeedTests { get; } = [];
    public ObservableCollection<EventItem> Events { get; } = [];
    public ObservableCollection<FixRow> Fixes { get; } = [];

    [ObservableProperty] private List<Choice<int>> _ranges;
    [ObservableProperty] private Choice<int> _selectedRange;
    [ObservableProperty] private bool _includeIdentifiers;
    [ObservableProperty] private string _hourNote = "";
    [ObservableProperty] private bool _hasHourData;
    [ObservableProperty] private string _storageInfo = "";
    [ObservableProperty] private bool _isEmpty;

    private static List<Choice<int>> BuildRanges() =>
    [
        new(1, L("History.Range.24h")),
        new(7, L("History.Range.7d")),
        new(30, L("History.Range.30d")),
    ];

    private bool _syncingRange;
    partial void OnSelectedRangeChanged(Choice<int> value) { if (!_syncingRange) Load(); }

    [RelayCommand]
    public void Load()
    {
        var to = DateTimeOffset.Now.AddMinutes(1);
        var from = DateTimeOffset.Now.AddDays(-(SelectedRange?.Value ?? 7));
        try
        {
            var lat = _history.GetLatency(from, to);
            Daily.Clear();
            foreach (var d in HistoryAnalytics.Daily(lat))
                Daily.Add(new DailyRow(d.Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), Localizer.Enum(d.Kind), d.Minutes.ToString(CultureInfo.InvariantCulture),
                    Localizer.Ms(d.AvgMs), Localizer.Ms(d.WorstP95Ms), Localizer.Ms(d.AvgJitterMs), d.LossPercent.ToString("0.##", CultureInfo.InvariantCulture) + "%"));

            Hours.Clear();
            var hod = HistoryAnalytics.HourOfDay(lat, LatencySeriesKind.Target);
            HasHourData = hod.Count > 0;
            HourNote = HasHourData ? L("History.HourNote") : LF("History.HourNotEnough", HistoryAnalytics.MinMinutesPerHourBucket.ToString(CultureInfo.InvariantCulture));
            if (HasHourData)
            {
                double max = hod.Where(h => h.AvgP95Ms.HasValue).Max(h => h.AvgP95Ms!.Value);
                foreach (var h in hod)
                    Hours.Add(new HourCell(h.Hour.ToString("00", CultureInfo.InvariantCulture), Localizer.Ms(h.AvgP95Ms),
                        h.AvgP95Ms is double v && max > 0 ? Math.Max(3, 80 * v / max) : 2,
                        ThemeService.Brush(h.Elevated ? "State.Warn" : h.AvgP95Ms is null ? "Border.Subtle" : "Accent"),
                        $"{h.Hour:00}:00 · p95 {Localizer.Ms(h.AvgP95Ms)} · {h.Minutes} min"));
            }

            Scans.Clear();
            foreach (var r in _history.GetScans(50).Where(r => r.Started >= from))
                Scans.Add(new ScanRow(Localizer.DateTime(r.Started), r.Cancelled ? L("Report.Cancelled") : Localizer.Enum(r.Verdict), ThemeService.Brush(StateBrushes.KeyFor(r.Verdict)),
                    r.TargetName, r.TargetStats is { Received: > 0 } t ? $"avg {Localizer.Ms(t.AvgMs)} · p95 {Localizer.Ms(t.P95Ms)} · {t.LossPercent:0.#}%" : LF("History.FindingsCount", r.Findings.Count.ToString(CultureInfo.InvariantCulture)), r));

            SpeedTests.Clear();
            foreach (var s in _history.GetSpeedTests(30))
                SpeedTests.Add(new SpeedRow(Localizer.DateTime(s.Time), Localizer.Enum(s.Source), s.DownMbps is double dn ? $"{dn:0.#} Mbps" : "—", s.UpMbps is double up ? $"{up:0.#} Mbps" : "—", s.Note));

            Events.Clear();
            foreach (var e in _history.GetEvents(from, to, 200)) Events.Add(OverviewViewModel.ToItem(e));

            Fixes.Clear();
            foreach (var a in _history.GetFixAttempts(100).Where(a => a.Started >= from))
            {
                var vm = new FixResultViewModel(a, _ => Task.CompletedTask);
                Fixes.Add(new FixRow(vm.When, vm.Title, vm.OutcomeText, vm.Brush, string.Join(" — ", new[] { vm.Reason, vm.BeforeAfter }.Where(s => s.Length > 0))));
            }

            IsEmpty = Daily.Count == 0 && Scans.Count == 0 && Events.Count == 0 && SpeedTests.Count == 0;
            StorageInfo = LF("History.Storage", _history.Location, _settings.Current.RetentionDays.ToString(CultureInfo.InvariantCulture));
        }
        catch (Exception ex) { _log.Error("Loading history failed", ex); StorageInfo = L("History.LoadFailed"); }
    }

    [RelayCommand]
    private void OpenScan(ScanRow? row)
    {
        if (row is not null) { _scan.ShowReport(row.Report, fromHistory: true); OpenScanRequested?.Invoke(); }
    }

    public event Action? OpenScanRequested;

    [RelayCommand]
    private void ExportJson()
    {
        var to = DateTimeOffset.Now.AddMinutes(1);
        var from = DateTimeOffset.Now.AddDays(-(SelectedRange?.Value ?? 7));
        var json = ReportExporter.BuildJson(new ExportOptions(IncludeIdentifiers, AppInfo.Version), _engine.Snapshot,
            _history.GetLatency(from, to), _history.GetThroughput(from, to), _history.GetScans(500).Where(s => s.Started >= from).ToList(),
            _history.GetEvents(from, to, 5000), _history.GetGameSessions(500).Where(g => g.Start >= from).ToList(), _history.GetSpeedTests(500));
        Save($"networkbeast-history-{DateTime.Now:yyyyMMdd-HHmm}.json", "JSON|*.json", json);
    }

    [RelayCommand]
    private void ExportCsv()
    {
        var to = DateTimeOffset.Now.AddMinutes(1);
        var from = DateTimeOffset.Now.AddDays(-(SelectedRange?.Value ?? 7));
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = L("History.ChooseFolder") };
        if (dlg.ShowDialog() != true) return;
        try
        {
            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture);
            var enc = new System.Text.UTF8Encoding(true);
            File.WriteAllText(Path.Combine(dlg.FolderName, $"networkbeast-latency-{stamp}.csv"), ReportExporter.LatencyCsv(_history.GetLatency(from, to)), enc);
            File.WriteAllText(Path.Combine(dlg.FolderName, $"networkbeast-throughput-{stamp}.csv"), ReportExporter.ThroughputCsv(_history.GetThroughput(from, to)), enc);
            File.WriteAllText(Path.Combine(dlg.FolderName, $"networkbeast-scans-{stamp}.csv"), ReportExporter.ScansCsv(_history.GetScans(500).Where(s => s.Started >= from)), enc);
            File.WriteAllText(Path.Combine(dlg.FolderName, $"networkbeast-events-{stamp}.csv"), ReportExporter.EventsCsv(_history.GetEvents(from, to, 5000)), enc);
            _toasts.Show(L("Toast.Exported"), dlg.FolderName, "State.Ok", true);
        }
        catch (Exception ex) { _log.Error("CSV export failed", ex); _toasts.Show(L("Toast.ExportFailed"), ex.Message, "State.Bad", true); }
    }

    private void Save(string name, string filter, string content)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog { FileName = name, Filter = filter };
        if (dlg.ShowDialog() != true) return;
        try { File.WriteAllText(dlg.FileName, content, new System.Text.UTF8Encoding(true)); _toasts.Show(L("Toast.Exported"), dlg.FileName, "State.Ok", true); }
        catch (Exception ex) { _log.Error("Export failed", ex); _toasts.Show(L("Toast.ExportFailed"), ex.Message, "State.Bad", true); }
    }

    [RelayCommand]
    private async Task ClearAllAsync()
    {
        if (!await _dialogs.ConfirmAsync(L("History.ClearTitle"), L("History.ClearBody"), L("History.ClearConfirm"), danger: true)) return;
        try { _history.ClearAll(); _scan.Previous.Clear(); Load(); _toasts.Show(L("History.Cleared"), "", "State.Ok", true); }
        catch (Exception ex) { _log.Error("Clearing history failed", ex); }
    }

    protected override void OnLanguageChanged()
    {
        var v = SelectedRange?.Value ?? 7;
        Ranges = BuildRanges();
        _syncingRange = true;
        try { SelectedRange = Ranges.First(r => r.Value == v); } finally { _syncingRange = false; }
        Load();
    }
}
