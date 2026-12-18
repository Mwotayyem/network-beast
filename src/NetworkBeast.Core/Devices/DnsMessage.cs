using System.Net;
using System.Text;

namespace NetworkBeast.Core.Devices;

public enum DnsRecordType : ushort
{
    A = 1,
    Ptr = 12,
    Txt = 16,
    Aaaa = 28,
    Srv = 33,
    Any = 255,
}

public sealed record DnsRecord(string Name, DnsRecordType Type, string? Target = null, IPAddress? Address = null, IReadOnlyList<string>? Texts = null);

/// <summary>Minimal DNS message codec for mDNS / DNS-SD (RFC 6762/6763): queries out, PTR/SRV/TXT/A/AAAA in.</summary>
public static class DnsMessage
{
    public const int MaxNameJumps = 32;

    /// <summary>Builds a standard query with the unicast-response bit set on each question.</summary>
    public static byte[] BuildQuery(IEnumerable<string> names, DnsRecordType type = DnsRecordType.Ptr)
    {
        var ms = new MemoryStream();
        var list = names.ToList();
        void U16(int v) { ms.WriteByte((byte)(v >> 8)); ms.WriteByte((byte)v); }
        U16(0); U16(0); U16(list.Count); U16(0); U16(0); U16(0);
        foreach (var n in list)
        {
            foreach (var label in n.TrimEnd('.').Split('.'))
            {
                var b = Encoding.UTF8.GetBytes(label);
                if (b.Length is 0 or > 63) throw new ArgumentException("bad label", nameof(names));
                ms.WriteByte((byte)b.Length);
                ms.Write(b);
            }
            ms.WriteByte(0);
            U16((int)type);
            U16(0x8001); // QU bit + class IN
        }
        return ms.ToArray();
    }

    /// <summary>Parses answers + additional records. Malformed packets yield what could be read safely.</summary>
    public static IReadOnlyList<DnsRecord> Parse(ReadOnlySpan<byte> p)
    {
        var records = new List<DnsRecord>();
        if (p.Length < 12) return records;
        int qd = U16(p, 4), an = U16(p, 6), ns = U16(p, 8), ar = U16(p, 10);
        int pos = 12;
        try
        {
            for (int i = 0; i < qd; i++) { ReadName(p, ref pos); pos += 4; }
            int total = an + ns + ar;
            for (int i = 0; i < total && pos + 10 <= p.Length; i++)
            {
                string name = ReadName(p, ref pos);
                if (pos + 10 > p.Length) break;
                var type = (DnsRecordType)U16(p, pos);
                int rdLen = U16(p, pos + 8);
                pos += 10;
                if (pos + rdLen > p.Length) break;
                int rd = pos;
                switch (type)
                {
                    case DnsRecordType.A when rdLen == 4:
                        records.Add(new DnsRecord(name, type, Address: new IPAddress(p.Slice(rd, 4))));
                        break;
                    case DnsRecordType.Aaaa when rdLen == 16:
                        records.Add(new DnsRecord(name, type, Address: new IPAddress(p.Slice(rd, 16))));
                        break;
                    case DnsRecordType.Ptr:
                        { int q = rd; records.Add(new DnsRecord(name, type, Target: ReadName(p, ref q))); }
                        break;
                    case DnsRecordType.Srv when rdLen >= 7:
                        { int q = rd + 6; records.Add(new DnsRecord(name, type, Target: ReadName(p, ref q))); }
                        break;
                    case DnsRecordType.Txt:
                        {
                            var texts = new List<string>();
                            int q = rd;
                            while (q < rd + rdLen)
                            {
                                int len = p[q++];
                                if (q + len > rd + rdLen) break;
                                texts.Add(Encoding.UTF8.GetString(p.Slice(q, len)));
                                q += len;
                            }
                            records.Add(new DnsRecord(name, type, Texts: texts));
                            break;
                        }
                }
                pos += rdLen;
            }
        }
        catch (IndexOutOfRangeException) { /* truncated packet */ }
        catch (ArgumentOutOfRangeException) { }
        return records;
    }

    private static int U16(ReadOnlySpan<byte> p, int at) => p[at] << 8 | p[at + 1];

    public static string ReadName(ReadOnlySpan<byte> p, ref int pos)
    {
        var sb = new StringBuilder();
        int cursor = pos;
        bool jumped = false;
        int jumps = 0;
        while (true)
        {
            int len = p[cursor];
            if (len == 0) { cursor++; break; }
            if ((len & 0xC0) == 0xC0)
            {
                int target = ((len & 0x3F) << 8) | p[cursor + 1];
                if (!jumped) pos = cursor + 2;
                jumped = true;
                if (++jumps > MaxNameJumps || target >= p.Length) throw new IndexOutOfRangeException();
                cursor = target;
                continue;
            }
            cursor++;
            if (sb.Length > 0) sb.Append('.');
            sb.Append(Encoding.UTF8.GetString(p.Slice(cursor, len)));
            cursor += len;
            if (sb.Length > 512) throw new IndexOutOfRangeException();
        }
        if (!jumped) pos = cursor;
        return sb.ToString();
    }

    /// <summary>"Living Room._googlecast._tcp.local" → "Living Room". Escaped "\032" → space.</summary>
    public static string InstanceLabel(string instanceName)
    {
        int i = instanceName.IndexOf("._", StringComparison.Ordinal);
        var s = i > 0 ? instanceName[..i] : instanceName;
        return System.Text.RegularExpressions.Regex.Replace(s, @"\\(\d{3})", m => ((char)int.Parse(m.Groups[1].Value)).ToString()).Trim();
    }

    /// <summary>"Living Room._googlecast._tcp.local" → "_googlecast._tcp".</summary>
    public static string? ServiceOf(string instanceName)
    {
        int i = instanceName.IndexOf("._", StringComparison.Ordinal);
        if (i < 0) return null;
        var rest = instanceName[(i + 1)..];
        return rest.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ? rest[..^6] : rest;
    }
}
