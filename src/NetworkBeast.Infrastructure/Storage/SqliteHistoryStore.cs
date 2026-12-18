using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using NetworkBeast.Core.Export;
using NetworkBeast.Core.History;
using NetworkBeast.Core.Models;

namespace NetworkBeast.Infrastructure.Storage;

/// <summary>
/// Local SQLite history (WAL journal for crash safety). Stores minute aggregates, scans, events,
/// game sessions and speed tests. Timestamps are Unix milliseconds (UTC) plus the local offset.
/// </summary>
public sealed class SqliteHistoryStore : IHistoryStore
{
    public const int SchemaVersion = 2;
    private readonly SqliteConnection _db;
    private readonly object _gate = new();

    public SqliteHistoryStore(string path)
    {
        Location = path;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        _db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Cache = SqliteCacheMode.Private }.ToString());
        _db.Open();
        Exec("PRAGMA journal_mode=WAL;");
        Exec("PRAGMA synchronous=NORMAL;");
        Migrate();
    }

    public string Location { get; }

    private void Migrate()
    {
        Exec("CREATE TABLE IF NOT EXISTS meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);");
        int version = 0;
        using (var cmd = _db.CreateCommand())
        {
            cmd.CommandText = "SELECT value FROM meta WHERE key='schema_version'";
            if (cmd.ExecuteScalar() is string v) version = int.Parse(v, CultureInfo.InvariantCulture);
        }
        if (version < 1)
        {
            Exec("""
                CREATE TABLE IF NOT EXISTS latency (ts INTEGER NOT NULL, off INTEGER NOT NULL, kind TEXT NOT NULL, label TEXT NOT NULL,
                    sent INTEGER, received INTEGER, min REAL, avg REAL, p95 REAL, max REAL, jitter REAL);
                CREATE INDEX IF NOT EXISTS ix_latency_ts ON latency(ts);
                CREATE TABLE IF NOT EXISTS throughput (ts INTEGER NOT NULL, off INTEGER NOT NULL, adapter TEXT NOT NULL,
                    avg_down REAL, max_down REAL, avg_up REAL, max_up REAL, samples INTEGER);
                CREATE INDEX IF NOT EXISTS ix_throughput_ts ON throughput(ts);
                CREATE TABLE IF NOT EXISTS scans (id TEXT PRIMARY KEY, ts INTEGER NOT NULL, verdict TEXT NOT NULL, json TEXT NOT NULL);
                CREATE INDEX IF NOT EXISTS ix_scans_ts ON scans(ts);
                CREATE TABLE IF NOT EXISTS events (ts INTEGER NOT NULL, off INTEGER NOT NULL, kind TEXT NOT NULL, detail TEXT NOT NULL, args TEXT NOT NULL);
                CREATE INDEX IF NOT EXISTS ix_events_ts ON events(ts);
                CREATE TABLE IF NOT EXISTS game_sessions (id TEXT PRIMARY KEY, ts INTEGER NOT NULL, json TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS speed_tests (ts INTEGER NOT NULL, json TEXT NOT NULL);
                """);
            version = 1;
        }
        if (version < 2)
        {
            // v2: connected-device inventory and fix-attempt journal. Existing data is untouched.
            Exec("""
                CREATE TABLE IF NOT EXISTS devices (id TEXT PRIMARY KEY, last_seen INTEGER NOT NULL, json TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS fix_attempts (id TEXT PRIMARY KEY, ts INTEGER NOT NULL, json TEXT NOT NULL);
                CREATE INDEX IF NOT EXISTS ix_fix_ts ON fix_attempts(ts);
                """);
        }
        Exec($"INSERT OR REPLACE INTO meta(key, value) VALUES('schema_version', '{SchemaVersion}');");
    }

    public void AddFixAttempt(Core.Remediation.FixAttempt attempt)
    {
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "INSERT OR REPLACE INTO fix_attempts VALUES($id,$ts,$j)";
            cmd.Parameters.AddWithValue("$id", attempt.Id.ToString());
            cmd.Parameters.AddWithValue("$ts", Ms(attempt.Started));
            cmd.Parameters.AddWithValue("$j", JsonSerializer.Serialize(attempt, ReportExporter.Json));
            cmd.ExecuteNonQuery();
        }
    }

    public IReadOnlyList<Core.Remediation.FixAttempt> GetFixAttempts(int limit) => ReadJson<Core.Remediation.FixAttempt>("SELECT json FROM fix_attempts ORDER BY ts DESC LIMIT $n", limit);

    public IReadOnlyList<Core.Devices.DeviceRecord> LoadDevices() => ReadJson<Core.Devices.DeviceRecord>("SELECT json FROM devices ORDER BY last_seen DESC LIMIT $n", 5000);

    public void SaveDevices(IReadOnlyList<Core.Devices.DeviceRecord> devices)
    {
        lock (_gate)
        {
            using var tx = _db.BeginTransaction();
            using (var del = _db.CreateCommand()) { del.Transaction = tx; del.CommandText = "DELETE FROM devices"; del.ExecuteNonQuery(); }
            using var cmd = _db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO devices VALUES($id,$ts,$j)";
            foreach (var d in devices)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("$id", d.Id);
                cmd.Parameters.AddWithValue("$ts", Ms(d.LastSeen));
                cmd.Parameters.AddWithValue("$j", JsonSerializer.Serialize(d, ReportExporter.Json));
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    public void ClearDevices() => Exec("DELETE FROM devices");

    private void Exec(string sql)
    {
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }
    }

    private static long Ms(DateTimeOffset t) => t.ToUnixTimeMilliseconds();
    private static int Off(DateTimeOffset t) => (int)t.Offset.TotalMinutes;
    private static DateTimeOffset From(long ms, long offMin) => DateTimeOffset.FromUnixTimeMilliseconds(ms).ToOffset(TimeSpan.FromMinutes(offMin));
    private static object N(double? v) => v is double d ? d : DBNull.Value;
    private static double? RN(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetDouble(i);

    public void AddLatency(IEnumerable<LatencyAggregate> rows)
    {
        lock (_gate)
        {
            using var tx = _db.BeginTransaction();
            using var cmd = _db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO latency VALUES($ts,$off,$kind,$label,$sent,$recv,$min,$avg,$p95,$max,$jit)";
            foreach (var r in rows)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("$ts", Ms(r.MinuteStart)); cmd.Parameters.AddWithValue("$off", Off(r.MinuteStart));
                cmd.Parameters.AddWithValue("$kind", r.Kind.ToString()); cmd.Parameters.AddWithValue("$label", r.TargetLabel);
                cmd.Parameters.AddWithValue("$sent", r.Sent); cmd.Parameters.AddWithValue("$recv", r.Received);
                cmd.Parameters.AddWithValue("$min", N(r.MinMs)); cmd.Parameters.AddWithValue("$avg", N(r.AvgMs));
                cmd.Parameters.AddWithValue("$p95", N(r.P95Ms)); cmd.Parameters.AddWithValue("$max", N(r.MaxMs)); cmd.Parameters.AddWithValue("$jit", N(r.JitterMs));
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    public void AddThroughput(IEnumerable<ThroughputAggregate> rows)
    {
        lock (_gate)
        {
            using var tx = _db.BeginTransaction();
            using var cmd = _db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO throughput VALUES($ts,$off,$a,$ad,$md,$au,$mu,$n)";
            foreach (var r in rows)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("$ts", Ms(r.MinuteStart)); cmd.Parameters.AddWithValue("$off", Off(r.MinuteStart));
                cmd.Parameters.AddWithValue("$a", r.AdapterName);
                cmd.Parameters.AddWithValue("$ad", r.AvgDownBps); cmd.Parameters.AddWithValue("$md", r.MaxDownBps);
                cmd.Parameters.AddWithValue("$au", r.AvgUpBps); cmd.Parameters.AddWithValue("$mu", r.MaxUpBps);
                cmd.Parameters.AddWithValue("$n", r.Samples);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    public void AddScan(ScanReport report)
    {
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "INSERT OR REPLACE INTO scans VALUES($id,$ts,$v,$j)";
            cmd.Parameters.AddWithValue("$id", report.Id.ToString());
            cmd.Parameters.AddWithValue("$ts", Ms(report.Started));
            cmd.Parameters.AddWithValue("$v", report.Verdict.ToString());
            cmd.Parameters.AddWithValue("$j", JsonSerializer.Serialize(report, ReportExporter.Json));
            cmd.ExecuteNonQuery();
        }
    }

    public void AddEvent(NetworkEvent e)
    {
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "INSERT INTO events VALUES($ts,$off,$k,$d,$a)";
            cmd.Parameters.AddWithValue("$ts", Ms(e.Time)); cmd.Parameters.AddWithValue("$off", Off(e.Time));
            cmd.Parameters.AddWithValue("$k", e.Kind); cmd.Parameters.AddWithValue("$d", e.DetailKey);
            cmd.Parameters.AddWithValue("$a", JsonSerializer.Serialize(e.Args));
            cmd.ExecuteNonQuery();
        }
    }

    public void AddGameSession(GameSessionSummary s)
    {
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "INSERT OR REPLACE INTO game_sessions VALUES($id,$ts,$j)";
            cmd.Parameters.AddWithValue("$id", s.Id.ToString());
            cmd.Parameters.AddWithValue("$ts", Ms(s.Start));
            cmd.Parameters.AddWithValue("$j", JsonSerializer.Serialize(s, ReportExporter.Json));
            cmd.ExecuteNonQuery();
        }
    }

    public void AddSpeedTest(SpeedTestResult r)
    {
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "INSERT INTO speed_tests VALUES($ts,$j)";
            cmd.Parameters.AddWithValue("$ts", Ms(r.Time));
            cmd.Parameters.AddWithValue("$j", JsonSerializer.Serialize(r, ReportExporter.Json));
            cmd.ExecuteNonQuery();
        }
    }

    public IReadOnlyList<LatencyAggregate> GetLatency(DateTimeOffset from, DateTimeOffset to)
    {
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT ts,off,kind,label,sent,received,min,avg,p95,max,jitter FROM latency WHERE ts BETWEEN $a AND $b ORDER BY ts";
            cmd.Parameters.AddWithValue("$a", Ms(from)); cmd.Parameters.AddWithValue("$b", Ms(to));
            using var r = cmd.ExecuteReader();
            var list = new List<LatencyAggregate>();
            while (r.Read())
            {
                var kind = Enum.TryParse<LatencySeriesKind>(r.GetString(2), out var k) ? k : LatencySeriesKind.Target;
                list.Add(new LatencyAggregate(From(r.GetInt64(0), r.GetInt64(1)), kind, r.GetString(3), r.GetInt32(4), r.GetInt32(5), RN(r, 6), RN(r, 7), RN(r, 8), RN(r, 9), RN(r, 10)));
            }
            return list;
        }
    }

    public IReadOnlyList<ThroughputAggregate> GetThroughput(DateTimeOffset from, DateTimeOffset to)
    {
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT ts,off,adapter,avg_down,max_down,avg_up,max_up,samples FROM throughput WHERE ts BETWEEN $a AND $b ORDER BY ts";
            cmd.Parameters.AddWithValue("$a", Ms(from)); cmd.Parameters.AddWithValue("$b", Ms(to));
            using var r = cmd.ExecuteReader();
            var list = new List<ThroughputAggregate>();
            while (r.Read())
                list.Add(new ThroughputAggregate(From(r.GetInt64(0), r.GetInt64(1)), r.GetString(2), r.GetDouble(3), r.GetDouble(4), r.GetDouble(5), r.GetDouble(6), r.GetInt32(7)));
            return list;
        }
    }

    private List<T> ReadJson<T>(string sql, int limit)
    {
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = sql;
            cmd.Parameters.AddWithValue("$n", limit);
            using var r = cmd.ExecuteReader();
            var list = new List<T>();
            while (r.Read())
            {
                try { if (JsonSerializer.Deserialize<T>(r.GetString(0), ReportExporter.Json) is { } v) list.Add(v); }
                catch (JsonException) { /* skip unreadable row */ }
            }
            return list;
        }
    }

    public IReadOnlyList<ScanReport> GetScans(int limit) => ReadJson<ScanReport>("SELECT json FROM scans ORDER BY ts DESC LIMIT $n", limit);
    public IReadOnlyList<GameSessionSummary> GetGameSessions(int limit) => ReadJson<GameSessionSummary>("SELECT json FROM game_sessions ORDER BY ts DESC LIMIT $n", limit);
    public IReadOnlyList<SpeedTestResult> GetSpeedTests(int limit) => ReadJson<SpeedTestResult>("SELECT json FROM speed_tests ORDER BY ts DESC LIMIT $n", limit);

    public IReadOnlyList<NetworkEvent> GetEvents(DateTimeOffset from, DateTimeOffset to, int limit)
    {
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT ts,off,kind,detail,args FROM events WHERE ts BETWEEN $a AND $b ORDER BY ts DESC LIMIT $n";
            cmd.Parameters.AddWithValue("$a", Ms(from)); cmd.Parameters.AddWithValue("$b", Ms(to)); cmd.Parameters.AddWithValue("$n", limit);
            using var r = cmd.ExecuteReader();
            var list = new List<NetworkEvent>();
            while (r.Read())
            {
                string[] args;
                try { args = JsonSerializer.Deserialize<string[]>(r.GetString(4)) ?? []; } catch (JsonException) { args = []; }
                list.Add(new NetworkEvent(From(r.GetInt64(0), r.GetInt64(1)), r.GetString(2), r.GetString(3), args));
            }
            return list;
        }
    }

    public int Purge(DateTimeOffset olderThan)
    {
        long cut = Ms(olderThan);
        int total = 0;
        lock (_gate)
        {
            foreach (var t in new[] { "latency", "throughput", "scans", "events", "game_sessions", "speed_tests", "fix_attempts" })
            {
                using var cmd = _db.CreateCommand();
                cmd.CommandText = $"DELETE FROM {t} WHERE ts < $c";
                cmd.Parameters.AddWithValue("$c", cut);
                total += cmd.ExecuteNonQuery();
            }
        }
        return total;
    }

    public void ClearAll()
    {
        lock (_gate)
        {
            foreach (var t in new[] { "latency", "throughput", "scans", "events", "game_sessions", "speed_tests", "fix_attempts" })
            {
                using var cmd = _db.CreateCommand();
                cmd.CommandText = $"DELETE FROM {t}";
                cmd.ExecuteNonQuery();
            }
            using var vac = _db.CreateCommand();
            vac.CommandText = "VACUUM";
            vac.ExecuteNonQuery();
        }
    }

    public void Dispose()
    {
        lock (_gate) { _db.Close(); _db.Dispose(); }
        SqliteConnection.ClearAllPools();
    }
}
