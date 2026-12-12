using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Xml.Linq;

namespace ReelPrep.Core;

/// <summary>A computer or NAS that announced file sharing on the local network.</summary>
/// <param name="Name">The name to use in \\name\share paths.</param>
/// <param name="Address">Its IPv4 address, when known.</param>
/// <param name="Source">"WS-Discovery" or "Bonjour".</param>
public sealed record NetworkDevice(string Name, IPAddress? Address, string Source);

/// <summary>
/// Finds computers and NAS boxes on the local network, like Explorer's Network view: a WS-Discovery probe (what
/// Windows and Synology/Samba "wsdd" answer) and a Bonjour (mDNS) query for SMB file sharing. Only asks and
/// listens; nothing is sent to any device beyond the standard discovery messages.
/// </summary>
public static class NetworkDiscovery
{
    private static readonly IPEndPoint WsdGroup = new(IPAddress.Parse("239.255.255.250"), 3702);
    private static readonly IPEndPoint MdnsGroup = new(IPAddress.Parse("224.0.0.251"), 5353);
    private const string SmbService = "_smb._tcp.local";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(3) };

    /// <summary>
    /// Asks the network and reports each device once (by name and address) as it answers. Listens for
    /// <paramref name="listen"/>, then waits up to a few seconds more for the names of WS-Discovery devices.
    /// This computer itself is left out. <paramref name="found"/> is called from background threads.
    /// </summary>
    public static async Task DiscoverAsync(Action<NetworkDevice> found, TimeSpan listen, CancellationToken ct = default)
    {
        var gate = new object();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var addresses = new HashSet<IPAddress>();
        var locals = LocalAddresses();
        void Report(NetworkDevice d)
        {
            if (d.Name.Length == 0 || d.Name.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase)) return;
            if (d.Address != null && locals.Contains(d.Address)) return;
            lock (gate)
            {
                if (names.Contains(d.Name) || (d.Address != null && addresses.Contains(d.Address))) return;
                names.Add(d.Name);
                if (d.Address != null) addresses.Add(d.Address);
            }
            found(d);
        }

        using var listening = CancellationTokenSource.CreateLinkedTokenSource(ct);
        listening.CancelAfter(listen);
        await Task.WhenAll(locals.Select(a => WsDiscoveryAsync(a, Report, listening.Token, ct))
            .Concat(locals.Select(a => BonjourAsync(a, Report, listening.Token))));
    }

    /// <summary>IPv4 addresses of the network adapters that are up (not loopback).</summary>
    public static List<IPAddress> LocalAddresses()
    {
        var list = new List<IPAddress>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                if (!nic.SupportsMulticast) continue;
                foreach (var u in nic.GetIPProperties().UnicastAddresses)
                    if (u.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(u.Address)) list.Add(u.Address);
            }
        }
        catch (NetworkInformationException) { }
        return list;
    }

    private static UdpClient MulticastSender(IPAddress local)
    {
        var udp = new UdpClient(new IPEndPoint(local, 0));
        udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, local.GetAddressBytes());
        udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 1);
        return udp;
    }

    // ---------- WS-Discovery ----------

    private static async Task WsDiscoveryAsync(IPAddress local, Action<NetworkDevice> report, CancellationToken listening, CancellationToken ct)
    {
        var naming = new List<Task>();
        try
        {
            using var udp = MulticastSender(local);
            var probe = Encoding.UTF8.GetBytes(Probe(Guid.NewGuid()));
            await udp.SendAsync(probe, WsdGroup, listening);
            await Task.Delay(150, listening);
            await udp.SendAsync(probe, WsdGroup, listening); // UDP may drop one; answers are deduplicated
            var answered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (true)
            {
                var r = await udp.ReceiveAsync(listening);
                if (ParseProbeMatch(r.Buffer) is not { IsComputer: true } m || !answered.Add(m.Endpoint)) continue;
                naming.Add(NameWsdDeviceAsync(m, r.RemoteEndPoint.Address, report, ct));
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
        await Task.WhenAll(naming);
    }

    /// <summary>The probe: "who is a device?" (wsdd only answers the exact type text "wsdp:Device").</summary>
    public static string Probe(Guid id) =>
        "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
        "<soap:Envelope xmlns:soap=\"http://www.w3.org/2003/05/soap-envelope\" xmlns:wsa=\"http://schemas.xmlsoap.org/ws/2004/08/addressing\" " +
        "xmlns:wsd=\"http://schemas.xmlsoap.org/ws/2005/04/discovery\" xmlns:wsdp=\"http://schemas.xmlsoap.org/ws/2006/02/devprof\">" +
        "<soap:Header><wsa:To>urn:schemas-xmlsoap-org:ws:2005:04:discovery</wsa:To>" +
        "<wsa:Action>http://schemas.xmlsoap.org/ws/2005/04/discovery/Probe</wsa:Action>" +
        $"<wsa:MessageID>urn:uuid:{id}</wsa:MessageID></soap:Header>" +
        "<soap:Body><wsd:Probe><wsd:Types>wsdp:Device</wsd:Types></wsd:Probe></soap:Body></soap:Envelope>";

    public sealed record ProbeMatch(string Endpoint, string Types, string[] XAddrs)
    {
        /// <summary>A computer (Windows, Samba/NAS) rather than a printer or scanner.</summary>
        public bool IsComputer => Types.Contains("Computer", StringComparison.OrdinalIgnoreCase);
    }

    public static ProbeMatch? ParseProbeMatch(byte[] message)
    {
        try
        {
            var doc = XDocument.Parse(Encoding.UTF8.GetString(message));
            var match = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "ProbeMatch");
            if (match == null) return null;
            string Text(string name) => match.Descendants().FirstOrDefault(e => e.Name.LocalName == name)?.Value.Trim() ?? "";
            return new ProbeMatch(Text("Address"), Text("Types"), Text("XAddrs").Split(' ', StringSplitOptions.RemoveEmptyEntries));
        }
        catch (Exception) { return null; }
    }

    private static async Task NameWsdDeviceAsync(ProbeMatch m, IPAddress from, Action<NetworkDevice> report, CancellationToken ct)
    {
        string? name = null;
        var url = m.XAddrs.FirstOrDefault(x => x.Contains("//" + from + ":", StringComparison.Ordinal) || x.Contains("//" + from + "/", StringComparison.Ordinal))
                  ?? m.XAddrs.FirstOrDefault(x => x.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !x.Contains('['));
        if (url != null)
        {
            try
            {
                // Talk to the address that answered: the name in the URL (e.g. http://NAS:5357/…) may not resolve.
                url = new UriBuilder(url) { Host = from.ToString() }.Uri.ToString();
                using var request = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = new StringContent(MetadataGet(m.Endpoint, Guid.NewGuid()), Encoding.UTF8, "application/soap+xml"),
                };
                using var response = await Http.SendAsync(request, ct);
                name = ParseComputerName(await response.Content.ReadAsStringAsync(ct));
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException) { }
        }
        name ??= await ReverseNameAsync(from, ct);
        report(new NetworkDevice(name ?? from.ToString(), from, "WS-Discovery"));
    }

    /// <summary>"Get" for the device's metadata, which carries its computer name.</summary>
    public static string MetadataGet(string endpoint, Guid id) =>
        "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
        "<soap:Envelope xmlns:soap=\"http://www.w3.org/2003/05/soap-envelope\" xmlns:wsa=\"http://schemas.xmlsoap.org/ws/2004/08/addressing\">" +
        $"<soap:Header><wsa:To>{System.Security.SecurityElement.Escape(endpoint)}</wsa:To>" +
        "<wsa:Action>http://schemas.xmlsoap.org/ws/2004/09/transfer/Get</wsa:Action>" +
        $"<wsa:MessageID>urn:uuid:{id}</wsa:MessageID>" +
        "<wsa:ReplyTo><wsa:Address>http://schemas.xmlsoap.org/ws/2004/08/addressing/role/anonymous</wsa:Address></wsa:ReplyTo>" +
        "</soap:Header><soap:Body /></soap:Envelope>";

    /// <summary>The name in the metadata's &lt;pub:Computer&gt;, e.g. "NAS/Workgroup:WORKGROUP" → "NAS".</summary>
    public static string? ParseComputerName(string metadata)
    {
        try
        {
            var computer = XDocument.Parse(metadata).Descendants().FirstOrDefault(e => e.Name.LocalName == "Computer")?.Value.Trim();
            if (string.IsNullOrEmpty(computer)) return null;
            var name = computer.Split('/')[0].Trim();
            return name.Length > 0 ? name : null;
        }
        catch (Exception) { return null; }
    }

    private static async Task<string?> ReverseNameAsync(IPAddress ip, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            var host = (await Dns.GetHostEntryAsync(ip.ToString(), timeout.Token)).HostName;
            var first = host.Split('.')[0];
            return first.Length > 0 && !IPAddress.TryParse(host, out _) ? first : null;
        }
        catch (Exception) { return null; }
    }

    // ---------- Bonjour (mDNS) ----------

    private static async Task BonjourAsync(IPAddress local, Action<NetworkDevice> report, CancellationToken listening)
    {
        try
        {
            using var udp = MulticastSender(local);
            // Sent from an ordinary port, so responders answer straight back to it (RFC 6762 "legacy unicast").
            var query = MdnsQuery(SmbService);
            await udp.SendAsync(query, MdnsGroup, listening);
            await Task.Delay(150, listening);
            await udp.SendAsync(query, MdnsGroup, listening);
            while (true)
            {
                var r = await udp.ReceiveAsync(listening);
                foreach (var d in ParseMdnsAnswer(r.Buffer, r.RemoteEndPoint.Address)) report(d);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }

    /// <summary>A DNS query for the PTR records of <paramref name="service"/>.</summary>
    public static byte[] MdnsQuery(string service)
    {
        var b = new List<byte> { 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0 }; // id 0, flags 0, one question
        foreach (var label in service.Split('.'))
        {
            var bytes = Encoding.UTF8.GetBytes(label);
            b.Add((byte)bytes.Length);
            b.AddRange(bytes);
        }
        b.AddRange(new byte[] { 0, 0, 12, 0, 1 }); // end of name, type PTR, class IN
        return b.ToArray();
    }

    /// <summary>Devices offering SMB in an mDNS answer: the host name from its SRV record (else the service
    /// instance name) and its address from the A record (else the sender's address).</summary>
    public static List<NetworkDevice> ParseMdnsAnswer(byte[] msg, IPAddress from)
    {
        var result = new List<NetworkDevice>();
        try
        {
            if (msg.Length < 12 || (msg[2] & 0x80) == 0) return result; // not a response
            int qd = msg[4] << 8 | msg[5], records = (msg[6] << 8 | msg[7]) + (msg[8] << 8 | msg[9]) + (msg[10] << 8 | msg[11]);
            int pos = 12;
            for (int i = 0; i < qd; i++) { ReadName(msg, ref pos); pos += 4; }

            var instances = new List<string>();
            var targets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);    // instance → host
            var hosts = new Dictionary<string, IPAddress>(StringComparer.OrdinalIgnoreCase);   // host → address
            for (int i = 0; i < records && pos < msg.Length; i++)
            {
                var name = ReadName(msg, ref pos);
                int type = msg[pos] << 8 | msg[pos + 1];
                int length = msg[pos + 8] << 8 | msg[pos + 9];
                pos += 10;
                int data = pos;
                pos += length;
                if (pos > msg.Length) break;
                switch (type)
                {
                    case 12 when name.Equals(SmbService, StringComparison.OrdinalIgnoreCase): // PTR
                        int p = data;
                        instances.Add(ReadName(msg, ref p));
                        break;
                    case 33: // SRV: priority, weight, port, target
                        int s = data + 6;
                        targets[name] = ReadName(msg, ref s);
                        break;
                    case 1 when length == 4: // A
                        hosts[name] = new IPAddress(msg.AsSpan(data, 4));
                        break;
                }
            }
            foreach (var instance in instances)
            {
                string? host = targets.GetValueOrDefault(instance);
                var label = (host ?? instance).Split('.')[0].Trim();
                var address = host != null && hosts.TryGetValue(host, out var a) ? a : from;
                if (label.Length > 0) result.Add(new NetworkDevice(label, address, "Bonjour"));
            }
        }
        catch (Exception ex) when (ex is IndexOutOfRangeException or ArgumentException) { }
        return result;
    }

    private static string ReadName(byte[] msg, ref int pos)
    {
        var labels = new List<string>();
        int p = pos, jumps = 0;
        bool jumped = false;
        while (true)
        {
            int len = msg[p];
            if (len == 0) { p++; break; }
            if ((len & 0xC0) == 0xC0)
            {
                if (++jumps > 20) throw new ArgumentException("bad name");
                int target = (len & 0x3F) << 8 | msg[p + 1];
                if (!jumped) { pos = p + 2; jumped = true; }
                p = target;
                continue;
            }
            labels.Add(Encoding.UTF8.GetString(msg, p + 1, len));
            p += len + 1;
        }
        if (!jumped) pos = p;
        return string.Join('.', labels);
    }
}
