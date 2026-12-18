using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NetworkBeast.App.Services;
using NetworkBeast.Core.Abstractions;
using NetworkBeast.Core.History;
using NetworkBeast.Core.Localization;
using NetworkBeast.Core.Remediation;
using NetworkBeast.Core.Monitoring;
using static NetworkBeast.App.Localization.Strings;

namespace NetworkBeast.App.ViewModels;

public sealed partial class FixItemViewModel(FixCandidate c) : ObservableObject
{
    public FixCandidate Candidate { get; } = c;
    [ObservableProperty] private bool _isSelected = c.PreSelected;
    public bool IsAdvisory => Candidate.IsAdvisory;
    public bool IsActionable => !Candidate.IsAdvisory;
    public string Title => L(Candidate.TitleKey);
    public string Evidence => Candidate.EvidenceKey.Length > 0 ? LF(Candidate.EvidenceKey, Candidate.EvidenceArgs) : "";
    public string Why => Candidate.WhyKey.Length > 0 ? L(Candidate.WhyKey) : "";
    public string Affects => Candidate.AffectsKey.Length > 0 ? LF(Candidate.AffectsKey, Candidate.AffectsArgs) : "";
    public string Expected => Candidate.ExpectedKey.Length > 0 ? L(Candidate.ExpectedKey) : "";
    public string Verify => Candidate.VerifyKey.Length > 0 ? L(Candidate.VerifyKey) : "";
    public string Badges => IsAdvisory ? "" : string.Join(" · ", new[]
    {
        Localizer.Enum(Candidate.Scope),
        LF("Fix.Badge.Risk", Localizer.Enum(Candidate.Risk)),
        Candidate.MayDisrupt ? L("Fix.Badge.Disrupt") : L("Fix.Badge.NoDisrupt"),
        Candidate.RequiresElevation ? L("Fix.Badge.Admin") : L("Fix.Badge.NoAdmin"),
        Candidate.CanUndo ? L("Fix.Badge.Undo") : L("Fix.Badge.NoUndo"),
    });
    public Brush Brush => ThemeService.Brush(Candidate.Group switch
    {
        FixPlanGroup.SafeToApply => "State.Ok",
        FixPlanGroup.NeedsConfirmation => "State.Warn",
        FixPlanGroup.NotLocallyFixable => "State.Info",
        _ => "State.Inconclusive",
    });
}

public sealed partial class FixResultViewModel(FixAttempt attempt, Func<FixResultViewModel, Task> undo) : ObservableObject
{
    [ObservableProperty] private FixAttempt _attempt = attempt;
    public string Title => L($"Fix.{Attempt.ActionId}.Title");
    public string OutcomeText => Localizer.Enum(Attempt.Outcome) + (Attempt.Automatic ? " · " + L("Heal.Auto") : "");
    public Brush Brush => ThemeService.Brush(Attempt.Outcome switch
    {
        FixOutcome.Improved or FixOutcome.Undone => "State.Ok",
        FixOutcome.NoLongerNeeded or FixOutcome.NoMeasurableChange or FixOutcome.RolledBack => "State.Info",
        FixOutcome.PostponedGaming or FixOutcome.CircuitOpen or FixOutcome.ElevationDenied or FixOutcome.PreconditionFailed or FixOutcome.Cancelled => "State.Warn",
        _ => "State.Bad",
    });
    public string Reason => Attempt.ReasonKey.Length > 0 ? LF(Attempt.ReasonKey, Attempt.ReasonArgs) : "";
    public string BeforeAfter => Attempt.Before is null ? "" :
        LF("Fix.BeforeAfter", LF(Attempt.Before.DescriptionKey, Attempt.Before.Args), Attempt.After is null ? "—" : LF(Attempt.After.DescriptionKey, Attempt.After.Args));
    public string When => Localizer.DateTime(Attempt.Started);
    public bool CanUndo => Attempt.UndoAvailable && !Attempt.Undone;
    [RelayCommand(CanExecute = nameof(CanUndo))] private Task UndoAsync() => undo(this);
    public void Refresh() { OnPropertyChanged(string.Empty); UndoCommand.NotifyCanExecuteChanged(); }
}

public sealed record StepRow(string Time, string Text, Brush Brush);

public sealed partial class AutoHealItemViewModel(string id, bool allowed, Action<string, bool> changed) : ObservableObject
{
    public string Id { get; } = id;
    public string Title => L($"Fix.{Id}.Title");
    public string Why => L($"Fix.{Id}.Why");
    [ObservableProperty] private bool _isAllowed = allowed;
    partial void OnIsAllowedChanged(bool value) => changed(Id, value);
}

/// <summary>Diagnose &amp; Fix + Auto-Heal. Scan stays read-only; nothing changes without an approved plan.</summary>
public sealed partial class RemediationViewModel : ViewModelBase
{
    private readonly ScanSessionViewModel _scan;
    private readonly RemediationPlanner _planner;
    private readonly RemediationRunner _runner;
    private readonly AutoHealController _heal;
    private readonly IFixEnvironment _env;
    private readonly SettingsService _settings;
    private readonly IHistoryStore _history;
    private readonly DialogService _dialogs;
    private readonly ToastService _toasts;
    private readonly IAppLog _log;
    private CancellationTokenSource? _cts;
    private CancellationTokenSource? _healCts;
    private readonly MonitoringEngine _engine;
    private readonly System.Windows.Threading.DispatcherTimer _healTimer;
    private bool _healBusy;
    private bool _syncingHeal;

    public RemediationViewModel(ScanSessionViewModel scan, RemediationPlanner planner, RemediationRunner runner, AutoHealController heal, IFixEnvironment env,
        SettingsService settings, IHistoryStore history, DialogService dialogs, ToastService toasts, IAppLog log, MonitoringEngine engine)
    {
        _scan = scan; _planner = planner; _runner = runner; _heal = heal; _env = env; _settings = settings; _history = history; _dialogs = dialogs; _toasts = toasts; _log = log;
        _engine = engine;
        AutoHealEnabled = settings.Current.AutoHealEnabled;
        BuildHealItems();
        LoadJournal();
        heal.Healed += a => Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            Journal.Insert(0, new FixResultViewModel(a, UndoAsync));
            _history.AddEvent(new NetworkEvent(DateTimeOffset.Now, NetworkEventKinds.AutoHeal, "Ev.AutoHeal", [L($"Fix.{a.ActionId}.Title"), Localizer.Enum(a.Outcome)]));
            if (_settings.Current.NotificationsEnabled) _toasts.Show(L("Heal.Toast"), $"{L($"Fix.{a.ActionId}.Title")} — {Localizer.Enum(a.Outcome)}", "Accent");
        });
        _healTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        _healTimer.Tick += async (_, _) => await HealTickAsync();
        _healTimer.Start();
    }

    public event Action? NavigateToDiagnosis;
    public event Action? EmergencyStopRequested;

    public ObservableCollection<FixItemViewModel> SafeItems { get; } = [];
    public ObservableCollection<FixItemViewModel> ConfirmItems { get; } = [];
    public ObservableCollection<FixItemViewModel> AdviceItems { get; } = [];
    public ObservableCollection<FixItemViewModel> InconclusiveItems { get; } = [];
    public ObservableCollection<StepRow> Steps { get; } = [];
    public ObservableCollection<FixResultViewModel> Results { get; } = [];
    public ObservableCollection<FixResultViewModel> Journal { get; } = [];
    public ObservableCollection<AutoHealItemViewModel> HealItems { get; } = [];

    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(DiagnoseAndFixCommand), nameof(ApplyCommand))] private bool _isBusy;
    [ObservableProperty] private bool _hasPlan;
    [ObservableProperty] private string _phase = "";
    [ObservableProperty] private string _planSummary = "";
    [ObservableProperty] private bool _autoHealEnabled;
    [ObservableProperty] private string _autoHealStatus = "";

    private bool NotBusy() => !IsBusy;
    private bool CanApply() => !IsBusy && HasPlan && SafeItems.Count + ConfirmItems.Count > 0;
    partial void OnHasPlanChanged(bool value) => ApplyCommand.NotifyCanExecuteChanged();

    // Status lines keep their key so they follow a language switch instead of freezing in the old language.
    private string _phaseKey = "";
    private void SetPhase(string key) { _phaseKey = key; Phase = L(key); }
    private void UpdatePlanSummary() => PlanSummary = HasPlan
        ? LF("Fix.PlanSummary", SafeItems.Count.ToString(), ConfirmItems.Count.ToString(), AdviceItems.Count.ToString(), InconclusiveItems.Count.ToString())
        : "";

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private async Task DiagnoseAndFixAsync()
    {
        NavigateToDiagnosis?.Invoke();
        if (_env.IsGaming) { SetPhase("Protection.Gaming"); return; }
        IsBusy = true;
        _cts = new CancellationTokenSource();
        using var protection = new GamingWorkLease(_engine, _cts.Token);
        ClearPlan();
        Results.Clear();
        Steps.Clear();
        try
        {
            SetPhase("Fix.Phase.Scanning");
            await _scan.ScanCommand.ExecuteAsync(null);
            protection.Token.ThrowIfCancellationRequested();
            if (_scan.Report is { Cancelled: true }) { SetPhase("Scan.Cancelled"); return; }
            SetPhase("Fix.Phase.Planning");
            var report = _scan.Report;
            var plan = await Task.Run(() => _planner.BuildAsync(_env, report, protection.Token));
            foreach (var c in plan.Items)
            {
                var vm = new FixItemViewModel(c);
                (c.Group switch
                {
                    FixPlanGroup.SafeToApply => SafeItems,
                    FixPlanGroup.NeedsConfirmation => ConfirmItems,
                    FixPlanGroup.NotLocallyFixable => AdviceItems,
                    _ => InconclusiveItems,
                }).Add(vm);
            }
            HasPlan = true;
            UpdatePlanSummary();
            SetPhase(SafeItems.Count + ConfirmItems.Count == 0 ? "Fix.Phase.NothingToFix" : "Fix.Phase.Review");
        }
        catch (OperationCanceledException) { SetPhase(_env.IsGaming ? "Protection.Gaming" : "Scan.Cancelled"); }
        catch (Exception ex) { _log.Error("Diagnose & Fix failed", ex); SetPhase("Fix.Phase.Error"); }
        finally { IsBusy = false; _cts?.Dispose(); _cts = null; }
    }

    private void ClearPlan()
    {
        SafeItems.Clear(); ConfirmItems.Clear(); AdviceItems.Clear(); InconclusiveItems.Clear();
        HasPlan = false; PlanSummary = "";
    }

    [RelayCommand(CanExecute = nameof(CanApply))]
    private async Task ApplyAsync()
    {
        if (_env.IsGaming) { SetPhase("Protection.Gaming"); return; }
        var chosen = SafeItems.Concat(ConfirmItems).Where(i => i.IsSelected).ToList();
        if (chosen.Count == 0) { SetPhase("Fix.Phase.NoneSelected"); return; }

        // One approval for the displayed plan …
        var rows = chosen.Select(i => new DetailRow(i.Title, i.Affects.Length > 0 ? i.Affects : i.Why, i.Badges, false)).ToList();
        if (!await _dialogs.ConfirmAsync(L("Fix.ConfirmTitle"), L("Fix.ConfirmBody"), L("Fix.Apply"), false, rows)) return;
        // … plus a separate, explicit confirmation for anything that touches Windows.
        var windows = chosen.Where(i => i.Candidate.Scope != FixScope.AppLocal).ToList();
        if (windows.Count > 0)
        {
            var wrows = windows.Select(i => new DetailRow(i.Title, i.Affects + (i.Candidate.MayDisrupt ? " — " + L("Fix.Badge.Disrupt") : "") + (i.Candidate.RequiresElevation ? " — " + L("Fix.Badge.Admin") : ""), null, false)).ToList();
            if (!await _dialogs.ConfirmAsync(L("Fix.ConfirmWindowsTitle"), L("Fix.ConfirmWindowsBody"), L("Fix.ApplyWindows"), true, wrows))
                chosen = chosen.Except(windows).ToList();
            if (chosen.Count == 0) return;
        }

        IsBusy = true;
        _cts = new CancellationTokenSource();
        using var protection = new GamingWorkLease(_engine, _cts.Token);
        SetPhase("Fix.Phase.Applying");
        Steps.Clear();
        var dispatcher = Application.Current.Dispatcher;
        try
        {
            var ids = chosen.Select(i => i.Candidate.ActionId).ToList();
            var attempts = await Task.Run(() => _runner.RunAsync(ids, _env, automatic: false,
                e => dispatcher.BeginInvoke(() => Steps.Insert(0, new StepRow(Localizer.Time(e.Time), $"{L($"Fix.{e.ActionId}.Title")}: {LF(e.MessageKey, e.Args)}", ThemeService.Brush(e.Ok ? "State.Ok" : "State.Warn")))),
                protection.Token));
            foreach (var a in attempts)
            {
                var vm = new FixResultViewModel(a, UndoAsync);
                Results.Add(vm);
                Journal.Insert(0, vm);
                _history.AddEvent(new NetworkEvent(DateTimeOffset.Now, NetworkEventKinds.FixApplied, "Ev.Fix", [L($"Fix.{a.ActionId}.Title"), Localizer.Enum(a.Outcome)]));
            }
            if (_env.IsGaming || attempts.Any(a => a.Outcome == FixOutcome.PostponedGaming)) SetPhase("Protection.Gaming");
            else { SetPhase("Fix.Phase.Done"); ClearPlan(); }
        }
        catch (OperationCanceledException) { SetPhase(_env.IsGaming ? "Protection.Gaming" : "Fix.Reason.Cancelled"); }
        catch (Exception ex) { _log.Error("Applying fixes failed", ex); SetPhase("Fix.Phase.Error"); }
        finally { IsBusy = false; _cts?.Dispose(); _cts = null; }
    }

    [RelayCommand]
    private void Cancel()
    {
        _cts?.Cancel();
        _scan.CancelCommand.Execute(null);
    }

    [RelayCommand] private void Skip() { ClearPlan(); SetPhase("Fix.Phase.Skipped"); }

    private async Task UndoAsync(FixResultViewModel r)
    {
        if (_env.IsGaming) { SetPhase("Protection.Gaming"); return; }
        if (!await _dialogs.ConfirmAsync(L("Fix.UndoTitle"), LF("Fix.UndoBody", r.Title), L("Fix.Undo"))) return;
        var undone = await Task.Run(() => _runner.UndoAsync(r.Attempt, _env));
        r.Attempt = r.Attempt with { Undone = undone.Outcome == FixOutcome.Undone, UndoAvailable = undone.Outcome == FixOutcome.PostponedGaming };
        r.Refresh();
        Journal.Insert(0, new FixResultViewModel(undone, UndoAsync));
    }

    public void LoadJournal()
    {
        Journal.Clear();
        try { foreach (var a in _history.GetFixAttempts(30)) Journal.Add(new FixResultViewModel(a, UndoAsync)); } catch { }
    }

    // ---------------- Auto-Heal ----------------

    private void BuildHealItems()
    {
        HealItems.Clear();
        foreach (var id in FixCatalog.AutoHealEligible.OrderBy(x => x))
            HealItems.Add(new AutoHealItemViewModel(id, _settings.Current.AutoHealAllowlist.Contains(id), (i, on) =>
                _settings.Update(s => s.AutoHealAllowlist = on ? [.. s.AutoHealAllowlist.Append(i).Distinct()] : s.AutoHealAllowlist.Where(x => x != i).ToList())));
        AutoHealStatus = _settings.Current.AutoHealEnabled ? L("Heal.StatusOn") : L("Heal.StatusOff");
    }

    partial void OnAutoHealEnabledChanged(bool value)
    {
        if (_syncingHeal || _settings.Current.AutoHealEnabled == value) return;
        if (value)
        {
            _ = EnableAsync();
            return;
        }
        _settings.Update(s => s.AutoHealEnabled = false);
        AutoHealStatus = L("Heal.StatusOff");
    }

    private async Task EnableAsync()
    {
        bool ok = await _dialogs.ConfirmAsync(L("Heal.EnableTitle"), L("Heal.EnableBody"), L("Heal.Enable"));
        if (ok) { _settings.Update(s => s.AutoHealEnabled = true); AutoHealStatus = L("Heal.StatusOn"); }
        else SetHealToggle(false);
    }

    [RelayCommand]
    private void EmergencyDisable()
    {
        EmergencyStopRequested?.Invoke();
        _healCts?.Cancel();
        _cts?.Cancel();
        _scan.CancelCommand.Execute(null);
        _settings.Update(s => s.AutoHealEnabled = false);
        SetHealToggle(false);
        AutoHealStatus = L("Heal.StatusStopped");
        _toasts.Show(L("Heal.Stopped"), "", "State.Warn", true);
    }

    private void SetHealToggle(bool on)
    {
        _syncingHeal = true;
        try { AutoHealEnabled = on; } finally { _syncingHeal = false; }
    }

    private async Task HealTickAsync()
    {
        if (_healBusy || IsBusy || !_settings.Current.AutoHealEnabled || _env.IsGaming) return;
        _healBusy = true;
        _healCts = new CancellationTokenSource();
        using var protection = new GamingWorkLease(_engine, _healCts.Token);
        try { await Task.Run(() => _heal.CheckAsync(_env, protection.Token)); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _log.Warn("Auto-Heal tick failed: " + ex.GetType().Name); }
        finally { _healBusy = false; _healCts?.Dispose(); _healCts = null; }
    }

    protected override void OnLanguageChanged()
    {
        if (_phaseKey.Length > 0) Phase = L(_phaseKey);
        UpdatePlanSummary();
        BuildHealItems();
        foreach (var r in Journal) r.Refresh();
        foreach (var r in Results) r.Refresh();
        foreach (var col in new[] { SafeItems, ConfirmItems, AdviceItems, InconclusiveItems })
        {
            var items = col.ToList();
            col.Clear();
            foreach (var i in items) { var n = new FixItemViewModel(i.Candidate) { IsSelected = i.IsSelected }; col.Add(n); }
        }
    }
}
