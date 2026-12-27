using System;
using System.Collections.Generic;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace PlayLink
{
    /// <summary>一次房主与朋友之间的隧道会话：协商通道（Epic 网络 / 直连 / 中继），然后交给 StreamManager。</summary>
    public class PeerLink
    {
        public readonly string Gid;
        readonly MqttBus bus;
        readonly UdpHub hub;
        readonly string sigTopic;
        readonly bool isHostSide;
        readonly bool relayOnly;
        readonly string hostPortSpec;
        readonly string targetHost;
        readonly string bindAddr;
        readonly List<PortMap> allowedPorts;
        readonly List<string> peerCands;
        readonly uint tag;
        readonly Action<string> log;
        readonly string topicGu, topicHg;
        readonly string localEosId;
        readonly string peerEosId;
        // 打洞 / Epic P2P 建立与判定超时（给点对点连接更多时间，避免过早退回中继）
        const int PunchTimeoutMs = 20000;
        const int DirectWaitMs = 20000;
        const int EosConnectTimeoutMs = 60000;
        readonly SessionCrypto crypto;

        MqttChannel relayCh;
        ReliableUdpChannel directCh;
        EosPeerChannel eosCh;
        FailoverChannel failCh;
        IFrameChannel ch;
        IFrameChannel streamChannel;
        StreamManager streams;
        readonly object stateLock = new object();
        bool localConfirmed, peerDirect, decided;
        bool useEosOnFallback, smartSkipped;
        int lastDirectNotify;
        IPEndPoint confirmedEp;
        volatile bool stopped;
        Thread controlThread;
        public string Transport = "";

        public event Action<PeerLink, List<PortMap>, string> Connected;
        public event Action<PeerLink, string> Failed;
        public event Action<PeerLink, string> StatusChanged;
        /// <summary>隧道（StreamManager）就绪：虚拟网卡模式在这里挂接 IP 包转发。</summary>
        public event Action<PeerLink, StreamManager> StreamsReady;
        public bool UseVnic;
        public bool VnicOnly;   // 朋友间 Mesh 专用：只承载虚拟网卡 IP 包，不做端口转发/握手
        public string VnicVip = "";

        void RaiseStreamsReady(StreamManager sm) { Action<PeerLink, StreamManager> h = StreamsReady; if (h != null) h(this, sm); }

        public static string TransportName(string tr)
        {
            if (tr == "eos") return "Epic 网络";
            if (tr == "direct") return "P2P 直连";
            if (tr == "relay") return "服务器中继";
            if (tr == "open2p2") return "OpenP2P 加速";
            if (tr == "easytier") return "EasyTier 局域网";
            return tr;
        }

        public PeerLink(MqttBus bus, UdpHub hub, string code, string gid, string hostNonce, string guestNonce,
            bool isHostSide, bool relayOnly, List<string> peerCands, string hostPortSpec, List<PortMap> allowedPorts,
            string targetHost, string bindAddr, string localEosId, string peerEosId, Action<string> log, byte[] ecdhSecret = null)
        {
            this.bus = bus; this.hub = hub; this.Gid = gid;
            this.isHostSide = isHostSide; this.relayOnly = relayOnly;
            this.peerCands = peerCands ?? new List<string>();
            this.hostPortSpec = hostPortSpec; this.allowedPorts = allowedPorts;
            this.targetHost = targetHost; this.bindAddr = bindAddr; this.log = log;
            this.localEosId = localEosId ?? ""; this.peerEosId = peerEosId ?? "";
            sigTopic = "playlink/v2/" + code + "/sig";
            topicGu = "playlink/v2/" + code + "/d/" + gid + "/gu";
            topicHg = "playlink/v2/" + code + "/d/" + gid + "/hg";
            tag = Util.SessionTag(code, hostNonce, guestNonce);
            crypto = new SessionCrypto(code, hostNonce, guestNonce, ecdhSecret);
        }

        /// <summary>当前数据通道的往返延迟（毫秒），未知为 -1。</summary>
        public int RttMs { get { IFrameChannel c = streamChannel ?? ch; return c == null ? -1 : c.RttMs; } }
        /// <summary>当前数据通道的估算丢包率（%），中继无法统计时为 -1。</summary>
        public int LossPercent { get { IFrameChannel c = streamChannel ?? ch; return c == null ? -1 : c.LossPercent; } }
        /// <summary>经本连接隧道发送/接收的累计字节数。</summary>
        public long BytesUp { get { StreamManager s = streams; return s == null ? 0 : s.BytesUp; } }
        public long BytesDown { get { StreamManager s = streams; return s == null ? 0 : s.BytesDown; } }

        void Log(string s) { if (log != null) log(s); }
        void RaiseStatus(string s) { Action<PeerLink, string> h = StatusChanged; if (h != null) h(this, s); }
        void RaiseConnected(List<PortMap> ports, string tr) { Action<PeerLink, List<PortMap>, string> h = Connected; if (h != null) h(this, ports, tr); }
        void RaiseFailed(string why) { Action<PeerLink, string> h = Failed; if (h != null) h(this, why); }

        public void Start()
        {
            if (isHostSide) relayCh = new MqttChannel(bus, topicGu, topicHg, crypto);
            else relayCh = new MqttChannel(bus, topicHg, topicGu, crypto);
            lock (stateLock) { ch = relayCh; }
            Log(crypto.UsingEcdh ? "端到端加密已启用（AES-256-CBC + HMAC-SHA256，密钥由 ECDH P-256 协商）"
                : "端到端加密已启用（AES-256-CBC + HMAC-SHA256，密钥由房间码与会话随机数派生）");

            bool bothEos = localEosId.Length > 0 && peerEosId.Length > 0 && EosRuntime.Instance.IsReady;
            if (bothEos && !relayOnly)
            {
                // 延迟优先：双方即使已登录 Epic，也先尝试点对点 UDP 直连（通常比经过 Epic 中转更低延迟）；
                // 智能选路：NAT 检测为对称/受限时跳过无谓的 UDP 打洞等待，直接走 Epic 网络，降低连接等待并提高成功率。
                lock (stateLock) { useEosOnFallback = true; }
                int natType = NatDetect.Type;
                if (natType == NatDetect.Blocked)
                {
                    smartSkipped = true;
                    lock (stateLock) { if (!stopped) DoDecideLocked(false); }
                    Log("智能选路：检测到 UDP 受限，跳过 UDP 打洞，直接使用 Epic 网络（断线自动降级中继）...");
                }
                else
                {
                    hub.StartPunch(tag, peerCands, OnPunchConfirmed, PunchTimeoutMs, OnPunchFail, OnPeerDirect);
                    Log("双方都已登录 Epic 网络，先尝试 UDP P2P 直连（延迟更低；超时自动改用 Epic 网络）...");
                }
            }
            else if (bothEos)
            {
                EosPeerChannel ec = new EosPeerChannel(EosRuntime.Instance, peerEosId, crypto);
                lock (stateLock)
                {
                    if (!stopped)
                    {
                        eosCh = ec;
                        failCh = new FailoverChannel(ec, relayCh);
                        failCh.OnSwitched += OnFailoverSwitched;
                        ch = failCh;
                        decided = true; Transport = "eos";
                    }
                }
                Log("双方都已登录 Epic 网络，优先通过 Epic 网络（EOS P2P）建立连接，断线时自动降级服务器中继...");
            }
            else if (!relayOnly)
            {
                hub.StartPunch(tag, peerCands, OnPunchConfirmed, PunchTimeoutMs, OnPunchFail, OnPeerDirect);
                Log("正在尝试 P2P 打洞（同时保持中继通道可用）...");
            }
            else
            {
                Log("已按设置跳过打洞，直接使用服务器中继");
            }
            controlThread = new Thread(ControlLoop);
            controlThread.IsBackground = true;
            controlThread.Start();
        }

        void OnPunchFail()
        {
            bool dec = false;
            lock (stateLock) { dec = decided; }
            if (!dec) Log(useEosOnFallback ? "UDP 直连超时，将改用 Epic 网络" : "打洞超时，将使用服务器中继");
        }

        void SendDirectNotify()
        {
            try { bus.PublishText(sigTopic, "t=direct&g=" + Gid + "&f=" + (isHostSide ? "h" : "g")); } catch { }
        }

        void OnPunchConfirmed(IPEndPoint ep)
        {
            bool sendDirect = false;
            lock (stateLock)
            {
                if (stopped || decided) return;
                if (!localConfirmed)
                {
                    localConfirmed = true;
                    confirmedEp = ep;
                    lastDirectNotify = Util.Now();
                    sendDirect = true;
                }
            }
            if (sendDirect)
            {
                Log("收到对端直连数据包: " + ep + "，回告对方");
                hub.SendNotify(tag, ep); // 低延迟 UDP 回告，对方收到即可立即建立直连
                SendDirectNotify();      // MQTT 回告作为兜底
            }
            lock (stateLock)
            {
                if (!decided) TryDecideLocked();
            }
        }

        public void OnPeerDirect()
        {
            lock (stateLock)
            {
                if (stopped || decided) return;
                peerDirect = true;
                TryDecideLocked();
            }
        }

        void TryDecideLocked()
        {
            if (decided) return;
            if (localConfirmed && peerDirect) DoDecideLocked(true);
        }

        void OnFailoverSwitched(string reason)
        {
            Transport = "relay";
            string desc;
            if (reason == "backup-active") desc = "对端已切换到服务器中继，本端同步切换（P2P 通道未连通或已失效）";
            else if (reason == "primary-dead") desc = "P2P 直连/Epic 通道超时，已自动切换到服务器中继";
            else desc = "P2P 通道不可用（" + reason + "），已自动切换到服务器中继";
            Log(desc + "，连接保持不中断");
            RaiseStatus("relay");
        }

        void DoDecideLocked(bool direct)
        {
            decided = true;
            hub.CancelPunch(tag);
            if (direct)
            {
                directCh = new ReliableUdpChannel(hub, tag, confirmedEp, crypto);
                // 中继通道保持在线作为热备：直连 6 秒收不到对端数据时自动降级，不断线
                failCh = new FailoverChannel(directCh, relayCh);
                failCh.OnSwitched += OnFailoverSwitched;
                ch = failCh;
                Transport = "direct";
                Log("P2P 直连已建立（点对点 UDP，不经过服务器；断线自动降级中继）");
            }
            else if (useEosOnFallback)
            {
                EosPeerChannel ec = new EosPeerChannel(EosRuntime.Instance, peerEosId, crypto);
                eosCh = ec;
                // Epic 通道同样保留中继热备：Epic 断线/超时后自动降级服务器中继
                failCh = new FailoverChannel(ec, relayCh);
                failCh.OnSwitched += OnFailoverSwitched;
                ch = failCh;
                Transport = "eos";
                if (smartSkipped) Log("已按智能选路直接使用 Epic 网络（延迟可能略高，断线自动降级中继）");
                else Log("UDP 直连未能在限定时间内打通，改用 Epic 网络（延迟可能略高，断线自动降级中继）");
            }
            else
            {
                ch = relayCh;
                Transport = "relay";
                Log("使用服务器中继通道（数据经公共服务器转发，TLS 加密）");
            }
        }

        /// <summary>Epic 网络没能按时连通时，切换到 MQTT 中继通道。优先通过 FailoverChannel 热切换（不断流）。</summary>
        void SwitchToRelay()
        {
            FailoverChannel fc = failCh;
            if (fc != null)
            {
                fc.SwitchToBackup("eos-timeout");
                return;
            }
            EosPeerChannel old = null;
            lock (stateLock)
            {
                if (ch == relayCh || stopped) return;
                old = eosCh; eosCh = null; ch = relayCh; Transport = "relay";
            }
            try { if (old != null) old.Close(); } catch { }
            RaiseStatus("relay");
        }

        static bool IsChannelDead(IFrameChannel fch)
        {
            FailoverChannel fc = fch as FailoverChannel;
            if (fc != null) fch = fc.Active;
            EosPeerChannel ec = fch as EosPeerChannel;
            return ec != null && ec.IsDead;
        }

        /// <summary>房主侧：确认 Epic 通道真的连通（对端收到 PORTS 后会回 READY）。
        /// 注意仍在由 StreamManager 正常消费 Incoming，READY 只做标记，不会丢弃握手期间提前到达的游戏数据。</summary>
        bool WaitReadyFlag(StreamManager sm, IFrameChannel fch, int timeoutMs)
        {
            int until = Util.Now() + timeoutMs;
            while (!stopped && Util.Now() < until)
            {
                if (sm.ReadySeen) return true;
                if (IsChannelDead(fch)) return false;
                Thread.Sleep(15);
            }
            return sm.ReadySeen;
        }

        void ControlLoop()
        {
            int deadline = Util.Now() + DirectWaitMs;
            while (!stopped)
            {
                bool dec;
                lock (stateLock) { dec = decided; }
                if (!dec)
                {
                    if (Util.Now() >= deadline)
                    {
                        lock (stateLock) { if (!decided) DoDecideLocked(false); }
                        continue;
                    }
                    // 直连已确认但对方的确认回告丢了：每 500ms 重发一次（UDP 优先 + MQTT 兜底），直到双方都确认，避免明明能直连却退回中继
                    bool notify = false;
                    IPEndPoint notifyEp = null;
                    lock (stateLock)
                    {
                        if (localConfirmed && !peerDirect && Util.Now() - lastDirectNotify >= 500)
                        {
                            lastDirectNotify = Util.Now();
                            notify = true;
                            notifyEp = confirmedEp;
                        }
                    }
                    if (notify)
                    {
                        hub.SendNotify(tag, notifyEp);
                        SendDirectNotify();
                    }
                    Thread.Sleep(25);
                    continue;
                }
                break;
            }
            if (stopped) return;

            IFrameChannel fch;
            string tr;
            lock (stateLock) { fch = ch; tr = Transport; }

            if (VnicOnly)
            {
                // 朋友间 Mesh 通道：只建立 IP 包帧通道，不监听游戏端口、不交换 PORTS
                StreamManager msm = new StreamManager(fch, isHostSide, "", "", new List<PortMap>(), log);
                streamChannel = fch;
                streams = msm;
                RaiseStatus(tr);
                RaiseStreamsReady(streams);
                RaiseConnected(new List<PortMap>(), tr);
                return;
            }

            if (isHostSide)
            {
                // 先建好 StreamManager 再发 PORTS：Epic 通道握手期间朋友可能已经开新连接，
                // 旧实现用 TryTake 等 READY 会把非 READY 帧吃掉，导致前几个连接/数据丢失
                StreamManager sm = new StreamManager(fch, true, targetHost, "", allowedPorts, log);
                if (tr == "eos")
                {
                    fch.Send(Frame.Ports(hostPortSpec));
                    bool ready = WaitReadyFlag(sm, fch, EosConnectTimeoutMs);
                    if (stopped) { try { sm.Close(); } catch { } return; }
                    if (!ready)
                    {
                        Log("Epic 网络未能在限定时间内连通，自动改用服务器中继");
                        FailoverChannel fc = fch as FailoverChannel;
                        if (fc != null)
                        {
                            // 热切换：同一个 wrapper 的 StreamManager 无缝改走中继，不重建、不断流；并在中继上补发一次端口信息（首份走 EOS 已丢）
                            fc.SwitchToBackup("eos-timeout");
                            try { fch.Send(Frame.Ports(hostPortSpec)); } catch { }
                            lock (stateLock) { tr = Transport; }
                        }
                        else
                        {
                            try { sm.Close(); } catch { }
                            SwitchToRelay();
                            lock (stateLock) { fch = ch; tr = Transport; }
                            sm = new StreamManager(fch, true, targetHost, "", allowedPorts, log);
                            fch.Send(Frame.Ports(hostPortSpec));
                        }
                    }
                }
                else
                {
                    fch.Send(Frame.Ports(hostPortSpec));
                }
                RaiseStatus(tr);
                streamChannel = fch;
                streams = sm;
                RaiseStreamsReady(streams);
                RaiseConnected(allowedPorts, tr);
            }
            else
            {
                int waitUntil = Util.Now() + EosConnectTimeoutMs;
                int eosDeadline = Util.Now() + EosConnectTimeoutMs;
                while (!stopped && Util.Now() < waitUntil)
                {
                    if (tr == "eos" && (Util.Now() > eosDeadline || IsChannelDead(fch)))
                    {
                        Log("Epic 网络未能连通，自动改用服务器中继");
                        FailoverChannel fc = fch as FailoverChannel;
                        if (fc != null) fc.SwitchToBackup("eos-timeout");
                        else SwitchToRelay();
                        lock (stateLock) { fch = ch; tr = Transport; }
                        eosDeadline = Util.Now() + EosConnectTimeoutMs;
                        waitUntil = Util.Now() + EosConnectTimeoutMs;
                    }
                    byte[] f;
                    try
                    {
                        if (!fch.Incoming.TryTake(out f, 200)) continue;
                    }
                    catch { break; }
                    if (f == null || f.Length < 1) continue;
                    if (f[0] == Frame.PORTS)
                    {
                        // 以通道当前实际激活方向为准（收到 PORTS 时可能恰好刚由 EOS 降级到中继）
                        string actualTr = fch is FailoverChannel ? fch.Kind : tr;
                        if (actualTr == "eos") { try { fch.Send(Frame.Simple(Frame.READY, 0)); } catch { } }
                        string spec = Encoding.UTF8.GetString(f, 1, f.Length - 1);
                        string err;
                        List<PortMap> ps = Util.ParsePorts(spec, out err);
                        if (ps.Count == 0)
                        {
                            RaiseFailed("房主端口配置无效: " + err);
                            return;
                        }
                        RaiseStatus(actualTr);
                        streamChannel = fch;
                        streams = new StreamManager(fch, false, "", bindAddr, ps, log);
                        RaiseStreamsReady(streams);
                        RaiseConnected(ps, actualTr);
                        return;
                    }
                }
                if (!stopped) RaiseFailed("等待房主端口信息超时");
            }
        }

        public void Close()
        {
            if (stopped) return;
            stopped = true;
            hub.CancelPunch(tag);
            try { if (failCh != null) failCh.Close(); } catch { }
            try { if (relayCh != null) relayCh.Close(); } catch { }
            try { if (directCh != null) directCh.Close(); } catch { }
            try { if (eosCh != null) eosCh.Close(); } catch { }
            try { if (streams != null) streams.Close(); } catch { }
        }
    }

    /// <summary>房主：创建房间、广播房间码、接受多个朋友加入。</summary>
    public class GuestInfo
    {
        public string Gid = "";
        public string Vip = "";
        public string Transport = "";
        public bool Connected;
    }

    public class HostEngine
    {
        readonly MqttBus bus;
        readonly UdpHub hub;
        readonly Action<string> log;
        public readonly string Code;
        public readonly string PortSpec;
        public readonly List<PortMap> Ports;
        readonly string targetHost;
        public bool RelayOnly;
        public string EosPuid = "";
        /// <summary>房间密码（可选）：为空表示不设密码；朋友加入时需在「加入房间」页填写相同密码。</summary>
        public string Password = "";
        /// <summary>大厅/房间列表显示名称（如游戏预设名）。</summary>
        public string RoomLabel = "";
        /// <summary>朋友白名单（本机联机 ID，不区分大小写）：为空表示不限制；非空时只有名单内 ID 可加入。</summary>
        public List<string> Whitelist = new List<string>();
        // 虚拟网卡（虚拟局域网 10.77.0.0/24）：房主 10.77.0.1，朋友依次 10.77.0.2、10.77.0.3…
        public bool UseVnic;
        public bool OpenP2PEnabled;
        public string OpenP2PNode = "";
        /// <summary>EasyTier 虚拟局域网（可选，实验）：与内置虚拟网卡二选一；启用后房主 10.126.126.1、朋友 10.126.126.2+。</summary>
        public bool EasyTierEnabled;
        EasyTierManager easyTier;
        bool easyTierActive;
        public bool EasyTierActive { get { return easyTier != null && easyTierActive; } }
        volatile OpenP2PManager openP2P;
        volatile bool openP2PActive;
        int lastO2PWaitLog;
        public string VnicAdapterName = "PlayLink";
        VnicHost vnic;
        public bool VnicActive { get { return vnic != null; } }
        public string VnicError = "";
        readonly Dictionary<string, string> usedVips = new Dictionary<string, string>(); // vip -> gid (需在 slots 锁内访问)
        readonly Dictionary<string, string> usedEtVips = new Dictionary<string, string>(); // EasyTier vip -> gid (需在 slots 锁内访问)
        readonly string Sid = Util.RandHex(6);
        readonly string Nonce = Util.RandHex(8);
        readonly string SigTopic;
        string sigKey;
        Thread beaconThread;
        volatile bool running;
        CngKey ecdhKey;
        string ecdhPub = "";
        LanHostBeacon lanBeacon;

        class GuestSlot
        {
            public string Gid;
            public string Vip = "";
            public string Transport = "";
            public PeerLink Link;
            public bool Connected;
            public bool OpenP2PRequested;
            public string EtVip = "";
            public int LastEtSeen; // 最近一次收到该朋友 EasyTier 心跳的时间（Util.Now 毫秒）
        }
        readonly Dictionary<string, GuestSlot> slots = new Dictionary<string, GuestSlot>();
        public event Action OnChanged;

        public HostEngine(MqttBus bus, UdpHub hub, string code, string portSpec, List<PortMap> ports, string targetHost, bool relayOnly, Action<string> log)
        {
            this.bus = bus; this.hub = hub; this.Code = code; this.PortSpec = portSpec; this.Ports = ports;
            this.targetHost = targetHost; this.RelayOnly = relayOnly; this.log = log;
            SigTopic = "playlink/v2/" + code + "/sig";
        }

        void Log(string s) { if (log != null) log(s); }

        public bool Start()
        {
            running = true;
            if (UseVnic)
            {
                string verr;
                vnic = VnicHost.Start(VnicAdapterName, out verr);
                if (vnic == null)
                {
                    VnicError = verr ?? "未知错误";
                    Log("[虚拟网卡] 启用失败: " + VnicError + "（继续使用端口转发模式）");
                }
                else
                {
                    Log("[虚拟网卡] 已创建虚拟网卡「" + VnicAdapterName + "」，本机虚拟 IP " + VnicHost.HostIp + "（虚拟局域网 10.77.0.0/24）；朋友加入后自动分配 10.77.0.2、10.77.0.3…");
                    Log("[虚拟网卡] 游戏内选择「局域网」即可看到房间；不能填 IP 的游戏会通过虚拟网卡广播自动发现。");
                }
            }
            ecdhKey = EcdhHelper.NewKey(out ecdhPub);
            sigKey = bus.Subscribe(SigTopic, OnSig);
            beaconThread = new Thread(BeaconLoop); beaconThread.IsBackground = true; beaconThread.Start();
            try { lanBeacon = new LanHostBeacon(Code, PortSpec); } catch { }
            if (EasyTierEnabled && !UseVnic)
            {
                string eerr;
                EasyTierManager em = EasyTierManager.StartHost(Code, Settings.EasyTierPeer, log, OnEasyTierHostExited, out eerr);
                if (em != null) easyTier = em; // 先挂上，避免退出事件早于赋值到达时状态错乱
                if (em != null && em.IsAlive)
                {
                    easyTierActive = true;
                    Log("[EasyTier] 虚拟局域网已启动（核心 v" + EasyTierManager.Version + "），本机虚拟 IP " + EasyTierManager.HostVip + "（10.126.126.0/24）；朋友加入后游戏内连接 " + EasyTierManager.HostVip + ":端口（网络生效约需 3~8 秒）");
                }
                else
                {
                    easyTier = null; easyTierActive = false;
                    if (em != null) { try { em.Dispose(); } catch { } }
                    Log("[EasyTier] 启动失败: " + (eerr ?? "进程启动后立即退出") + "（继续使用原有直连/中继通道）");
                }
            }
            else if (EasyTierEnabled && UseVnic) Log("[EasyTier] 已勾选内置虚拟网卡，EasyTier 本次跳过（两者二选一）");
            if (OpenP2PEnabled && !UseVnic && !easyTierActive)
            {
                string node = OpenP2PManager.BuildUniqueNodeName(OpenP2PNode);
                string oerr;
                OpenP2PManager m = OpenP2PManager.StartHost(Code, node, log, OnOpenP2PHostExited, out oerr);
                if (m != null)
                {
                    openP2P = m; OpenP2PNode = node;
                    Log("[OpenP2P] 房主节点进程已启动（线路: " + OpenP2PManager.ModeDisplayName(OpenP2PManager.CurrentMode) + "），节点名: " + node + "；正在登录 OpenP2P 网络（约 10~20 秒，登录完成后自动接受朋友）...");
                    OpenP2PManager mm = m;
                    Thread o2pReadyThread = new Thread(delegate ()
                    {
                        string werr;
                        if (!mm.WaitReady(60000, out werr))
                        {
                            if (!running || openP2P != mm) return;
                            Log("[OpenP2P] 房主节点登录失败: " + werr + "（继续使用原有直连/中继通道）");
                            openP2P = null; openP2PActive = false;
                            try { mm.Dispose(); } catch { }
                            return;
                        }
                        if (!running || openP2P != mm) return;
                        openP2PActive = true;
                        Log("[OpenP2P] 房主节点已登录上线，节点名: " + node + "；朋友加入时将自动使用 OpenP2P 加速");
                        PublishBeacon();
                    });
                    o2pReadyThread.IsBackground = true; o2pReadyThread.Start();
                }
                else
                {
                    Log("[OpenP2P] 启动失败: " + oerr + "（自动改用原有直连/中继通道）");
                }
            }
            PublishBeacon();
            PublishLobby();
            return true;
        }

        void OnEasyTierHostExited()
        {
            lock (slots)
            {
                easyTierActive = false; easyTier = null;
                if (!running) return;
                List<string> rm = null;
                foreach (KeyValuePair<string, GuestSlot> kv in slots)
                    if (kv.Value.Transport == "easytier") { if (rm == null) rm = new List<string>(); rm.Add(kv.Key); }
                if (rm != null)
                    for (int i = 0; i < rm.Count; i++) { slots.Remove(rm[i]); FreeVipLocked(rm[i]); }
                usedEtVips.Clear();
            }
            if (!running) return;
            Log("[EasyTier] 房主虚拟网卡进程已退出，EasyTier 朋友已从列表清理；其余通道不受影响，可重新创建房间恢复");
            if (OnChanged != null) OnChanged();
        }

        void OnOpenP2PHostExited()
        {
            if (!running) return;
            openP2PActive = false;
            List<string> notify = new List<string>();
            lock (slots)
            {
                List<string> rm = new List<string>();
                foreach (KeyValuePair<string, GuestSlot> kv in slots)
                    if (kv.Value.Link == null) { rm.Add(kv.Key); notify.Add(kv.Key); }
                for (int i = 0; i < rm.Count; i++) { slots.Remove(rm[i]); FreeVipLocked(rm[i]); }
            }
            // 通知仍依赖 OpenP2P 加速的朋友：房主节点已离线，请自动回退到普通直连/中继
            for (int i = 0; i < notify.Count; i++)
            {
                try { bus.PublishText(SigTopic, "t=o2pdown&h=" + Nonce + "&g=" + notify[i]); } catch { }
            }
            Log("[OpenP2P] 房主节点进程已退出，等待连接的朋友已清理，正在通知已连接的朋友自动改用直连/中继通道");
            if (OnChanged != null) OnChanged();
        }

        void BeaconLoop()
        {
            while (running)
            {
                Thread.Sleep(1000);
                if (!running) break;
                PublishBeacon();
                PublishLobby();
                // EasyTier 通道不走 PeerLink 心跳：清理超过 15 秒没有发来心跳的已连接朋友
                List<string> stale = null;
                lock (slots)
                {
                    int now = Util.Now();
                    foreach (KeyValuePair<string, GuestSlot> kv in slots)
                    {
                        GuestSlot gs = kv.Value;
                        if (gs.Connected && gs.Transport == "easytier" && gs.LastEtSeen != 0 && now - gs.LastEtSeen > 15000)
                        {
                            if (stale == null) stale = new List<string>();
                            stale.Add(kv.Key);
                        }
                    }
                    if (stale != null)
                        for (int i = 0; i < stale.Count; i++) { slots.Remove(stale[i]); FreeVipLocked(stale[i]); }
                }
                if (stale != null && running)
                {
                    Log("有 EasyTier 朋友已离线（超时），已从房间列表清理");
                    if (OnChanged != null) OnChanged();
                }
            }
        }

        string EosPart()
        {
            string s = EosPuid.Length > 0 ? "&e=" + EosPuid : "";
            if (ecdhPub.Length > 0) s += "&k=" + ecdhPub; // ECDH 公钥（URL-safe base64，不含 & = 等分隔符）
            if (!string.IsNullOrEmpty(Password)) s += "&pw=1"; // 只广播「需要密码」标志，不泄露密码本身
            return s;
        }

        void PublishBeacon()
        {
            bus.PublishText(SigTopic, "t=beacon&h=" + Sid + "&p=" + PortSpec + "&c=" + Util.JoinCands(hub.Cands) + "&n=" + Nonce + EosPart() + (vnic != null ? "&vn=1" : ""));
        }

        void PublishLobby()
        {
            if (!running) return;
            try
            {
                string nm = string.IsNullOrEmpty(RoomLabel) ? "PlayLink 房间" : RoomLabel;
                bus.PublishText(LobbyProtocol.Topic, LobbyProtocol.BuildBeacon(Code, nm, PortSpec, !string.IsNullOrEmpty(Password), vnic != null, Settings.PeerId));
            }
            catch { }
        }

        void PublishAccept(string gid, string vip)
        {
            string o2p = openP2PActive ? "&o=" + Uri.EscapeDataString(OpenP2PNode) + "&sp=" + Uri.EscapeDataString(PortSpec) + "&opm=" + OpenP2PManager.CurrentMode + "&opk=" + OpenP2PManager.ConfigFingerprint() : "";
            string et = easyTierActive ? "&etv=" + Uri.EscapeDataString(EasyTierManager.HostVip) : "";
            if (easyTierActive)
            {
                GuestSlot gs = null;
                lock (slots) slots.TryGetValue(gid, out gs);
                if (gs != null && !string.IsNullOrEmpty(gs.EtVip)) et += "&eti=" + Uri.EscapeDataString(gs.EtVip);
            }
            bus.PublishText(SigTopic, "t=accept&g=" + gid + "&h=" + Sid + "&c=" + Util.JoinCands(hub.Cands) + "&n=" + Nonce + EosPart() + (string.IsNullOrEmpty(vip) ? "" : "&v=" + vip) + o2p + et);
        }

        // 给新加入的朋友分配一个未占用的虚拟 IP（2..254），需在 slots 锁内调用
        string AllocVipLocked(string gid)
        {
            if (vnic == null) return "";
            for (int i = 2; i < 255; i++)
            {
                string vip = "10.77.0." + i;
                if (!usedVips.ContainsKey(vip)) { usedVips[vip] = gid; return vip; }
            }
            return "";
        }

        // 给新加入的朋友分配一个未占用的 EasyTier 虚拟 IP（10.126.126.2..254），需在 slots 锁内调用
        string AllocEtVipLocked(string gid)
        {
            if (!easyTierActive) return "";
            for (int i = 2; i < 255; i++)
            {
                string vip = "10.126.126." + i;
                if (!usedEtVips.ContainsKey(vip)) { usedEtVips[vip] = gid; return vip; }
            }
            return "";
        }

        void FreeVipLocked(string gid)
        {
            List<string> rm = null;
            foreach (KeyValuePair<string, string> kv in usedVips) if (kv.Value == gid) { if (rm == null) rm = new List<string>(); rm.Add(kv.Key); }
            if (rm != null) for (int i = 0; i < rm.Count; i++) usedVips.Remove(rm[i]);
            List<string> rmEt = null;
            foreach (KeyValuePair<string, string> kv in usedEtVips) if (kv.Value == gid) { if (rmEt == null) rmEt = new List<string>(); rmEt.Add(kv.Key); }
            if (rmEt != null) for (int i = 0; i < rmEt.Count; i++) usedEtVips.Remove(rmEt[i]);
        }

        void OnSig(byte[] payload)
        {
            string s = Encoding.UTF8.GetString(payload);
            string t = Util.ParseKV(s, "t");
            if (t == null) return;
            if (t == "join")
            {
                string gid = Util.ParseKV(s, "g");
                string gn = Util.ParseKV(s, "n");
                string cands = Util.ParseKV(s, "c") ?? "";
                string geos = Util.ParseKV(s, "e") ?? "";
                string guestK = Util.ParseKV(s, "k") ?? "";
                string w = Util.ParseKV(s, "w") ?? "";
                bool wantO2P = Util.ParseKV(s, "o2") == "1";
                bool wantEt = Util.ParseKV(s, "et") == "1";
                // 房主 OpenP2P 节点仍在登录：先不回复 accept，让朋友每 500ms 重试 join，登录完成后自动走 OpenP2P
                if (wantO2P && OpenP2PEnabled && !UseVnic && !openP2PActive && openP2P != null)
                {
                    if (Util.Now() - lastO2PWaitLog > 3000)
                    {
                        lastO2PWaitLog = Util.Now();
                        Log("有朋友加入，但 OpenP2P 节点仍在登录（通常 10~20 秒），登录完成后将自动接受...");
                    }
                    return;
                }
                if (string.IsNullOrEmpty(gid) || string.IsNullOrEmpty(gn)) return;
                if (!string.IsNullOrEmpty(Password) && w != Uri.EscapeDataString(Password))
                {
                    Log("有朋友尝试加入但房间密码不正确，已拒绝");
                    try { bus.PublishText(SigTopic, "t=deny&g=" + gid + "&r=pw"); } catch { }
                    return;
                }
                if (Whitelist != null && Whitelist.Count > 0)
                {
                    string pid = Util.ParseKV(s, "id") ?? "";
                    bool allowed = false;
                    if (pid.Length > 0)
                    {
                        for (int wi = 0; wi < Whitelist.Count; wi++)
                            if (string.Equals(Whitelist[wi].Trim(), pid, StringComparison.OrdinalIgnoreCase)) { allowed = true; break; }
                    }
                    if (!allowed)
                    {
                        Log("有朋友尝试加入但不在白名单中，已拒绝（对方联机 ID: " + (pid.Length > 0 ? pid : "未知") + "）");
                        try { bus.PublishText(SigTopic, "t=deny&g=" + gid + "&r=wl"); } catch { }
                        return;
                    }
                }
                GuestSlot slot = null;
                bool isNew = false;
                bool convertToLink = false;
                lock (slots)
                {
                    if (!slots.TryGetValue(gid, out slot))
                    {
                        slot = new GuestSlot(); slot.Gid = gid;
                        slot.Vip = AllocVipLocked(gid);
                        slot.EtVip = AllocEtVipLocked(gid);
                        slots[gid] = slot; isNew = true;
                    }
                    else if (!wantO2P && slot.Link == null)
                    {
                        // 朋友之前登记走 OpenP2P，现在自动回退/改用普通通道：复用该槽位并建立普通隧道
                        slot.Transport = ""; slot.Connected = false;
                        convertToLink = true;
                    }
                    slot.OpenP2PRequested = wantO2P;
                }
                PublishAccept(gid, slot.Vip);
                if (isNew || convertToLink)
                {
                    if (isNew)
                    {
                        if (easyTierActive && slot.EtVip.Length > 0 && !wantEt)
                            Log("有朋友加入房间，但对方未启用 EasyTier；已为对方预留虚拟 IP " + slot.EtVip + "，请对方在高级设置启用 EasyTier 并勾选加入后重新加入");
                        else if (easyTierActive && slot.EtVip.Length > 0)
                            Log("有朋友加入房间，EasyTier 虚拟 IP " + slot.EtVip + " 已分配，正在组网…");
                    }
                    if (!convertToLink && openP2PActive && slot.OpenP2PRequested)
                    {
                        Log("有朋友加入房间，等待 OpenP2P 加速打通端口映射...");
                        if (OnChanged != null) OnChanged();
                        return;
                    }
                    if (convertToLink) Log("朋友自动改用普通直连/中继通道，正在建立隧道...");
                    else Log("有朋友加入房间，正在建立隧道...");
                    if (OnChanged != null) OnChanged();
                    byte[] ecdhSecret = null;
                    if (ecdhKey != null && guestK.Length > 0) ecdhSecret = EcdhHelper.Derive(ecdhKey, guestK);
                    PeerLink link = new PeerLink(bus, hub, Code, gid, Nonce, gn, true, RelayOnly,
                        Util.SplitCands(cands), PortSpec, Ports, targetHost, "", EosPuid, geos, log, ecdhSecret);
                    link.UseVnic = (vnic != null && slot.Vip.Length > 0);
                    link.VnicVip = slot.Vip;
                    slot.Link = link;
                    GuestSlot slotRef = slot;
                    link.StreamsReady += delegate (PeerLink l, StreamManager sm)
                    {
                        if (slotRef.Link != l) return;
                        VnicHost vh = vnic;
                        if (vh != null && slotRef.Vip.Length > 0 && vh.AddGuest(slotRef.Vip, sm))
                        {
                            Log("[虚拟网卡] 朋友虚拟 IP: " + slotRef.Vip + "（对方游戏里选局域网即可，或直接连 " + slotRef.Vip + "）");
                        }
                        sm.OnFatal += delegate
                        {
                            if (slotRef.Link != l) return; // 已切换为 EasyTier 等其它传输，旧隧道的回调忽略
                            bool wasConnected = slotRef.Connected;
                            slotRef.Connected = false;
                            lock (slots)
                            {
                                GuestSlot cur;
                                if (slots.TryGetValue(slotRef.Gid, out cur) && cur == slotRef)
                                {
                                    slots.Remove(slotRef.Gid);
                                    FreeVipLocked(slotRef.Gid);
                                }
                            }
                            VnicHost vh2 = vnic;
                            if (vh2 != null && slotRef.Vip.Length > 0) vh2.RemoveGuest(slotRef.Vip);
                            try { l.Close(); } catch { }
                            if (wasConnected) Log("朋友的连接通道超时断开，已清理该连接");
                            if (OnChanged != null) OnChanged();
                        };
                    };
                    link.Connected += delegate (PeerLink l, List<PortMap> p, string tr)
                    {
                        if (slotRef.Link != l) return;
                        slotRef.Transport = tr; slotRef.Connected = true;
                        Log("朋友已连通，方式: " + PeerLink.TransportName(tr) + "，可以开始在游戏里联机了");
                        if (OnChanged != null) OnChanged();
                    };
                    link.StatusChanged += delegate (PeerLink l, string tr)
                    {
                        if (slotRef.Link != l) return;
                        slotRef.Transport = tr;
                        if (slotRef.Connected) Log("与朋友的连接已切换为: " + PeerLink.TransportName(tr));
                        if (OnChanged != null) OnChanged();
                    };
                    link.Failed += delegate (PeerLink l, string why)
                    {
                        if (slotRef.Link != l) return;
                        Log("与朋友的连接失败: " + why);
                        lock (slots) { slots.Remove(slotRef.Gid); FreeVipLocked(slotRef.Gid); }
                        VnicHost vh = vnic;
                        if (vh != null) vh.RemoveGuest(slotRef.Vip);
                        if (OnChanged != null) OnChanged();
                    };
                    link.Start();
                }
            }
            else if (t == "etok")
            {
                // 朋友 EasyTier 组网成功：标记为已连通并停掉旧的备用隧道，避免旧隧道超时把该朋友从列表里清掉
                string gid = Util.ParseKV(s, "g");
                string h = Util.ParseKV(s, "h");
                GuestSlot slot = null;
                lock (slots) { if (gid != null && h == Sid) slots.TryGetValue(gid, out slot); }
                if (slot == null) return;
                PeerLink old = slot.Link;
                slot.Link = null;
                if (old != null) { try { old.Close(); } catch { } }
                slot.Transport = "easytier"; slot.Connected = true; slot.LastEtSeen = Util.Now();
                Log("朋友已通过 EasyTier 虚拟局域网连通（虚拟 IP " + (slot.EtVip.Length > 0 ? slot.EtVip : "未知") + "），游戏内连接 " + EasyTierManager.HostVip + " 对应端口或局域网搜房即可");
                if (OnChanged != null) OnChanged();
            }
            else if (t == "etping")
            {
                string gid = Util.ParseKV(s, "g");
                string h = Util.ParseKV(s, "h");
                if (gid == null || h != Sid) return;
                lock (slots)
                {
                    GuestSlot slot = null;
                    if (slots.TryGetValue(gid, out slot) && slot.Transport == "easytier") slot.LastEtSeen = Util.Now();
                }
            }
            else if (t == "o2p")
            {
                string gid = Util.ParseKV(s, "g");
                string h = Util.ParseKV(s, "h");
                GuestSlot slot = null;
                lock (slots) { if (gid != null) slots.TryGetValue(gid, out slot); }
                if (slot == null || h != Sid) return;
                slot.Transport = "open2p2"; slot.Connected = true;
                Log("朋友已通过 OpenP2P 加速连通（游戏端口已映射到本机），可以开始联机了");
                if (OnChanged != null) OnChanged();
            }
            else if (t == "o2pfail")
            {
                string gid = Util.ParseKV(s, "g");
                GuestSlot slot = null;
                lock (slots)
                {
                    if (gid != null && slots.TryGetValue(gid, out slot))
                    {
                        // 若朋友已经自动回退并建立了普通隧道，迟到的 o2pfail 不能把它清掉
                        if (slot.Link != null) slot = null;
                        else { slots.Remove(gid); FreeVipLocked(gid); }
                    }
                }
                if (slot != null) { Log("朋友的 OpenP2P 加速启动失败，已清理该连接"); if (OnChanged != null) OnChanged(); }
            }
            else if (t == "direct")
            {
                string gid = Util.ParseKV(s, "g");
                string f = Util.ParseKV(s, "f");
                if (gid == null || f != "g") return;
                GuestSlot slot;
                lock (slots) { slots.TryGetValue(gid, out slot); }
                if (slot != null && slot.Link != null) slot.Link.OnPeerDirect();
            }
            else if (t == "leave")
            {
                // 朋友主动退出/通道断开：立即清理槽位与虚拟网卡，不必等 12 秒心跳超时
                string gid = Util.ParseKV(s, "g");
                if (string.IsNullOrEmpty(gid)) return;
                GuestSlot slot = null;
                lock (slots) { if (slots.TryGetValue(gid, out slot)) { slots.Remove(gid); FreeVipLocked(gid); } }
                if (slot == null) return;
                VnicHost vh = vnic;
                if (vh != null && slot.Vip.Length > 0) vh.RemoveGuest(slot.Vip);
                try { if (slot.Link != null) slot.Link.Close(); } catch { }
                Log("朋友已离开房间");
                if (OnChanged != null) OnChanged();
            }
        }

        public string Summary()
        {
            lock (slots)
            {
                int connected = 0, direct = 0, eos = 0, relay = 0, o2p = 0, et = 0;
                foreach (GuestSlot s in slots.Values)
                {
                    if (!s.Connected) continue;
                    connected++;
                    if (s.Transport == "eos") eos++;
                    else if (s.Transport == "direct") direct++;
                    else if (s.Transport == "open2p2") o2p++;
                    else if (s.Transport == "easytier") et++;
                    else relay++;
                }
                if (connected == 0)
                {
                    string etWait = easyTierActive ? " · EasyTier 已开启，本机虚拟 IP " + EasyTierManager.HostVip : "";
                    return "等待朋友加入…" + etWait;
                }
                List<string> parts = new List<string>();
                if (eos > 0) parts.Add("Epic " + eos);
                if (direct > 0) parts.Add("直连 " + direct);
                if (o2p > 0) parts.Add("OpenP2P " + o2p);
                if (et > 0) parts.Add("EasyTier " + et);
                if (relay > 0) parts.Add("中继 " + relay);
                if (parts.Count == 0) { parts.Add("直连 0"); parts.Add("中继 0"); }
                return "已连接 " + connected + " 位朋友（" + string.Join(" · ", parts.ToArray()) + "）" + (easyTierActive ? " · EasyTier 局域网 " + EasyTierManager.HostVip : "");
            }
        }

        /// <summary>所有已连接朋友的平均往返延迟（毫秒），无样本返回 -1。</summary>
        public int AvgRttMs
        {
            get
            {
                int sum = 0, n = 0;
                lock (slots)
                {
                    foreach (GuestSlot s in slots.Values)
                    {
                        if (!s.Connected || s.Link == null) continue;
                        int r = s.Link.RttMs;
                        if (r >= 0) { sum += r; n++; }
                    }
                }
                return n > 0 ? sum / n : -1;
            }
        }

        /// <summary>所有已连接朋友的平均丢包率（%），无样本返回 -1。</summary>
        public int AvgLossPercent
        {
            get
            {
                int sum = 0, n = 0;
                lock (slots)
                {
                    foreach (GuestSlot s in slots.Values)
                    {
                        if (!s.Connected || s.Link == null) continue;
                        int l = s.Link.LossPercent;
                        if (l >= 0) { sum += l; n++; }
                    }
                }
                return n > 0 ? sum / n : -1;
            }
        }

        /// <summary>连接质量文本，如「延迟 18 ms · 丢包 0%」；尚无测量数据时返回空串。</summary>
        public string QualitySummary()
        {
            int rtt = AvgRttMs;
            int loss = AvgLossPercent;
            List<string> parts = new List<string>();
            if (rtt >= 0) parts.Add("延迟 " + rtt + " ms");
            if (loss >= 0) parts.Add("丢包 " + loss + "%");
            return string.Join(" · ", parts.ToArray());
        }

        public int ConnectedCount
        {
            get
            {
                int n = 0;
                lock (slots) { foreach (GuestSlot s in slots.Values) if (s.Connected) n++; }
                return n;
            }
        }

        public long BytesUp
        {
            get { long v = 0; lock (slots) { foreach (GuestSlot s in slots.Values) if (s.Link != null) v += s.Link.BytesUp; } return v; }
        }
        public long BytesDown
        {
            get { long v = 0; lock (slots) { foreach (GuestSlot s in slots.Values) if (s.Link != null) v += s.Link.BytesDown; } return v; }
        }

        /// <summary>当前房间内的朋友列表快照（用于界面选择踢出）。</summary>
        public List<GuestInfo> SnapshotGuests()
        {
            List<GuestInfo> r = new List<GuestInfo>();
            lock (slots)
            {
                foreach (GuestSlot s in slots.Values)
                {
                    GuestInfo gi = new GuestInfo();
                    gi.Gid = s.Gid; gi.Vip = s.Vip; gi.Transport = s.Transport; gi.Connected = s.Connected;
                    r.Add(gi);
                }
            }
            return r;
        }

        /// <summary>把指定朋友移出房间：通知对方并立即关闭其连接、释放虚拟 IP。</summary>
        public bool Kick(string gid)
        {
            if (string.IsNullOrEmpty(gid)) return false;
            GuestSlot slot = null;
            lock (slots)
            {
                if (slots.TryGetValue(gid, out slot)) { slots.Remove(gid); FreeVipLocked(gid); }
            }
            if (slot == null) return false;
            try { bus.PublishText(SigTopic, "t=kick&g=" + gid); } catch { }
            VnicHost vh = vnic;
            if (vh != null && slot.Vip.Length > 0) { try { vh.RemoveGuest(slot.Vip); } catch { } }
            try { if (slot.Link != null) slot.Link.Close(); } catch { }
            Log("已将一位朋友移出房间");
            if (OnChanged != null) OnChanged();
            return true;
        }

        public void Stop()
        {
            if (!running) return;
            running = false;
            try { bus.PublishText(LobbyProtocol.Topic, LobbyProtocol.BuildBye(Code, Settings.PeerId)); } catch { }
            try { bus.PublishText(SigTopic, "t=bye"); } catch { }
            lock (slots)
            {
                foreach (GuestSlot s in slots.Values) { try { if (s.Link != null) s.Link.Close(); } catch { } }
                slots.Clear();
                usedVips.Clear();
                usedEtVips.Clear();
            }
            VnicHost vh = vnic; vnic = null;
            if (vh != null) { try { vh.Dispose(); } catch { } }
            if (sigKey != null) { bus.Unsubscribe(sigKey); sigKey = null; }
            OpenP2PManager om = openP2P; openP2P = null; openP2PActive = false;
            if (om != null) { try { om.Dispose(); } catch { } }
            EasyTierManager etm = easyTier; easyTier = null; easyTierActive = false;
            if (etm != null) { try { etm.Dispose(); } catch { } }
            try { if (lanBeacon != null) lanBeacon.Dispose(); } catch { }
            lanBeacon = null;
            try { if (ecdhKey != null) { ecdhKey.Dispose(); ecdhKey = null; } } catch { } ecdhPub = "";
            if (OnChanged != null) OnChanged();
        }
    }

    /// <summary>朋友：输入房间码找到房主，建立隧道并在本机监听对应端口。</summary>
    public class GuestEngine
    {
        readonly MqttBus bus;
        readonly UdpHub hub;
        readonly Action<string> log;
        readonly string bindAddr;
        public string Code;
        public string EosPuid = "";
        public string Password = "";
        /// <summary>大厅/房间列表显示名称（如游戏预设名）。</summary>
        public string RoomLabel = "";
        string Gid = Util.RandHex(6);
        readonly string Nonce = Util.RandHex(8);
        string SigTopic;
        string sigKey;
        Thread joinThread;
        volatile bool running;
        volatile bool sessionWanted;
        int reconnectAttempts;
        volatile bool accepted;
        volatile bool leaveSent;
        int joinDeadline;
        public volatile int State;        // 0 空闲, 1 查找房间, 2 建立连接, 3 已连接, 4 失败
        public string StateText = "";
        public string Transport = "";
        public List<PortMap> Ports = new List<PortMap>();
        public bool RelayOnly;
        // 虚拟网卡（虚拟局域网 10.77.0.0/24）：朋友侧虚拟 IP 由房主分配
        public bool UseVnic;
        public bool OpenP2PEnabled;
        public string VnicAdapterName = "PlayLink";
        VnicGuest vnic;
        public bool VnicActive { get { return vnic != null; } }
        public string Vip = "";
        public string VnicError = "";
        PeerLink link;
        string HostNonce = "";
        MeshManager mesh;
        volatile OpenP2PManager openP2P;
        volatile bool o2pFallback; // OpenP2P 不可用后本会话自动改用普通直连/中继，避免死等 OpenP2P
        public bool EasyTierEnabled;
        EasyTierManager easyTier;
        public string EtVip = "";
        public bool EasyTierActive { get { return easyTier != null; } }
        CngKey guestEcdhKey;
        string guestEcdhPub = "";
        public event Action OnChanged;

        /// <summary>当前连接的往返延迟（毫秒），未知为 -1。</summary>
        public int RttMs { get { PeerLink l = link; return l == null ? -1 : l.RttMs; } }
        /// <summary>当前连接的估算丢包率（%），中继无法统计时为 -1。</summary>
        public int LossPercent { get { PeerLink l = link; return l == null ? -1 : l.LossPercent; } }
        public long BytesUp { get { PeerLink l = link; return l == null ? 0 : l.BytesUp; } }
        public long BytesDown { get { PeerLink l = link; return l == null ? 0 : l.BytesDown; } }

        /// <summary>v2.2 Mesh：当前同房间朋友与连接方式（用于成员列表展示）。</summary>
        public string MeshSummary()
        {
            MeshManager mm = mesh;
            if (mm == null) return "";
            List<string> ps = mm.SnapshotPeers();
            if (ps.Count == 0) return "";
            return "同房间朋友：" + string.Join("  ", ps.ToArray());
        }

        public GuestEngine(MqttBus bus, UdpHub hub, string bindAddr, bool relayOnly, Action<string> log)
        {
            this.bus = bus; this.hub = hub; this.bindAddr = bindAddr; this.RelayOnly = relayOnly; this.log = log;
        }

        void Log(string s) { if (log != null) log(s); }
        void Changed() { Action h = OnChanged; if (h != null) h(); }

        public bool Join(string code)
        {
            sessionWanted = true;
            reconnectAttempts = 0;
            o2pFallback = false;
            return StartJoin(code);
        }

        bool StartJoin(string code)
        {
            if (running)
            {
                // 上一次连接失败（State==4）后允许直接再次加入：先清理旧会话/虚拟网卡
                if (State != 4) return false;
                StopInternal(false);
            }
            Gid = Util.RandHex(6);
            Code = code;
            SigTopic = "playlink/v2/" + code + "/sig";
            running = true; accepted = false; leaveSent = false; State = 1; StateText = "正在查找房间…"; Transport = ""; Ports = new List<PortMap>();
            Vip = ""; VnicError = "";
            guestEcdhKey = EcdhHelper.NewKey(out guestEcdhPub);
            Changed();
            sigKey = bus.Subscribe(SigTopic, OnSig);
            joinDeadline = Util.Now() + ((OpenP2PEnabled && !UseVnic) ? 60000 : 20000);
            joinThread = new Thread(JoinLoop); joinThread.IsBackground = true; joinThread.Start();
            return true;
        }

        void JoinLoop()
        {
            while (running && !accepted)
            {
                if (Util.Now() > joinDeadline)
                {
                    if (!accepted)
                    {
                        running = false;
                        State = 4;
                        StateText = "未找到房间：请确认房间码正确，且房主已经点了「创建房间」";
                        Changed();
                        Log("查找房间超时");
                    }
                    break;
                }
                string cands = Util.JoinCands(hub.Cands);
                string epart = EosPuid.Length > 0 ? "&e=" + EosPuid : "";
                if (guestEcdhPub.Length > 0) epart += "&k=" + guestEcdhPub;
                if (!string.IsNullOrEmpty(Password)) epart += "&w=" + Uri.EscapeDataString(Password);
                epart += "&id=" + Uri.EscapeDataString(Settings.PeerId);
                if (OpenP2PEnabled && !UseVnic && !o2pFallback) epart += "&o2=1";
                if (EasyTierEnabled && !UseVnic) epart += "&et=1";
                bus.PublishText(SigTopic, "t=join&g=" + Gid + "&c=" + cands + "&n=" + Nonce + epart);
                Thread.Sleep(500);
            }
        }

        // 会话恢复：连接意外中断后自动重新查找同一房间码并重建连接（最多 3 次）
        void HandleLinkLost(string reason, bool allowReconnect)
        {
            bool wanted = sessionWanted;
            StopInternal(false);
            if (!wanted || !allowReconnect)
            {
                sessionWanted = false;
                State = 4; StateText = "连接已断开（" + reason + "），请重新加入房间"; Changed();
                Log("连接已断开: " + reason);
                return;
            }
            if (reconnectAttempts >= 3)
            {
                sessionWanted = false;
                State = 4; StateText = "连接已断开（自动恢复失败，请重新加入）"; Changed();
                Log("连接中断（" + reason + "），已自动重试 3 次仍未恢复，请重新加入房间");
                return;
            }
            reconnectAttempts++;
            int attempt = reconnectAttempts;
            State = 2; StateText = "连接中断，正在自动恢复（" + attempt + "/3）…"; Changed();
            Log("连接中断（" + reason + "），正在自动恢复（第 " + attempt + "/3 次）...");
            Thread th = new Thread(delegate ()
            {
                Thread.Sleep(1500 + (attempt - 1) * 1000);
                if (!sessionWanted) return;
                if (running) return;
                string code = Code;
                if (!StartJoin(code)) return;
                State = 2; StateText = "正在自动恢复连接（" + attempt + "/3）…"; Changed();
                Log("正在自动重新加入房间 " + code + "（第 " + attempt + "/3 次）...");
            });
            th.IsBackground = true; th.Start();
        }

        void StartOpenP2PLink(string hostNode, string portSpec, string hostSid)
        {
            List<PortMap> ps = null;
            string perr;
            try { ps = Util.ParsePorts(portSpec, out perr); } catch { ps = null; }
            if (ps == null || ps.Count == 0)
            {
                OpenP2PFailed(hostSid, "房主端口信息无效");
                return;
            }
            string node = OpenP2PManager.DefaultNodeName;
            string err;
            OpenP2PManager mgr = OpenP2PManager.StartGuest(Code, node, hostNode, ps, log, OnGuestOpenP2PExited, out err);
            if (mgr == null) { OpenP2PFailed(hostSid, err ?? "启动失败"); return; }
            if (!running || o2pFallback) { try { mgr.Dispose(); } catch { } return; }
            openP2P = mgr;
            State = 2; StateText = "OpenP2P 节点登录中（约 10~20 秒）…"; Changed();
            Log("[OpenP2P] 加速核心已启动（线路: " + OpenP2PManager.ModeDisplayName(OpenP2PManager.CurrentMode) + "，本机节点 " + node + " → 房主节点 " + hostNode + "），正在登录 OpenP2P 节点（约 10~20 秒）...");
            string werr;
            if (!mgr.WaitReady(60000, out werr))
            {
                bool wasCurrent = (openP2P == mgr);
                if (wasCurrent) { openP2P = null; try { mgr.Dispose(); } catch { } }
                if (wasCurrent && running && !o2pFallback) OpenP2PFailed(hostSid, werr);
                return;
            }
            if (!running || openP2P != mgr || o2pFallback) { try { mgr.Dispose(); } catch { } return; }
            // 登录成功不等于端口映射已生效：OpenP2P 实测在登录后约 1~5 秒才启动本地端口监听，必须等到所有端口都 LISTEN 才能让游戏连接
            State = 2; StateText = "OpenP2P 节点已登录，正在等待端口映射生效（约 3~8 秒）…"; Changed();
            Log("[OpenP2P] 节点已登录，正在等待端口映射生效（" + Util.FormatPorts(ps) + "，约 3~8 秒）...");
            if (!OpenP2PManager.IsFastP2P)
            {
                string portErr;
                if (!mgr.WaitPortsReady(ps, 25000, out portErr))
                {
                    bool wasCurrent = (openP2P == mgr);
                    if (wasCurrent) { openP2P = null; try { mgr.Dispose(); } catch { } }
                    if (wasCurrent && running && !o2pFallback) OpenP2PFailed(hostSid, portErr);
                    return;
                }
            }
            else Thread.Sleep(2500);
            if (!running || openP2P != mgr || o2pFallback) { try { mgr.Dispose(); } catch { } return; }
            Ports = ps; Transport = "open2p2"; State = 3;
            StateText = "已连接（OpenP2P 加速）";
            Changed();
            Log("[OpenP2P] 加速通道已就绪（线路: " + OpenP2PManager.ModeDisplayName(OpenP2PManager.CurrentMode) + "，本机节点 " + node + " → 房主节点 " + hostNode + "），端口映射已监听：" + Util.FormatPorts(ps) + "，游戏内连接 127.0.0.1 对应端口即可");
            try { bus.PublishText(SigTopic, "t=o2p&g=" + Gid + "&h=" + hostSid); } catch { }
        }

        void OpenP2PFailed(string hostSid, string why)
        {
            bool alreadyFallback = o2pFallback;
            try { bus.PublishText(SigTopic, "t=o2pfail&g=" + Gid + "&h=" + hostSid); } catch { }
            OpenP2PManager om = openP2P; openP2P = null;
            if (om != null) { try { om.Dispose(); } catch { } }
            if (!running || alreadyFallback) return;
            o2pFallback = true;
            accepted = false;
            State = 2; StateText = "OpenP2P 暂不可用，正在自动改用普通直连/中继…"; Changed();
            Log("OpenP2P 加速不可用: " + why + "；正在自动回退到普通直连/中继通道，无需手动关闭 OpenP2P（OpenP2P 日志已保留在数据目录 logs 下）");
            Thread th = new Thread(delegate ()
            {
                Thread.Sleep(800);
                if (!running || accepted || !o2pFallback) return;
                joinDeadline = Util.Now() + 20000;
                joinThread = new Thread(JoinLoop);
                joinThread.IsBackground = true;
                joinThread.Start();
            });
            th.IsBackground = true; th.Start();
        }

        void OnGuestOpenP2PExited()
        {
            if (!running || State != 3) return;
            OpenP2PManager om = openP2P; openP2P = null;
            if (om != null) { try { om.Dispose(); } catch { } }
            o2pFallback = true; // OpenP2P 退出后重连直接走普通直连/中继，避免再次卡在 OpenP2P
            HandleLinkLost("OpenP2P 通道已断开", true);
        }

        void OnGuestEasyTierExited()
        {
            if (!running) return;
            EasyTierManager etm = easyTier; easyTier = null;
            if (etm != null) { try { etm.Dispose(); } catch { } }
            if (State == 3 && Transport == "easytier")
            {
                HandleLinkLost("EasyTier 虚拟局域网已断开", true);
            }
        }

        void StartEasyTierGuest(string hostVip, string myVip, string hn, string hc, string heos, string hvip, byte[] ecdhSecret, string hostSid)
        {
            if (!running) { return; }
            string err;
            EasyTierManager mgr = EasyTierManager.StartGuest(Code, myVip, hostVip, Settings.EasyTierPeer, log, OnGuestEasyTierExited, out err);
            if (mgr != null) easyTier = mgr;
            if (mgr == null || !mgr.IsAlive)
            {
                easyTier = null;
                if (mgr != null) { try { mgr.Dispose(); } catch { } }
                Log("[EasyTier] 启动失败: " + (err ?? "进程启动后立即退出") + "（自动改用端口转发/原有通道）");
                if (!running) return;
                StartAcceptedLink(hn, hc, heos, hvip, ecdhSecret);
                return;
            }
            if (!running) { easyTier = null; try { mgr.Dispose(); } catch { } return; }
            EtVip = myVip;
            State = 3; Transport = "easytier";
            StateText = "已连接（EasyTier 虚拟局域网）";
            Changed();
            Log("[EasyTier] 虚拟局域网已连通：本机虚拟 IP " + myVip + "，房主虚拟 IP " + hostVip + "；游戏里直接连接 " + hostVip + "（或局域网刷新房间），网络生效约需 3~8 秒");
            try { bus.PublishText(SigTopic, "t=etok&g=" + Gid + "&h=" + hostSid); } catch { }
            // EasyTier 通道不走 PeerLink 心跳：每 3 秒向房主报一次在线，房主据此检测掉线/崩溃
            string hbHost = hostSid;
            Thread hb = new Thread(delegate ()
            {
                int tick = 0;
                while (running && easyTier != null && Transport == "easytier")
                {
                    if (tick > 0) { try { bus.PublishText(SigTopic, "t=etping&g=" + Gid + "&h=" + hbHost); } catch { } }
                    tick++;
                    for (int i = 0; i < 3 && running && easyTier != null && Transport == "easytier"; i++) Thread.Sleep(1000);
                }
            });
            hb.IsBackground = true; hb.Start();
        }

        void StartAcceptedLink(string hn, string hc, string heos, string hvip, byte[] ecdhSecret)
        {
            if (!running) return;
            // 虚拟网卡：房主启用了虚拟网卡时 accept 里带分配给我的虚拟 IP
            if (UseVnic && hvip.Length > 0)
            {
                string verr;
                VnicGuest vg = VnicGuest.Start(VnicAdapterName, hvip, out verr);
                if (vg != null)
                {
                    vnic = vg; Vip = hvip;
                    Log("[虚拟网卡] 已创建虚拟网卡「" + VnicAdapterName + "」，本机虚拟 IP " + hvip + "，房主虚拟 IP " + VnicHost.HostIp + "（虚拟局域网 10.77.0.0/24）");
                }
                else
                {
                    VnicError = verr ?? "未知错误";
                    Log("[虚拟网卡] 启用失败: " + VnicError + "（继续使用端口转发模式）");
                }
            }
            else if (UseVnic)
            {
                VnicError = "房主未启用虚拟网卡";
                Log("[虚拟网卡] 房主没有启用虚拟网卡（或房主版本较旧），本次仅使用端口转发模式");
            }
            if (!running) return;
            Changed();
            Log("已找到房主，开始建立连接...");
            PeerLink lk = new PeerLink(bus, hub, Code, Gid, hn, Nonce, false, RelayOnly,
                Util.SplitCands(hc), "", null, "", bindAddr, EosPuid, heos, log, ecdhSecret);
            lk.UseVnic = (vnic != null);
            lk.VnicVip = Vip;
            lk.StatusChanged += delegate (PeerLink l, string tr)
            {
                Transport = tr;
                if (State == 3)
                {
                    StateText = "已连接（" + PeerLink.TransportName(tr) + "）";
                    Changed();
                }
            };
            lk.StreamsReady += delegate (PeerLink l, StreamManager sm)
            {
                VnicGuest vg = vnic;
                if (vg != null) vg.Attach(sm);
                if (vg != null && !RelayOnly && !string.IsNullOrEmpty(HostNonce) && !string.IsNullOrEmpty(Vip) && mesh == null)
                {
                    try
                    {
                        MeshManager mm = new MeshManager(bus, hub, Code, HostNonce, Vip, Gid, EosPuid, bindAddr, vg, log);
                        mm.OnPeersChanged = Changed;
                        mesh = mm;
                        mm.Start();
                    }
                    catch (Exception ex) { Log("[Mesh] 启动失败: " + ex.Message); }
                }
                // 连接建立后通道超时（直连/Epic/中继任一方式）：明确通知断开并清理，不再让界面停在“已连接”
                sm.OnFatal += delegate
                {
                    if (!running || link != l) return;
                    HandleLinkLost("通道超时", true);
                };
            };
            lk.Connected += delegate (PeerLink l, List<PortMap> p, string tr)
            {
                Ports = p; Transport = tr; State = 3;
                reconnectAttempts = 0;
                StateText = "已连接（" + PeerLink.TransportName(tr) + "）";
                Changed();
            };
            lk.Failed += delegate (PeerLink l, string why)
            {
                if (!running || (link != null && link != l)) return;
                bool canRetry = why == null || why.IndexOf("配置无效", StringComparison.Ordinal) < 0;
                HandleLinkLost("连接失败: " + why, canRetry);
            };
            link = lk;
            lk.Start();
        }

        void OnSig(byte[] payload)
        {
            string s = Encoding.UTF8.GetString(payload);
            string t = Util.ParseKV(s, "t");
            if (t == null) return;
            if (t == "accept")
            {
                if (accepted || !running) return;
                string g = Util.ParseKV(s, "g");
                if (g != Gid) return;
                string hn = Util.ParseKV(s, "n");
                string hc = Util.ParseKV(s, "c") ?? "";
                string heos = Util.ParseKV(s, "e") ?? "";
                string hvip = Util.ParseKV(s, "v") ?? "";
                string hostK = Util.ParseKV(s, "k") ?? "";
                string hostO2P = Uri.UnescapeDataString(Util.ParseKV(s, "o") ?? "");
                string portSpec = Uri.UnescapeDataString(Util.ParseKV(s, "sp") ?? "");
                string hostSid = Util.ParseKV(s, "h") ?? "";
                string hostMode = Util.ParseKV(s, "opm") ?? "";
                string hostOpk = Util.ParseKV(s, "opk") ?? "";
                string etv = Util.ParseKV(s, "etv") ?? "";
                string eti = Util.ParseKV(s, "eti") ?? "";
                if (string.IsNullOrEmpty(hn)) return;
                HostNonce = hn;
                byte[] ecdhSecret = null;
                if (guestEcdhKey != null && hostK.Length > 0) ecdhSecret = EcdhHelper.Derive(guestEcdhKey, hostK);
                accepted = true;
                if (EasyTierEnabled && !UseVnic && etv.Length > 0 && eti.Length > 0)
                {
                    State = 2; StateText = "已找到房主，正在启动 EasyTier 虚拟局域网…";
                    string ev = etv, ei = eti, ahn = hn, ahc = hc, aheos = heos, ahvip = hvip, ahs = hostSid;
                    byte[] sec = ecdhSecret;
                    Thread etThread = new Thread(delegate () { StartEasyTierGuest(ev, ei, ahn, ahc, aheos, ahvip, sec, ahs); });
                    etThread.IsBackground = true;
                    etThread.Start();
                    return;
                }
                if (EasyTierEnabled && !UseVnic && etv.Length == 0)
                    Log("[EasyTier] 已启用但房主未开启 EasyTier 虚拟局域网，本次沿用原有直连/中继通道");
                if (OpenP2PEnabled && !UseVnic && !o2pFallback && hostO2P.Length > 0 && portSpec.Length > 0)
                {
                    if (hostMode.Length > 0 && !string.Equals(hostMode, Settings.OpenP2PMode, StringComparison.OrdinalIgnoreCase))
                    {
                        OpenP2PFailed(hostSid, "线路不一致：房主使用「" + OpenP2PManager.ModeDisplayName(hostMode) + "」，你当前选择「" + OpenP2PManager.ModeDisplayName(Settings.OpenP2PMode) + "」，请双方在高级设置选择同一线路");
                        return;
                    }
                    if (hostOpk.Length > 0 && !string.Equals(hostOpk, OpenP2PManager.ConfigFingerprint(), StringComparison.OrdinalIgnoreCase))
                    {
                        OpenP2PFailed(hostSid, "OpenP2P 配置不一致：双方必须选择同一线路；自定义模式需填写同一个 OpenP2P 账号的相同 Token 和服务器");
                        return;
                    }
                    State = 2; StateText = "已找到房主，正在启动 OpenP2P 加速…";
                    string encodedHost = hostO2P, encodedSpec = portSpec, hs = hostSid;
                    Thread o2pThread = new Thread(delegate () { StartOpenP2PLink(encodedHost, encodedSpec, hs); });
                    o2pThread.IsBackground = true;
                    o2pThread.Start();
                    return;
                }
                State = 2; StateText = "已找到房主，正在建立连接…";
                // accept 回调运行在 MQTT 读线程上：创建虚拟网卡（netsh 配置可能耗时 1~3 秒）等重活必须挪到独立线程，
                // 否则会卡住整个 MQTT 接收线程，连 PORTS/直连包/Epic 握手帧都跟着延迟甚至超时
                Thread acceptThread = new Thread(delegate () { StartAcceptedLink(hn, hc, heos, hvip, ecdhSecret); });
                acceptThread.IsBackground = true;
                acceptThread.Start();
            }
            else if (t == "deny")
            {
                if (!running) return;
                string g = Util.ParseKV(s, "g");
                if (g != Gid) return;
                string r = Util.ParseKV(s, "r") ?? "";
                running = false;
                State = 4;
                StateText = r == "pw" ? "房间密码错误，请检查密码后重试" : (r == "wl" ? "你不在房主白名单中（把你的联机 ID 发给房主添加）" : "房主拒绝了加入请求");
                Changed();
                Log(StateText);
            }
            else if (t == "kick")
            {
                if (!running) return;
                string g = Util.ParseKV(s, "g");
                if (g != Gid) return;
                sessionWanted = false;
                StopInternal(false);
                State = 4; StateText = "你已被房主移出房间"; Changed();
                Log("你已被房主移出房间");
            }
            else if (t == "bye")
            {
                if (running && (State == 2 || State == 3))
                {
                    // 房主关闭了房间
                    bool wasRunning = running;
                    sessionWanted = false;
                    StopInternal(false);
                    State = 4; StateText = "房主已关闭房间"; Changed();
                    if (wasRunning) Log("房主已关闭房间，连接断开");
                }
            }
            else if (t == "o2pdown")
            {
                string g = Util.ParseKV(s, "g");
                string h = Util.ParseKV(s, "h");
                if (g != Gid || h != HostNonce) return;
                if (running && (Transport == "open2p2" || openP2P != null))
                {
                    Log("[OpenP2P] 房主节点已离线，正在自动改用普通直连/中继通道...");
                    o2pFallback = true;
                    HandleLinkLost("房主 OpenP2P 节点已离线", true);
                }
            }
            else if (t == "direct")
            {
                if (link == null) return;
                string g = Util.ParseKV(s, "g");
                string f = Util.ParseKV(s, "f");
                if (g == Gid && f == "h") link.OnPeerDirect();
            }
        }

        void StopInternal(bool markStopped)
        {
            // 主动退出/断开时通知房主立即清理（房主不用等心跳超时）
            if (running && !leaveSent && SigTopic != null)
            {
                leaveSent = true;
                try { bus.PublishText(SigTopic, "t=leave&g=" + Gid); } catch { }
            }
            running = false;
            MeshManager mm = mesh; mesh = null;
            if (mm != null) { try { mm.Dispose(); } catch { } }
            HostNonce = "";
            try { if (link != null) link.Close(); } catch { }
            link = null;
            OpenP2PManager om = openP2P; openP2P = null;
            if (om != null) { try { om.Dispose(); } catch { } }
            EasyTierManager etm = easyTier; easyTier = null;
            if (etm != null) { try { etm.Dispose(); } catch { } }
            EtVip = "";
            VnicGuest vg = vnic; vnic = null;
            if (vg != null) { try { vg.Dispose(); } catch { } }
            Vip = ""; VnicError = "";
            try { if (guestEcdhKey != null) { guestEcdhKey.Dispose(); guestEcdhKey = null; } } catch { } guestEcdhPub = "";
            if (sigKey != null) { bus.Unsubscribe(sigKey); sigKey = null; }
            if (markStopped) { State = 0; StateText = ""; }
        }

        public void Stop()
        {
            sessionWanted = false;
            StopInternal(true);
            Changed();
        }
    }
}
