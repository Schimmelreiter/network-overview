using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Xml.Linq;

namespace NetworkOverview.Core.Discovery;

/// <summary>A device found via SSDP/UPnP, with data from its device description.</summary>
public sealed class SsdpDevice
{
    public string IPv4 { get; set; } = "";
    public string Location { get; set; } = "";
    public string Server { get; set; } = "";
    public string FriendlyName { get; set; } = "";
    public string Manufacturer { get; set; } = "";
    public string ModelName { get; set; } = "";
    public string ModelNumber { get; set; } = "";
    public string DeviceType { get; set; } = "";
    public List<string> Usns { get; } = new();
    /// <summary>Pictures the device offers of itself.</summary>
    public List<UpnpIcon> Icons { get; } = new();
    /// <summary>The picture fetched from the device (base64); only for routers.</summary>
    public string Icon { get; set; } = "";
    public bool IsRouter => Rx.IsMatch(DeviceType, @"InternetGatewayDevice|device:fritzbox:");

    /// <summary>Model text for display, e.g. "GS308E" or "WebOS TV 55UK6300".</summary>
    public string Model
    {
        get
        {
            if (ModelName.Length == 0) return ModelNumber;
            if (ModelName.StartsWith("FRITZ!", StringComparison.OrdinalIgnoreCase)) return ModelName;   // number: "7590 - avm"
            if (ModelNumber.Length == 0 || ModelName.Contains(ModelNumber, StringComparison.OrdinalIgnoreCase)) return ModelName;
            return ModelName + " " + ModelNumber;
        }
    }
}

public sealed record UpnpIcon(string MimeType, int Width, int Height, string Url);

/// <summary>SSDP M-SEARCH (UPnP discovery) followed by fetching the device descriptions.</summary>
public static class Ssdp
{
    static readonly IPEndPoint Group = new(IPAddress.Parse("239.255.255.250"), 1900);

    public static List<SsdpDevice> Discover(IPAddress localIp, int durationMs, Action<string>? log = null, CancellationToken ct = default)
    {
        var byIp = new Dictionary<string, SsdpDevice>();
        using (var udp = new UdpClient(new IPEndPoint(localIp, 0)))
        {
            try { udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, localIp.GetAddressBytes()); }
            catch (SocketException ex) { log?.Invoke("SSDP socket option: " + ex.Message); }
            udp.Client.ReceiveTimeout = 100;
            var req = Encoding.ASCII.GetBytes("M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nMAN: \"ssdp:discover\"\r\nMX: 2\r\nST: ssdp:all\r\n\r\n");
            var sw = Stopwatch.StartNew();
            int sent = 0;
            while (sw.ElapsedMilliseconds < durationMs && !ct.IsCancellationRequested)
            {
                if (sent < 2 && sw.ElapsedMilliseconds >= sent * 800)
                {
                    try { udp.Send(req, req.Length, Group); } catch (SocketException ex) { log?.Invoke("SSDP send: " + ex.Message); }
                    sent++;
                }
                try
                {
                    var ep = new IPEndPoint(IPAddress.Any, 0);
                    var data = udp.Receive(ref ep);
                    var headers = ParseHeaders(Encoding.UTF8.GetString(data));
                    string ip = ep.Address.ToString();
                    if (!headers.TryGetValue("LOCATION", out var loc)) continue;
                    if (!byIp.TryGetValue(ip, out var d)) byIp[ip] = d = new SsdpDevice { IPv4 = ip };
                    // prefer the root device description
                    if (d.Location.Length == 0 || (headers.TryGetValue("ST", out var st) && st.Contains("rootdevice", StringComparison.OrdinalIgnoreCase)))
                        d.Location = loc;
                    if (headers.TryGetValue("SERVER", out var server)) d.Server = server;
                    if (headers.TryGetValue("USN", out var usn) && !d.Usns.Contains(usn)) d.Usns.Add(usn);
                }
                catch (SocketException) { }
            }
        }

        // fetch device descriptions (only from the responding host itself)
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(3) };
        var tasks = byIp.Values.Select(async d =>
        {
            try
            {
                if (!Uri.TryCreate(d.Location, UriKind.Absolute, out var uri) || uri.Host != d.IPv4 || uri.Scheme != Uri.UriSchemeHttp) return;
                var xml = await http.GetStringAsync(uri, ct);
                ParseDescription(xml, d);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Xml.XmlException) { }
        }).ToArray();
        try { Task.WaitAll(tasks, 5000); } catch (AggregateException) { }
        var list = byIp.Values.ToList();
        log?.Invoke($"SSDP: {list.Count} devices");
        return list;
    }

    /// <summary>MAC vendor of the FRITZ! products.</summary>
    public static bool IsFritzVendor(string vendor) => Rx.IsMatch(vendor, @"^(AVM\b|FRITZ!)");

    const int MaxDescription = 512 * 1024, MaxIcon = 256 * 1024;

    static HttpClient Http(int maxBytes, int timeoutMs) =>
        new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromMilliseconds(timeoutMs), MaxResponseContentBufferSize = maxBytes };

    /// <summary>
    /// Completes the devices found: a FRITZ!Box answers the general search only if "transmit status information
    /// over UPnP" is enabled, but hands out its description when asked directly. Routers are also asked for the
    /// picture they offer of themselves.
    /// </summary>
    public static void CompleteRouters(List<SsdpDevice> found, IEnumerable<string> fritzIps, Action<string>? log = null, CancellationToken ct = default, int port = 49000, int timeoutMs = 3000)
    {
        using var http = Http(MaxDescription, timeoutMs);
        using var pictures = Http(MaxIcon, timeoutMs);
        async Task<SsdpDevice?> Ask(string ip)
        {
            foreach (var file in new[] { "tr64desc.xml", "fboxdesc.xml" })
            {
                try
                {
                    var d = new SsdpDevice { IPv4 = ip, Location = $"http://{ip}:{port}/{file}" };
                    ParseDescription(await http.GetStringAsync(d.Location, ct), d);
                    if (d.IsRouter) return d;
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Xml.XmlException) { }
            }
            return null;
        }
        async Task Picture(SsdpDevice d)
        {
            var url = BestIcon(d);
            if (url == null) return;
            try
            {
                var data = await pictures.GetByteArrayAsync(url, ct);
                if (IsPicture(data)) d.Icon = Convert.ToBase64String(data);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { }
            log?.Invoke($"UPnP: {d.IPv4} '{d.FriendlyName}' picture {url} {(d.Icon.Length > 0 ? "loaded" : "not usable")}");
        }
        var direct = fritzIps.Distinct().Where(ip => !found.Any(d => d.IPv4 == ip && d.IsRouter)).Select(Ask).ToArray();
        foreach (var d in Task.WhenAll(direct).GetAwaiter().GetResult())
        {
            if (d == null) continue;
            found.RemoveAll(x => x.IPv4 == d.IPv4);
            found.Add(d);
        }
        Task.WhenAll(found.Where(d => d.IsRouter).Select(Picture)).GetAwaiter().GetResult();
    }

    /// <summary>The picture closest to what the map needs (drawn at about 50 units, up to 3x zoom), PNG before JPEG;
    /// only from the device itself.</summary>
    public static Uri? BestIcon(SsdpDevice d)
    {
        if (!Uri.TryCreate(d.Location, UriKind.Absolute, out var location)) return null;
        foreach (var i in d.Icons.Where(i => i.MimeType is "image/png" or "image/jpeg" or "image/jpg")
                                 .OrderBy(i => i.Width >= 96 ? 0 : 1).ThenBy(i => Math.Abs(i.Width - 120)).ThenBy(i => i.MimeType == "image/png" ? 0 : 1))
            if (Uri.TryCreate(location, i.Url, out var u) && u.Scheme == Uri.UriSchemeHttp && u.Host == d.IPv4) return u;
        return null;
    }

    /// <summary>PNG or JPEG by its first bytes.</summary>
    public static bool IsPicture(byte[] b) =>
        b.Length > 8 && (b[0] == 0x89 && b[1] == 'P' && b[2] == 'N' && b[3] == 'G' || b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF);

    public static Dictionary<string, string> ParseHeaders(string response)
    {
        var h = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in response.Split('\n').Skip(1))
        {
            int i = line.IndexOf(':');
            if (i > 0) h[line[..i].Trim()] = line[(i + 1)..].Trim();
        }
        return h;
    }

    public static void ParseDescription(string xml, SsdpDevice d)
    {
        var doc = XDocument.Parse(xml);
        var dev = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "device");
        if (dev == null) return;
        string V(string name) => dev.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value.Trim() ?? "";
        d.FriendlyName = V("friendlyName");
        d.Manufacturer = V("manufacturer");
        d.ModelName = V("modelName");
        d.ModelNumber = V("modelNumber");
        d.DeviceType = V("deviceType");
        d.Icons.Clear();
        foreach (var i in dev.Elements().Where(e => e.Name.LocalName == "iconList").Elements())
        {
            string I(string name) => i.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value.Trim() ?? "";
            int.TryParse(I("width"), out int w);
            int.TryParse(I("height"), out int h);
            if (I("url").Length > 0) d.Icons.Add(new UpnpIcon(I("mimetype").ToLowerInvariant(), w, h, I("url")));
        }
    }
}
