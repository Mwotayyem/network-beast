using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NetworkBeast.App.Services;
using NetworkBeast.Core.Abstractions;
using NetworkBeast.Core.Diagnostics;
using NetworkBeast.Core.Export;
using NetworkBeast.Core.History;
using NetworkBeast.Core.Localization;
using NetworkBeast.Core.Models;
using NetworkBeast.Core.Monitoring;
using static NetworkBeast.App.Localization.Strings;

namespace NetworkBeast.App.ViewModels;

public sealed partial class PhaseStepViewModel(ScanPhase phase) : ObservableObject
{
    public ScanPhase Phase { get; } = phase;
    public int Number => (int)Phase;
    [ObservableProperty] private string _title = "";
    [ObservableProperty] private PhaseOutcome? _outcome;
    [ObservableProperty] private bool _isActive;
    [ObservableProperty] private string _message = "";
    [ObservableProperty] private Brush _brush = Brushes.Gray;
    [ObservableProperty] private Geometry _icon = Geometry.Empty;

    public void Refresh()
    {
        Title = L($"Scan.Phase.{Phase}");
        var key = IsActive ? "State.Testing" : Outcome is { } o ? StateBrushes.KeyFor(o) : "State.Unknown";
        Brush = ThemeService.Brush(key);
        Icon = StateBrushes.Icon(IsActive ? "Icon.Scan" : Outcome is { } oo ? StateBrushes.IconFor(oo) : "Icon.Skip");
    }
}

public sealed record TimelineItem(string Time, string Text, Brush Brush);

public sealed record FindingViewModel(string Severity, Brush Brush, string Title, string Evidence, string Caveat, string Action)
{
    public bool HasCaveat => Caveat.Length > 0;
    public bool HasAction => Action.Length > 0;
}

/// <summary>Shared scan session (used by Overview/map and Smart Diagnosis). One scan at a time.</summary>
public sealed partial class ScanSessionViewModel : ViewModelBase
{
    private readonly ScanOrchestrator _orchestrator;
    private readonly MonitoringEngine _engine;
    private readonly SettingsService _settings;
    private readonly IHistoryStore _history;
    private readonly NetworkMapViewModel _map;
    private readonly ToastService _toasts;
    private readonly IAppLog _log;
    private CancellationTokenSource? _cts;
    private readonly List<ScanEvent> _events = [];

    public ScanSessionViewModel(ScanOrchestrator orchestrator, MonitoringEngine engine, SettingsService settings, IHistoryStore history,
        NetworkMapViewModel map, ToastService toasts, IAppLog log)
    {
        _orchestrator = orchestrator; _engine = engine; _settings = settings; _history = history; _map = map; _toasts = toasts; _log = log;
        foreach (var p in Enum.GetValues<ScanPhase>()) { var s = new PhaseStepViewModel(p); s.Refresh(); Steps.Add(s); }
        try { Previous = history.GetScans(20).ToList(); } catch (Exception ex) { log.Error("Loading scan history failed", ex); }
        if (Previous.FirstOrDefault() is { } last) ShowReport(last, fromHistory: true);
    }

    public ObservableCollection<PhaseStepViewModel> Steps { get; } = [];
    public ObservableCollection<TimelineItem> Timeline { get; } = [];
    public ObservableCollection<FindingViewModel> Findings { get; } = [];
    public ObservableCollection<DetailRow> Technical { get; } = [];
    public List<ScanReport> Previous { get; private set; } = [];

    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(ScanCommand))] private bool _isScanning;
    [ObservableProperty] private double _progress;
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private ScanReport? _report;
    [ObservableProperty] private bool _hasReport;
    [ObservableProperty] private string _verdictText = "";
    [ObservableProperty] private Brush _verdictBrush = Brushes.Gray;
    [ObservableProperty] private string _verdictSummary = "";
    [ObservableProperty] private string _reportTime = "";
    [ObservableProperty] private string _comparisonText = "";
    [ObservableProperty] private bool _showTechnical;
    [ObservableProperty] private bool _reportIsFromHistory;
    [ObservableProperty] private string _nextSteps = "";

    public event Action<ScanReport>? Completed;

    private static double Now => UiClock.Seconds;

    [RelayCommand(CanExecute = nameof(CanScan))]
    private async Task ScanAsync()
    {
        if (IsScanning) return;
        var s = _settings.Current;
        bool gaming = _engine.IsGaming;
        if (gaming) { StatusText = L("Protection.Gaming"); return; }
        var options = new ScanOptions
        {
            Target = s.SelectedTarget,
            DnsTestHost = s.DnsTestHost,
            TargetProbeCount = gaming ? Math.Min(5, s.ScanProbeCount) : s.ScanProbeCount,
            GatewayProbeCount = gaming ? 3 : Math.Min(5, s.ScanProbeCount),
            ProbeTimeoutMs = s.ProbeTimeoutMs,
            ProbeSpacingMs = gaming ? 500 : 200,
            PreferredAdapterId = s.PreferredAdapterId,
            ManualGateway = s.ManualGateway,
            Thresholds = RuleThresholds.From(s),
        };

        _engine.RefreshSnapshotNow();
        _map.Rebuild();
        Timeline.Clear();
        _events.Clear();
        foreach (var st in Steps) { st.Outcome = null; st.IsActive = false; st.Message = ""; st.Refresh(); }
        Progress = 0;
        IsScanning = true;
        _cts = new CancellationTokenSource();
        using var protection = new Core.Monitoring.GamingWorkLease(_engine, _cts.Token);
        var dispatcher = Application.Current.Dispatcher;
        try
        {
            var report = await Task.Run(() => _orchestrator.RunAsync(options, e => dispatcher.InvokeAsync(() => OnEvent(e)), protection.Token));
            // Let queued UI events drain before presenting the report.
            await dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Background);
            SaveReport(report);
            ShowReport(report, fromHistory: false);
            Completed?.Invoke(report);
            if (!report.Cancelled)
                _toasts.Show(L("Toast.ScanDone"), $"{Localizer.Enum(report.Verdict)} — {Localizer.Ltr(report.TargetName)}", StateBrushes.KeyFor(report.Verdict));
        }
        catch (OperationCanceledException) { StatusText = L(_engine.IsGaming ? "Protection.Gaming" : "Scan.Cancelled"); }
        catch (Exception ex)
        {
            _log.Error("Scan failed unexpectedly", ex);
            StatusText = L("Scan.Error");
            _map.ApplyScanEvent(new ScanEvent { Kind = ScanEventKind.ScanCancelled, Time = DateTimeOffset.Now }, Now);
        }
        finally
        {
            IsScanning = false;
            _cts.Dispose();
            _cts = null;
        }
    }

    private bool CanScan() => !IsScanning;

    [RelayCommand]
    private void Cancel()
    {
        if (_cts is { IsCancellationRequested: false } cts) { cts.Cancel(); StatusText = L("Scan.Cancelling"); }
    }

    private void OnEvent(ScanEvent e)
    {
        _events.Add(e);
        _map.ApplyScanEvent(e, Now);
        AddTimeline(e);
        UpdateSteps(e);
    }

    private void AddTimeline(ScanEvent e)
    {
        string text = e.Kind switch
        {
            ScanEventKind.ProbeReply when e.Probe is { } p => p.Ok
                ? Localizer.Ltr($"{Localizer.Enum(p.Method)} {p.Target}: {Localizer.Ms(p.RttMs)}")
                : $"{Localizer.Ltr(Localizer.Enum(p.Method) + " " + p.Target)}: {Localizer.Enum(p.Status)}",
            ScanEventKind.PhaseStarted => "▶ " + L(e.MessageKey),
            _ => e.MessageKey.Length > 0 ? LF(e.MessageKey, e.MessageArgs) : "",
        };
        var brushKey = e.Kind switch
        {
            ScanEventKind.PhaseCompleted => StateBrushes.KeyFor(e.Outcome),
            ScanEventKind.ProbeReply => e.Probe?.Ok == true ? "State.Ok" : "State.Warn",
            ScanEventKind.ScanCancelled => "State.Unknown",
            _ => "Text.Secondary",
        };
        if (text.Length > 0 && e.Kind != ScanEventKind.ProbeSent)
        {
            Timeline.Insert(0, new TimelineItem(Localizer.Time(e.Time), text, ThemeService.Brush(brushKey)));
            while (Timeline.Count > 150) Timeline.RemoveAt(Timeline.Count - 1);
        }
    }

    private void UpdateSteps(ScanEvent e)
    {
        if (e.Phase is ScanPhase phase)
        {
            var step = Steps.First(s => s.Phase == phase);
            if (e.Kind == ScanEventKind.PhaseStarted) { step.IsActive = true; step.Outcome = null; StatusText = step.Title; }
            if (e.Kind == ScanEventKind.ProbeSent && e.MessageArgs.Length >= 3) step.Message = LF("Scan.ProbeSent", e.MessageArgs);
            if (e.Kind == ScanEventKind.PhaseCompleted)
            {
                step.IsActive = false; step.Outcome = e.Outcome; step.Message = LF(e.MessageKey, e.MessageArgs);
                Progress = Steps.Count(s => s.Outcome is not null) / (double)Steps.Count;
            }
            step.Refresh();
        }
        if (e.Kind == ScanEventKind.ScanCancelled)
        {
            foreach (var st in Steps.Where(s => s.Outcome is null)) { st.IsActive = false; st.Outcome = PhaseOutcome.Cancelled; st.Message = L("Scan.Cancelled"); st.Refresh(); }
            StatusText = L("Scan.Cancelled");
        }
        if (e.Kind == ScanEventKind.ScanCompleted) { Progress = 1; StatusText = ""; }
    }

    private void SaveReport(ScanReport report)
    {
        if (report.IsSimulated) return; // demo results never enter history
        try
        {
            _history.AddScan(report);
            _history.AddEvent(new NetworkEvent(DateTimeOffset.Now, NetworkEventKinds.ScanCompleted, "Ev.ScanCompleted", [report.Verdict.ToString()]));
        }
        catch (Exception ex) { _log.Error("Saving scan failed", ex); }
        Previous.Insert(0, report);
        if (Previous.Count > 50) Previous.RemoveAt(Previous.Count - 1);
    }

    public void ShowReport(ScanReport r, bool fromHistory)
    {
        Report = r;
        HasReport = true;
        ReportIsFromHistory = fromHistory;
        RenderReport();
    }

    private void RenderReport()
    {
        if (Report is not { } r) return;
        VerdictText = r.Cancelled ? L("Report.Cancelled") : Localizer.Enum(r.Verdict);
        VerdictBrush = ThemeService.Brush(StateBrushes.KeyFor(r.Verdict));
        VerdictSummary = r.Cancelled ? L("Report.CancelledSummary") : L($"Report.Summary.{r.Verdict}");
        ReportTime = (ReportIsFromHistory ? L("Report.FromHistory") + " · " : "") + Localizer.DateTime(r.Started) + (r.IsSimulated ? " · " + L("Demo.Badge") : "");
        Findings.Clear();
        foreach (var f in r.Findings)
            Findings.Add(new FindingViewModel(Localizer.Enum(f.Severity), ThemeService.Brush(StateBrushes.KeyFor(f.Severity)),
                LF(f.TitleKey, f.TitleArgs), f.EvidenceKey.Length > 0 ? LF(f.EvidenceKey, f.EvidenceArgs) : "",
                f.CaveatKey.Length > 0 ? L(f.CaveatKey) : "", f.ActionKey.Length > 0 ? L(f.ActionKey) : ""));
        var actions = r.Findings.Where(f => f.ActionKey.Length > 0).Select(f => "• " + L(f.ActionKey)).Distinct().ToList();
        NextSteps = actions.Count > 0 ? string.Join("\n", actions) : L("Report.NoActions");

        Technical.Clear();
        Technical.Add(new DetailRow(L("Detail.Adapter"), r.AdapterName ?? "—", null, false));
        Technical.Add(new DetailRow(L("Detail.LinkSpeed"), r.LinkSpeedBps > 0 ? ScanOrchestrator.FormatLink(r.LinkSpeedBps) : "—"));
        Technical.Add(new DetailRow(L("Detail.Gateway"), r.Gateway ?? "—"));
        if (r.GatewayStats is { } g) Technical.Add(new DetailRow(L("Detail.GatewayRtt"), StatsLine(g)));
        if (r.Dns is { } d) Technical.Add(new DetailRow("DNS", d.Success ? $"{d.HostName}: {d.ElapsedMs:0.#} ms" : $"{d.HostName}: {d.Error}"));
        Technical.Add(new DetailRow(L("Detail.Target"), $"{r.TargetHost}" + (r.TargetResolvedAddress is { } ta && ta != r.TargetHost ? $" → {ta}" : "")));
        if (r.TargetStats is { } t) Technical.Add(new DetailRow(L("Detail.TargetRtt"), StatsLine(t)));
        if (r.TcpFallbackRttMs is double tcp) Technical.Add(new DetailRow(L("Detail.TcpFallback"), Localizer.Ms(tcp)));
        Technical.Add(new DetailRow(L("Detail.Duration"), $"{(r.Finished - r.Started).TotalSeconds:0.0} s"));

        var cmp = HistoryAnalytics.CompareWithPrevious(r, Previous);
        ComparisonText = cmp is null ? L("Report.NoComparison")
            : LF("Report.Comparison", Localizer.DateTime(cmp.Previous.Started), Delta(cmp.TargetAvgDeltaMs, "ms"), Delta(cmp.TargetLossDelta, "%"), Delta(cmp.GatewayAvgDeltaMs, "ms"));
    }

    private static string Delta(double? v, string unit) => v is double d ? (d > 0 ? "+" : "") + d.ToString("0.#", CultureInfo.InvariantCulture) + " " + unit : "—";

    private static string StatsLine(RttStats s) => s.Received == 0
        ? $"0/{s.Sent} {L("Common.Replies")}"
        : $"avg {Localizer.Ms(s.AvgMs)} · p95 {Localizer.Ms(s.P95Ms)} · ±{Localizer.Ms(s.JitterProxyMs)} · {s.LossPercent:0.#}% ({s.Received}/{s.Sent})";

    [RelayCommand] private void ToggleTechnical() => ShowTechnical = !ShowTechnical;

    [RelayCommand]
    private void ExportJson()
    {
        if (Report is null) return;
        Save($"networkbeast-scan-{Report.Started:yyyyMMdd-HHmmss}.json", "JSON|*.json", ReportExporter.ScanToJson(Report));
    }

    [RelayCommand]
    private void ExportCsv()
    {
        if (Report is null) return;
        Save($"networkbeast-scan-{Report.Started:yyyyMMdd-HHmmss}.csv", "CSV|*.csv", ReportExporter.ScansCsv([Report]));
    }

    private void Save(string name, string filter, string content)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog { FileName = name, Filter = filter, InitialDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NetworkBeast", "exports") };
        if (dlg.ShowDialog() != true) return;
        try { File.WriteAllText(dlg.FileName, content, new System.Text.UTF8Encoding(true)); _toasts.Show(L("Toast.Exported"), dlg.FileName, "State.Ok", true); }
        catch (Exception ex) { _log.Error("Export failed", ex); _toasts.Show(L("Toast.ExportFailed"), ex.Message, "State.Bad", true); }
    }

    protected override void OnLanguageChanged()
    {
        foreach (var s in Steps)
        {
            s.Refresh();
            var done = _events.LastOrDefault(e => e.Phase == s.Phase && e.Kind == ScanEventKind.PhaseCompleted);
            if (done is not null) s.Message = LF(done.MessageKey, done.MessageArgs);
        }
        RenderReport();
        StatusText = "";
        RebuildTimeline();
    }

    private void RebuildTimeline()
    {
        Timeline.Clear();
        foreach (var e in _events) AddTimeline(e);
    }

    protected override void OnThemeChanged()
    {
        foreach (var s in Steps) s.Refresh();
        RenderReport();
        RebuildTimeline();
    }
}
