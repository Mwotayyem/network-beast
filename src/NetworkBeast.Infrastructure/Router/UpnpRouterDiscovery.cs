using System.Net;
using System.Net.Sockets;
using System.Text;
using NetworkBeast.Core.Abstractions;
using NetworkBeast.Core.Models;

namespace NetworkBeast.Infrastructure.Router;

/// <summary>
/// Opt-in, read-only UPnP/SSDP discovery restricted to the gateway address. Reads only the public
/// device-description XML (friendly name, manufacturer, model). No login, no admin pages, no control
/// actions, no serial number or UDN collected.
/// </summary>
public sealed class UpnpRouterDiscovery(IClock clock, IAppLog log) : IRouterDiscovery
{
    private static readonly IPEndPoint SsdpV4 = new(IPAddress.Parse("239.255.255.250"), 1900);

    public async Task<UpnpDeviceDescription?> QueryUpnpAsync(IPAddress gateway, CancellationToken ct)
    {
        if (gateway.AddressFamily != AddressFamily.InterNetwork) return null;
        var location = await DiscoverLocationAsync(gateway, ct).ConfigureAwait(false);
        if (location is null) return null;
        return await FetchDescriptionAsync(location, gateway, ct).ConfigureAwait(false);
    }

    private async Task<Uri?> DiscoverLocationAsync(IPAddress gateway, CancellationToken ct)
    {
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        udp.Client.Bind(new IPEndPoint(IPAddress.Any, 0));
        string[] searchTargets = ["urn:schemas-upnp-org:device:InternetGatewayDevice:1", "upnp:rootdevice"];
        foreach (var st in searchTargets)
        {
            var msg = $"M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nMAN: \"ssdp:discover\"\r\nMX: 2\r\nST: {st}\r\n\r\n";
            var bytes = Encoding.ASCII.GetBytes(msg);
            await udp.SendAsync(bytes, bytes.Length, SsdpV4).ConfigureAwait(false);
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            while (true)
            {
                var res = await udp.ReceiveAsync(cts.Token).ConfigureAwait(false);
                if (!res.RemoteEndPoint.Address.Equals(gateway)) continue; // only the gateway may answer
                var text = Encoding.ASCII.GetString(res.Buffer, 0, Math.Min(res.Buffer.Length, 4096));
                foreach (var line in text.Split("\r\n"))
                {
                    if (!line.StartsWith("LOCATION:", StringComparison.OrdinalIgnoreCase)) continue;
                    var value = line[9..].Trim();
                    if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttp
                        && IPAddress.TryParse(uri.Host, out var host) && host.Equals(gateway))
                        return uri;
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
    }

    private async Task<UpnpDeviceDescription?> FetchDescriptionAsync(Uri location, IPAddress gateway, CancellationToken ct)
    {
        var f = await Devices.UpnpDescriptionReader.FetchAsync(location, gateway, TimeSpan.FromSeconds(4), ct).ConfigureAwait(false);
        if (f is null || (f.FriendlyName is null && f.Manufacturer is null && f.ModelName is null)) { log.Info("UPnP description unavailable or empty"); return null; }
        return new UpnpDeviceDescription(f.FriendlyName, f.Manufacturer, f.ModelName, f.ModelNumber, f.ModelDescription, gateway.ToString(), clock.Now);
    }
}