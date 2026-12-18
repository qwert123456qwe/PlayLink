using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace PlayLink
{
    /// <summary>自动端口映射：优先 NAT-PMP（RFC 6886，网关 UDP 5351，快且无需 XML），失败再试 UPnP IGD。
    /// 只映射 UdpHub 的 UDP 端口（所有直连/打洞流量都走这一个端口），成功后把 公网IP:端口 加入候选地址。</summary>
    public static class NatMapper
    {
        public static void StartAsync(int udpPort, Action<string> onMapped, Action<string> log)
        {
            Thread t = new Thread(delegate ()
            {
                try
                {
                    string via = null;
                    string ep = TryNatPmp(udpPort, out via);
                    if (ep == null) ep = TryUpnp(udpPort, out via);
                    if (ep != null)
                    {
                        if (log != null) log("[端口映射] " + via + " 成功：UDP " + udpPort + " → 公网 " + ep);
                        if (onMapped != null) { try { onMapped(ep); } catch { } }
                    }
                    else
                    {
                        if (log != null) log("[端口映射] 路由器不支持或未开启 UPnP/NAT-PMP，继续使用 STUN 与打洞/中继");
                    }
                }
                catch { }
            });
            t.IsBackground = true;
            t.Start();
        }

        static IPAddress GetGateway()
        {
            try
            {
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    foreach (GatewayIPAddressInformation gw in ni.GetIPProperties().GatewayAddresses)
                    {
                        if (gw.Address != null && gw.Address.AddressFamily == AddressFamily.InterNetwork && !gw.Address.Equals(IPAddress.Any))
                            return gw.Address;
                    }
                }
            }
            catch { }
            return null;
        }

        internal static string LocalIPv4For(IPAddress gateway)
        {
            try
            {
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    if (ni.Name.StartsWith("PlayLink", StringComparison.OrdinalIgnoreCase)) continue;
                    bool hasGw = false;
                    foreach (GatewayIPAddressInformation gw in ni.GetIPProperties().GatewayAddresses)
                        if (gateway != null && gateway.Equals(gw.Address)) { hasGw = true; break; }
                    if (gateway != null && !hasGw) continue;
                    foreach (UnicastIPAddressInformation ua in ni.GetIPProperties().UnicastAddresses)
                        if (ua.Address.AddressFamily == AddressFamily.InterNetwork) return ua.Address.ToString();
                }
            }
            catch { }
            return null;
        }

        // ---------------- NAT-PMP ----------------
        static string TryNatPmp(int udpPort, out string via)
        {
            via = null;
            IPAddress gw = GetGateway();
            if (gw == null) return null;
            try
            {
                using (Socket s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
                {
                    s.ReceiveTimeout = 450;
                    IPEndPoint ep = new IPEndPoint(gw, 5351);
                    // 1) 查询公网 IP（opcode 0）
                    IPAddress pub = null;
                    byte[] req0 = new byte[2];
                    byte[] buf = new byte[64];
                    for (int attempt = 0; attempt < 3 && pub == null; attempt++)
                    {
                        try
                        {
                            s.SendTo(req0, ep);
                            EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                            int n = s.ReceiveFrom(buf, ref from);
                            if (n >= 12 && buf[0] == 0 && buf[1] == 128 && buf[2] == 0 && buf[3] == 0)
                                pub = new IPAddress(new byte[] { buf[8], buf[9], buf[10], buf[11] });
                        }
                        catch { }
                    }
                    if (pub == null) return null;
                    // 2) 申请 UDP 端口映射（opcode 1，生命周期 7200 秒）
                    byte[] req = new byte[12];
                    req[0] = 0; req[1] = 1;
                    req[4] = (byte)(udpPort >> 8); req[5] = (byte)udpPort;
                    req[6] = (byte)(udpPort >> 8); req[7] = (byte)udpPort;
                    req[8] = 0; req[9] = 0; req[10] = 0x1C; req[11] = 0x20;
                    for (int attempt = 0; attempt < 3; attempt++)
                    {
                        try
                        {
                            s.SendTo(req, ep);
                            EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                            int n = s.ReceiveFrom(buf, ref from);
                            if (n >= 16 && buf[0] == 0 && buf[1] == 130 && buf[2] == 0 && buf[3] == 0)
                            {
                                int mapped = (buf[10] << 8) | buf[11];
                                if (mapped <= 0) continue;
                                via = "NAT-PMP";
                                return pub.ToString() + ":" + mapped;
                            }
                        }
                        catch { }
                    }
                }
            }
            catch { }
            return null;
        }

        // ---------------- UPnP IGD ----------------
        static string TryUpnp(int udpPort, out string via)
        {
            via = null;
            IPAddress gw = GetGateway();
            if (gw == null) return null;
            List<string> locations = DiscoverUpnpLocations();
            int tried = 0;
            foreach (string loc in locations)
            {
                if (tried++ >= 2) break;
                try
                {
                    string xml = HttpGet(loc);
                    if (string.IsNullOrEmpty(xml)) continue;
                    string svcType, ctrlUrl;
                    if (!FindWanService(xml, out svcType, out ctrlUrl)) continue;
                    string baseUrl = ExtractTag(xml, "URLBase");
                    string absCtrl = ResolveUrl(string.IsNullOrEmpty(baseUrl) ? loc : baseUrl.Trim(), ctrlUrl.Trim());
                    if (string.IsNullOrEmpty(absCtrl)) continue;
                    string lanIp = LocalIPv4For(gw);
                    if (string.IsNullOrEmpty(lanIp)) continue;
                    bool ok = UpnpAddPortMapping(absCtrl, svcType, lanIp, udpPort);
                    if (!ok) continue;
                    string pub = UpnpGetExternalIp(absCtrl, svcType);
                    if (string.IsNullOrEmpty(pub)) continue;
                    via = "UPnP";
                    return pub + ":" + udpPort;
                }
                catch { }
            }
            return null;
        }

        static List<string> DiscoverUpnpLocations()
        {
            List<string> list = new List<string>();
            try
            {
                using (Socket s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
                {
                    s.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                    s.Bind(new IPEndPoint(IPAddress.Any, 0));
                    s.ReceiveTimeout = 300;
                    byte[] req = Encoding.ASCII.GetBytes(
                        "M-SEARCH * HTTP/1.1\r\n" +
                        "HOST: 239.255.255.250:1900\r\n" +
                        "MAN: \"ssdp:discover\"\r\n" +
                        "MX: 1\r\n" +
                        "ST: urn:schemas-upnp-org:device:InternetGatewayDevice:1\r\n\r\n");
                    s.SendTo(req, new IPEndPoint(IPAddress.Parse("239.255.255.250"), 1900));
                    int end = Util.Now() + 1200;
                    byte[] buf = new byte[2048];
                    while (Util.Now() < end)
                    {
                        try
                        {
                            EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                            int n = s.ReceiveFrom(buf, ref from);
                            if (n <= 0) continue;
                            string resp = Encoding.ASCII.GetString(buf, 0, n);
                            string loc = HeaderValue(resp, "LOCATION");
                            if (!string.IsNullOrEmpty(loc) && !list.Contains(loc)) list.Add(loc);
                        }
                        catch (SocketException) { }
                    }
                }
            }
            catch { }
            return list;
        }

        static string HeaderValue(string text, string name)
        {
            string[] lines = text.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string ln in lines)
            {
                int c = ln.IndexOf(':');
                if (c <= 0) continue;
                if (string.Equals(ln.Substring(0, c).Trim(), name, StringComparison.OrdinalIgnoreCase))
                    return ln.Substring(c + 1).Trim();
            }
            return null;
        }

        internal static string ExtractTag(string xml, string tag)
        {
            if (string.IsNullOrEmpty(xml)) return null;
            string open = "<" + tag, close = "</" + tag + ">";
            int i = xml.IndexOf(open, StringComparison.OrdinalIgnoreCase);
            if (i < 0) return null;
            int gt = xml.IndexOf('>', i);
            if (gt < 0) return null;
            int j = xml.IndexOf(close, gt, StringComparison.OrdinalIgnoreCase);
            if (j < 0) return null;
            return xml.Substring(gt + 1, j - gt - 1).Trim();
        }

        /// <summary>在 IGD 描述 XML 中找出 WANIPConnection / WANPPPConnection 服务的 serviceType 与 controlURL。</summary>
        internal static bool FindWanService(string xml, out string serviceType, out string controlUrl)
        {
            serviceType = null; controlUrl = null;
            if (string.IsNullOrEmpty(xml)) return false;
            int pos = 0;
            while (true)
            {
                int s = xml.IndexOf("<service>", pos, StringComparison.OrdinalIgnoreCase);
                if (s < 0) break;
                int e = xml.IndexOf("</service>", s, StringComparison.OrdinalIgnoreCase);
                if (e < 0) break;
                string block = xml.Substring(s, e - s);
                string st = ExtractTag(block, "serviceType");
                if (!string.IsNullOrEmpty(st) && (st.IndexOf("WANIPConnection", StringComparison.OrdinalIgnoreCase) >= 0
                    || st.IndexOf("WANPPPConnection", StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    string cu = ExtractTag(block, "controlURL");
                    if (!string.IsNullOrEmpty(cu)) { serviceType = st; controlUrl = cu; return true; }
                }
                pos = e + 10;
            }
            return false;
        }

        internal static string ResolveUrl(string baseUrl, string rel)
        {
            if (string.IsNullOrEmpty(rel)) return null;
            if (rel.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) return rel;
            Uri b;
            if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out b)) return null;
            Uri r;
            if (Uri.TryCreate(b, rel, out r)) return r.ToString();
            return null;
        }

        static bool UpnpAddPortMapping(string ctrlUrl, string svcType, string lanIp, int udpPort)
        {
            string body =
                "<?xml version=\"1.0\"?>" +
                "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\">" +
                "<s:Body><u:AddPortMapping xmlns:u=\"" + svcType + "\">" +
                "<NewRemoteHost></NewRemoteHost><NewExternalPort>" + udpPort + "</NewExternalPort><NewProtocol>UDP</NewProtocol>" +
                "<NewInternalPort>" + udpPort + "</NewInternalPort><NewInternalClient>" + lanIp + "</NewInternalClient>" +
                "<NewEnabled>1</NewEnabled><NewPortMappingDescription>PlayLink</NewPortMappingDescription><NewLeaseDuration>7200</NewLeaseDuration>" +
                "</u:AddPortMapping></s:Body></s:Envelope>";
            string resp = HttpPostSoap(ctrlUrl, "\"" + svcType + "#AddPortMapping\"", body);
            return resp != null && resp.IndexOf("AddPortMappingResponse", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        static string UpnpGetExternalIp(string ctrlUrl, string svcType)
        {
            string body =
                "<?xml version=\"1.0\"?>" +
                "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\">" +
                "<s:Body><u:GetExternalIPAddress xmlns:u=\"" + svcType + "\"></u:GetExternalIPAddress></s:Body></s:Envelope>";
            string resp = HttpPostSoap(ctrlUrl, "\"" + svcType + "#GetExternalIPAddress\"", body);
            string ip = ExtractTag(resp, "NewExternalIPAddress");
            if (string.IsNullOrEmpty(ip)) return null;
            IPAddress a;
            if (!IPAddress.TryParse(ip, out a)) return null;
            return ip;
        }

        static string HttpGet(string url)
        {
            try
            {
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                req.Proxy = null;
                req.Method = "GET";
                req.Timeout = 1800;
                req.ReadWriteTimeout = 1800;
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    return sr.ReadToEnd();
            }
            catch { return null; }
        }

        static string HttpPostSoap(string url, string soapAction, string body)
        {
            try
            {
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                req.Proxy = null;
                req.Method = "POST";
                req.Timeout = 1800;
                req.ReadWriteTimeout = 1800;
                req.ContentType = "text/xml; charset=\"utf-8\"";
                req.Headers["SOAPACTION"] = soapAction;
                byte[] data = Encoding.UTF8.GetBytes(body);
                req.ContentLength = data.Length;
                using (Stream s = req.GetRequestStream()) s.Write(data, 0, data.Length);
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    return sr.ReadToEnd();
            }
            catch { return null; }
        }
    }
}