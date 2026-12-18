using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NetworkBeast.App.Services;
using NetworkBeast.Core.Localization;
using NetworkBeast.Core.Models;
using NetworkBeast.Core.Topology;
using static NetworkBeast.App.Localization.Strings;

namespace NetworkBeast.App.ViewModels;

/// <summary>Base VM: re-localizes computed strings when the language or theme changes.</summary>
public abstract class ViewModelBase : ObservableObject
{
    protected ViewModelBase()
    {
        Localizer.LanguageChanged += () => OnLanguageChanged();
        ThemeService.ThemeChanged += () => OnThemeChanged();
    }

    protected virtual void OnLanguageChanged() { }
    protected virtual void OnThemeChanged() { }
}

public sealed record Choice<T>(T Value, string Display)
{
    public override string ToString() => Display;
}

public static class Choices
{
    public static List<Choice<T>> OfEnum<T>() where T : struct, Enum => Enum.GetValues<T>().Select(v => new Choice<T>(v, Localizer.Enum(v))).ToList();
}

/// <summary>Key/value row for detail panels; Value is rendered left-to-right (IPs/numbers).</summary>
public sealed record DetailRow(string Label, string Value, string? Source = null, bool IsValueLtr = true);

public static class StateBrushes
{
    public static string KeyFor(NodeState s) => s switch
    {
        NodeState.Available => "State.Ok",
        NodeState.Degraded => "State.Warn",
        NodeState.Unreachable => "State.Bad",
        NodeState.Disconnected => "State.Bad",
        NodeState.Inconclusive => "State.Inconclusive",
        NodeState.Testing => "State.Testing",
        _ => "State.Unknown",
    };

    public static string KeyFor(PhaseOutcome o) => o switch
    {
        PhaseOutcome.Success => "State.Ok",
        PhaseOutcome.Attention => "State.Warn",
        PhaseOutcome.Failed => "State.Bad",
        PhaseOutcome.Inconclusive => "State.Inconclusive",
        PhaseOutcome.Pending => "State.Testing",
        _ => "State.Unknown",
    };

    public static string KeyFor(HealthVerdict v) => v switch
    {
        HealthVerdict.Healthy => "State.Ok",
        HealthVerdict.Attention => "State.Warn",
        _ => "State.Inconclusive",
    };

    public static string KeyFor(FindingSeverity s) => s switch
    {
        FindingSeverity.Critical => "State.Bad",
        FindingSeverity.Attention => "State.Warn",
        _ => "State.Info",
    };

    public static string IconFor(PhaseOutcome o) => o switch
    {
        PhaseOutcome.Success => "Icon.Check",
        PhaseOutcome.Attention => "Icon.Warning",
        PhaseOutcome.Failed => "Icon.Error",
        PhaseOutcome.Inconclusive => "Icon.Question",
        PhaseOutcome.Skipped or PhaseOutcome.Cancelled => "Icon.Skip",
        _ => "Icon.Scan",
    };

    public static Geometry Icon(string key) => Application.Current.TryFindResource(key) as Geometry ?? Geometry.Empty;
}

/// <summary>In-window confirmation dialog (overlay). Awaitable.</summary>
public sealed partial class DialogViewModel : ObservableObject
{
    private readonly TaskCompletionSource<bool> _tcs = new();

    public DialogViewModel(string title, string body, string confirm, string cancel, bool danger, IReadOnlyList<DetailRow>? details = null)
    {
        Title = title; Body = body; ConfirmText = confirm; CancelText = cancel; IsDanger = danger;
        Details = details ?? [];
    }

    public string Title { get; }
    public string Body { get; }
    public string ConfirmText { get; }
    public string CancelText { get; }
    public bool IsDanger { get; }
    public IReadOnlyList<DetailRow> Details { get; }
    public bool HasDetails => Details.Count > 0;
    public Task<bool> Result => _tcs.Task;

    [RelayCommand] private void Confirm() => _tcs.TrySetResult(true);
    [RelayCommand] private void Cancel() => _tcs.TrySetResult(false);
}

public sealed partial class DialogService : ObservableObject
{
    [ObservableProperty] private DialogViewModel? _active;

    public async Task<bool> ConfirmAsync(string title, string body, string? confirm = null, bool danger = false, IReadOnlyList<DetailRow>? details = null)
    {
        var vm = new DialogViewModel(title, body, confirm ?? L("Common.Continue"), L("Common.Cancel"), danger, details);
        Active = vm;
        try { return await vm.Result; }
        finally { if (ReferenceEquals(Active, vm)) Active = null; }
    }
}

public sealed record ToastItem(string Title, string Message, string BrushKey, DateTimeOffset Time)
{
    public Brush Brush => ThemeService.Brush(BrushKey);
}

/// <summary>In-app notifications; auto-dismissed. Suppressed (recorded only) while gaming.</summary>
public sealed class ToastService
{
    public ObservableCollection<ToastItem> Items { get; } = [];
    public Func<bool> IsGaming { get; set; } = () => false;
    public Action<string, string>? TrayNotify { get; set; }

    public void Show(string title, string message, string brushKey = "State.Info", bool evenWhileGaming = false)
    {
        if (IsGaming() && !evenWhileGaming) return;
        var item = new ToastItem(title, message, brushKey, DateTimeOffset.Now);
        Items.Insert(0, item);
        while (Items.Count > 3) Items.RemoveAt(Items.Count - 1);
        TrayNotify?.Invoke(title, message);
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(7) };
        timer.Tick += (_, _) => { timer.Stop(); Items.Remove(item); };
        timer.Start();
    }
}
