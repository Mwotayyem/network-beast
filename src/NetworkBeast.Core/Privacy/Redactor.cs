using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace NetworkBeast.Core.Privacy;

/// <summary>Masks identifiers (MAC, public IP) for display, logs and exports.</summary>
public static partial class Redactor
{
    [GeneratedRegex(@"\b([0-9A-Fa-f]{2})[:-]([0-9A-Fa-f]{2})[:-]([0-9A-Fa-f]{2})[:-][0-9A-Fa-f]{2}[:-][0-9A-Fa-f]{2}[:-][0-9A-Fa-f]{2}\b")]
    private static partial Regex MacRegex();

    [GeneratedRegex(@"(?i)(password|passwd|pwd|secret|token|apikey|api_key|pppoe)\s*[=:]\s*\S+")]
    private static partial Regex SecretRegex();

    public static string MaskMac(string? mac)
    {
        if (string.IsNullOrWhiteSpace(mac)) return "—";
        var hex = new string(mac.Where(Uri.IsHexDigit).ToArray());
        if (hex.Length < 6) return "••";
        return $"{hex[..2]}-{hex[2..4]}-{hex[4..6]}-••-••-••".ToUpperInvariant();
    }

    public static string FormatMac(string? mac)
    {
        if (string.IsNullOrWhiteSpace(mac)) return "—";
        var hex = new string(mac.Where(Uri.IsHexDigit).ToArray());
        if (hex.Length != 12) return mac;
        return string.Join("-", Enumerable.Range(0, 6).Select(i => hex.Substring(i * 2, 2))).ToUpperInvariant();
    }

    /// <summary>True for private, loopback, link-local, CGNAT, ULA and documentation addresses.</summary>
    public static bool IsNonPublic(IPAddress a)
    {
        if (IPAddress.IsLoopback(a)) return true;
        if (a.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (a.IsIPv6LinkLocal || a.IsIPv6SiteLocal || a.IsIPv6UniqueLocal) return true;
            if (a.IsIPv4MappedToIPv6) return IsNonPublic(a.MapToIPv4());
            return false;
        }
        var b = a.GetAddressBytes();
        return b[0] == 10
            || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
            || (b[0] == 192 && b[1] == 168)
            || (b[0] == 169 && b[1] == 254)
            || (b[0] == 100 && b[1] >= 64 && b[1] <= 127)
            || b[0] == 127;
    }

    /// <summary>Masks the host part of addresses that look like the user's own public/global address.</summary>
    public static string MaskOwnAddress(IPAddress a)
    {
        if (IsNonPublic(a)) return a.ToString();
        if (a.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = a.GetAddressBytes();
            return $"{b[0]}.{b[1]}.•.•";
        }
        var s = a.ToString();
        var parts = s.Split(':');
        return parts.Length > 2 ? $"{parts[0]}:{parts[1]}:•••" : "•••";
    }

    /// <summary>Removes MACs and anything resembling a credential assignment from free text (logs).</summary>
    public static string ScrubText(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        text = MacRegex().Replace(text, m => $"{m.Groups[1].Value}-{m.Groups[2].Value}-{m.Groups[3].Value}-••-••-••");
        text = SecretRegex().Replace(text, m => m.Groups[1].Value + "=[redacted]");
        return text;
    }
}
