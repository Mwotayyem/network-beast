using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using NetworkBeast.Core.Models;

namespace NetworkBeast.Infrastructure.Windows;

/// <summary>
/// Documented iphlpapi.dll calls (read-only). GetBestInterface performs a local routing-table lookup;
/// it sends no packets. GetIpForwardTable2 reads the routing table.
/// </summary>
internal static class IpHelper
{
    private const ushort AF_UNSPEC = 0;
    private const ushort AF_INET = 2;
    private const ushort AF_INET6 = 23;
    private const int RowSize = 104;      // sizeof(MIB_IPFORWARD_ROW2) on x64/x86
    private const int TableHeader = 8;    // NumEntries + padding to 8-byte alignment

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern int GetBestInterface(uint dwDestAddr, out uint pdwBestIfIndex);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern int GetIpForwardTable2(ushort family, out IntPtr table);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern void FreeMibTable(IntPtr memory);

    /// <summary>Interface index Windows would use to reach a generic global IPv4 destination.</summary>
    public static int? BestIPv4InterfaceIndex()
    {
        try
        {
            // 192.0.2.1 is a TEST-NET documentation address: only used as a route-table lookup key.
            var bytes = IPAddress.Parse("192.0.2.1").GetAddressBytes();
            uint dest = BitConverter.ToUInt32(bytes, 0);
            return GetBestInterface(dest, out var idx) == 0 ? (int)idx : null;
        }
        catch (Exception) { return null; }
    }

    public static IReadOnlyList<DefaultRoute> DefaultRoutes()
    {
        var result = new List<DefaultRoute>();
        IntPtr table = IntPtr.Zero;
        try
        {
            if (GetIpForwardTable2(AF_UNSPEC, out table) != 0 || table == IntPtr.Zero) return result;
            int n = Marshal.ReadInt32(table);
            if (n < 0 || n > 100_000) return result;
            for (int i = 0; i < n; i++)
            {
                IntPtr row = table + TableHeader + i * RowSize;
                byte prefixLen = Marshal.ReadByte(row, 40);
                if (prefixLen != 0) continue; // default routes only
                int ifIndex = Marshal.ReadInt32(row, 8);
                var nextHop = ReadSockaddrInet(row + 44);
                if (nextHop is null) continue;
                int metric = Marshal.ReadInt32(row, 84);
                result.Add(new DefaultRoute(ifIndex, nextHop, metric, 0));
            }
        }
        catch (Exception) { /* routing table unavailable: callers fall back to adapter gateways */ }
        finally
        {
            if (table != IntPtr.Zero) FreeMibTable(table);
        }
        return result;
    }

    private static IPAddress? ReadSockaddrInet(IntPtr p)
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
            uint scope = (uint)Marshal.ReadInt32(p + 24);
            var a = new IPAddress(b);
            return a.IsIPv6LinkLocal && scope != 0 ? new IPAddress(b, scope) : a;
        }
        return null;
    }

    public static bool IsIPv6(IPAddress a) => a.AddressFamily == AddressFamily.InterNetworkV6;
}
