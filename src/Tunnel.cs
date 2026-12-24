using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace PlayLink
{
    /// <summary>
    /// 端口隧道核心：把帧通道上的 OPEN/DATA/UDP 等帧还原成本机 TCP 连接 / UDP 会话。
    /// 房主模式：收到 OPEN 后连接本机 127.0.0.1:port（游戏正在监听的端口）。
    /// 朋友模式：在本机监听同样的端口，把游戏流量转发给房主。
    /// </summary>
    public class StreamManager
    {
        readonly bool isHost;
        readonly string targetHost;
        readonly string bindAddr;
        readonly List<PortMap> ports;
        readonly Action<string> log;
        IFrameChannel channel;
        Thread dispatchThread;
        volatile bool closed;
        uint nextSid = 1;
        readonly object sidLock = new object();
        readonly ConcurrentDictionary<uint, StreamEntry> streams = new ConcurrentDictionary<uint, StreamEntry>();
        readonly ConcurrentDictionary<string, uint> udpGuestByRemote = new ConcurrentDictionary<string, uint>();
        // 房主侧：OPEN 之后、到本机游戏连接建立完成之前先到的 DATA 帧暂存于此（直连低延迟时很常见）
        readonly ConcurrentDictionary<uint, List<byte[]>> earlyData = new ConcurrentDictionary<uint, List<byte[]>>();
        // 直连快速通道下 UDP 数据报可能早于 OPEN 帧到达房主，先暂存，OPEN 建立后立即补发
        readonly ConcurrentDictionary<uint, List<byte[]>> earlyUdp = new ConcurrentDictionary<uint, List<byte[]>>();
        readonly object routeLock = new object(); // 保护 streams 查找与 earlyData 交接，避免建立瞬间数据乱序/丢失
        public volatile bool ReadySeen; // 收到对端 READY 帧（Epic 通道握手确认）
        readonly List<TcpListener> listeners = new List<TcpListener>();
        readonly List<UdpClient> udpListeners = new List<UdpClient>();
        public event Action OnFatal;
        /// <summary>虚拟网卡模式：通道上收到的 IP 包帧交给这里处理（由 VnicHost / VnicGuest 设置）。</summary>
        public Action<byte[]> ExtraFrameHandler;
        long bytesUp, bytesDown;
        /// <summary>经隧道发送/接收的字节数（含帧头，用于流量统计）。</summary>
        public long BytesUp { get { return Interlocked.Read(ref bytesUp); } }
        public long BytesDown { get { return Interlocked.Read(ref bytesDown); } }

        void SendRaw(byte[] frame)
        {
            if (frame == null) return;
            IFrameChannel ch = channel;
            if (ch == null) return;
            Interlocked.Add(ref bytesUp, frame.Length);
            ch.Send(frame);
        }

        /// <summary>通过当前隧道通道发一个虚拟网卡 IP 包帧（多线程安全由通道保证）。</summary>
        public void SendIpPacket(byte[] pkt)
        {
            if (closed || channel == null || pkt == null) return;
            SendRaw(Frame.IpPkt(pkt));
        }

        /// <summary>把已带 IPPKT 前缀的帧直接交给通道（零二次拷贝；用于房主在多位朋友之间转发同一 IP 包）。</summary>
        public void SendIpFrame(byte[] frame)
        {
            if (closed || channel == null || frame == null) return;
            SendRaw(frame);
        }

        class StreamEntry
        {
            public uint Sid;
            public bool Udp;
            public int Port;
            public TcpClient Tcp;
            public NetworkStream Net;
            public BlockingCollection<byte[]> WriteQueue;
            public UdpClient GameUdp;          // 房主侧：连向本机游戏的 UDP
            public IPEndPoint GuestUdpRemote;  // 朋友侧：游戏发来的来源地址
            public UdpClient GuestListener;    // 朋友侧：本地监听套接字缓存（避免每个回包线性查找）
            public volatile bool ReadDone;
            public volatile bool WriteDone;
        }

        public StreamManager(IFrameChannel channel, bool isHost, string targetHost, string bindAddr, List<PortMap> ports, Action<string> log)
        {
            this.channel = channel; this.isHost = isHost; this.targetHost = targetHost; this.bindAddr = bindAddr;
            this.ports = ports; this.log = log;
            this.channel.OnDead += OnChannelDead;
            dispatchThread = new Thread(DispatchLoop); Util.BoostNetThread(dispatchThread); dispatchThread.Start();
            if (!isHost) StartListeners();
        }

        void Log(string s) { if (log != null) log(s); }

        void OnChannelDead()
        {
            Log("通道超时断开");
            Action h = OnFatal; if (h != null) { try { h(); } catch { } }
        }

        uint AllocSid()
        {
            lock (sidLock) { uint s = nextSid; nextSid += 2; return s; }
        }

        // ---------------- 朋友侧：本地监听 ----------------
        void StartListeners()
        {
            foreach (PortMap pm in ports)
            {
                if (!pm.Udp)
                {
                    try
                    {
                        TcpListener l = new TcpListener(IPAddress.Parse(bindAddr), pm.Port);
                        l.Start();
                        listeners.Add(l);
                        TcpListener ll = l; int port = pm.Port;
                        Thread t = new Thread(delegate () { AcceptLoop(ll, port); }); Util.BoostNetThread(t); t.Start();
                        Log("本地监听 TCP " + bindAddr + ":" + pm.Port);
                    }
                    catch (Exception ex) { Log("监听 TCP " + pm.Port + " 失败: " + Friendly(ex)); }
                }
                else
                {
                    try
                    {
                        UdpClient u = new UdpClient(new IPEndPoint(IPAddress.Parse(bindAddr), pm.Port));
                        try { u.Client.IOControl(unchecked((int)0x9800000C), new byte[1], null); } catch { } // 关闭 UDP ConnectionReset 干扰
                        try { u.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.TypeOfService, 0xB8); } catch { }
                        udpListeners.Add(u);
                        UdpClient uu = u; int port = pm.Port;
                        Thread t = new Thread(delegate () { UdpListenLoop(uu, port); }); Util.BoostNetThread(t); t.Start();
                        Log("本地监听 UDP " + bindAddr + ":" + pm.Port);
                    }
                    catch (Exception ex) { Log("监听 UDP " + pm.Port + " 失败: " + Friendly(ex)); }
                }
            }
        }

        static string Friendly(Exception ex)
        {
            SocketException se = ex as SocketException;
            if (se != null && se.SocketErrorCode == SocketError.AddressAlreadyInUse) return "端口已被占用（游戏已开着这类程序？请先关掉占用该端口的程序）";
            return ex.Message;
        }

        void AcceptLoop(TcpListener l, int port)
        {
            while (!closed)
            {
                TcpClient c;
                try { c = l.AcceptTcpClient(); } catch { return; }
                try
                {
                    c.NoDelay = true;
                    uint sid = AllocSid();
                    StreamEntry e = new StreamEntry();
                    e.Sid = sid; e.Udp = false; e.Port = port; e.Tcp = c; e.Net = c.GetStream();
                    e.WriteQueue = new BlockingCollection<byte[]>();
                    streams[sid] = e;
                    SendRaw(Frame.Open(sid, false, port));
                    StartTcpPumps(e);
                }
                catch { try { c.Close(); } catch { } }
            }
        }

        void UdpListenLoop(UdpClient u, int port)
        {
            try
            {
                while (!closed)
                {
                    IPEndPoint remote = new IPEndPoint(IPAddress.Any, 0);
                    byte[] data;
                    try { data = u.Receive(ref remote); }
                    catch (SocketException se)
                    {
                        if (closed) return;
                        // 对端未监听时 Windows 会周期性报 ConnectionReset，只跳过本次继续等，不能退出循环
                        if (se.SocketErrorCode != SocketError.ConnectionReset) Thread.Sleep(2);
                        continue;
                    }
                    catch { return; }
                    string key = remote.ToString();
                    uint sid;
                    if (!udpGuestByRemote.TryGetValue(key, out sid))
                    {
                        sid = AllocSid();
                        StreamEntry e = new StreamEntry();
                        e.Sid = sid; e.Udp = true; e.Port = port; e.GuestUdpRemote = remote; e.GuestListener = u;
                        streams[sid] = e;
                        udpGuestByRemote[key] = sid;
                        SendRaw(Frame.Open(sid, true, port));
                    }
                    SendRaw(BuildUdp(sid, data));
                }
            }
            catch { }
        }

        static byte[] BuildUdp(uint sid, byte[] data)
        {
            byte[] b = new byte[5 + data.Length];
            b[0] = Frame.UDP;
            Frame.PutU32(b, 1, sid);
            Buffer.BlockCopy(data, 0, b, 5, data.Length);
            return b;
        }

        // ---------------- 帧分发 ----------------
        void DispatchLoop()
        {
            BlockingCollection<byte[]> inc = channel.Incoming;
            while (!closed)
            {
                byte[] f;
                try
                {
                    if (!inc.TryTake(out f, 300)) { if (closed) return; continue; }
                }
                catch { return; }
                if (f == null || f.Length < 1) continue;
                try { HandleFrame(f); } catch (Exception ex) { Log("处理帧异常: " + ex.Message); }
            }
        }

        void HandleFrame(byte[] f)
        {
            if (f == null || f.Length == 0) return;
            Interlocked.Add(ref bytesDown, f.Length);
            byte type = f[0];
            if (type == Frame.PORTS) return;
            if (type == Frame.READY) { ReadySeen = true; return; }
            if (type == Frame.IPPKT)
            {
                Action<byte[]> h = ExtraFrameHandler;
                if (h != null) { try { h(f); } catch { } }
                return;
            }
            if (f.Length < 5) return;
            uint sid = Frame.GetU32(f, 1);
            switch (type)
            {
                case Frame.OPEN:
                    if (!isHost) break;
                    if (f.Length < 8) break;
                    bool udp = f[5] == 2;
                    int port = (f[6] << 8) | f[7];
                    HandleOpen(sid, udp, port);
                    break;
                case Frame.OPENR:
                    break;
                case Frame.DATA:
                    {
                        StreamEntry e;
                        if (!streams.TryGetValue(sid, out e))
                        {
                            if (!isHost) break;
                            byte[] data = new byte[f.Length - 5];
                            Buffer.BlockCopy(f, 5, data, 0, data.Length);
                            lock (routeLock)
                            {
                                // 锁内复查：本机游戏连接可能刚建立完成，此时直接入队以保持字节顺序
                                if (streams.TryGetValue(sid, out e))
                                {
                                    if (e.WriteQueue != null && !e.WriteDone) { try { e.WriteQueue.Add(data); } catch { } }
                                }
                                else
                                {
                                    List<byte[]> l = earlyData.GetOrAdd(sid, delegate (uint k) { return new List<byte[]>(); });
                                    if (l.Count < 128) l.Add(data);
                                }
                            }
                            break;
                        }
                        if (e.WriteQueue != null && !e.WriteDone)
                        {
                            byte[] data = new byte[f.Length - 5];
                            Buffer.BlockCopy(f, 5, data, 0, data.Length);
                            try { e.WriteQueue.Add(data); } catch { }
                        }
                        break;
                    }
                case Frame.UDP:
                    {
                        StreamEntry e;
                        if (!streams.TryGetValue(sid, out e))
                        {
                            if (isHost)
                            {
                                // 游戏 UDP 走不可靠快速路径，可能比 OPEN 帧先到：暂存后在 HandleOpen 中按序补发
                                lock (routeLock)
                                {
                                    if (streams.TryGetValue(sid, out e))
                                    {
                                        byte[] d0 = new byte[f.Length - 5];
                                        Buffer.BlockCopy(f, 5, d0, 0, d0.Length);
                                        DeliverUdp(e, d0);
                                    }
                                    else
                                    {
                                        byte[] d0 = new byte[f.Length - 5];
                                        Buffer.BlockCopy(f, 5, d0, 0, d0.Length);
                                        List<byte[]> l = earlyUdp.GetOrAdd(sid, delegate (uint k) { return new List<byte[]>(); });
                                        if (l.Count < 64) l.Add(d0);
                                    }
                                }
                            }
                            break;
                        }
                        byte[] data = new byte[f.Length - 5];
                        Buffer.BlockCopy(f, 5, data, 0, data.Length);
                        DeliverUdp(e, data);
                        break;
                    }
                case Frame.FIN:
                    {
                        StreamEntry e;
                        if (streams.TryGetValue(sid, out e))
                        {
                            // 对端不再发送数据：把本地排队的数据写完后半关闭本端发送方向
                            if (e.WriteQueue != null && !e.WriteDone)
                            {
                                try { e.WriteQueue.CompleteAdding(); } catch { }
                            }
                            else
                            {
                                e.WriteDone = true;
                                CleanupIfDone(e);
                            }
                        }
                        break;
                    }
                case Frame.RST:
                    {
                        StreamEntry e;
                        if (streams.TryGetValue(sid, out e)) CloseEntry(e);
                        break;
                    }
            }
        }

        UdpClient FindListener(int port)
        {
            // 同一端口只有一个监听器，按顺序查找即可（端口数量很少）
            for (int i = 0; i < udpListeners.Count; i++) { try { if (((IPEndPoint)udpListeners[i].Client.LocalEndPoint).Port == port) return udpListeners[i]; } catch { } }
            return null;
        }

        void DeliverUdp(StreamEntry e, byte[] data)
        {
            if (e == null || data == null) return;
            if (isHost)
            {
                if (e.GameUdp != null) { try { e.GameUdp.Send(data, data.Length); } catch { } }
            }
            else if (e.GuestUdpRemote != null)
            {
                UdpClient u = e.GuestListener ?? FindListener(e.Port);
                if (u != null) { try { u.Send(data, data.Length, e.GuestUdpRemote); } catch { } }
            }
        }

        void FlushEarlyUdp(StreamEntry e)
        {
            List<byte[]> l;
            if (earlyUdp.TryRemove(e.Sid, out l))
            {
                foreach (byte[] b in l) DeliverUdp(e, b);
            }
        }

        // ---------------- 房主侧：连接本机游戏 ----------------
        void HandleOpen(uint sid, bool udp, int port)
        {
            bool allowed = false;
            foreach (PortMap pm in ports) { if (pm.Udp == udp && pm.Port == port) { allowed = true; break; } }
            if (!allowed)
            {
                Log("拒绝未授权端口请求: " + (udp ? "udp" : "tcp") + ":" + port);
                SendRaw(Frame.OpenR(sid, false));
                SendRaw(Frame.Simple(Frame.RST, sid));
                return;
            }
            if (!udp)
            {
                Thread t = new Thread(delegate () { HostConnectTcp(sid, port); }); Util.BoostNetThread(t); t.Start();
            }
            else
            {
                try
                {
                    UdpClient u = new UdpClient();
                    try { u.Client.IOControl(unchecked((int)0x9800000C), new byte[1], null); } catch { }
                    try { u.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.TypeOfService, 0xB8); } catch { }
                    u.Connect(targetHost, port);
                    StreamEntry e = new StreamEntry();
                    e.Sid = sid; e.Udp = true; e.Port = port; e.GameUdp = u;
                    lock (routeLock)
                    {
                        streams[sid] = e;
                        FlushEarlyUdp(e);
                    }
                    SendRaw(Frame.OpenR(sid, true));
                    Thread t = new Thread(delegate () { HostUdpRecvLoop(e); }); Util.BoostNetThread(t); t.Start();
                    Log("已转发 UDP :" + port + " → " + targetHost + ":" + port);
                }
                catch (Exception ex)
                {
                    Log("连接游戏 UDP " + port + " 失败: " + ex.Message);
                    SendRaw(Frame.OpenR(sid, false));
                    SendRaw(Frame.Simple(Frame.RST, sid));
                }
            }
        }

        void HostConnectTcp(uint sid, int port)
        {
            TcpClient c = new TcpClient();
            try
            {
                IAsyncResult ar = c.BeginConnect(targetHost, port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(4000) || !c.Connected)
                {
                    try { c.Close(); } catch { }
                    List<byte[]> drop; earlyData.TryRemove(sid, out drop);
                    List<byte[]> dropUdp; earlyUdp.TryRemove(sid, out dropUdp);
                    Log("连接本机游戏 TCP " + port + " 超时（请确认游戏已经开好房间并监听该端口）");
                    SendRaw(Frame.OpenR(sid, false));
                    SendRaw(Frame.Simple(Frame.RST, sid));
                    return;
                }
                c.EndConnect(ar);
                c.NoDelay = true;
                StreamEntry e = new StreamEntry();
                e.Sid = sid; e.Udp = false; e.Port = port; e.Tcp = c; e.Net = c.GetStream();
                e.WriteQueue = new BlockingCollection<byte[]>();
                lock (routeLock)
                {
                    streams[sid] = e;
                    FlushEarlyData(e);
                }
                SendRaw(Frame.OpenR(sid, true));
                StartTcpPumps(e);
                Log("已建立 TCP 隧道 :" + port);
            }
            catch (Exception ex)
            {
                try { c.Close(); } catch { }
                List<byte[]> drop2; earlyData.TryRemove(sid, out drop2);
                List<byte[]> dropUdp2; earlyUdp.TryRemove(sid, out dropUdp2);
                Log("连接本机游戏 TCP " + port + " 失败: " + ex.Message);
                SendRaw(Frame.OpenR(sid, false));
                SendRaw(Frame.Simple(Frame.RST, sid));
            }
        }

        void HostUdpRecvLoop(StreamEntry e)
        {
            IPEndPoint any = new IPEndPoint(IPAddress.Any, 0);
            while (!closed && e.GameUdp != null)
            {
                byte[] data;
                try { data = e.GameUdp.Receive(ref any); }
                catch (SocketException se)
                {
                    // 游戏还没回包时 Windows 会不断报 ConnectionReset（ICMP 端口不可达）；
                    // 原来这个 catch 在循环外，一次 reset 就会让该 UDP 流永久失去“游戏→朋友”方向，这里必须继续循环
                    if (closed) return;
                    if (se.SocketErrorCode != SocketError.ConnectionReset) Thread.Sleep(2);
                    continue;
                }
                catch { return; }
                try { SendRaw(BuildUdp(e.Sid, data)); } catch { return; }
            }
        }

        // ---------------- TCP 双向泵 ----------------
        void FlushEarlyData(StreamEntry e)
        {
            List<byte[]> l;
            if (earlyData.TryRemove(e.Sid, out l))
            {
                // 调用方持有 routeLock，此处直接按到达顺序入队
                foreach (byte[] b in l) { try { e.WriteQueue.Add(b); } catch { } }
            }
        }

        void StartTcpPumps(StreamEntry e)
        {
            Thread wt = new Thread(delegate () { WriteLoop(e); }); Util.BoostNetThread(wt); wt.Start();
            Thread rt = new Thread(delegate () { ReadLoop(e); }); Util.BoostNetThread(rt); rt.Start();
        }

        void WriteLoop(StreamEntry e)
        {
            bool writeFailed = false;
            try
            {
                while (!closed)
                {
                    byte[] first;
                    try { first = e.WriteQueue.Take(); } catch { break; }
                    // 尽量合并队列里已到达的小块，一次系统调用写入，提升大流量（文件/资源下载）吞吐
                    List<byte[]> batch = null;
                    int total = first.Length;
                    while (total < 65536)
                    {
                        byte[] more;
                        if (!e.WriteQueue.TryTake(out more)) break;
                        if (batch == null) { batch = new List<byte[]>(); batch.Add(first); }
                        batch.Add(more);
                        total += more.Length;
                    }
                    if (batch == null) e.Net.Write(first, 0, first.Length);
                    else
                    {
                        byte[] all = new byte[total];
                        int o = 0;
                        for (int i = 0; i < batch.Count; i++) { Buffer.BlockCopy(batch[i], 0, all, o, batch[i].Length); o += batch[i].Length; }
                        e.Net.Write(all, 0, total);
                    }
                }
                try { e.Tcp.Client.Shutdown(SocketShutdown.Send); } catch { }
            }
            catch { writeFailed = true; }
            if (writeFailed && !closed)
            {
                // 写本机连接失败：通知对端立即 RST 并关闭本地连接，避免半开连接残留
                try { SendRaw(Frame.Simple(Frame.RST, e.Sid)); } catch { }
                e.ReadDone = true;
                CloseEntry(e);
                return;
            }
            e.WriteDone = true;
            CleanupIfDone(e);
        }

        void ReadLoop(StreamEntry e)
        {
            byte[] buf = new byte[16000];
            try
            {
                while (!closed)
                {
                    int n = e.Net.Read(buf, 0, buf.Length);
                    if (n <= 0) break;
                    SendRaw(Frame.Data(e.Sid, buf, 0, n));
                }
            }
            catch { }
            e.ReadDone = true;
            try { SendRaw(Frame.Simple(Frame.FIN, e.Sid)); } catch { }
            CleanupIfDone(e);
        }

        void CleanupIfDone(StreamEntry e)
        {
            if (e.ReadDone && e.WriteDone) CloseEntry(e);
        }

        void CloseEntry(StreamEntry e)
        {
            StreamEntry dummy;
            streams.TryRemove(e.Sid, out dummy);
            try { if (e.Tcp != null) e.Tcp.Close(); } catch { }
            try { if (e.GameUdp != null) e.GameUdp.Close(); } catch { }
            if (e.WriteQueue != null) { try { e.WriteQueue.CompleteAdding(); } catch { } }
            if (!isHost && e.GuestUdpRemote != null)
            {
                uint d; udpGuestByRemote.TryRemove(e.GuestUdpRemote.ToString(), out d);
            }
        }

        public void Close()
        {
            if (closed) return;
            closed = true;
            foreach (TcpListener l in listeners) { try { l.Stop(); } catch { } }
            foreach (UdpClient u in udpListeners) { try { u.Close(); } catch { } }
            foreach (StreamEntry e in streams.Values) CloseEntry(e);
        }
    }
}