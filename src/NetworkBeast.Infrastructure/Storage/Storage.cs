using System.Globalization;
using System.Text;
using System.Text.Json;
using NetworkBeast.Core.Abstractions;
using NetworkBeast.Core.Export;
using NetworkBeast.Core.Models;
using NetworkBeast.Core.Privacy;

namespace NetworkBeast.Infrastructure.Storage;

/// <summary>All app data lives under %LOCALAPPDATA%\NetworkBeast.</summary>
public sealed class AppPaths
{
    public AppPaths(string? root = null)
    {
        // NETWORKBEAST_DATA_DIR lets developers/testers run an isolated instance without touching real user data.
        var overrideDir = Environment.GetEnvironmentVariable("NETWORKBEAST_DATA_DIR");
        Root = root ?? (string.IsNullOrWhiteSpace(overrideDir)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NetworkBeast")
            : Path.GetFullPath(overrideDir));
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(LogDirectory);
        Directory.CreateDirectory(ExportDirectory);
    }

    public string Root { get; }
    public string SettingsFile => Path.Combine(Root, "settings.json");
    public string HistoryDatabase => Path.Combine(Root, "history.db");
    public string LogDirectory => Path.Combine(Root, "logs");
    public string ExportDirectory => Path.Combine(Root, "exports");
}

/// <summary>Writes a file atomically: temp file + replace, so a crash never leaves a half-written file.</summary>
public static class AtomicFile
{
    public static void WriteAllText(string path, string content)
    {
        var dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);
        var tmp = Path.Combine(dir, "." + Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        File.WriteAllText(tmp, content, new UTF8Encoding(false));
        try
        {
            if (File.Exists(path)) File.Replace(tmp, path, null, ignoreMetadataErrors: true);
            else File.Move(tmp, path);
        }
        catch (IOException)
        {
            File.Copy(tmp, path, overwrite: true);
            File.Delete(tmp);
        }
    }
}

public sealed class JsonSettingsStore(string path, IAppLog log) : ISettingsStore
{
    private static readonly JsonSerializerOptions Options = new(ReportExporter.Json) { WriteIndented = true };

    public string SettingsPath => path;

    public AppSettings Load()
    {
        try
        {
            if (!File.Exists(path)) return FirstRunDefaults();
            var json = File.ReadAllText(path);
            var s = JsonSerializer.Deserialize<AppSettings>(json, Options) ?? FirstRunDefaults();
            s.Normalize();
            return s;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            log.Error("Settings unreadable; keeping a backup and using defaults", ex);
            try { File.Copy(path, path + ".bad", overwrite: true); } catch { }
            return FirstRunDefaults();
        }
    }

    public void Save(AppSettings settings)
    {
        settings.Normalize();
        AtomicFile.WriteAllText(path, JsonSerializer.Serialize(settings, Options));
    }

    private static AppSettings FirstRunDefaults()
    {
        var s = new AppSettings
        {
            Language = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ar" ? AppLanguage.Arabic : AppLanguage.English,
        };
        s.Normalize();
        return s;
    }
}

/// <summary>Size-bounded local text log. Every line passes through the redactor.</summary>
public sealed class FileLog : IAppLog
{
    private const long MaxBytes = 1_000_000;
    private readonly string _file;
    private readonly object _gate = new();

    public FileLog(string directory)
    {
        Directory.CreateDirectory(directory);
        _file = Path.Combine(directory, "networkbeast.log");
    }

    public string FilePath => _file;

    public void Info(string message) => Write("INFO", message, null);
    public void Warn(string message) => Write("WARN", message, null);
    public void Error(string message, Exception? ex = null) => Write("ERROR", message, ex);

    private void Write(string level, string message, Exception? ex)
    {
        try
        {
            var line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} [{level}] {Redactor.ScrubText(message)}";
            if (ex is not null) line += $" | {ex.GetType().Name}: {Redactor.ScrubText(ex.Message)}";
            lock (_gate)
            {
                var fi = new FileInfo(_file);
                if (fi.Exists && fi.Length > MaxBytes)
                {
                    var old = _file + ".1";
                    if (File.Exists(old)) File.Delete(old);
                    File.Move(_file, old);
                }
                File.AppendAllText(_file, line + Environment.NewLine, Encoding.UTF8);
            }
        }
        catch { /* logging must never crash the app */ }
    }
}
