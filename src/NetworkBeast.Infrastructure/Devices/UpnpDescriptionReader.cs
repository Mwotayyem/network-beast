using System.Net;
using System.Xml;

namespace NetworkBeast.Infrastructure.Devices;

public sealed record UpnpDescriptionFields(string? FriendlyName, string? Manufacturer, string? ModelName, string? ModelNumber, string? ModelDescription, string? DeviceType);

/// <summary>
/// Reads a UPnP root-device description (public XML a device advertises on the LAN). Bounded size/time,
/// DTDs prohibited, no redirects, only from the same host that advertised it. Serial numbers/UDNs are ignored.
/// </summary>
public static class UpnpDescriptionReader
{
    public const int MaxBytes = 64 * 1024;

    public static async Task<UpnpDescriptionFields?> FetchAsync(Uri location, IPAddress expectedHost, TimeSpan timeout, CancellationToken ct)
    {
        if (location.Scheme != Uri.UriSchemeHttp || !IPAddress.TryParse(location.Host, out var host) || !host.Equals(expectedHost)) return null;
        using var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false };
        using var http = new HttpClient(handler) { Timeout = timeout };
        using var resp = await http.GetAsync(location, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return null;
        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            buffer.Write(chunk, 0, read);
            if (buffer.Length > MaxBytes) return null;
        }
        buffer.Position = 0;
        return Parse(buffer);
    }

    public static UpnpDescriptionFields? Parse(Stream xml)
    {
        string? friendly = null, manufacturer = null, model = null, number = null, description = null, deviceType = null;
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreComments = true, MaxCharactersInDocument = MaxBytes };
        try
        {
            using var xr = XmlReader.Create(xml, settings);
            int deviceDepth = -1;
            xr.Read();
            while (!xr.EOF)
            {
                if (xr.NodeType == XmlNodeType.Element)
                {
                    if (xr.LocalName == "device" && deviceDepth < 0) { deviceDepth = xr.Depth; xr.Read(); continue; }
                    if (deviceDepth >= 0 && xr.Depth == deviceDepth + 1 && !xr.IsEmptyElement) // root device fields only
                    {
                        string name = xr.LocalName;
                        if (name is "friendlyName" or "manufacturer" or "modelName" or "modelNumber" or "modelDescription" or "deviceType")
                        {
                            var v = Clean(xr.ReadElementContentAsString()); // advances the reader
                            switch (name)
                            {
                                case "friendlyName": friendly ??= v; break;
                                case "manufacturer": manufacturer ??= v; break;
                                case "modelName": model ??= v; break;
                                case "modelNumber": number ??= v; break;
                                case "modelDescription": description ??= v; break;
                                case "deviceType": deviceType ??= v; break;
                            }
                            continue;
                        }
                    }
                }
                xr.Read();
            }
        }
        catch (XmlException) { return null; }
        if (friendly is null && manufacturer is null && model is null && deviceType is null) return null;
        return new UpnpDescriptionFields(friendly, manufacturer, model, number, description, deviceType);
    }

    private static string? Clean(string s)
    {
        s = s.Trim();
        if (s.Length == 0) return null;
        return s.Length > 120 ? s[..120] : s;
    }
}
