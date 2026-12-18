using System.Globalization;
using NetworkBeast.Core.Models;

namespace NetworkBeast.Core.Localization;

/// <summary>
/// In-process bilingual string table (English / Arabic). Switching language raises
/// <see cref="LanguageChanged"/> so the UI updates in place without restart.
/// Numbers are always formatted with invariant (Western) digits; IPs and hostnames are never translated.
/// </summary>
public static class Localizer
{
    private static AppLanguage _language = AppLanguage.English;

    public static AppLanguage Language => _language;
    public static bool IsRightToLeft => _language == AppLanguage.Arabic;
    public static CultureInfo Culture => _language == AppLanguage.Arabic ? CultureInfo.GetCultureInfo("ar") : CultureInfo.GetCultureInfo("en");

    public static event Action? LanguageChanged;

    public static void SetLanguage(AppLanguage language)
    {
        if (_language == language) return;
        _language = language;
        LanguageChanged?.Invoke();
    }

    public static IReadOnlyCollection<string> Keys => Catalog.Entries.Keys;

    public static bool Has(string key) => Catalog.Entries.ContainsKey(key);

    public static string Get(string key) => Get(key, _language);

    public static string Get(string key, AppLanguage language)
    {
        if (Catalog.Entries.TryGetValue(key, out var v)) return language == AppLanguage.Arabic ? v.Ar : v.En;
        return key;
    }

    public static string Format(string key, params string[] args) => FormatIn(_language, key, args);

    public static string FormatIn(AppLanguage language, string key, params string[] args)
    {
        var template = Get(key, language);
        if (args is null || args.Length == 0) return template;
        if (language == AppLanguage.Arabic) args = args.Select(Ltr).ToArray();
        try { return string.Format(CultureInfo.InvariantCulture, template, args.Cast<object>().ToArray()); }
        catch (FormatException) { return template + " (" + string.Join(", ", args) + ")"; }
    }

    /// <summary>LEFT-TO-RIGHT MARK. WPF ignores LRE/PDF embeddings but honours this strong character.</summary>
    internal const char Lrm = '‎';

    /// <summary>No-break space between a value and its unit so "1 Gbps" never wraps apart.</summary>
    public const string Nbsp = " ";

    /// <summary>
    /// In Arabic, brackets a run with no Arabic letters (IP, host, "12 ms", a date) with LRM marks so the
    /// bidi algorithm keeps its internal order (digits after an LRM resolve to LTR, rule W7).
    /// No-op in English and for text that already contains Arabic.
    /// </summary>
    public static string Ltr(string? s)
    {
        if (string.IsNullOrEmpty(s) || _language != AppLanguage.Arabic) return s ?? "";
        if (s[0] == Lrm || s.Any(IsArabicLetter)) return s;
        return Lrm + s + Lrm;
    }

    internal static bool IsArabicLetter(char c) => c is >= '؀' and <= 'ۿ' or >= 'ݐ' and <= 'ݿ' or >= 'ﭐ' and <= '﷿' or >= 'ﹰ' and <= '﻿';

    public static string Number(double? v, string format = "0.#") => v is double d ? d.ToString(format, CultureInfo.InvariantCulture) : "—";

    public static string Ms(double? v)
    {
        if (v is not double d) return "—";
        if (d < 1) return "<1" + Nbsp + "ms";
        return d.ToString(d < 10 ? "0.#" : "0", CultureInfo.InvariantCulture) + Nbsp + "ms";
    }

    public static string Bitrate(double? bps)
    {
        if (bps is not double b || double.IsNaN(b)) return "—";
        if (b >= 1_000_000_000) return (b / 1_000_000_000).ToString("0.00", CultureInfo.InvariantCulture) + Nbsp + "Gbps";
        if (b >= 1_000_000) return (b / 1_000_000).ToString(b >= 100_000_000 ? "0" : "0.0", CultureInfo.InvariantCulture) + Nbsp + "Mbps";
        if (b >= 1_000) return (b / 1_000).ToString("0", CultureInfo.InvariantCulture) + Nbsp + "Kbps";
        return b.ToString("0", CultureInfo.InvariantCulture) + Nbsp + "bps";
    }

    public static string Bytes(long bytes)
    {
        double b = bytes;
        string[] u = ["B", "KB", "MB", "GB", "TB"];
        int i = 0;
        while (b >= 1024 && i < u.Length - 1) { b /= 1024; i++; }
        return b.ToString(i == 0 ? "0" : "0.0", CultureInfo.InvariantCulture) + Nbsp + u[i];
    }

    public static string Time(DateTimeOffset? t) => t is DateTimeOffset v ? Ltr(v.LocalDateTime.ToString("HH:mm:ss", CultureInfo.InvariantCulture)) : "—";

    public static string DateTime(DateTimeOffset? t) => t is DateTimeOffset v ? Ltr(v.LocalDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)) : "—";

    public static string Duration(TimeSpan d)
    {
        if (d.TotalHours >= 1) return $"{(int)d.TotalHours}h {d.Minutes:00}m";
        if (d.TotalMinutes >= 1) return $"{(int)d.TotalMinutes}m {d.Seconds:00}s";
        return $"{d.Seconds}s";
    }

    public static string Enum<T>(T value) where T : struct, System.Enum => Get($"{typeof(T).Name}.{value}");
}
