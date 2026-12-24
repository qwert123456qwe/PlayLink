using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace PlayLink
{
    /// <summary>帧通道抽象：上层按“帧”收发，保证顺序与可靠（中继由 MQTT/TLS 保证，直连由 ReliableUdpChannel 保证）。</summary>
    public interface IFrameChannel
    {
        string Kind { get; }              // "direct"(P2P 直连) / "relay"(服务器中继) / "eos"(Epic 网络)
        BlockingCollection<byte[]> Incoming { get; }
        int RttMs { get; }                // 最近测得往返延迟（毫秒），未知为 -1
        int LossPercent { get; }          // 估算丢包率（0-100），无法统计为 -1
        void Send(byte[] frame);
        event Action OnDead;
        void Close();
    }

    public static class Frame
    {
        public const byte OPEN = 1;
        public const byte OPENR = 2;
        public const byte DATA = 3;
        public const byte FIN = 4;
        public const byte RST = 5;
        public const byte UDP = 6;
        public const byte PORTS = 9;
        public const byte READY = 10;
        public const byte IPPKT = 11;   // 虚拟网卡模式：1 字节类型 + 一个原始 IPv4 包
        public const byte PING = 12;    // 中继通道保活心跳（不进入数据分发，只用于检测对端超时）
        public const byte PONG = 13;    // 心跳应答（原样回带时间戳，用于计算中继 RTT）

        public static byte[] IpPkt(byte[] packet)
        {
            byte[] b = new byte[1 + packet.Length];
            b[0] = IPPKT;
            Buffer.BlockCopy(packet, 0, b, 1, packet.Length);
            return b;
        }

        public static byte[] Open(uint sid, bool udp, int port)
        {
            byte[] b = new byte[8];
            b[0] = OPEN;
            PutU32(b, 1, sid);
            b[5] = (byte)(udp ? 2 : 1);
            b[6] = (byte)(port >> 8); b[7] = (byte)(port & 0xff);
            return b;
        }
        public static byte[] OpenR(uint sid, bool ok)
        {
            byte[] b = new byte[6];
            b[0] = OPENR; PutU32(b, 1, sid); b[5] = (byte)(ok ? 1 : 0);
            return b;
        }
        public static byte[] Data(uint sid, byte[] payload, int off, int len)
        {
            byte[] b = new byte[5 + len];
            b[0] = DATA; PutU32(b, 1, sid);
            Buffer.BlockCopy(payload, off, b, 5, len);
            return b;
        }
        public static byte[] Simple(byte type, uint sid)
        {
            byte[] b = new byte[5];
            b[0] = type; PutU32(b, 1, sid);
            return b;
        }
        public static byte[] Ports(string spec)
        {
            byte[] s = Encoding.UTF8.GetBytes(spec ?? "");
            byte[] b = new byte[1 + s.Length];
            b[0] = PORTS;
            Buffer.BlockCopy(s, 0, b, 1, s.Length);
            return b;
        }
        public static uint GetU32(byte[] b, int o)
        {
            return ((uint)b[o] << 24) | ((uint)b[o + 1] << 16) | ((uint)b[o + 2] << 8) | b[o + 3];
        }
        public static void PutU32(byte[] b, int o, uint v)
        {
            b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v;
        }
        public static void PutU16(byte[] b, int o, int v)
        {
            b[o] = (byte)(v >> 8); b[o + 1] = (byte)(v & 0xff);
        }
        public static int GetU16(byte[] b, int o)
        {
            return (b[o] << 8) | b[o + 1];
        }
    }

    public class MqttChannel : IFrameChannel
    {
        readonly MqttBus bus;
        readonly string subKey;
        readonly string outTopic;
        readonly BlockingCollection<byte[]> incoming = new BlockingCollection<byte[]>();
        // 异步发送队列：TLS 写可能阻塞（服务器抖动/重连），放到独立写线程后游戏收发线程与虚拟网卡不再被卡住；
        // 单写线程 + 有界队列同时保证帧顺序与内存上限（队列满时对上层形成天然背压）
        readonly BlockingCollection<byte[]> outQueue = new BlockingCollection<byte[]>(4096);
        static readonly byte[] PingFrame = new byte[] { Frame.PING, 0, 0, 0, 0 };
        readonly Thread writerThread;
        readonly Thread heartThread;
        readonly SessionCrypto crypto;
        volatile bool closed;
        volatile int lastRecv;
        volatile int rttMs = -1;
        int deadFired;

        public MqttChannel(MqttBus bus, string subTopic, string outTopic, SessionCrypto crypto = null)
        {
            this.bus = bus;
            this.outTopic = outTopic;
            this.crypto = crypto;
            lastRecv = Util.Now();
            subKey = bus.Subscribe(subTopic, OnData);
            writerThread = new Thread(SendLoop); Util.BoostNetThread(writerThread); writerThread.Start();
            heartThread = new Thread(HeartLoop); Util.BoostNetThread(heartThread); heartThread.Start();
        }

        void OnData(byte[] payload)
        {
            if (closed) return;
            if (payload == null || payload.Length == 0) return;
            lastRecv = Util.Now();
            if (payload[0] == Frame.PING)
            {
                // 回一个 PONG 并原样回带 4 字节时间戳，对方据此计算 RTT（断线时不回，避免把陈旧心跳塞进待补发队列）
                if (bus.Connected)
                {
                    try { bus.Publish(outTopic, new byte[] { Frame.PONG, payload.Length > 4 ? payload[1] : (byte)0, payload.Length > 4 ? payload[2] : (byte)0, payload.Length > 4 ? payload[3] : (byte)0, payload.Length > 4 ? payload[4] : (byte)0 }); } catch { }
                }
                return;
            }
            if (payload[0] == Frame.PONG)
            {
                if (payload.Length >= 5)
                {
                    int sent = (int)Frame.GetU32(payload, 1);
                    int d = Util.Now() - sent;
                    if (d >= 0 && d < 60000) rttMs = d;
                }
                return;
            }
            byte[] plain = payload;
            if (crypto != null)
            {
                plain = crypto.Decrypt(payload, 0, payload.Length);
                if (plain == null) return; // 损坏/伪造帧
            }
            try { incoming.Add(plain); } catch { }
        }

        public string Kind { get { return "relay"; } }
        public BlockingCollection<byte[]> Incoming { get { return incoming; } }
        public int RttMs { get { return rttMs; } }
        public int LossPercent { get { return -1; } }
        public event Action OnDead;

        void SendLoop()
        {
            List<byte[]> batch = new List<byte[]>();
            while (!closed)
            {
                byte[] first;
                try { first = outQueue.Take(); } catch { return; }
                if (closed) return;
                batch.Clear(); batch.Add(first);
                int total = first.Length;
                // 队列里已有积压时合并成一次 TLS 写入（最多 32 帧/64KB），显著提升中继吞吐并减少小包开销
                while (batch.Count < 32 && total < 65536)
                {
                    byte[] more;
                    if (!outQueue.TryTake(out more)) break;
                    if (more == null) continue;
                    batch.Add(more); total += more.Length;
                }
                if (closed) return;
                try { bus.PublishBatch(outTopic, batch); } catch { }
            }
        }

        void HeartLoop()
        {
            int ticks = 0;
            while (!closed)
            {
                Thread.Sleep(200);
                if (closed) return;
                if (++ticks >= 10) // 每 2 秒发一次保活（带时间戳用于 RTT 测量）
                {
                    ticks = 0;
                    // 仅服务器在线时发送：断线期间不发陈旧心跳，避免占满待补发队列或重连后集中回 PONG
                    if (bus.Connected)
                    {
                        byte[] pf = new byte[5];
                        pf[0] = Frame.PING;
                        Frame.PutU32(pf, 1, (uint)Util.Now());
                        try { bus.Publish(outTopic, pf); } catch { }
                    }
                }
                if (Util.Now() - lastRecv > 12000 && Interlocked.Exchange(ref deadFired, 1) == 0)
                {
                    Action h = OnDead; if (h != null) { try { h(); } catch { } }
                }
            }
        }

        public void Send(byte[] frame)
        {
            if (closed || frame == null) return;
            try
            {
                byte[] wire = crypto != null ? crypto.Encrypt(frame) : frame;
                byte t = frame.Length > 0 ? frame[0] : (byte)0;
                // 虚拟网卡 IP 包 / UDP 数据报允许丢弃（上层协议自行重传）；TCP 隧道等可靠帧在队列满时短暂等待，
                // 把背压传回游戏本地连接，避免中继高峰时静默丢帧导致 TCP 流损坏
                bool unreliable = t == Frame.IPPKT || t == Frame.UDP;
                if (unreliable) outQueue.Add(wire);
                else outQueue.TryAdd(wire, 200);
            }
            catch { }
        }

        public void Close()
        {
            if (closed) return;
            closed = true;
            bus.Unsubscribe(subKey);
            try { outQueue.CompleteAdding(); } catch { }
            try { incoming.CompleteAdding(); } catch { }
        }
    }

    /// <summary>共享 UDP 套接字：负责 STUN 公网地址探测、打洞、按会话标签分发直连数据包。</summary>
    public class UdpHub
    {
        const byte KindPunch = 1, KindData = 2, KindAck = 3, KindNotify = 5; // KindNotify：UDP 直连确认通知（替代慢速 MQTT 回告）
        static readonly byte[] Magic = new byte[] { (byte)'P', (byte)'L' };

        readonly Socket sock;
        Socket sock6;              // IPv6 套接字（全局 IPv6 直连优先，两块网卡无 NAT 时可绕过打洞）
        public int LocalPort;
        public int LocalPort6;
        public bool HasIPv6 { get { return sock6 != null; } }
        Thread rxThread6;
        Thread punchThread;
        volatile bool closed;
        readonly object regLock = new object();
        readonly Dictionary<uint, ReliableUdpChannel> channels = new Dictionary<uint, ReliableUdpChannel>();
        readonly Dictionary<uint, PunchState> punches = new Dictionary<uint, PunchState>();
        volatile List<string> cands = new List<string>();
        readonly object candsLock = new object();
        public List<string> Cands { get { return cands; } }
        public event Action<string> OnLog;

        /// <summary>线程安全追加一个候选地址（如 NAT 映射成功后得到的公网映射地址），已存在则不重复添加。</summary>
        public void AddCandidate(string ep)
        {
            if (string.IsNullOrEmpty(ep)) return;
            lock (candsLock)
            {
                List<string> cur = cands;
                if (cur.Contains(ep)) return;
                List<string> next = new List<string>(cur);
                next.Add(ep);
                cands = next;
            }
        }

        class PunchState
        {
            public uint Tag;
            public List<IPEndPoint> Targets = new List<IPEndPoint>();
            public Action<IPEndPoint> OnConfirmed;
            public Action OnPeerAck;
            public Action OnFail;
            public int Start;
            public int TimeoutMs;
            public bool Notified;
        }

        public UdpHub()
        {
            sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            sock.Bind(new IPEndPoint(IPAddress.Any, 0));
            try { sock.ReceiveBufferSize = 2 * 1024 * 1024; } catch { }
            try { sock.SendBufferSize = 512 * 1024; } catch { }
            // 关闭 Windows 的 SIO_UDP_CONNRESET：对端端口未开时 ICMP 不可达不再让 ReceiveFrom 抛 ConnectionReset
            try { sock.IOControl(unchecked((int)0x9800000C), new byte[1], null); } catch { }
            // 尽力设置 DSCP 优先标记（EF），让路由器/系统 Wi-Fi 调度优先转发联机数据报，降低排队延迟；失败忽略
            try { sock.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.TypeOfService, 0xB8); } catch { }
            LocalPort = ((IPEndPoint)sock.LocalEndPoint).Port;

            // 尝试创建 IPv6 套接字（IPv6Only，尽量复用 IPv4 同一个端口；失败则随机端口），用于 IPv6 直连优先
            try
            {
                Socket s6 = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp);
                try { s6.SetSocketOption(SocketOptionLevel.IPv6, (SocketOptionName)27, true); } catch { } // IPV6_V6ONLY
                try { s6.Bind(new IPEndPoint(IPAddress.IPv6Any, LocalPort)); }
                catch { s6.Bind(new IPEndPoint(IPAddress.IPv6Any, 0)); }
                try { s6.ReceiveBufferSize = 2 * 1024 * 1024; } catch { }
                try { s6.SendBufferSize = 512 * 1024; } catch { }
                sock6 = s6;
                LocalPort6 = ((IPEndPoint)s6.LocalEndPoint).Port;
            }
            catch { sock6 = null; }
        }

        static bool ParseCandidate(string c, out IPAddress ip, out int port)
        {
            ip = null; port = 0;
            if (string.IsNullOrEmpty(c)) return false;
            c = c.Trim();
            if (c.StartsWith("["))
            {
                int close = c.IndexOf(']');
                if (close <= 1) return false;
                if (!IPAddress.TryParse(c.Substring(1, close - 1), out ip)) return false;
                if (close + 1 >= c.Length || c[close + 1] != ':') return false;
                return int.TryParse(c.Substring(close + 2), out port) && port > 0 && port <= 65535;
            }
            int ci = c.LastIndexOf(':');
            if (ci <= 0) return false;
            if (!IPAddress.TryParse(c.Substring(0, ci), out ip)) return false;
            return int.TryParse(c.Substring(ci + 1), out port) && port > 0 && port <= 65535;
        }

        void Log(string s) { Action<string> h = OnLog; if (h != null) h(s); }

        /// <summary>探测本机候选地址（局域网 IP + 公网映射），必须在开始收包线程前调用。</summary>
        public void Discover()
        {
            List<string> list = new List<string>();
            // IPv6 候选排在最前（IPv6 直连优先：双方都有全局 IPv6 时直接互通，无需 NAT 打洞）
            if (sock6 != null)
            {
                try
                {
                    foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                    {
                        if (ni.OperationalStatus != OperationalStatus.Up) continue;
                        if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                        if (ni.Name.StartsWith("PlayLink", StringComparison.OrdinalIgnoreCase)) continue;
                        foreach (UnicastIPAddressInformation ua in ni.GetIPProperties().UnicastAddresses)
                        {
                            if (ua.Address.AddressFamily != AddressFamily.InterNetworkV6) continue;
                            if (IPAddress.IsLoopback(ua.Address)) continue;
                            byte[] ab6 = ua.Address.GetAddressBytes();
                            if (ab6.Length != 16 || ab6[0] == 0xFF || (ab6[0] == 0xFE && (ab6[1] & 0xC0) == 0x80)) continue;
                            AddUnique(list, "[" + ua.Address.ToString() + "]:" + LocalPort6);
                        }
                    }
                }
                catch { }
            }
            string pub = DiscoverPublic();
            try
            {
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    if (ni.Name.StartsWith("PlayLink", StringComparison.OrdinalIgnoreCase)) continue; // 不把本工具虚拟网卡地址当公网候选
                    foreach (UnicastIPAddressInformation ua in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        string ip = ua.Address.ToString();
                        if (ip.StartsWith("169.254.")) continue;
                        AddUnique(list, ip + ":" + LocalPort);
                    }
                }
            }
            catch { }
            // DiscoverPublic 返回的已经是 STUN 观察到的「公网IP:映射端口」，直接作为候选（此前误再拼一次本机端口，
// 产生 ip:port:port 的无效候选，导致跨公网直连时无法用 STUN 候选打洞）
            if (pub != null) AddUnique(list, pub);
            AddUnique(list, "127.0.0.1:" + LocalPort); // 同机测试 / 本机回环
            lock (candsLock) { cands = list; }
            Log("本机 UDP 端口 " + LocalPort + "，候选地址: " + string.Join(", ", list.ToArray()) + (pub == null ? "（未能探测到公网映射，打洞可能不可用）" : ""));
            // 后台尝试 UPnP/NAT-PMP 自动端口映射，成功后把公网映射地址追加为候选（不阻塞启动）
            try
            {
                NatMapper.StartAsync(LocalPort, delegate (string ep) { AddCandidate(ep); }, delegate (string s) { Log(s); });
            }
            catch { }
        }

        static void AddUnique(List<string> l, string s) { if (!l.Contains(s)) l.Add(s); }

        // 并行向多个 STUN 服务器发 Binding 请求（仍用同一个 UDP socket，保证看到的 NAT 映射端口一致），
        // 谁先响应就用谁，整体最多等 1.3 秒；避免某个 STUN 被墙时顺序重试拖慢好几秒。
        string DiscoverPublic()
        {
            string[] names = new string[] { "stun.l.google.com", "stun.chat.bilibili.com", "stun.cloudflare.com", "stun.qq.com" };
            int[] ports = new int[] { 19302, 3478, 3478, 3478 };
            int n = names.Length;
            IPAddress[] addrs = new IPAddress[n];
            Thread[] rs = new Thread[n];
            for (int i = 0; i < n; i++)
            {
                int idx = i;
                rs[i] = new Thread(delegate ()
                {
                    try
                    {
                        IPAddress[] all = Dns.GetHostAddresses(names[idx]);
                        foreach (IPAddress a in all) if (a.AddressFamily == AddressFamily.InterNetwork) { addrs[idx] = a; break; }
                    }
                    catch { }
                });
                rs[i].IsBackground = true; rs[i].Start();
            }
            int dnsWait = Util.Now() + 700;
            for (int i = 0; i < n; i++) { int r = dnsWait - Util.Now(); if (r <= 0) break; try { rs[i].Join(r); } catch { } }

            byte[][] txs = new byte[n][];
            byte[][] reqs = new byte[n][];
            List<int> sent = new List<int>();
            Random rnd = new Random();
            for (int i = 0; i < n; i++)
            {
                if (addrs[i] == null) continue;
                byte[] tx = new byte[12];
                rnd.NextBytes(tx);
                txs[i] = tx;
                byte[] req = new byte[20];
                req[0] = 0; req[1] = 1; // Binding Request
                req[4] = 0x21; req[5] = 0x12; req[6] = 0xA4; req[7] = 0x42;
                Buffer.BlockCopy(tx, 0, req, 8, 12);
                reqs[i] = req;
                try { sock.SendTo(req, new IPEndPoint(addrs[i], ports[i])); sent.Add(i); } catch { }
            }
            int deadline = Util.Now() + 1300;
            int resendAt = Util.Now() + 300;
            bool resent = false;
            byte[] buf = new byte[512];
            while (sent.Count > 0 && Util.Now() < deadline)
            {
                if (!resent && Util.Now() >= resendAt)
                {
                    resent = true;
                    for (int j = 0; j < sent.Count; j++) { int idx2 = sent[j]; try { sock.SendTo(reqs[idx2], new IPEndPoint(addrs[idx2], ports[idx2])); } catch { } }
                }
                int remain = deadline - Util.Now();
                if (remain <= 0) break;
                if (!sock.Poll(Math.Min(remain, 200) * 1000, SelectMode.SelectRead)) continue;
                EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                int got;
                try { got = sock.ReceiveFrom(buf, ref from); } catch { break; }
                if (got < 20 || buf[0] != 1 || buf[1] != 1) continue;
                for (int i = 0; i < sent.Count; i++)
                {
                    int idx = sent[i];
                    bool txOk = true;
                    for (int k = 0; k < 12; k++) if (buf[k + 8] != txs[idx][k]) { txOk = false; break; }
                    if (!txOk) continue;
                    string ip; int port;
                    if (ParseStunAddr(buf, got, out ip, out port))
                    {
                        Log("STUN(" + names[idx] + ") 公网映射: " + ip + ":" + port);
                        return ip + ":" + port;
                    }
                }
            }
            return null;
        }

        static bool ParseStunAddr(byte[] buf, int n, out string ip, out int port)
        {
            ip = null; port = 0;
            int i = 20;
            while (i + 4 <= n)
            {
                int at = (buf[i] << 8) | buf[i + 1];
                int alen = (buf[i + 2] << 8) | buf[i + 3];
                if (i + 4 + alen > n) break;
                if ((at == 0x0020 || at == 0x0001) && alen >= 8)
                {
                    int fam = buf[i + 5];
                    int p = ((buf[i + 6] << 8) | buf[i + 7]);
                    byte[] a = new byte[4];
                    Buffer.BlockCopy(buf, i + 8, a, 0, 4);
                    if (at == 0x0020)
                    {
                        p ^= 0x2112;
                        a[0] ^= 0x21; a[1] ^= 0x12; a[2] ^= 0xA4; a[3] ^= 0x42;
                    }
                    if (fam == 1)
                    {
                        ip = a[0] + "." + a[1] + "." + a[2] + "." + a[3];
                        port = p;
                        return true;
                    }
                }
                i += 4 + alen;
            }
            return false;
        }

        public void Start()
        {
            Thread rxThread = new Thread(RxLoop); Util.BoostNetThread(rxThread); rxThread.Start();
            if (sock6 != null) { rxThread6 = new Thread(RxLoop6); Util.BoostNetThread(rxThread6); rxThread6.Start(); }
            punchThread = new Thread(PunchLoop); punchThread.IsBackground = true; punchThread.Start();
        }

        public void StartPunch(uint tag, List<string> cands, Action<IPEndPoint> onConfirmed, int timeoutMs, Action onFail, Action onPeerAck = null)
        {
            PunchState ps = new PunchState();
            ps.Tag = tag; ps.OnConfirmed = onConfirmed; ps.OnFail = onFail; ps.OnPeerAck = onPeerAck; ps.Start = Util.Now(); ps.TimeoutMs = timeoutMs;
            foreach (string c in cands)
            {
                IPAddress ip; int port;
                if (!ParseCandidate(c, out ip, out port)) continue;
                if (ip.AddressFamily == AddressFamily.InterNetworkV6 && sock6 == null) continue;
                ps.Targets.Add(new IPEndPoint(ip, port));
            }
            if (ps.Targets.Count == 0) { if (onFail != null) onFail(); return; }
            lock (regLock) { punches[tag] = ps; }
            // 立即先连发 3 个打洞包，降低首个包丢失/NAT 首次映射丢弃导致打洞失败的概率
            Random burstR = new Random();
            for (int b = 0; b < 3; b++) SendPunchNow(ps, burstR);
        }

        static byte[] BuildPunchPkt(PunchState ps, Random r)
        {
            byte[] pkt = new byte[11];
            pkt[0] = Magic[0]; pkt[1] = Magic[1]; pkt[2] = KindPunch;
            Frame.PutU32(pkt, 3, ps.Tag);
            Frame.PutU32(pkt, 7, (uint)r.Next());
            return pkt;
        }

        void SendToEndpoint(byte[] pkt, IPEndPoint ep)
        {
            try
            {
                Socket s = ep.AddressFamily == AddressFamily.InterNetworkV6 ? sock6 : sock;
                if (s == null) return;
                s.SendTo(pkt, ep);
            }
            catch { }
        }

        /// <summary>向已确认的对端直连地址发送“我已收到你的打洞包”通知（走 UDP，几毫秒到达，不依赖慢速 MQTT）。</summary>
        public void SendNotify(uint tag, IPEndPoint ep)
        {
            if (ep == null) return;
            byte[] pkt = new byte[7];
            pkt[0] = Magic[0]; pkt[1] = Magic[1]; pkt[2] = KindNotify;
            Frame.PutU32(pkt, 3, tag);
            SendToEndpoint(pkt, ep);
        }

        void SendPunchNow(PunchState ps, Random r)
        {
            byte[] pkt = BuildPunchPkt(ps, r);
            foreach (IPEndPoint ep in ps.Targets) SendToEndpoint(pkt, ep);
        }

        public void CancelPunch(uint tag)
        {
            lock (regLock) { punches.Remove(tag); }
        }

        public void Register(uint tag, ReliableUdpChannel ch)
        {
            lock (regLock) { channels[tag] = ch; }
        }

        public void Unregister(uint tag)
        {
            lock (regLock) { channels.Remove(tag); }
        }

        public void SendPacket(uint tag, byte[] pkt, IPEndPoint ep)
        {
            if (pkt == null || ep == null) return;
            SendToEndpoint(pkt, ep);
        }

        void PunchLoop()
        {
            Random r = new Random();
            while (!closed)
            {
                Thread.Sleep(40);
                List<PunchState> expired = null;
                List<PunchState> actives = null;
                lock (regLock)
                {
                    if (punches.Count == 0) continue;
                    foreach (PunchState ps in punches.Values)
                    {
                        if (Util.Now() - ps.Start > ps.TimeoutMs) { if (expired == null) expired = new List<PunchState>(); expired.Add(ps); }
                        else { if (actives == null) actives = new List<PunchState>(); actives.Add(ps); }
                    }
                    if (expired != null) foreach (PunchState ps in expired) punches.Remove(ps.Tag);
                }
                if (expired != null) foreach (PunchState ps in expired) { Action f = ps.OnFail; if (f != null) { try { f(); } catch { } } }
                if (actives != null)
                {
                    foreach (PunchState ps in actives) { SendPunchNow(ps, r); SendPunchNow(ps, r); }
                }
            }
        }

        void RxLoop()
        {
            byte[] buf = new byte[65535];
            while (!closed)
            {
                try
                {
                    EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                    int n = sock.ReceiveFrom(buf, ref from);
                    HandleDatagram(buf, n, (IPEndPoint)from);
                }
                catch (SocketException) { try { Thread.Sleep(1); } catch { } }
                catch (ObjectDisposedException) { return; }
                catch (Exception ex) { Log("UDP 接收异常: " + ex.Message); }
            }
        }

        void RxLoop6()
        {
            byte[] buf = new byte[65535];
            while (!closed)
            {
                try
                {
                    Socket s6 = sock6;
                    if (s6 == null) return;
                    EndPoint from = new IPEndPoint(IPAddress.IPv6Any, 0);
                    int n = s6.ReceiveFrom(buf, ref from);
                    HandleDatagram(buf, n, (IPEndPoint)from);
                }
                catch (SocketException) { try { Thread.Sleep(1); } catch { } }
                catch (ObjectDisposedException) { return; }
                catch (Exception ex) { if (!closed) Log("IPv6 UDP 接收异常: " + ex.Message); }
            }
        }

        void HandleDatagram(byte[] buf, int n, IPEndPoint ep)
        {
            if (n < 7) return;
            if (buf[0] != Magic[0] || buf[1] != Magic[1]) return;
            byte kind = buf[2];
            uint tag = Frame.GetU32(buf, 3);
            if (kind == KindNotify)
            {
                // 对端通过 UDP 直接告知“已收到我方打洞包”：立即确认双向可达，无需等待 MQTT 回告
                Action ack = null;
                lock (regLock)
                {
                    PunchState psn;
                    if (punches.TryGetValue(tag, out psn)) ack = psn.OnPeerAck;
                }
                if (ack != null) { try { ack(); } catch { } }
                return;
            }
            ReliableUdpChannel ch = null;
            PunchState confirmed = null;
            lock (regLock)
            {
                if (channels.ContainsKey(tag)) ch = channels[tag];
                else if (punches.ContainsKey(tag))
                {
                    // 收到对端数据包：通知上层“已打通”，但继续打洞直到上层明确取消
                    // （避免一方停止发 punch，另一方永远收不到对端直连包）
                    PunchState ps = punches[tag];
                    if (!ps.Notified) { ps.Notified = true; confirmed = ps; }
                }
            }
            if (ch != null) { ch.OnPacket(buf, 0, n, ep); return; }
            if (confirmed != null)
            {
                Action<IPEndPoint> cb = confirmed.OnConfirmed;
                if (cb != null) { try { cb(ep); } catch { } }
                lock (regLock) { if (channels.ContainsKey(tag)) ch = channels[tag]; }
                if (ch != null) ch.OnPacket(buf, 0, n, ep);
            }
        }

        public void Close()
        {
            closed = true;
            try { sock.Close(); } catch { }
            try { if (sock6 != null) sock6.Close(); } catch { }
        }
    }

    /// <summary>点对点直连通道：UDP 之上的可靠有序帧传输（消息分片 + 累计 ACK + 选择确认 + 重传）。</summary>
    public class ReliableUdpChannel : IFrameChannel
    {
        const int MagicLen = 2;
        const int HeaderLen = 15;          // 2 magic + 1 kind + 4 tag + 4 seq/pktId + 2 fragIdx + 2 fragCount
        const int MaxPayload = 1100;       // 单片数据大小
        const int Window = 128;            // 未确认消息窗口（1 条确认即释放；足够跑满高速局域网 TCP 隧道）
        const int MaxFrags = 64;
        const byte KindData = 2, KindAck = 3, KindUnrel = 4;   // KindUnrel：不可靠单包/分片（虚拟网卡 IP 包专用，不重传）

        readonly UdpHub hub;
        readonly uint tag;
        readonly Action<byte[]> sendFn;
        readonly string kind;
        readonly SessionCrypto crypto;
        IPEndPoint remote;
        readonly BlockingCollection<byte[]> incoming = new BlockingCollection<byte[]>();
        readonly BlockingCollection<byte[]> outQueue = new BlockingCollection<byte[]>();

        class OutMsg
        {
            public uint Seq;
            public byte[][] Frags;
            public int LastSent;
            public int FirstSent;
            public int Rto;
            public bool Retx;
        }

        volatile int rttVal = -1;
        volatile int lossVal = 0;
        int sentCount;
        int retxCount;
        int rtoBase = 200;   // 自适应 RTO 基准（由 ACK 往返样本的 SRTT + 4×RTTVAR 计算，限制在 40~700ms）
        int srtt = -1;
        int rttvar = 0;
        readonly object statLock = new object();

        readonly object sendLock = new object();
        readonly Dictionary<uint, OutMsg> unacked = new Dictionary<uint, OutMsg>();
        uint nextSeq = 1;

        readonly object recvLock = new object();
        uint expected = 1;
        readonly Dictionary<uint, byte[][]> rFrags = new Dictionary<uint, byte[][]>();
        readonly Dictionary<uint, int> rGot = new Dictionary<uint, int>();
        readonly Dictionary<uint, byte[]> rComplete = new Dictionary<uint, byte[]>();
        // 不可靠分片重组（IPPKT 专用）
        class UnrelMsg { public byte[][] Frags; public int Got; public int T0; }
        readonly Dictionary<uint, UnrelMsg> rUnrel = new Dictionary<uint, UnrelMsg>();
        int nextUnrelId;

        volatile bool needAck;
        volatile bool closed;
        volatile bool dead;
        int lastRecv;
        int lastSentAny;
        int initialDeadMs;
        bool receivedAny;
        Thread txThread;
        Thread timerThread;

        public string Kind { get { return kind; } }
        public BlockingCollection<byte[]> Incoming { get { return incoming; } }
        public int RttMs { get { return rttVal; } }
        public int LossPercent { get { return lossVal; } }
        public event Action OnDead;
        public bool IsDead { get { return dead; } }

        public ReliableUdpChannel(UdpHub hub, uint tag, IPEndPoint remote, SessionCrypto crypto = null)
        {
            this.hub = hub; this.tag = tag; this.remote = remote; this.kind = "direct"; this.crypto = crypto;
            lastRecv = Util.Now(); lastSentAny = Util.Now();
            hub.Register(tag, this);
            txThread = new Thread(TxLoop); Util.BoostNetThread(txThread); txThread.Start();
            timerThread = new Thread(TimerLoop); Util.BoostNetThread(timerThread); timerThread.Start();
        }

        /// <summary>不依赖 UdpHub 的构造：上层给出一个“发送数据报”的回调（用于 Epic 网络 / EOS P2P 等外部通道）。</summary>
        public ReliableUdpChannel(string kind, Action<byte[]> sendFn, SessionCrypto crypto = null, int initialDeadMs = 0)
        {
            this.hub = null; this.tag = 0; this.remote = null; this.sendFn = sendFn; this.kind = kind; this.crypto = crypto; this.initialDeadMs = initialDeadMs;
            lastRecv = Util.Now(); lastSentAny = Util.Now();
            txThread = new Thread(TxLoop); Util.BoostNetThread(txThread); txThread.Start();
            timerThread = new Thread(TimerLoop); Util.BoostNetThread(timerThread); timerThread.Start();
        }

        void SendRaw(byte[] pkt)
        {
            if (hub != null) { try { hub.SendPacket(tag, pkt, remote); } catch { } }
            else if (sendFn != null) { try { sendFn(pkt); } catch { } }
        }

        public void Send(byte[] frame)
        {
            if (closed || frame == null) return;
            // 虚拟网卡 IP 包走不可靠快速路径：不排队、不占窗口、不重传，丢包交给 TCP/游戏协议自行恢复，
            // 避免一个包丢失导致后续所有包被队头阻塞（可靠通道仍用于 OPEN/DATA/PORTS 等控制帧）。
            if (frame.Length > 0 && (frame[0] == Frame.IPPKT || frame[0] == Frame.UDP)) { SendUnreliable(frame); return; }
            try { outQueue.Add(frame); } catch { }
        }

        void SendUnreliable(byte[] frame)
        {
            if (crypto != null) frame = crypto.Encrypt(frame);
            int len = frame.Length;
            int fragCount = (len + MaxPayload - 1) / MaxPayload;
            if (fragCount < 1) fragCount = 1;
            if (fragCount > MaxFrags) return;
            uint id = (uint)Interlocked.Increment(ref nextUnrelId);
            if (fragCount == 1)
            {
                byte[] p = new byte[HeaderLen + len];
                p[0] = (byte)'P'; p[1] = (byte)'L'; p[2] = KindUnrel;
                Frame.PutU32(p, 3, tag);
                Frame.PutU32(p, 7, id);
                Frame.PutU16(p, 11, 0);
                Frame.PutU16(p, 13, 1);
                Buffer.BlockCopy(frame, 0, p, HeaderLen, len);
                SendRaw(p);
                lastSentAny = Util.Now();
                return;
            }
            for (int i = 0; i < fragCount; i++)
            {
                int off = i * MaxPayload;
                int n = Math.Min(MaxPayload, len - off);
                byte[] p = new byte[HeaderLen + n];
                p[0] = (byte)'P'; p[1] = (byte)'L'; p[2] = KindUnrel;
                Frame.PutU32(p, 3, tag);
                Frame.PutU32(p, 7, id);
                Frame.PutU16(p, 11, i);
                Frame.PutU16(p, 13, fragCount);
                Buffer.BlockCopy(frame, off, p, HeaderLen, n);
                SendRaw(p);
            }
            lastSentAny = Util.Now();
        }

        static byte[] MakePacket(byte kind, uint tag, byte[] payload, int off, int len)
        {
            byte[] p = new byte[7 + len]; // 2 magic + 1 kind + 4 tag + payload
            p[0] = (byte)'P'; p[1] = (byte)'L'; p[2] = kind;
            Frame.PutU32(p, 3, tag);
            if (len > 0) Buffer.BlockCopy(payload, off, p, 7, len);
            return p;
        }

        void TxLoop()
        {
            while (!closed)
            {
                byte[] msg;
                try { msg = outQueue.Take(); } catch { return; }
                if (crypto != null) msg = crypto.Encrypt(msg);
                lock (sendLock)
                {
                    while (unacked.Count >= Window && !closed) Monitor.Wait(sendLock, 300);
                    if (closed) return;
                }
                int fragCount = (msg.Length + MaxPayload - 1) / MaxPayload;
                if (fragCount < 1) fragCount = 1;
                if (fragCount > MaxFrags)
                {
                    // 超大帧：截断（上层帧最大 8KB 左右，不会走到这里）
                    fragCount = MaxFrags;
                    byte[] cut = new byte[MaxFrags * MaxPayload];
                    Buffer.BlockCopy(msg, 0, cut, 0, Math.Min(msg.Length, cut.Length));
                    msg = cut;
                }
                uint seq;
                lock (sendLock) { seq = nextSeq++; }
                byte[][] frags = new byte[fragCount][];
                for (int i = 0; i < fragCount; i++)
                {
                    int off = i * MaxPayload;
                    int len = Math.Min(MaxPayload, msg.Length - off);
                    byte[] f = new byte[HeaderLen + len];
                    f[0] = (byte)'P'; f[1] = (byte)'L'; f[2] = 2; // DATA
                    Frame.PutU32(f, 3, tag);
                    Frame.PutU32(f, 7, seq);
                    Frame.PutU16(f, 11, i);
                    Frame.PutU16(f, 13, fragCount);
                    Buffer.BlockCopy(msg, off, f, HeaderLen, len);
                    frags[i] = f;
                }
                OutMsg om = new OutMsg();
                lock (sendLock)
                {
                    om.Seq = seq;
                    om.Frags = frags;
                    om.Rto = rtoBase;
                    om.FirstSent = Util.Now();
                    unacked[om.Seq] = om;
                    lock (statLock)
                    {
                        sentCount++;
                        if (sentCount > 500) { sentCount >>= 1; retxCount >>= 1; }
                        lossVal = Math.Min(100, retxCount * 100 / (sentCount + retxCount));
                    }
                }
                SendMsg(om);
            }
        }

        void SendMsg(OutMsg om)
        {
            for (int i = 0; i < om.Frags.Length; i++) SendRaw(om.Frags[i]);
            om.LastSent = Util.Now();
            lastSentAny = Util.Now();
        }

        void SendAck()
        {
            uint exp;
            ulong sack = 0;
            lock (recvLock)
            {
                exp = expected;
                // 只遍历已到达的乱序完整消息（通常 0~几个），不再固定扫描 64 个位
                foreach (uint s in rComplete.Keys)
                {
                    if (s > exp && s <= exp + 64) sack |= 1UL << (int)(s - exp - 1);
                }
            }
            byte[] p = new byte[7 + 12];
            p[0] = (byte)'P'; p[1] = (byte)'L'; p[2] = 3;
            Frame.PutU32(p, 3, tag);
            Frame.PutU32(p, 7, exp);
            for (int i = 0; i < 8; i++) p[11 + i] = (byte)(sack >> (56 - i * 8));
            SendRaw(p); lastSentAny = Util.Now();
        }

        void TimerLoop()
        {
            while (!closed)
            {
                Thread.Sleep(2); // 配合 1ms 系统定时器精度：重传检查粒度 2ms，降低丢包恢复延迟
                try
                {
                    int now = Util.Now();
                    List<OutMsg> retx = null;
                    lock (sendLock)
                    {
                        foreach (OutMsg om in unacked.Values)
                        {
                            if (now - om.LastSent > om.Rto)
                            {
                                if (retx == null) retx = new List<OutMsg>();
                                retx.Add(om);
                            }
                        }
                    }
                    if (retx != null)
                    {
                        foreach (OutMsg om in retx)
                        {
                            om.Rto = Math.Min(om.Rto * 2, 800);
                            if (!om.Retx) { om.Retx = true; lock (statLock) { retxCount++; lossVal = Math.Min(100, retxCount * 100 / (sentCount + retxCount)); } }
                            SendMsg(om);
                        }
                    }
                    if (needAck) { needAck = false; SendAck(); }
                    if (now - lastSentAny > 1500) SendAck();
                    // 清理超时未收齐的不可靠分片（丢失的分片不会重传）
                    lock (recvLock)
                    {
                        if (rUnrel.Count > 0)
                        {
                            List<uint> stale = null;
                            foreach (KeyValuePair<uint, UnrelMsg> kv in rUnrel)
                            {
                                if (now - kv.Value.T0 > 600) { if (stale == null) stale = new List<uint>(); stale.Add(kv.Key); }
                            }
                            if (stale != null) foreach (uint k in stale) rUnrel.Remove(k);
                        }
                    }
                    int deadLimit = receivedAny ? 15000 : (initialDeadMs > 0 ? initialDeadMs : 15000);
                    if (now - lastRecv > deadLimit && !dead) // 空闲时每 1.5 秒有 ACK 保活：15 秒无任何对端包才判定直连/Epic 失效，给弱网抖动更多恢复时间
                    {
                        dead = true;
                        Action h = OnDead; if (h != null) { try { h(); } catch { } }
                    }
                }
                catch { }
            }
        }

        public void OnPacketDirect(byte[] data) { if (data != null) OnPacket(data, 0, data.Length, null); }

        public void OnPacket(byte[] data, IPEndPoint ep)
        {
            if (data == null) return;
            OnPacket(data, 0, data.Length, ep);
        }

        /// <summary>从接收缓冲区 [off, off+len) 解析数据包（免去每个包一次整包拷贝）。</summary>
        public void OnPacket(byte[] buf, int off, int len, IPEndPoint ep)
        {
            if (closed) return;
            if (len < 7) return;
            if (Frame.GetU32(buf, off + 3) != tag) return;
            byte kind = buf[off + 2];
            lastRecv = Util.Now();
            receivedAny = true;
            if (ep != null) remote = ep; // 允许 NAT 映射变化
            if (kind == KindUnrel) // 不可靠快速包：单包直投递 / 多分片尽力重组，不 ACK、不重传
            {
                if (len < HeaderLen) return;
                uint id = Frame.GetU32(buf, off + 7);
                int fragIdx = Frame.GetU16(buf, off + 11);
                int fragCount = Frame.GetU16(buf, off + 13);
                if (fragCount < 1 || fragCount > MaxFrags || fragIdx >= fragCount) return;
                int plen = len - HeaderLen;
                if (plen < 0) return;
                if (fragCount == 1)
                {
                    byte[] one;
                    if (crypto == null)
                    {
                        one = new byte[plen];
                        if (plen > 0) Buffer.BlockCopy(buf, off + HeaderLen, one, 0, plen);
                    }
                    else one = crypto.Decrypt(buf, off + HeaderLen, plen);
                    if (one != null) { try { incoming.Add(one); } catch { } }
                    return;
                }
                byte[] done = null;
                lock (recvLock)
                {
                    // 防内存膨胀：优先清掉 600ms 前的过期重组项，仍超限时只淘汰最早的一个，不再整表清空（避免误杀在途分片）
                    if (rUnrel.Count >= 1024)
                    {
                        uint oldestKey = 0; int oldestT = int.MaxValue;
                        List<uint> stale0 = null;
                        foreach (KeyValuePair<uint, UnrelMsg> kv0 in rUnrel)
                        {
                            if (lastRecv - kv0.Value.T0 > 600) { if (stale0 == null) stale0 = new List<uint>(); stale0.Add(kv0.Key); }
                            else if (kv0.Value.T0 < oldestT) { oldestT = kv0.Value.T0; oldestKey = kv0.Key; }
                        }
                        if (stale0 != null) foreach (uint k0 in stale0) rUnrel.Remove(k0);
                        if (rUnrel.Count >= 1024 && oldestT != int.MaxValue) rUnrel.Remove(oldestKey);
                    }
                    UnrelMsg um;
                    if (!rUnrel.TryGetValue(id, out um))
                    {
                        um = new UnrelMsg();
                        um.Frags = new byte[fragCount][];
                        um.T0 = lastRecv;
                        rUnrel[id] = um;
                    }
                    if (um.Frags.Length != fragCount) return;
                    if (um.Frags[fragIdx] == null)
                    {
                        // 加密时先重组完整密文，再整包解密校验（不能逐片解密）
                        byte[] piece = new byte[plen];
                        if (plen > 0) Buffer.BlockCopy(buf, off + HeaderLen, piece, 0, plen);
                        um.Frags[fragIdx] = piece;
                        um.Got++;
                    }
                    if (um.Got == fragCount)
                    {
                        rUnrel.Remove(id);
                        int total = 0;
                        for (int i = 0; i < fragCount; i++) total += um.Frags[i].Length;
                        done = new byte[total];
                        int o2 = 0;
                        for (int i = 0; i < fragCount; i++) { Buffer.BlockCopy(um.Frags[i], 0, done, o2, um.Frags[i].Length); o2 += um.Frags[i].Length; }
                        if (crypto != null) done = crypto.Decrypt(done, 0, done.Length);
                    }
                }
                if (done != null) { try { incoming.Add(done); } catch { } }
                return;
            }
            if (kind == KindData) // DATA
            {
                if (len < HeaderLen) return;
                uint seq = Frame.GetU32(buf, off + 7);
                int fragIdx = Frame.GetU16(buf, off + 11);
                int fragCount = Frame.GetU16(buf, off + 13);
                if (fragCount < 1 || fragCount > MaxFrags || fragIdx >= fragCount) return;
                int plen = len - HeaderLen;
                bool ackNow = false;
                lock (recvLock)
                {
                    if (seq < expected) { needAck = true; ackNow = true; }
                    else if (seq <= expected + 4096)
                    {
                    byte[][] arr;
                    if (!rFrags.TryGetValue(seq, out arr))
                    {
                        arr = new byte[fragCount][];
                        rFrags[seq] = arr;
                        rGot[seq] = 0;
                    }
                    if (arr.Length != fragCount) return;
                    if (arr[fragIdx] == null)
                    {
                        // 先按原始分片重组完整密文，收齐后再整包解密并校验 HMAC
                        byte[] piece = new byte[plen];
                        if (plen > 0) Buffer.BlockCopy(buf, off + HeaderLen, piece, 0, plen);
                        arr[fragIdx] = piece;
                        rGot[seq] = rGot[seq] + 1;
                    }
                    if (rGot[seq] == fragCount)
                    {
                        int total = 0;
                        for (int i = 0; i < fragCount; i++) total += arr[i].Length;
                        byte[] full = new byte[total];
                        int o2 = 0;
                        for (int i = 0; i < fragCount; i++) { Buffer.BlockCopy(arr[i], 0, full, o2, arr[i].Length); o2 += arr[i].Length; }
                        rFrags.Remove(seq); rGot.Remove(seq);
                        if (crypto != null) full = crypto.Decrypt(full, 0, full.Length);
                        if (full != null)
                        {
                            rComplete[seq] = full;
                            while (rComplete.ContainsKey(expected))
                            {
                                byte[] m = rComplete[expected];
                                rComplete.Remove(expected);
                                expected++;
                                try { incoming.Add(m); } catch { }
                            }
                            needAck = true;
                            ackNow = true;
                        }
                    }
                    }
                }
                // 收到完整消息后立刻回 ACK（不再等 25ms 定时器），显著降低可靠通道往返等待
                if (ackNow) { needAck = false; SendAck(); }
            }
            else if (kind == KindAck) // ACK
            {
                if (len < 19) return;
                uint ackNext = Frame.GetU32(buf, off + 7);
                ulong sack = 0;
                for (int i = 0; i < 8; i++) sack = (sack << 8) | buf[off + 11 + i];
                List<OutMsg> fastRetx = null;
                lock (sendLock)
                {
                    List<uint> done = null;
                    uint sackMax = 0;
                    int now = Util.Now();
                    foreach (uint s in unacked.Keys)
                    {
                        bool ok = (s < ackNext);
                        if (s >= ackNext + 1 && s <= ackNext + 64)
                        {
                            int bit = (int)(s - (ackNext + 1));
                            if ((sack & (1UL << bit)) != 0) { ok = true; if (s > sackMax) sackMax = s; }
                        }
                        if (ok) { if (done == null) done = new List<uint>(); done.Add(s); }
                    }
                    if (done != null)
                    {
                        foreach (uint s in done)
                        {
                            OutMsg om;
                            if (unacked.TryGetValue(s, out om) && !om.Retx && om.FirstSent > 0)
                            {
                                int sample = now - om.FirstSent;
                                if (sample >= 0 && sample < 60000)
                                {
                                    int cur = rttVal;
                                    rttVal = cur < 0 ? sample : (cur * 7 + sample) / 8;
                                    if (srtt < 0) { srtt = sample; rttvar = sample / 2; }
                                    else
                                    {
                                        int diff = Math.Abs(srtt - sample);
                                        rttvar = (rttvar * 3 + diff) / 4;
                                        srtt = (srtt * 7 + sample) / 8;
                                    }
                                    int rto = srtt + Math.Max(25, rttvar * 4);
                                    if (rto < 40) rto = 40;
                                    if (rto > 700) rto = 700;
                                    rtoBase = rto;
                                }
                            }
                            unacked.Remove(s);
                        }
                        Monitor.PulseAll(sendLock);
                    }
                    // 快速重传：SACK 表明后面的消息已到达，说明 sackMax 之前存在丢包，不必干等 RTO（250ms→600ms）
                    // 只对“发出已超过 25ms”的消息重传，避免 RTT 内的正常在途包被误重发
                    if (sackMax > 0)
                    {
                        // 快速重传阈值随 RTT 自适应（约 3/4 RTT，最小 12ms），避免高延迟链路上把仍在途的消息误重发
                        int fastThresh = srtt > 0 ? Math.Max(12, srtt * 3 / 4) : 25;
                        foreach (OutMsg om in unacked.Values)
                        {
                            if (om.Seq < sackMax && now - om.LastSent >= fastThresh)
                            {
                                om.LastSent = now;
                                if (fastRetx == null) fastRetx = new List<OutMsg>();
                                fastRetx.Add(om);
                            }
                        }
                    }
                }
                if (fastRetx != null)
                {
                    foreach (OutMsg om in fastRetx)
                    {
                        try
                        {
                            if (!om.Retx)
                            {
                                om.Retx = true;
                                lock (statLock) { retxCount++; lossVal = Math.Min(100, retxCount * 100 / (sentCount + retxCount)); }
                            }
                            for (int i = 0; i < om.Frags.Length; i++) SendRaw(om.Frags[i]);
                            lastSentAny = Util.Now();
                        }
                        catch { }
                    }
                }
            }
        }

        public void Close()
        {
            if (closed) return;
            closed = true;
            if (hub != null) hub.Unregister(tag);
            try { outQueue.CompleteAdding(); } catch { }
            try { incoming.CompleteAdding(); } catch { }
            lock (sendLock) { try { Monitor.PulseAll(sendLock); } catch { } }
        }
    }

    /// <summary>断线自动降级中继：把主通道（直连 / Epic P2P）和备用通道（服务器中继）包成一个逻辑通道。
    /// 发送始终走 active（初始为主通道）；主通道 6 秒收不到对端数据触发 OnDead 时自动切到备用通道发送，
    /// 同时继续转发主通道残留数据，保证切换瞬间不乱序不丢帧。备用通道也失效时才向上抛 OnDead。</summary>
    public class FailoverChannel : IFrameChannel
    {
        readonly IFrameChannel primary;
        readonly IFrameChannel backup;
        readonly BlockingCollection<byte[]> incoming = new BlockingCollection<byte[]>();
        volatile IFrameChannel active;
        volatile bool closed;
        volatile bool primaryEnded;
        volatile bool backupEnded;
        int switched;
        int deadFired;
        int switchedCount;
        Thread pump;

        public event Action OnDead;
        public event Action<string> OnSwitched;
        /// <summary>发生过几次降级（0/1）。</summary>
        public int SwitchedCount { get { return switchedCount; } }
        public IFrameChannel Active { get { return active; } }

        public FailoverChannel(IFrameChannel primary, IFrameChannel backup)
        {
            this.primary = primary;
            this.backup = backup;
            active = primary;
            primary.OnDead += delegate { if (closed) return; SwitchToBackup("primary-dead"); };
            backup.OnDead += delegate
            {
                if (closed) return;
                if (active == backup) FireDead();
            };
            pump = new Thread(PumpLoop); Util.BoostNetThread(pump); pump.Start();
        }

        static bool TryRead(IFrameChannel ch, int ms, out byte[] frame)
        {
            frame = null;
            try { return ch.Incoming.TryTake(out frame, ms); }
            catch (ObjectDisposedException) { return false; }
            catch (InvalidOperationException) { return false; }
            catch { return false; }
        }

        void PumpLoop()
        {
            // 事件驱动转发：阻塞等待任一通道来帧立即唤醒（不再 1ms 轮询休眠），
            // 降低直连 / Epic 通道每包 0~1ms 的转发抖动，同时空闲时几乎不占 CPU
            BlockingCollection<byte[]>[] waitBoth = null;
            while (!closed)
            {
                byte[] f;
                bool got = false;
                if (!primaryEnded)
                {
                    if (TryRead(primary, 0, out f))
                    {
                        if (f != null) { try { incoming.Add(f); } catch { return; } got = true; }
                    }
                    else if (primary.Incoming.IsAddingCompleted) primaryEnded = true;
                }
                if (!got && !backupEnded)
                {
                    if (TryRead(backup, 0, out f))
                    {
                        if (f != null)
                        {
                            // 备用通道收到对端应用数据，说明对端已切到中继：本端同步切换发送方向（避免继续往失效主通道发）
                            if (active != backup) SwitchToBackup("backup-active");
                            try { incoming.Add(f); } catch { return; }
                            got = true;
                        }
                    }
                    else if (backup.Incoming.IsAddingCompleted) backupEnded = true;
                }
                if (got) continue;
                if (primaryEnded && backupEnded) return;
                try
                {
                    byte[] any = null;
                    if (!primaryEnded && !backupEnded)
                    {
                        if (waitBoth == null) waitBoth = new BlockingCollection<byte[]>[] { primary.Incoming, backup.Incoming };
                        int idx = BlockingCollection<byte[]>.TryTakeFromAny(waitBoth, out any, 200);
                        if (idx == 1 && any != null && active != backup) SwitchToBackup("backup-active");
                    }
                    else if (!primaryEnded)
                    {
                        primary.Incoming.TryTake(out any, 200);
                    }
                    else if (!backupEnded)
                    {
                        backup.Incoming.TryTake(out any, 200);
                        if (any != null && active != backup) SwitchToBackup("backup-active");
                    }
                    if (any != null) { try { incoming.Add(any); } catch { return; } }
                }
                catch (ObjectDisposedException) { return; }
                catch (InvalidOperationException) { waitBoth = null; } // 某通道已 CompleteAdding：回到循环顶部重新判定
                catch { try { Thread.Sleep(1); } catch { } }
            }
        }

        public void SwitchToBackup(string reason)
        {
            if (closed) return;
            if (Interlocked.Exchange(ref switched, 1) != 0) return;
            IFrameChannel old = active;
            if (backup == null || backup == old) { FireDead(); return; }
            active = backup;
            Interlocked.Increment(ref switchedCount);
            Action<string> cb = OnSwitched;
            if (cb != null) { try { cb(reason ?? "primary-dead"); } catch { } }
        }

        void FireDead()
        {
            if (closed) return;
            if (Interlocked.Exchange(ref deadFired, 1) != 0) return;
            Action h = OnDead; if (h != null) { try { h(); } catch { } }
        }

        public string Kind { get { IFrameChannel a = active; return a == null ? "relay" : a.Kind; } }
        public BlockingCollection<byte[]> Incoming { get { return incoming; } }
        public int RttMs { get { IFrameChannel a = active; return a == null ? -1 : a.RttMs; } }
        public int LossPercent { get { IFrameChannel a = active; return a == null ? -1 : a.LossPercent; } }

        public void Send(byte[] frame)
        {
            if (closed || frame == null) return;
            IFrameChannel a = active;
            if (a != null) a.Send(frame);
        }

        public void Close()
        {
            if (closed) return;
            closed = true;
            try { primary.Close(); } catch { }
            try { if (backup != null) backup.Close(); } catch { }
            try { incoming.CompleteAdding(); } catch { }
        }
    }
}