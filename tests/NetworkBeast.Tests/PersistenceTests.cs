using System.Text.Json;
using NetworkBeast.Core.Abstractions;
using NetworkBeast.Core.Actions;
using NetworkBeast.Core.Export;
using NetworkBeast.Core.History;
using NetworkBeast.Core.Models;
using NetworkBeast.Core.Privacy;
using NetworkBeast.Infrastructure.Storage;
using NetworkBeast.Infrastructure.Windows;

namespace NetworkBeast.Tests;

public class SettingsTests
{
    [Fact]
    public void Defaults_do_not_contain_any_user_specific_values()
    {
        var s = new AppSettings();
        Assert.Null(s.PlanDownMbps);
        Assert.Null(s.PlanUpMbps);
        Assert.Equal("", s.RouterBrand);
        Assert.Equal("", s.RouterModel);
        Assert.Equal("", s.IspName);
        Assert.Equal("", s.ManualGateway);
        Assert.Equal("", s.SpeedTestUrl);
        Assert.False(s.DemoMode);
        Assert.False(s.StartWithWindows);
        Assert.True(s.Targets.Count > 1);
        Assert.Equal(AppTheme.Dark, s.Theme);
    }

    [Fact]
    public void Roundtrip_and_normalize()
    {
        using var dir = new TempDir();
        var store = new JsonSettingsStore(Path.Combine(dir.Path, "settings.json"), NullLog.Instance);
        var s = store.Load();
        s.Language = AppLanguage.Arabic;
        s.PlanDownMbps = 250;
        s.PingIntervalSeconds = 0;              // invalid → clamped
        s.GameProcessNames = ["Game.EXE", "game", " other "];
        s.Targets.Add(new DiagnosticTarget("custom", "Custom", "test.example"));
        store.Save(s);
        var back = store.Load();
        Assert.Equal(AppLanguage.Arabic, back.Language);
        Assert.Equal(250, back.PlanDownMbps);
        Assert.Equal(1, back.PingIntervalSeconds);
        Assert.Equal(["Game", "other"], back.GameProcessNames);
        Assert.Contains(back.Targets, t => t.Id == "custom");
    }

    [Fact]
    public void Corrupt_file_falls_back_to_defaults_and_keeps_backup()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "settings.json");
        File.WriteAllText(path, "{ not json");
        var s = new JsonSettingsStore(path, NullLog.Instance).Load();
        Assert.NotNull(s);
        Assert.True(File.Exists(path + ".bad"));
    }
}

public class HistoryTests
{
    private static ScanReport Report(DateTimeOffset at, bool simulated = false, double avg = 20) => new()
    {
        Id = Guid.NewGuid(), Started = at, Finished = at.AddSeconds(5), IsSimulated = simulated, Verdict = HealthVerdict.Healthy,
        TargetHost = "198.51.100.20", TargetName = "Test",
        TargetStats = new RttStats { Sent = 10, Received = 10, AvgMs = avg },
        Findings = [new Finding { RuleId = "wifi", Severity = FindingSeverity.Info, TitleKey = "F.Wifi.Title" }],
    };

    [Fact]
    public void Sqlite_roundtrip_purge_and_clear()
    {
        using var dir = new TempDir();
        using var db = new SqliteHistoryStore(Path.Combine(dir.Path, "h.db"));
        var now = DateTimeOffset.Now;
        db.AddLatency([new LatencyAggregate(now.AddDays(-40), LatencySeriesKind.Target, "T", 30, 29, 10, 12, 15, 18, 1.5),
                       new LatencyAggregate(now, LatencySeriesKind.Gateway, "G", 30, 30, 1, 1, 2, 3, 0.2)]);
        db.AddThroughput([new ThroughputAggregate(now, "Test Ethernet", 1e6, 2e6, 1e5, 2e5, 60)]);
        db.AddScan(Report(now));
        db.AddEvent(new NetworkEvent(now, NetworkEventKinds.AdapterChanged, "Ev.AdapterChanged", ["a", "b"]));
        db.AddSpeedTest(new SpeedTestResult { Time = now, Source = SpeedTestSource.ManualImport, DownMbps = 100 });

        Assert.Equal(2, db.GetLatency(now.AddDays(-50), now.AddMinutes(1)).Count);
        var scan = Assert.Single(db.GetScans(10));
        Assert.Equal(20, scan.TargetStats!.AvgMs);
        Assert.Equal("wifi", scan.Findings.Single().RuleId);
        Assert.Equal(["a", "b"], db.GetEvents(now.AddMinutes(-1), now.AddMinutes(1), 10).Single().Args);
        Assert.Equal(100, db.GetSpeedTests(5).Single().DownMbps);

        Assert.Equal(1, db.Purge(now.AddDays(-30)));
        Assert.Single(db.GetLatency(now.AddDays(-50), now.AddMinutes(1)));
        db.ClearAll();
        Assert.Empty(db.GetScans(10));
    }

    [Fact]
    public void Guarded_store_never_persists_simulated_data()
    {
        var inner = new InMemoryHistoryStore();
        bool demo = false;
        var guarded = new GuardedHistoryStore(inner, () => demo);
        guarded.AddScan(Report(DateTimeOffset.Now, simulated: true));
        guarded.AddLatency([new LatencyAggregate(DateTimeOffset.Now, LatencySeriesKind.Target, "T", 1, 1, 1, 1, 1, 1, null, IsSimulated: true)]);
        Assert.Empty(inner.GetScans(10));
        Assert.Empty(inner.GetLatency(DateTimeOffset.MinValue, DateTimeOffset.MaxValue));

        demo = true;
        guarded.AddScan(Report(DateTimeOffset.Now));
        guarded.AddEvent(new NetworkEvent(DateTimeOffset.Now, "x", "y", []));
        Assert.Empty(inner.GetScans(10));
        Assert.Equal(4, guarded.DroppedSimulatedWrites);

        demo = false;
        guarded.AddScan(Report(DateTimeOffset.Now));
        Assert.Single(inner.GetScans(10));
    }

    [Fact]
    public void Hour_of_day_needs_enough_data()
    {
        var day = new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);
        var few = Enumerable.Range(0, 5).Select(i => new LatencyAggregate(day.AddMinutes(i), LatencySeriesKind.Target, "T", 30, 30, 1, 10, 12, 15, 1));
        Assert.Empty(HistoryAnalytics.HourOfDay(few, LatencySeriesKind.Target));

        var rows = new List<LatencyAggregate>();
        foreach (var h in new[] { 9, 10, 11, 21 })
            for (int m = 0; m < 15; m++)
                rows.Add(new LatencyAggregate(day.ToLocalTime().Date.AddHours(h).AddMinutes(m), LatencySeriesKind.Target, "T", 30, 30, 1, 10, h == 21 ? 60 : 15, 70, 1));
        var stats = HistoryAnalytics.HourOfDay(rows, LatencySeriesKind.Target);
        Assert.Equal(24, stats.Count);
        Assert.True(stats[21].Elevated);
        Assert.False(stats[10].Elevated);
    }

    [Fact]
    public void Compare_with_previous_scan_of_same_target()
    {
        var older = Report(DateTimeOffset.Now.AddHours(-1), avg: 30);
        var current = Report(DateTimeOffset.Now, avg: 20);
        var cmp = HistoryAnalytics.CompareWithPrevious(current, [current, older])!;
        Assert.Equal(-10, cmp.TargetAvgDeltaMs);
        Assert.Null(HistoryAnalytics.CompareWithPrevious(current, [current]));
    }
}

public class ActionTests
{
    private sealed class FakeAction(bool verifyWorks) : ISafeAction
    {
        public string State = "off";
        public ActionDescriptor Describe(bool on) => new() { Id = "fake", TitleKey = "t", ModificationsKey = "m", ExpectedImpactKey = "i", CanRollback = true };
        public bool PrerequisitesMet(out string reasonKey) { reasonKey = ""; return true; }
        public string CaptureState() => State;
        public void Apply(bool on) => State = verifyWorks ? (on ? "on" : "off") : "broken";
        public bool Verify(bool on) => State == (on ? "on" : "off");
        public void Restore(string s) => State = s;
    }

    [Fact]
    public void Applies_and_verifies()
    {
        var a = new FakeAction(true);
        var r = SafeActionRunner.Run(a, true);
        Assert.Equal(ActionRunStatus.Applied, r.Status);
        Assert.Equal("off", r.PriorState);
        Assert.Equal(ActionRunStatus.RolledBack, SafeActionRunner.Rollback(a, r.PriorState!).Status);
        Assert.Equal("off", a.State);
    }

    [Fact]
    public void Failed_verification_rolls_back()
    {
        var a = new FakeAction(false);
        Assert.Equal(ActionRunStatus.VerificationFailedRolledBack, SafeActionRunner.Run(a, true).Status);
        Assert.Equal("off", a.State);
    }

    [Fact]
    public void Already_in_state_does_nothing()
    {
        Assert.Equal(ActionRunStatus.AlreadyInDesiredState, SafeActionRunner.Run(new FakeAction(true), false).Status);
    }

    [Fact]
    public void Startup_registration_is_reversible_in_isolated_test_key()
    {
        const string testKey = @"Software\NetworkBeastTests\Run";
        var exe = typeof(ActionTests).Assembly.Location;
        var action = new StartupRegistrationAction(exe, testKey);
        try
        {
            Assert.False(action.Describe(true).ClaimsOptimization);
            var on = SafeActionRunner.Run(action, true);
            Assert.Equal(ActionRunStatus.Applied, on.Status);
            Assert.True(action.Verify(true));
            Assert.Equal(ActionRunStatus.RolledBack, SafeActionRunner.Rollback(action, on.PriorState!).Status);
            Assert.True(action.Verify(false));
        }
        finally
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(@"Software\NetworkBeastTests", throwOnMissingSubKey: false);
        }
    }
}

public class PrivacyAndExportTests
{
    [Fact]
    public void Mac_is_masked_and_secrets_scrubbed()
    {
        Assert.Equal("02-AB-CD-••-••-••", Redactor.MaskMac("02ABCD123456"));
        var scrubbed = Redactor.ScrubText("adapter 02-AB-CD-12-34-56 password=hunter2 token: abc");
        Assert.DoesNotContain("12-34-56", scrubbed);
        Assert.DoesNotContain("hunter2", scrubbed);
        Assert.DoesNotContain("abc", scrubbed);
    }

    [Fact]
    public void Non_public_ranges_are_detected()
    {
        Assert.True(Redactor.IsNonPublic(System.Net.IPAddress.Parse("10.20.30.40")));
        Assert.True(Redactor.IsNonPublic(System.Net.IPAddress.Parse("100.64.1.1")));
        Assert.True(Redactor.IsNonPublic(System.Net.IPAddress.Parse("fe80::1")));
        Assert.False(Redactor.IsNonPublic(System.Net.IPAddress.Parse("198.51.100.20")));
        Assert.Equal("198.51.•.•", Redactor.MaskOwnAddress(System.Net.IPAddress.Parse("198.51.100.20")));
    }

    [Fact]
    public void Export_masks_identifiers_by_default()
    {
        var a = Sample.Adapter(gateway: Sample.Gateway) with { PhysicalAddress = "0200AABBCCDD" };
        var masked = ReportExporter.ToExport(a, includeIdentifiers: false);
        Assert.Equal("02-00-AA-••-••-••", masked.Mac);
        var full = ReportExporter.ToExport(a, includeIdentifiers: true);
        Assert.Equal("02-00-AA-BB-CC-DD", full.Mac);

        var snap = new NetworkSnapshot { Adapters = [a], ActiveAdapterId = a.Id, Timestamp = DateTimeOffset.Now };
        var json = ReportExporter.BuildJson(new ExportOptions(false, "test"), snap, [], [], [], [], [], []);
        Assert.DoesNotContain("BB-CC-DD", json);
        using var doc = JsonDocument.Parse(json);
        Assert.False(doc.RootElement.GetProperty("includesIdentifiers").GetBoolean());
    }

    [Fact]
    public void Csv_neutralises_formula_injection()
    {
        Assert.Equal("'=cmd", ReportExporter.Csv("=cmd"));
        Assert.Equal("\"a,b\"", ReportExporter.Csv("a,b"));
    }
}
