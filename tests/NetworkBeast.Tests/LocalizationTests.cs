using System.Text.RegularExpressions;
using NetworkBeast.Core.Localization;
using NetworkBeast.Core.Models;
using NetworkBeast.Core.Topology;

namespace NetworkBeast.Tests;

[Collection("Localization")]
public class LocalizationTests
{
    [Fact]
    public void Every_key_has_english_and_arabic_with_matching_placeholders()
    {
        var placeholder = new Regex(@"\{(\d+)\}");
        foreach (var key in Localizer.Keys)
        {
            var en = Localizer.Get(key, AppLanguage.English);
            var ar = Localizer.Get(key, AppLanguage.Arabic);
            Assert.False(string.IsNullOrWhiteSpace(en), key);
            Assert.False(string.IsNullOrWhiteSpace(ar), key);
            var pe = placeholder.Matches(en).Select(m => m.Value).Distinct().OrderBy(x => x).ToList();
            var pa = placeholder.Matches(ar).Select(m => m.Value).Distinct().OrderBy(x => x).ToList();
            Assert.True(pe.SequenceEqual(pa), $"Placeholder mismatch in {key}");
        }
    }

    [Theory]
    [InlineData(typeof(NodeState))]
    [InlineData(typeof(EdgeState))]
    [InlineData(typeof(HealthVerdict))]
    [InlineData(typeof(PhaseOutcome))]
    [InlineData(typeof(FindingSeverity))]
    [InlineData(typeof(Provenance))]
    [InlineData(typeof(AdapterMedia))]
    [InlineData(typeof(ProbeStatus))]
    [InlineData(typeof(ProbeMethod))]
    [InlineData(typeof(MotionMode))]
    [InlineData(typeof(AppTheme))]
    [InlineData(typeof(AppLanguage))]
    [InlineData(typeof(MotionPreference))]
    [InlineData(typeof(GamingModePreference))]
    [InlineData(typeof(ActiveSelectionReason))]
    [InlineData(typeof(SpeedTestSource))]
    [InlineData(typeof(NetworkBeast.Core.Metrics.QualityLevel))]
    [InlineData(typeof(NetworkBeast.Core.Metrics.Confidence))]
    [InlineData(typeof(NetworkBeast.Core.Metrics.UseProfile))]
    [InlineData(typeof(NetworkBeast.Core.Metrics.MetricDirection))]
    [InlineData(typeof(NetworkBeast.Core.Metrics.MetricSource))]
    [InlineData(typeof(NetworkBeast.Core.Devices.DeviceType))]
    [InlineData(typeof(NetworkBeast.Core.Devices.DeviceSource))]
    [InlineData(typeof(NetworkBeast.Core.Devices.PresenceState))]
    [InlineData(typeof(NetworkBeast.Core.Remediation.FixScope))]
    [InlineData(typeof(NetworkBeast.Core.Remediation.FixRisk))]
    [InlineData(typeof(NetworkBeast.Core.Remediation.FixPlanGroup))]
    [InlineData(typeof(NetworkBeast.Core.Remediation.FixOutcome))]
    [InlineData(typeof(AdapterClass))]
    public void Every_enum_value_is_localized(Type enumType)
    {
        foreach (var name in Enum.GetNames(enumType))
            Assert.True(Localizer.Has($"{enumType.Name}.{name}"), $"{enumType.Name}.{name}");
    }

    [Fact]
    public void Every_dynamic_key_family_is_complete()
    {
        var missing = new List<string>();
        void Need(string k) { if (!Localizer.Has(k)) missing.Add(k); }
        foreach (var k in Enum.GetValues<NetworkBeast.Core.Metrics.MetricKind>())
            foreach (var part in new[] { "Name", "What", "Good", "Do", "Formula" }) Need($"M.{k}.{part}");
        foreach (var l in Enum.GetValues<NetworkBeast.Core.Metrics.QualityLevel>()) Need($"S.Lead.{l}");
        foreach (var s in Enum.GetValues<NetworkBeast.Core.Devices.DiscoveryStage>()) Need($"Dev.Stage.{s}");
        foreach (var p in Enum.GetValues<NetworkBeast.Core.Devices.PresenceState>()) Need($"Dev.PresenceWhy.{p}");
        foreach (var a in NetworkBeast.Core.Remediation.FixCatalog.CreateAll())
            foreach (var part in new[] { "Title", "Why", "Affects", "Expected", "Verify" }) Need($"Fix.{a.Id}.{part}");
        foreach (var k in new[] { "Q.Reason.NotMeasured", "Q.Reason.NoReplies", "Q.Reason.TooFew", "Q.Reason.Median", "Q.Reason.Jitter", "Q.Reason.TooFewLoss", "Q.Reason.Loss",
                                  "Q.Reason.SingleLoss", "Q.Reason.DnsFailed", "Q.Reason.DnsSingle", "Q.Reason.LinkUnknown", "Q.Reason.LinkAbovePlan", "Q.Reason.LinkBelowPlan",
                                  "Q.Reason.Link", "Q.Reason.LinkWifi", "Q.Reason.Usage", "Q.Reason.UsageOfPlan", "Q.Reason.NoSpeedTest", "Q.Reason.SpeedVsPlan",
                                  "Q.Reason.SpeedAbsolute", "Q.Reason.HopSilent", "Q.Reason.Hop" })
            Need(k);
        Assert.True(missing.Count == 0, "Missing: " + string.Join(", ", missing));
    }

    [Fact]
    public void Every_scan_phase_is_localized()
    {
        foreach (var p in Enum.GetValues<ScanPhase>()) Assert.True(Localizer.Has($"Scan.Phase.{p}"), p.ToString());
    }

    [Fact]
    public void Language_switch_raises_event_and_changes_text_but_not_numbers()
    {
        int raised = 0;
        void H() => raised++;
        Localizer.LanguageChanged += H;
        try
        {
            Localizer.SetLanguage(AppLanguage.English);
            var en = Localizer.Format("Scan.Gateway.Ok", "10.20.30.1", "1.5", "2");
            Localizer.SetLanguage(AppLanguage.Arabic);
            var ar = Localizer.Format("Scan.Gateway.Ok", "10.20.30.1", "1.5", "2");
            Assert.True(raised >= 1);
            Assert.NotEqual(en, ar);
            Assert.Contains("10.20.30.1", ar);
            Assert.Contains("1.5", ar);
            Assert.True(Localizer.IsRightToLeft);
        }
        finally
        {
            Localizer.LanguageChanged -= H;
            Localizer.SetLanguage(AppLanguage.English);
        }
    }

    [Fact]
    public void Formatting_helpers_use_invariant_digits()
    {
        Assert.Equal("<1\u00A0ms", Localizer.Ms(0));
        Assert.Equal("12\u00A0ms", Localizer.Ms(12.2));
        Assert.Equal("1.5\u00A0ms", Localizer.Ms(1.5));
        Assert.Equal("1.00\u00A0Gbps", Localizer.Bitrate(1e9));
        Assert.Equal("443\u00A0Mbps", Localizer.Bitrate(443e6));
        Assert.Equal("—", Localizer.Bitrate(null));
    }

    /// <summary>Every key referenced from the WPF app (XAML {l:Tr Key} and C# L("Key")) must exist.</summary>
    [Fact]
    public void All_keys_used_by_the_app_exist()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "NetworkBeast.slnx"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        var app = Path.Combine(dir!, "src", "NetworkBeast.App");
        var xamlKey = new Regex(@"\{l:Tr\s+([A-Za-z0-9_.]+)\}");
        var csKey = new Regex(@"\bL\(""([A-Za-z0-9_.]+)""");
        var csFmt = new Regex(@"\bLF\(""([A-Za-z0-9_.]+)""");
        var missing = new List<string>();
        foreach (var f in Directory.EnumerateFiles(app, "*.*", SearchOption.AllDirectories).Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")))
        {
            if (!f.EndsWith(".xaml") && !f.EndsWith(".cs")) continue;
            var text = File.ReadAllText(f);
            foreach (Match m in xamlKey.Matches(text).Concat(csKey.Matches(text)).Concat(csFmt.Matches(text)))
                if (!Localizer.Has(m.Groups[1].Value)) missing.Add($"{Path.GetFileName(f)}: {m.Groups[1].Value}");
        }
        Assert.True(missing.Count == 0, "Missing keys:\n" + string.Join("\n", missing.Distinct()));
    }
}
