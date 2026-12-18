using System.Runtime.InteropServices;
using System.Text;
using NetworkBeast.Core.Abstractions;
using NetworkBeast.Core.Wireless;

namespace NetworkBeast.Infrastructure.Wireless;

/// <summary>
/// Read-only Wi-Fi survey through the Native Wifi API (wlanapi.dll): WlanScan, then WlanGetNetworkBssList.
/// It never switches the radio on, connects, or changes a profile. A radio that is off and Windows location
/// privacy (which gates scan results on recent Windows 11 builds) are reported as states for the user to decide.
/// </summary>
public sealed class WlanApiScanner(IClock clock, IAppLog log) : IWifiScanner
{
    private const int ClientVersion = 2;
    private const int ErrorSuccess = 0;
    private const int ErrorAccessDenied = 5;
    private const int ErrorInvalidState = 5023;
    private const int ErrorNdisDot11PowerStateInvalid = unchecked((int)0x80342002);
    private const int OpcodeRadioState = 4;
    private const int Dot11RadioOff = 2;
    private const int InterfaceInfoSize = 532;   // GUID(16) + WCHAR[256](512) + WLAN_INTERFACE_STATE(4)
    public const int BssEntrySize = 360;

    [DllImport("wlanapi.dll")] private static extern int WlanOpenHandle(int clientVersion, IntPtr reserved, out int negotiated, out IntPtr handle);
    [DllImport("wlanapi.dll")] private static extern int WlanCloseHandle(IntPtr handle, IntPtr reserved);
    [DllImport("wlanapi.dll")] private static extern int WlanEnumInterfaces(IntPtr handle, IntPtr reserved, out IntPtr list);
    [DllImport("wlanapi.dll")] private static extern int WlanScan(IntPtr handle, ref Guid iface, IntPtr ssid, IntPtr ie, IntPtr reserved);
    [DllImport("wlanapi.dll")] private static extern int WlanGetNetworkBssList(IntPtr handle, ref Guid iface, IntPtr ssid, int bssType, [MarshalAs(UnmanagedType.Bool)] bool securityEnabled, IntPtr reserved, out IntPtr list);
    [DllImport("wlanapi.dll")] private static extern int WlanQueryInterface(IntPtr handle, ref Guid iface, int opcode, IntPtr reserved, out int size, out IntPtr data, out int valueType);
    [DllImport("wlanapi.dll")] private static extern void WlanFreeMemory(IntPtr memory);

    public async Task<WifiScanResult> ScanAsync(CancellationToken ct)
    {
        var now = clock.Now;
        IntPtr h;
        try
        {
            if (WlanOpenHandle(ClientVersion, IntPtr.Zero, out _, out h) != ErrorSuccess) return new(WifiScanState.NoAdapter, [], now);
        }
        catch (DllNotFoundException) { return new(WifiScanState.NoAdapter, [], now); } // WLAN AutoConfig not present (e.g. Server SKU)
        try
        {
            if (FirstInterface(h) is not (Guid id, string name)) return new(WifiScanState.NoAdapter, [], now);
            if (RadioOff(h, id)) return new(WifiScanState.RadioOff, [], now, name);

            int scan = WlanScan(h, ref id, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (scan is ErrorInvalidState or ErrorNdisDot11PowerStateInvalid) return new(WifiScanState.RadioOff, [], now, name);
            if (scan == ErrorAccessDenied) return new(WifiScanState.LocationDenied, [], now, name);
            // Drivers finish a scan within ~4 s; results are read once instead of polling the radio.
            await Task.Delay(TimeSpan.FromSeconds(4), ct).ConfigureAwait(false);

            int rc = WlanGetNetworkBssList(h, ref id, IntPtr.Zero, 3 /* dot11_BSS_type_any */, false, IntPtr.Zero, out var list);
            if (rc == ErrorAccessDenied) return new(WifiScanState.LocationDenied, [], clock.Now, name);
            if (rc is ErrorInvalidState or ErrorNdisDot11PowerStateInvalid) return new(WifiScanState.RadioOff, [], clock.Now, name);
            if (rc != ErrorSuccess) { log.Warn($"WlanGetNetworkBssList failed: {rc}"); return new(WifiScanState.Failed, [], clock.Now, name); }
            try { return new(WifiScanState.Ok, ParseBssList(list), clock.Now, name); }
            finally { WlanFreeMemory(list); }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { log.Warn("Wi-Fi scan failed: " + ex.GetType().Name); return new(WifiScanState.Failed, [], clock.Now); }
        finally { WlanCloseHandle(h, IntPtr.Zero); }
    }

    private static (Guid, string)? FirstInterface(IntPtr h)
    {
        if (WlanEnumInterfaces(h, IntPtr.Zero, out var list) != ErrorSuccess) return null;
        try
        {
            int count = Marshal.ReadInt32(list);
            if (count < 1) return null;
            var item = list + 8;
            var guid = Marshal.PtrToStructure<Guid>(item);
            var name = Marshal.PtrToStringUni(item + 16, 256).TrimEnd('\0');
            return (guid, name);
        }
        finally { WlanFreeMemory(list); }
    }

    private static bool RadioOff(IntPtr h, Guid id)
    {
        if (WlanQueryInterface(h, ref id, OpcodeRadioState, IntPtr.Zero, out _, out var data, out _) != ErrorSuccess) return false;
        try
        {
            int phys = Marshal.ReadInt32(data);
            if (phys < 1) return false;
            // WLAN_PHY_RADIO_STATE { dwPhyIndex; dot11SoftwareRadioState; dot11HardwareRadioState } × phys
            for (int i = 0; i < Math.Min(phys, 64); i++)
            {
                int sw = Marshal.ReadInt32(data, 4 + i * 12 + 4);
                int hw = Marshal.ReadInt32(data, 4 + i * 12 + 8);
                if (sw != Dot11RadioOff && hw != Dot11RadioOff) return false;
            }
            return true;
        }
        finally { WlanFreeMemory(data); }
    }

    /// <summary>WLAN_BSS_LIST { dwTotalSize; dwNumberOfItems; WLAN_BSS_ENTRY[] } with 360-byte entries.</summary>
    public static List<WifiBss> ParseBssList(IntPtr list)
    {
        int count = Marshal.ReadInt32(list, 4);
        var result = new List<WifiBss>(count);
        for (int i = 0; i < count; i++)
        {
            var e = list + 8 + i * BssEntrySize;
            result.Add(ParseEntry(e));
        }
        return result;
    }

    /// <summary>
    /// WLAN_BSS_ENTRY offsets: SSID length 0, SSID bytes 4 (32), BSSID 40 (6), RSSI 56, centre frequency kHz 92.
    /// </summary>
    public static WifiBss ParseEntry(IntPtr e)
    {
        int len = Math.Clamp(Marshal.ReadInt32(e), 0, 32);
        var ssidBytes = new byte[len];
        Marshal.Copy(e + 4, ssidBytes, 0, len);
        var mac = new byte[6];
        Marshal.Copy(e + 40, mac, 0, 6);
        int rssi = Marshal.ReadInt32(e, 56);
        int khz = Marshal.ReadInt32(e, 92);
        string ssid = ssidBytes.All(b => b == 0) ? "" : Encoding.UTF8.GetString(ssidBytes);
        return new WifiBss(ssid, string.Join(":", mac.Select(b => b.ToString("X2"))), khz / 1000, rssi);
    }
}
