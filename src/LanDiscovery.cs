using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace PlayLink
{
    /// <summary>局域网自动发现：房主每秒向局域网广播一个 UDP 信标（房间码 + 端口），同一局域网的朋友自动看到并一键加入（不需要联网/房间码）。</summary>
    public class LanHostBeacon : IDisposable
    {
        public const int Port = 47899;
        public const string Magic = "PLDISC1|";
        readonly string code;
        readonly string portSpec;
        Thread th;
        volatile bool running;

        public LanHostBeacon(string code, string portSpec)
        {
            this.code = code; this.portSpec = portSpec ?? "";
            running = true;
            th = new Thread(Loop); th.IsBackground = true; th.Start();
        }

        void Loop()
        {
            try
            {
                using (Socket s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
                {
                    s.EnableBroadcast = true;
                    byte[] data = Encoding.UTF8.GetBytes(Magic + code + "|" + portSpec);
                    while (running)
                    {
                        List<IPAddress> targets = BroadcastAddrs();
                        for (int i = 0; i < targets.Count; i++)
                        {
                            try { s.SendTo(data, new IPEndPoint(targets[i], Port)); } catch { }
                        }
                        for (int i = 0; i < 10 && running; i++) Thread.Sleep(100);
                    }
                }
            }
            catch { }
        }

        static List<IPAddress> BroadcastAddrs()
        {
            List<IPAddress> list = new List<IPAddress>();
            list.Add(IPAddress.Broadcast);
            try
            {
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    if (ni.Name.StartsWith("PlayLink", StringComparison.OrdinalIgnoreCase)) continue;
                    foreach (UnicastIPAddressInformation ua in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        if (ua.IPv4Mask == null) continue;
                        byte[] ip = ua.Address.GetAddressBytes();
                        byte[] mask = ua.IPv4Mask.GetAddressBytes();
                        if (ip.Length != 4 || mask.Length != 4) continue;
                        byte[] bc = new byte[4];
                        for (int i = 0; i < 4; i++) bc[i] = (byte)((ip[i] & mask[i]) | ~mask[i]);
                        IPAddress a = new IPAddress(bc);
                        if (!list.Contains(a)) list.Add(a);
                    }
                }
            }
            catch { }
            return list;
        }

        public void Dispose()
        {
            running = false;
        }
    }

    /// <summary>朋友侧监听局域网信标，维护最近 8 秒内看到的房间。</summary>
    public class LanRoomListener : IDisposable
    {
        public class Room
        {
            public string Code;
            public string Ports;
            public int LastSeen;
        }
        Socket sock;
        Thread th;
        volatile bool running;
        readonly Dictionary<string, Room> rooms = new Dictionary<string, Room>();
        readonly object lockObj = new object();
        public event Action Changed;
        public string LastError = "";

        public LanRoomListener()
        {
            try
            {
                Socket s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                s.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                s.Bind(new IPEndPoint(IPAddress.Any, LanHostBeacon.Port));
                s.ReceiveTimeout = 800;
                sock = s;
                running = true;
                th = new Thread(Loop); th.IsBackground = true; th.Start();
            }
            catch (Exception ex) { LastError = ex.Message; }
        }

        void Loop()
        {
            byte[] buf = new byte[2048];
            while (running && sock != null)
            {
                try
                {
                    EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                    int n = sock.ReceiveFrom(buf, ref from);
                    if (n <= 0) continue;
                    string s = Encoding.UTF8.GetString(buf, 0, n);
                    if (!s.StartsWith(LanHostBeacon.Magic, StringComparison.Ordinal)) continue;
                    string[] parts = s.Split('|');
                    if (parts.Length < 3) continue;
                    string code = Util.NormalizeCode(parts[1]);
                    if (code.Length != 6) continue;
                    string ports = parts[2];
                    bool changed = false;
                    lock (lockObj)
                    {
                        Room r;
                        if (!rooms.TryGetValue(code, out r)) { r = new Room(); r.Code = code; rooms[code] = r; changed = true; }
                        if (r.Ports != ports) { r.Ports = ports; changed = true; }
                        r.LastSeen = Util.Now();
                    }
                    if (changed && Changed != null) { try { Changed(); } catch { } }
                }
                catch (SocketException) { }
                catch { }
            }
        }

        public List<Room> Snapshot()
        {
            List<Room> list = new List<Room>();
            int now = Util.Now();
            bool removed = false;
            lock (lockObj)
            {
                List<string> dead = null;
                foreach (KeyValuePair<string, Room> kv in rooms)
                {
                    if (now - kv.Value.LastSeen > 8000) { if (dead == null) dead = new List<string>(); dead.Add(kv.Key); }
                }
                if (dead != null) { foreach (string k in dead) rooms.Remove(k); removed = true; }
                foreach (Room r in rooms.Values) list.Add(r);
            }
            if (removed && Changed != null) { try { Changed(); } catch { } }
            return list;
        }

        public void Dispose()
        {
            running = false;
            try { if (sock != null) sock.Close(); } catch { }
        }
    }
}