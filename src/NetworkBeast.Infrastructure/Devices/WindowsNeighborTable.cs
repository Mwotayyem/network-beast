using System.Net;
using System.Runtime.InteropServices;
using NetworkBeast.Core.Abstractions;
using NetworkBeast.Core.Devices;

namespace NetworkBeast.Infrastructure.Devices;

/// <summary>
/// Reads the Windows neighbor cache (IPv4 ARP + IPv6 NDP) via documented iphlpapi GetIpNetTable2.
/// Purely local and read-only: no packets are sent. Entries are evidence of recent contact, not of a live connection.
/// </summary>
public sealed class WindowsNeighborTable(IAppLog log) : INeighborTable
{
    private const ushort AF_UNSPEC = 0, AF_INET = 2, AF_INET6 = 23;
    private const int RowSize = 88;     // sizeof(MIB_IPNET_ROW2)
    private const int TableHeader = 8;  // NumEntries + padding to 8-byte alignment

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern int GetIpNetTable2(ushort family, out IntPtr table);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern void FreeMibTable(IntPtr memory);

    public IReadOnlyList<NeighborEntry> Read()
    {
        var list = new List<NeighborEntry>();
        IntPtr table = IntPtr.Zero;
        try
        {
            int rc = GetIpNetTable2(AF_UNSPEC, out table);
            if (rc != 0 || table == IntPtr.Zero) { log.Warn($"GetIpNetTable2 returned {rc}"); return list; }
            int n = Marshal.ReadInt32(table);
            if (n is < 0 or > 65_536) return list;
            for (int i = 0; i < n; i++)
            {
                IntPtr row = table + TableHeader + i * RowSize;
                var addr = ReadSockaddr(row);
                if (addr is null) continue;
                int ifIndex = Marshal.ReadInt32(row, 28);
                int macLen = Marshal.ReadInt32(row, 72);
                string? mac = null;
                if (macLen == 6)
                {
                    var b = new byte[6];
                    Marshal.Copy(row + 40, b, 0, 6);
                    mac = Convert.ToHexString(b);
                }
                int state = Marshal.ReadInt32(row, 76);
                byte flags = Marshal.ReadByte(row, 80);
                list.Add(new NeighborEntry(addr, mac, ifIndex, state is >= 0 and <= 6 ? (NeighborState)state : NeighborState.Unknown, (flags & 0x01) != 0));
            }
        }
        catch (Exception ex) { log.Error("Reading neighbor table failed", ex); }
        finally
        {
            if (table != IntPtr.Zero) FreeMibTable(table);
        }
        return list;
    }

    private static IPAddress? ReadSockaddr(IntPtr p)
    {
        ushort family = (ushort)Marshal.ReadInt16(p);
        if (family == AF_INET)
        {
            var b = new byte[4];
            Marshal.Copy(p + 4, b, 0, 4);
            return new IPAddress(b);
        }
        if (family == AF_INET6)
        {
            var b = new byte[16];
            Marshal.Copy(p + 8, b, 0, 16);
            return new IPAddress(b);
        }
        return null;
    }
}
