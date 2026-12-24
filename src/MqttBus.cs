using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace PlayLink
{
    /// <summary>
    /// 极简 MQTT 3.1.1 客户端（仅 QoS0 publish / subscribe），走 TLS。
    /// 用于房间信令与打洞失败时的数据中继。
    /// </summary>
    public class MqttBus
    {
        // 公共 MQTT 服务器（固定的统一顺序，房主与朋友必须连到同一服务器才能互相发现房间；
        // 普通端口 1883 延迟更低且链路层数据已有端到端 AES+HMAC 加密，TLS 作为后续备选）
        // 格式: host, port, 是否 TLS
        static readonly string[][] Brokers = new string[][] {
            new string[] { "broker.emqx.io", "1883", "0" },
            new string[] { "broker.emqx.io", "8883", "1" },
            new string[] { "test.mosquitto.org", "1883", "0" },
            new string[] { "test.mosquitto.org", "8883", "1" },
            new string[] { "mqtt.eclipseprojects.io", "1883", "0" },
            new string[] { "mqtt.eclipseprojects.io", "8883", "1" }
        };
        static List<string[]> brokerOrder;
        static readonly object brokerOrderLock = new object();

        // 固定统一顺序（不再各自测速排序）：避免双方因几毫秒抖动选中不同公共服务器而互相找不到房间，
        // 同时省去启动时最长 0.85 秒的并行探测等待
        static List<string[]> GetBrokerOrder()
        {
            lock (brokerOrderLock)
            {
                if (brokerOrder != null) return brokerOrder;
                List<string[]> list = new List<string[]>();
                for (int i = 0; i < Brokers.Length; i++) list.Add((string[])Brokers[i].Clone());
                brokerOrder = list;
                return brokerOrder;
            }
        }

        TcpClient tcp;
        Stream stream;
        Thread readThread;
        Thread pingThread;
        volatile bool closed;
        volatile bool connected;
        int nextPacketId = 1;
        readonly object writeLock = new object();
        readonly object pubLock = new object();
        // 断线期间/重连瞬间待补发的消息：PUBLISH 失败或未连接时暂存，重连后按原顺序补发；
        // 上限 4096 帧，防止服务器长时间不可达时内存无限增长（旧行为是直接丢弃，短抖动也会打断 TCP 隧道）
        class OutItem { public string Topic; public byte[] Payload; }
        readonly Queue<OutItem> pending = new Queue<OutItem>();
        const int MaxPending = 4096;
        readonly object handlerLock = new object();
        readonly Dictionary<string, Action<byte[]>> handlers = new Dictionary<string, Action<byte[]>>();
        readonly Dictionary<string, string> handlerTopics = new Dictionary<string, string>();
        // 按主题索引的快速回调表：中继每条数据都要分发，避免每条都线性遍历全部订阅并解码主题
        readonly Dictionary<string, List<Action<byte[]>>> topicHandlers = new Dictionary<string, List<Action<byte[]>>>();
        readonly Dictionary<string, byte[]> topicUtf8Cache = new Dictionary<string, byte[]>();
        readonly object topicCacheLock = new object();
        int handlerSeq = 0;
        static volatile bool tlsUnsupported; // 本机 Schannel 不支持 TLS 时记住，之后直接走普通端口，省去每个 TLS 节点反复失败等待
        readonly byte[] rbuf = new byte[16384];
        int rpos, rlen;
        string currentBroker = "";
        bool useTls = true;
        readonly string clientId;

        public event Action<string> OnLog;
        public event Action OnReconnected;
        public bool Connected { get { return connected; } }
        public string BrokerName { get { return currentBroker; } }

        /// <summary>解析自定义服务器地址：host:port、host:port|tls、tls://host:port 或 host|port|1。</summary>
        public static bool TryParseEndpoint(string line, out string host, out int port, out bool tls)
        {
            host = ""; port = 0; tls = false;
            if (string.IsNullOrEmpty(line)) return false;
            string s = line.Trim();
            if (s.StartsWith("tls://", StringComparison.OrdinalIgnoreCase)) { tls = true; s = s.Substring(6); }
            else if (s.StartsWith("mqtt://", StringComparison.OrdinalIgnoreCase)) { s = s.Substring(7); }
            string[] parts = s.Replace('：', ':').Split(new char[] { '|', ':' }, StringSplitOptions.None);
            if (parts.Length < 2) return false;
            host = parts[0].Trim();
            if (host.Length == 0 || host.IndexOf(' ') >= 0 || host.IndexOf('/') >= 0) return false;
            if (!int.TryParse(parts[1].Trim(), out port) || port < 1 || port > 65535) return false;
            for (int i = 2; i < parts.Length; i++)
            {
                string t = parts[i].Trim().ToLowerInvariant();
                if (t == "tls" || t == "ssl" || t == "1" || t == "true") tls = true;
            }
            return true;
        }

        public MqttBus()
        {
            clientId = "playlink_" + Util.RandHex(8);
        }

        void Log(string s) { Action<string> h = OnLog; if (h != null) h(s); }

        public bool Connect()
        {
            closed = false;
            // TLS 优先；个别精简版/老系统 Schannel 不支持 TLS 1.2 时自动改用同一服务器的 1883 普通端口
            // 若用户在设置里配置了自己的 MQTT 服务器（broker.txt），优先尝试它，失败后自动回退公共服务器
            List<string[]> list = new List<string[]>();
            try
            {
                string bl = Settings.BrokerLine;
                string[] blines = bl.Replace("\r", "").Split(new char[] { '\n', '|' });
                if (blines.Length == 3)
                {
                    string ch; int cp; bool ct;
                    if (TryParseEndpoint(blines[0] + ":" + blines[1] + "|" + blines[2], out ch, out cp, out ct))
                    {
                        list.Add(new string[] { ch, cp.ToString(), ct ? "1" : "0" });
                        Log("已配置自定义信令/中继服务器: " + ch + ":" + cp + (ct ? " (TLS)" : "") + "，将优先连接（失败自动回退公共服务器）");
                    }
                }
            }
            catch { }
            bool hasCustom = list.Count > 0;
            List<string[]> defaults = GetBrokerOrder();
            for (int i = 0; i < defaults.Count; i++) list.Add(defaults[i]);
            if (!hasCustom && defaults.Count > 0)
                Log("使用统一公共服务器顺序，优先: " + defaults[0][0] + ":" + defaults[0][1] + (defaults[0][2] == "1" ? " (TLS)" : " (普通连接，数据端到端加密)"));
            for (int i = 0; i < list.Count; i++)
            {
                string h = list[i][0];
                int port = int.Parse(list[i][1]);
                useTls = list[i][2] == "1";
                if (useTls && tlsUnsupported) continue;
                Log("正在连接信令/中继服务器 " + h + ":" + port + (useTls ? " (TLS)" : "") + " ...");
                try
                {
                    ConnectInternal(h, port);
                    connected = true;
                    currentBroker = h + (useTls ? "" : "（非加密）");
                    readThread = new Thread(ReadLoop); Util.BoostNetThread(readThread); readThread.Start();
                    pingThread = new Thread(PingLoop); Util.BoostNetThread(pingThread); pingThread.Start();
                    Log("已连接服务器: " + h + ":" + port + (useTls ? " (TLS 加密)" : " (普通连接，未加密)"));
                    return true;
                }
                catch (Exception ex)
                {
                    if (useTls && IsTlsUnsupported(ex)) tlsUnsupported = true;
                    Log("连接 " + h + ":" + port + " 失败: " + ex.Message);
                    try { if (tcp != null) tcp.Close(); } catch { }
                    tcp = null; stream = null;
                }
            }
            Log("所有公共服务器均连接失败，请检查网络");
            return false;
        }

        void ConnectInternal(string host, int port)
        {
            TcpClient c = new TcpClient();
            try
            {
                IAsyncResult ar = c.BeginConnect(host, port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(5000)) { c.Close(); throw new Exception("连接超时"); }
                c.EndConnect(ar);
                c.NoDelay = true;
                try { c.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true); } catch { }
                if (useTls)
                {
                    try { System.Net.ServicePointManager.SecurityProtocol = (SecurityProtocolType)12288 | (SecurityProtocolType)3072 | (SecurityProtocolType)768; } catch { }
                    SslStream ssl = new SslStream(c.GetStream(), false);
                    ssl.AuthenticateAsClient(host);
                    lock (writeLock) { tcp = c; stream = ssl; }
                }
                else
                {
                    lock (writeLock) { tcp = c; stream = c.GetStream(); }
                }

                // CONNECT
                rpos = 0; rlen = 0;
                byte[] clientIdBytes = Encoding.UTF8.GetBytes(clientId);
                using (MemoryStream body = new MemoryStream())
                {
                    WriteStr(body, "MQTT");
                    body.WriteByte(4);           // protocol level 3.1.1
                    body.WriteByte(0x02);        // clean session
                    body.WriteByte(0); body.WriteByte(60); // keepalive 60s
                    WriteStr(body, Encoding.UTF8.GetString(clientIdBytes));
                    byte[] b = body.ToArray();
                    byte[] pkt = new byte[2 + b.Length];
                    pkt[0] = 0x10; pkt[1] = (byte)b.Length;
                    Buffer.BlockCopy(b, 0, pkt, 2, b.Length);
                    lock (writeLock) { stream.Write(pkt, 0, pkt.Length); stream.Flush(); }
                }
                // 等待 CONNACK（设 6 秒读超时，避免服务器连上却不回包时永久卡住）
                c.ReceiveTimeout = 6000;
                int waited = 0;
                while (waited < 6000)
                {
                    byte type; byte[] body;
                    if (!ReadPacket(out type, out body)) throw new Exception("服务器断开");
                    if (type == 0x20)
                    {
                        if (body.Length >= 2 && body[1] != 0) throw new Exception("CONNACK 返回码 " + body[1]);
                        // 保持 90 秒读超时：我们每 25 秒发 PING，正常时每 25 秒必有 PINGRESP 可读；
                        // 若网络半开/NAT 静默丢包，90 秒内读超时抛异常 → 读线程自动触发重连，不再永久卡死
                        c.ReceiveTimeout = 90000;
                        return;
                    }
                }
                throw new Exception("等待 CONNACK 超时");
            }
            catch
            {
                if (tcp != c) { try { c.Close(); } catch { } }
                throw;
            }
        }

        static void WriteStr(Stream s, string text)
        {
            byte[] b = Encoding.UTF8.GetBytes(text);
            s.WriteByte((byte)(b.Length >> 8));
            s.WriteByte((byte)(b.Length & 0xff));
            s.Write(b, 0, b.Length);
        }

        static void WriteVarInt(Stream s, int x)
        {
            while (true)
            {
                byte b = (byte)(x & 0x7f);
                x >>= 7;
                if (x > 0) { s.WriteByte((byte)(b | 0x80)); }
                else { s.WriteByte(b); break; }
            }
        }

        bool ReadExact(byte[] buf, int off, int len)
        {
            // 带 16KB 读缓冲：MQTT 小包很多（中继数据每帧一个包），避免每个包头/主题多次系统调用（TLS 下尤其明显）
            int got = 0;
            while (got < len)
            {
                if (rpos >= rlen)
                {
                    rlen = stream.Read(rbuf, 0, rbuf.Length);
                    rpos = 0;
                    if (rlen <= 0) return false;
                }
                int take = Math.Min(len - got, rlen - rpos);
                Buffer.BlockCopy(rbuf, rpos, buf, off + got, take);
                rpos += take; got += take;
            }
            return true;
        }

        bool ReadPacket(out byte type, out byte[] body)
        {
            type = 0; body = null;
            byte[] one = new byte[1];
            if (!ReadExact(one, 0, 1)) return false;
            type = one[0];
            int mult = 1, len = 0;
            for (int i = 0; i < 4; i++)
            {
                if (!ReadExact(one, 0, 1)) return false;
                len += (one[0] & 0x7f) * mult;
                if ((one[0] & 0x80) == 0) break;
                mult *= 128;
            }
            if (len < 0 || len > 1024 * 1024) return false; // 异常/恶意超大包保护，触发重连而不是分配巨量内存
            body = new byte[len];
            if (len > 0 && !ReadExact(body, 0, len)) return false;
            return true;
        }

        void WriteRaw(byte header, byte[] body)
        {
            // 单次分配整包（固定头 + 变长长度最多 4 字节 + body），减少中转缓冲与拷贝
            int len = body.Length;
            int vl = 1;
            if (len >= 128) vl = 2;
            if (len >= 16384) vl = 3;
            if (len >= 2097152) vl = 4;
            byte[] all = new byte[1 + vl + len];
            all[0] = header;
            int x = len, pos = 1;
            do
            {
                byte b = (byte)(x & 0x7f);
                x >>= 7;
                if (x > 0) b |= 0x80;
                all[pos++] = b;
            } while (x > 0);
            if (len > 0) Buffer.BlockCopy(body, 0, all, pos, len);
            lock (writeLock)
            {
                if (stream == null) throw new IOException("未连接");
                stream.Write(all, 0, all.Length);
                stream.Flush();
            }
        }

        static bool IsTlsUnsupported(Exception ex)
        {
            for (Exception e = ex; e != null; e = e.InnerException)
            {
                string m = e.Message ?? "";
                if (m.IndexOf("SSPI", StringComparison.OrdinalIgnoreCase) >= 0
                    || e is System.Security.Authentication.AuthenticationException) return true;
            }
            return false;
        }

        byte[] TopicBytes(string topic)
        {
            lock (topicCacheLock)
            {
                byte[] b;
                if (!topicUtf8Cache.TryGetValue(topic, out b))
                {
                    b = Encoding.UTF8.GetBytes(topic);
                    if (topicUtf8Cache.Count < 2048) topicUtf8Cache[topic] = b;
                }
                return b;
            }
        }

        void PublishRaw(string topic, byte[] payload)
        {
            byte[] t = TopicBytes(topic);
            int bodyLen = 2 + t.Length + payload.Length;
            byte[] all = new byte[1 + VarIntLen(bodyLen) + bodyLen];
            AppendPublish(all, 0, t, payload); // 单次分配直接拼出完整 MQTT PUBLISH 包，省去 body 中转分配与拷贝
            lock (writeLock)
            {
                if (stream == null) throw new IOException("未连接");
                stream.Write(all, 0, all.Length);
                stream.Flush();
            }
        }

        void EnqueuePendingLocked(string topic, byte[] payload)
        {
            if (pending.Count >= MaxPending) return;
            OutItem it = new OutItem(); it.Topic = topic; it.Payload = payload;
            pending.Enqueue(it);
        }

        static int VarIntLen(int x)
        {
            if (x < 128) return 1;
            if (x < 16384) return 2;
            if (x < 2097152) return 3;
            return 4;
        }

        static int AppendPublish(byte[] dst, int pos, byte[] topicUtf8, byte[] payload)
        {
            int bodyLen = 2 + topicUtf8.Length + payload.Length;
            dst[pos++] = 0x30;
            int x = bodyLen;
            do
            {
                byte b = (byte)(x & 0x7f);
                x >>= 7;
                if (x > 0) b |= 0x80;
                dst[pos++] = b;
            } while (x > 0);
            dst[pos++] = (byte)(topicUtf8.Length >> 8);
            dst[pos++] = (byte)(topicUtf8.Length & 0xff);
            Buffer.BlockCopy(topicUtf8, 0, dst, pos, topicUtf8.Length); pos += topicUtf8.Length;
            Buffer.BlockCopy(payload, 0, dst, pos, payload.Length); pos += payload.Length;
            return pos;
        }

        void WritePublishBytes(byte[] all)
        {
            lock (writeLock)
            {
                if (stream == null) throw new IOException("未连接");
                stream.Write(all, 0, all.Length);
                stream.Flush();
            }
        }

        /// <summary>批量发布：把多帧合并成一次 TLS 写入（多个 MQTT PUBLISH 包连续写入同一 TCP 流），大幅减少小包 TLS 开销。</summary>
        public void PublishBatch(string topic, List<byte[]> frames)
        {
            if (frames == null || frames.Count == 0) return;
            if (frames.Count == 1) { Publish(topic, frames[0]); return; }
            if (closed) return;
            byte[] tu = TopicBytes(topic);
            int total = 0;
            for (int i = 0; i < frames.Count; i++)
            {
                if (frames[i] == null) continue;
                int bodyLen = 2 + tu.Length + frames[i].Length;
                total += 1 + VarIntLen(bodyLen) + bodyLen;
            }
            if (total == 0) return;
            byte[] all = new byte[total];
            int pos = 0;
            for (int i = 0; i < frames.Count; i++)
            {
                if (frames[i] == null) continue;
                pos = AppendPublish(all, pos, tu, frames[i]);
            }
            lock (pubLock)
            {
                if (connected)
                {
                    try { WritePublishBytes(all); return; }
                    catch (Exception ex)
                    {
                        connected = false;
                        Log("批量发送失败: " + ex.Message);
                        try { TcpClient c = tcp; if (c != null) c.Close(); } catch { }
                        for (int i = 0; i < frames.Count; i++) if (frames[i] != null) EnqueuePendingLocked(topic, frames[i]);
                        return;
                    }
                }
                for (int i = 0; i < frames.Count; i++) if (frames[i] != null) EnqueuePendingLocked(topic, frames[i]);
            }
        }

        void FlushPending()
        {
            lock (pubLock)
            {
                while (connected && pending.Count > 0)
                {
                    OutItem it = pending.Peek();
                    try { PublishRaw(it.Topic, it.Payload); pending.Dequeue(); }
                    catch (Exception ex)
                    {
                        connected = false;
                        try { Log("重连后补发失败: " + ex.Message); } catch { }
                        try { TcpClient c = tcp; if (c != null) c.Close(); } catch { }
                        break;
                    }
                }
            }
        }

        public void Publish(string topic, byte[] payload)
        {
            if (closed || payload == null) return;
            lock (pubLock)
            {
                if (connected)
                {
                    try { PublishRaw(topic, payload); return; }
                    catch (Exception ex)
                    {
                        connected = false;
                        Log("发送失败: " + ex.Message);
                        // 关闭底层连接，让读线程立即感知并触发自动重连（否则半开连接会一直卡住）
                        try { TcpClient c = tcp; if (c != null) c.Close(); } catch { }
                        EnqueuePendingLocked(topic, payload);
                    }
                }
                else EnqueuePendingLocked(topic, payload);
            }
        }

        public void PublishText(string topic, string text)
        {
            Publish(topic, Encoding.UTF8.GetBytes(text));
        }

        public string Subscribe(string topic, Action<byte[]> handler)
        {
            string key = "h" + (++handlerSeq);
            lock (handlerLock)
            {
                handlers[key] = handler; handlerTopics[key] = topic;
                List<Action<byte[]>> l;
                if (!topicHandlers.TryGetValue(topic, out l)) { l = new List<Action<byte[]>>(); topicHandlers[topic] = l; }
                l.Add(handler);
            }
            SendSubscribe(topic);
            return key;
        }

        public void Unsubscribe(string key)
        {
            string topic = null;
            lock (handlerLock)
            {
                if (handlerTopics.ContainsKey(key)) { topic = handlerTopics[key]; handlerTopics.Remove(key); }
                Action<byte[]> act;
                if (handlers.TryGetValue(key, out act))
                {
                    handlers.Remove(key);
                    List<Action<byte[]>> l;
                    if (topic != null && topicHandlers.TryGetValue(topic, out l))
                    {
                        l.Remove(act);
                        if (l.Count == 0) topicHandlers.Remove(topic);
                    }
                }
            }
            // 同一主题可能还被别的会话使用，这里不向服务器发 UNSUBSCRIBE，只在本地丢弃回调即可。
        }

        void SendSubscribe(string topic)
        {
            if (!connected) return;
            try
            {
                int pid;
                lock (writeLock) { pid = nextPacketId++; if (nextPacketId > 60000) nextPacketId = 1; }
                byte[] t = Encoding.UTF8.GetBytes(topic);
                byte[] body = new byte[2 + 2 + t.Length + 1];
                body[0] = (byte)(pid >> 8); body[1] = (byte)(pid & 0xff);
                body[2] = (byte)(t.Length >> 8); body[3] = (byte)(t.Length & 0xff);
                Buffer.BlockCopy(t, 0, body, 4, t.Length);
                body[4 + t.Length] = 0; // QoS 0
                WriteRaw(0x82, body);
            }
            catch (Exception ex) { Log("订阅失败: " + ex.Message); }
        }

        void ResubscribeAll()
        {
            HashSet<string> topics = new HashSet<string>();
            lock (handlerLock) { foreach (string t in handlerTopics.Values) topics.Add(t); }
            foreach (string t in topics) SendSubscribe(t);
        }

        void ReadLoop()
        {
            while (!closed)
            {
                try
                {
                    while (!closed)
                    {
                        byte type; byte[] body;
                        if (!ReadPacket(out type, out body)) throw new IOException("连接断开");
                        byte t = (byte)(type >> 4);
                        if (t == 3) HandlePublish(body);
                        // 其他类型（SUBACK / PINGRESP）忽略
                    }
                }
                catch (Exception ex)
                {
                    if (closed) return;
                    connected = false;
                    Log("服务器连接断开: " + ex.Message + "，3 秒后重连...");
                    try { if (tcp != null) tcp.Close(); } catch { }
                }
                // 重连：首次 500ms 后立即重试，之后逐步退避到 3 秒，减少网络短暂抖动造成的断流时间
                int retryDelay = 500;
                while (!closed && !connected)
                {
                    Thread.Sleep(retryDelay);
                    if (closed) return;
                    List<string[]> defaults = GetBrokerOrder();
                    for (int i = 0; i < defaults.Count && !closed && !connected; i++)
                    {
                        try
                        {
                            if (defaults[i][2] == "1" && tlsUnsupported) continue;
                            try { TcpClient old = tcp; if (old != null) old.Close(); } catch { }
                            useTls = defaults[i][2] == "1";
                            ConnectInternal(defaults[i][0], int.Parse(defaults[i][1]));
                            currentBroker = defaults[i][0] + (useTls ? "" : "（非加密）");
                            connected = true;
                            ResubscribeAll();
                            Log("已重新连接服务器: " + defaults[i][0] + (useTls ? " (TLS)" : " (普通连接)"));
                            FlushPending();
                            retryDelay = 500;
                            Action h = OnReconnected; if (h != null) h();
                        }
                        catch (Exception ex)
                        {
                            if (useTls && IsTlsUnsupported(ex)) tlsUnsupported = true;
                            try { TcpClient old = tcp; if (old != null) old.Close(); } catch { }
                            lock (writeLock) { tcp = null; stream = null; }
                        }
                    }
                    if (!connected && retryDelay < 3000) retryDelay = Math.Min(retryDelay * 2, 3000);
                }
            }
        }

        void HandlePublish(byte[] body)
        {
            if (body.Length < 2) return;
            int tlen = (body[0] << 8) | body[1];
            if (2 + tlen > body.Length) return;
            string topic = Encoding.UTF8.GetString(body, 2, tlen);
            byte qos = 0; // 我们订阅时用 QoS0，服务器下发也是 QoS0
            int off = 2 + tlen + qos;
            if (off > body.Length) return;
            byte[] payload = new byte[body.Length - off];
            Buffer.BlockCopy(body, off, payload, 0, payload.Length);

            // 按主题直接查回调（O(1)），只有单回调时零列表分配；回调在锁外执行，避免阻塞其它订阅
            Action<byte[]> single = null;
            List<Action<byte[]>> multi = null;
            lock (handlerLock)
            {
                List<Action<byte[]>> l;
                if (topicHandlers.TryGetValue(topic, out l) && l.Count > 0)
                {
                    if (l.Count == 1) single = l[0];
                    else multi = new List<Action<byte[]>>(l);
                }
            }
            if (single != null) { try { single(payload); } catch { } }
            else if (multi != null)
            {
                for (int i = 0; i < multi.Count; i++)
                {
                    try { multi[i](payload); } catch { }
                }
            }
        }

        void PingLoop()
        {
            while (!closed)
            {
                Thread.Sleep(25000);
                if (closed || !connected) continue;
                try { WriteRaw(0xC0, new byte[0]); }
                catch (Exception ex)
                {
                    // 心跳写不出去说明连接已坏：主动断开让读线程重连（旧实现吞掉异常，半开连接会一直僵住）
                    connected = false;
                    Log("心跳发送失败: " + ex.Message);
                    try { TcpClient c = tcp; if (c != null) c.Close(); } catch { }
                }
            }
        }

        public void Close()
        {
            closed = true;
            connected = false;
            try { if (stream != null) stream.Close(); } catch { }
            try { TcpClient c = tcp; if (c != null) c.Close(); } catch { }
            lock (pubLock) { pending.Clear(); }
        }
    }
}