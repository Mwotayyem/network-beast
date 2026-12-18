using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NetworkBeast.App.Services;
using NetworkBeast.Core.Diagnostics;
using NetworkBeast.Core.History;
using NetworkBeast.Core.Localization;
using NetworkBeast.Core.Models;
using NetworkBeast.Core.Monitoring;
using static NetworkBeast.App.Localization.Strings;

namespace NetworkBeast.App.ViewModels;

public sealed record SessionRow(string Title, string When, string Duration, string Target, string Gateway, string Spikes, string Notes, string Verdict = "", Brush? VerdictBrush = null);

/// <summary>Gaming Center: detection (read-only process list), low-impact profile, session summaries.</summary>
public sealed partial class GamingViewModel : ViewModelBase
{
    private readonly MonitoringEngine _engine;
    private readonly SettingsService _settings;
    private readonly IHistoryStore _history;

    public GamingViewModel(MonitoringEngine engine, SettingsService settings, IHistoryStore history)
    {
        _engine = engine; _settings = settings; _history = history;
        _modes = Choices.OfEnum<GamingModePreference>();
        _selectedMode = _modes.First(m => m.Value == settings.Current.GamingMode);
        foreach (var g in settings.Current.GameProcessNames) Games.Add(g);
        LoadSessions();
    }

    public ObservableCollection<string> Games { get; } = [];
    public ObservableCollection<SessionRow> Sessions { get; } = [];
    [ObservableProperty] private List<Choice<GamingModePreference>> _modes;
    [ObservableProperty] private Choice<GamingModePreference> _selectedMode;
    [ObservableProperty] private string _newGame = "";
    [ObservableProperty] private string _statusTitle = "";
    [ObservableProperty] private string _statusSub = "";
    [ObservableProperty] private Brush _statusBrush = Brushes.Gray;
    [ObservableProperty] private string _profileText = "";
    [ObservableProperty] private string _liveSession = "";
    [ObservableProperty] private bool _hasSessions;

    partial void OnSelectedModeChanged(Choice<GamingModePreference> value)
    {
        if (value is null || value.Value == _settings.Current.GamingMode) return;
        _settings.Update(s => s.GamingMode = value.Value);
        _engine.PollGameOnce();
    }

    [RelayCommand]
    private void AddGame()
    {
        var name = AppSettings.NormalizeProcessName(NewGame);
        if (name.Length == 0 || name.IndexOfAny(['\\', '/', ':', '*', '?', '"', '<', '>', '|']) >= 0) return;
        if (Games.Contains(name, StringComparer.OrdinalIgnoreCase)) { NewGame = ""; return; }
        Games.Add(name);
        NewGame = "";
        _settings.Update(s => s.GameProcessNames = [.. Games]);
    }

    [RelayCommand]
    private void RemoveGame(string? name)
    {
        if (name is null) return;
        Games.Remove(name);
        _settings.Update(s => s.GameProcessNames = [.. Games]);
    }

    public void Tick()
    {
        var s = _settings.Current;
        if (_engine.IsGaming)
        {
            StatusTitle = _engine.ActiveGame is { } g ? LF("Gaming.Active", g) : L("Gaming.ForcedOn");
            StatusSub = L("Gaming.ActiveSub");
            StatusBrush = ThemeService.Brush("Accent2");
        }
        else
        {
            StatusTitle = s.GamingMode == GamingModePreference.Off ? L("Gaming.Off") : L("Gaming.Idle");
            StatusSub = s.GamingMode == GamingModePreference.Off ? L("Gaming.OffSub") : LF("Gaming.IdleSub", string.Join(", ", s.GameProcessNames.Select(n => n + ".exe")));
            StatusBrush = ThemeService.Brush("State.Unknown");
        }
        ProfileText = LF("Gaming.Profile", s.GamingPingIntervalSeconds.ToString(CultureInfo.InvariantCulture),
            (s.GamingThroughputIntervalMs / 1000.0).ToString("0.#", CultureInfo.InvariantCulture));
        if (_engine.GameSessionStart is DateTimeOffset start)
        {
            var since = _engine.TargetProbes.Snapshot().Where(p => p.Time >= start).ToList();
            var st = RttStatistics.Compute(since);
            LiveSession = LF("Gaming.LiveSession", Localizer.Duration(DateTimeOffset.Now - start), st.Sent.ToString(CultureInfo.InvariantCulture),
                Localizer.Ms(st.MedianMs), Localizer.Ms(st.P95Ms), st.LossPercent.ToString("0.#", CultureInfo.InvariantCulture));
        }
        else LiveSession = "";
    }

    public void LoadSessions()
    {
        Sessions.Clear();
        IReadOnlyList<GameSessionSummary> list = [];
        try { list = _history.GetGameSessions(20); } catch { }
        foreach (var x in list)
        {
            string notes = x.Spikes.Count == 0 ? L("Gaming.NoSpikes")
                : LF("Gaming.SpikeList", string.Join(", ", x.Spikes.Take(6).Select(sp => $"+{Localizer.Duration(TimeSpan.FromSeconds(sp.OffsetSeconds))} {Localizer.Ms(sp.RttMs)}")));
            if (x.NetworkEventsDuringSession > 0) notes += " · " + LF("Gaming.EventsDuring", x.NetworkEventsDuringSession.ToString(CultureInfo.InvariantCulture));
            // Sessions are always judged with the Competitive gaming profile, against the test target (not the game server).
            var ctx = new Core.Metrics.MetricContext { Profile = Core.Metrics.UseProfile.Gaming, Target = x.TargetLabel, Window = Localizer.Duration(x.Duration), Source = Core.Metrics.MetricSource.History };
            var rtt = Core.Metrics.MetricClassifier.Rtt(Core.Metrics.MetricKind.TargetRtt, x.Target, ctx);
            var loss = Core.Metrics.MetricClassifier.Loss(x.Target, ctx);
            var worst = new[] { rtt, loss }.Where(a => a.IsGraded).OrderByDescending(a => a.Level).FirstOrDefault() ?? rtt;
            var vm = new MetricViewModel().Update(worst);
            Sessions.Add(new SessionRow(x.Game, Localizer.DateTime(x.Start), Localizer.Duration(x.Duration),
                x.Target is { Sent: > 0 } t ? $"{x.TargetLabel}: {Localizer.Ms(t.MedianMs)} / p95 {Localizer.Ms(t.P95Ms)} / {t.LossPercent:0.#}%" : "—",
                x.Gateway is { Sent: > 0 } g ? $"{Localizer.Ms(g.MedianMs)} / p95 {Localizer.Ms(g.P95Ms)} / {g.LossPercent:0.#}%" : "—",
                x.Spikes.Count.ToString(CultureInfo.InvariantCulture), notes, $"{vm.VerdictText} — {vm.OneLiner}", vm.VerdictBrush));
        }
        HasSessions = Sessions.Count > 0;
    }

    protected override void OnLanguageChanged()
    {
        var sel = SelectedMode?.Value ?? _settings.Current.GamingMode;
        Modes = Choices.OfEnum<GamingModePreference>();
        SelectedMode = Modes.First(m => m.Value == sel);
        LoadSessions();
        Tick();
    }

    protected override void OnThemeChanged() => Tick();
}
