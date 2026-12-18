using System.Globalization;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NetworkBeast.App.Controls;
using NetworkBeast.App.Services;
using NetworkBeast.Core.Localization;
using NetworkBeast.Core.Metrics;
using static NetworkBeast.App.Localization.Strings;

namespace NetworkBeast.App.ViewModels;

/// <summary>
/// One explained metric: value, verdict (word + icon + colour), what it means, whether it is good, what to do,
/// the bands for the chosen profile and the evidence behind it. Built only from a <see cref="MetricAssessment"/>.
/// </summary>
public sealed partial class MetricViewModel : ObservableObject
{
    [ObservableProperty] private string _title = "";
    [ObservableProperty] private string _valueText = "—";
    [ObservableProperty] private string _verdictText = "";
    [ObservableProperty] private Brush _verdictBrush = Brushes.Gray;
    [ObservableProperty] private Geometry _verdictIcon = Geometry.Empty;
    [ObservableProperty] private string _oneLiner = "";
    [ObservableProperty] private string _what = "";
    [ObservableProperty] private string _isGood = "";
    [ObservableProperty] private string _whatToDo = "";
    [ObservableProperty] private string _direction = "";
    [ObservableProperty] private string _bandsText = "";
    [ObservableProperty] private IReadOnlyList<RangeSegment> _segments = [];
    [ObservableProperty] private double? _marker;
    [ObservableProperty] private string _evidence = "";
    [ObservableProperty] private string _confidenceText = "";
    [ObservableProperty] private string _staleText = "";
    [ObservableProperty] private string _formula = "";
    [ObservableProperty] private bool _isExpanded;
    [ObservableProperty] private bool _showFormula;
    [ObservableProperty] private string _accessibleName = "";
    [ObservableProperty] private string _sparkKey = "Accent";
    [ObservableProperty] private double[] _spark = [];

    public MetricAssessment? Assessment { get; private set; }

    [RelayCommand] private void Toggle() => IsExpanded = !IsExpanded;
    [RelayCommand] private void ToggleFormula() => ShowFormula = !ShowFormula;

    public static string BrushKeyFor(QualityLevel l) => l switch
    {
        QualityLevel.Excellent => "State.Ok",
        QualityLevel.Good => "State.Good",
        QualityLevel.Fair => "State.Warn",
        QualityLevel.Poor => "State.Poor",
        QualityLevel.Critical => "State.Bad",
        QualityLevel.Inconclusive => "State.Inconclusive",
        QualityLevel.Testing => "State.Testing",
        QualityLevel.Informational => "State.Info",
        _ => "State.Unknown",
    };

    public static string IconKeyFor(QualityLevel l) => l switch
    {
        QualityLevel.Excellent => "Icon.CheckDouble",
        QualityLevel.Good => "Icon.Check",
        QualityLevel.Fair => "Icon.Fair",
        QualityLevel.Poor => "Icon.Warning",
        QualityLevel.Critical => "Icon.Error",
        QualityLevel.InsufficientData => "Icon.Hourglass",
        QualityLevel.Testing => "Icon.Scan",
        QualityLevel.Informational => "Icon.Info",
        _ => "Icon.Question",
    };

    public static string FormatValue(MetricKind kind, double? v)
    {
        if (v is not double d) return "—";
        return kind switch
        {
            MetricKind.PacketLoss => d.ToString("0.#", CultureInfo.InvariantCulture) + "%",
            MetricKind.LinkSpeed => Localizer.Bitrate(d * 1_000_000),
            MetricKind.CurrentUsage => Localizer.Bitrate(d * 1_000_000),
            MetricKind.SpeedTestDown or MetricKind.SpeedTestUp => d.ToString("0.#", CultureInfo.InvariantCulture) + Localizer.Nbsp + "Mbps",
            _ => Localizer.Ms(d),
        };
    }

    /// <summary>Re-renders from an assessment (call again after language/theme change).</summary>
    public MetricViewModel Update(MetricAssessment a, string? valueOverride = null)
    {
        Assessment = a;
        string k = a.Kind.ToString();
        Title = L($"M.{k}.Name");
        ValueText = valueOverride ?? FormatValue(a.Kind, a.Value);
        VerdictText = Localizer.Enum(a.Level);
        VerdictBrush = ThemeService.Brush(BrushKeyFor(a.Level));
        VerdictIcon = StateBrushes.Icon(IconKeyFor(a.Level));
        OneLiner = a.ReasonKey.Length > 0 ? LF(a.ReasonKey, a.ReasonArgs) : "";
        What = L($"M.{k}.What");
        string profile = Localizer.Enum(a.Profile);
        IsGood = a.IsGraded
            ? LF("M.IsGood.Graded", VerdictText, profile) + " " + L($"M.{k}.Good")
            : LF("M.IsGood.NotGraded", VerdictText) + " " + L($"M.{k}.Good");
        WhatToDo = a.Level is QualityLevel.Excellent or QualityLevel.Good or QualityLevel.Informational ? L("M.Do.Fine") + " " + L($"M.{k}.Do") : L($"M.{k}.Do");
        Direction = Localizer.Enum(a.Direction);
        (Segments, BandsText) = BuildBands(a);
        Marker = a.Value is double v && Segments.Count > 0 ? Math.Min(v, Segments[^1].To) : null;
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(a.Target)) parts.Add(LF("M.Ev.Target", Localizer.Ltr(a.Target)));
        if (!string.IsNullOrEmpty(a.Window)) parts.Add(LF("M.Ev.Window", Localizer.Ltr(a.Window)));
        if (a.Samples > 0) parts.Add(LF("M.Ev.Samples", a.Samples.ToString(CultureInfo.InvariantCulture)));
        parts.Add(LF("M.Ev.Source", Localizer.Enum(a.Source)));
        if (a.MeasuredAt is { } t) parts.Add(LF("M.Ev.Time", Localizer.Time(t)));
        Evidence = string.Join(" · ", parts);
        ConfidenceText = a.IsGraded ? LF("M.Confidence", Localizer.Enum(a.Confidence)) : "";
        StaleText = a.Stale ? L("M.Stale") : "";
        Formula = L($"M.{k}.Formula");
        SparkKey = BrushKeyFor(a.Level) is "State.Unknown" ? "Accent" : BrushKeyFor(a.Level);
        AccessibleName = $"{Title}: {ValueText}, {VerdictText}. {OneLiner}";
        return this;
    }

    private static (IReadOnlyList<RangeSegment>, string) BuildBands(MetricAssessment a)
    {
        var bands = a.Bands;
        if (bands.Count == 0) return ([], L("M.Bands.None"));
        var segs = new List<RangeSegment>();
        var text = new List<string>();
        string unit = a.Kind is MetricKind.PacketLoss ? "%" : a.Kind is MetricKind.LinkSpeed or MetricKind.SpeedTestDown or MetricKind.SpeedTestUp ? " Mbps" : " ms";
        string N(double x) => x.ToString("0.#", CultureInfo.InvariantCulture) + unit;
        if (a.Direction == MetricDirection.HigherIsBetter)
        {
            // Worst on the left: 0 … poor … excellent … top.
            double top = bands[0].Limit * 1.5;
            double prev = 0;
            segs.Add(new RangeSegment(0, bands[^1].Limit, BrushKeyFor(QualityLevel.Critical)));
            prev = bands[^1].Limit;
            for (int i = bands.Count - 1; i >= 0; i--)
            {
                double to = i == 0 ? top : bands[i - 1].Limit;
                segs.Add(new RangeSegment(prev, to, BrushKeyFor(bands[i].Level)));
                prev = to;
            }
            foreach (var b in bands) text.Add($"{Localizer.Enum(b.Level)} ≥ {N(b.Limit)}");
            text.Add($"{Localizer.Enum(QualityLevel.Critical)} < {N(bands[^1].Limit)}");
        }
        else
        {
            double prev = 0;
            foreach (var b in bands) { segs.Add(new RangeSegment(prev, b.Limit, BrushKeyFor(b.Level))); prev = b.Limit; }
            segs.Add(new RangeSegment(prev, prev * 1.5, BrushKeyFor(QualityLevel.Critical)));
            foreach (var b in bands) text.Add($"{Localizer.Enum(b.Level)} < {N(b.Limit)}");
            text.Add($"{Localizer.Enum(QualityLevel.Critical)} ≥ {N(bands[^1].Limit)}");
        }
        bool profileDependent = a.Kind is MetricKind.TargetRtt or MetricKind.Jitter or MetricKind.PacketLoss;
        return (segs, string.Join(" · ", text) + (profileDependent ? " — " + Localizer.Enum(a.Profile) : ""));
    }
}
