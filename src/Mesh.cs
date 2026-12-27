using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;

namespace PlayLink
{
    /// <summary>
    /// v2.2 朋友间 Mesh 直连协调器（仅虚拟网卡模式）：
    /// 通过房间专属大厅主题互相发现朋友，按虚拟 IP 确定性决定角色，
    /// 复用 PeerLink 的 UDP 打洞 / Epic P2P / 中继热备建立朋友到朋友的独立通道。
    /// 广播仍走房主转发，单播优先走 Mesh 直连，直连失效自动回退房主转发。
    /// </summary>
    public class MeshManager : IDisposable
    {
        readonly MqttBus bus;
        readonly UdpHub hub;
        readonly string code;
        readonly string roomNonce;
        readonly string myVip;
        readonly uint myVipNum;
        readonly string selfGid;
        readonly string eosId;
        readonly string bindAddr;
        readonly VnicGuest vnic;
        readonly Action<string> log;
        readonly string meshTopic;
        readonly string sigTopic;
        readonly object peersLock = new object();
        readonly Dictionary<string, PeerInfo> peers = new Dictionary<string, PeerInfo>();
        string subMesh;
        string subSig;
        public Action OnPeersChanged;
        Thread loopThread;
        volatile bool closed;
        int lastHello;

        class PeerInfo
        {
            public string Vip = "";
            public uint VipNum;
            public string Gid = "";
            public string Cands = "";
            public string Eos = "";
            public string PeerId = "";
            public int LastSeen;
            public PeerLink Link;
            public string Via = "";
            public int RetryAt;
            public int RelaySince;
        }

        public MeshManager(MqttBus bus, UdpHub hub, string code, string roomNonce, string myVip, string selfGid,
            string eosId, string bindAddr, VnicGuest vnic, Action<string> log)
        {
            this.bus = bus; this.hub = hub; this.code = code; this.roomNonce = roomNonce ?? "";
            this.myVip = myVip ?? ""; this.selfGid = selfGid ?? ""; this.eosId = eosId ?? "";
            this.bindAddr = bindAddr; this.vnic = vnic; this.log = log;
            uint v; VnicHost.TryIp4(myVip, out v); myVipNum = v;
            meshTopic = "playlink/v2/" + code + "/mesh";
            sigTopic = "playlink/v2/" + code + "/sig";
        }

        void Log(string s) { Action<string> h = log; if (h != null) { try { h("[Mesh] " + s); } catch { } } }
        void NotifyChanged() { Action h = OnPeersChanged; if (h != null) { try { h(); } catch { } } }

        public int PeerCount { get { lock (peersLock) return peers.Count; } }

        public List<string> SnapshotPeers()
        {
            List<string> list = new List<string>();
            lock (peersLock)
            {
                foreach (PeerInfo p in peers.Values)
                    list.Add(p.Vip + (string.IsNullOrEmpty(p.Via) ? "（发现中）" : "（" + PeerLink.TransportName(p.Via) + "）"));
            }
            list.Sort();
            return list;
        }

        public void Start()
        {
            if (closed || myVipNum == 0) return;
            try { subMesh = bus.Subscribe(meshTopic, OnMeshRaw); } catch { }
            try { subSig = bus.Subscribe(sigTopic, OnSigRaw); } catch { }
            loopThread = new Thread(Loop); loopThread.IsBackground = true; loopThread.Name = "playlink-mesh"; loopThread.Start();
        }

        void PublishHello()
        {
            try
            {
                string msg = "t=mhello&v=" + Uri.EscapeDataString(myVip) + "&rn=" + Uri.EscapeDataString(roomNonce) +
                             "&g=" + Uri.EscapeDataString(selfGid) + "&c=" + Util.JoinCands(hub.Cands) +
                             "&e=" + Uri.EscapeDataString(eosId) + "&id=" + Uri.EscapeDataString(Settings.PeerId);
                bus.PublishText(meshTopic, msg);
                lastHello = Util.Now();
            }
            catch { }
        }

        void Loop()
        {
            while (!closed)
            {
                if (Util.Now() - lastHello >= 900) PublishHello();
                int now = Util.Now();
                List<PeerLink> closeList = null;
                List<PeerLink> startList = null;
                lock (peersLock)
                {
                    List<string> dead = null;
                    foreach (KeyValuePair<string, PeerInfo> kv in peers)
                    {
                        PeerInfo p = kv.Value;
                        if (now - p.LastSeen > 6500)
                        {
                            if (p.Link != null) { if (closeList == null) closeList = new List<PeerLink>(); closeList.Add(p.Link); p.Link = null; }
                            if (dead == null) dead = new List<string>();
                            dead.Add(kv.Key);
                            continue;
                        }
                        if (p.Link != null)
                        {
                            string tr = p.Link.Transport ?? "";
                            if (tr == "relay")
                            {
                                // 朋友间通道退化为公共中继：不占带宽，单播回退房主转发，稍后重试直连
                                if (p.RelaySince == 0) p.RelaySince = now;
                                else if (now - p.RelaySince > 1200)
                                {
                                    if (closeList == null) closeList = new List<PeerLink>();
                                    closeList.Add(p.Link);
                                    p.Link = null; p.Via = ""; p.RelaySince = 0; p.RetryAt = now + 10000;
                                    if (vnic != null) vnic.RemoveMeshRoute(p.Vip);
                                }
                            }
                            else p.RelaySince = 0;
                        }
                        else if (now >= p.RetryAt && p.Cands.Length > 0)
                        {
                            PeerLink lk = CreateLink(p);
                            if (lk != null)
                            {
                                p.Link = lk;
                                if (startList == null) startList = new List<PeerLink>();
                                startList.Add(lk);
                            }
                        }
                    }
                    if (dead != null) foreach (string d in dead) peers.Remove(d);
                }
                if (closeList != null) foreach (PeerLink l in closeList) { try { l.Close(); } catch { } }
                if (startList != null) foreach (PeerLink l in startList) { try { l.Start(); } catch { } }
                Thread.Sleep(180);
            }
        }

        PeerLink CreateLink(PeerInfo p)
        {
            bool hostSide = myVipNum < p.VipNum;
            uint low = Math.Min(myVipNum, p.VipNum), high = Math.Max(myVipNum, p.VipNum);
            string pair = low.ToString("x") + "-" + high.ToString("x");
            string gid = "m" + roomNonce + "-" + pair;
            string hn = "mesh-" + roomNonce + "-" + pair;
            string gn = "v1";
            List<string> cands = Util.SplitCands(p.Cands ?? "");
            PeerLink lk = new PeerLink(bus, hub, code, gid, hn, gn, hostSide, false, cands, "", null, "", bindAddr,
                eosId ?? "", p.Eos ?? "", log, null);
            lk.VnicOnly = true;
            lk.UseVnic = false;
            lk.VnicVip = myVip;
            string logVip = p.Vip;
            lk.StatusChanged += delegate (PeerLink l, string tr)
            {
                if (closed || tr == "relay") { if (vnic != null) vnic.RemoveMeshRoute(logVip); }
                if (closed) return;
                lock (peersLock)
                {
                    PeerInfo cur;
                    if (!peers.TryGetValue(logVip, out cur) || cur.Link != l) return;
                    cur.Via = tr;
                }
            };
            lk.StreamsReady += delegate (PeerLink l, StreamManager sm)
            {
                if (closed) return;
                lock (peersLock)
                {
                    PeerInfo cur;
                    if (!peers.TryGetValue(logVip, out cur) || cur.Link != l) return;
                }
                string tr = l.Transport ?? "";
                if (tr == "relay") { if (vnic != null) vnic.RemoveMeshRoute(logVip); return; }
                if (vnic != null && vnic.AddMeshRoute(logVip, sm, tr))
                {
                    Log("已与 " + logVip + " 建立朋友间直连（" + PeerLink.TransportName(tr) + "），单播流量不再经房主转发");
                    NotifyChanged();
                }
                sm.OnFatal += delegate { DropLink(logVip, l, "Mesh 通道超时断开"); };
            };
            lk.Connected += delegate (PeerLink l, List<PortMap> ps, string tr)
            {
                if (closed) return;
                lock (peersLock)
                {
                    PeerInfo cur;
                    if (peers.TryGetValue(logVip, out cur) && cur.Link == l) cur.Via = tr;
                }
            };
            lk.Failed += delegate (PeerLink l, string why) { DropLink(logVip, l, "直连未建立（" + (why ?? "未知原因") + "）"); };
            return lk;
        }

        void DropLink(string logVip, PeerLink l, string why)
        {
            if (vnic != null) vnic.RemoveMeshRoute(logVip);
            bool matched = false;
            lock (peersLock)
            {
                PeerInfo cur;
                if (peers.TryGetValue(logVip, out cur) && cur.Link == l)
                {
                    cur.Link = null; cur.Via = ""; cur.RelaySince = 0; cur.RetryAt = Util.Now() + 5000; matched = true;
                }
            }
            if (matched && !closed) { Log("与 " + logVip + " 的 " + (why ?? "连接中断") + "，单播已回退房主转发"); NotifyChanged(); }
            ThreadPool.QueueUserWorkItem(delegate { try { l.Close(); } catch { } });
        }

        void OnMeshRaw(byte[] payload)
        {
            try
            {
                if (closed || payload == null || payload.Length == 0) return;
                string s = Encoding.UTF8.GetString(payload);
                string t = Util.ParseKV(s, "t");
                if (t != "mhello" && t != "mbye") return;
                if ((Util.ParseKV(s, "rn") ?? "") != roomNonce) return;
                string vip = Uri.UnescapeDataString(Util.ParseKV(s, "v") ?? "");
                uint vnum;
                if (!VnicHost.TryIp4(vip, out vnum) || vnum == myVipNum || vnum == 0x0A4D0001u) return;
                PeerLink toClose = null;
                if (t == "mbye")
                {
                    lock (peersLock)
                    {
                        PeerInfo old;
                        if (peers.TryGetValue(vip, out old))
                        {
                            toClose = old.Link;
                            peers.Remove(vip);
                        }
                    }
                    if (vnic != null) vnic.RemoveMeshRoute(vip);
                    if (toClose != null) { try { toClose.Close(); } catch { } }
                    return;
                }
                string gid = Util.ParseKV(s, "g") ?? "";
                if (gid.Length == 0) return;
                string cands = Util.ParseKV(s, "c") ?? "";
                string eos = Util.ParseKV(s, "e") ?? "";
                string pid = Uri.UnescapeDataString(Util.ParseKV(s, "id") ?? "");
                bool isNew = false;
                lock (peersLock)
                {
                    PeerInfo p;
                    if (!peers.TryGetValue(vip, out p))
                    {
                        p = new PeerInfo(); p.Vip = vip; p.VipNum = vnum; p.Gid = gid;
                        peers[vip] = p;
                        isNew = true;
                    }
                    if (p.Gid != gid)
                    {
                        // 同一虚拟 IP 换了新会话：关闭旧通道，重新协调
                        toClose = p.Link; p.Link = null; p.Via = ""; p.RetryAt = 0; p.RelaySince = 0;
                        p.Gid = gid;
                    }
                    p.Cands = cands; p.Eos = eos; p.PeerId = pid; p.LastSeen = Util.Now();
                }
                if (toClose != null) { try { toClose.Close(); } catch { } if (vnic != null) vnic.RemoveMeshRoute(vip); }
                if (isNew) NotifyChanged();
            }
            catch { }
        }

        void OnSigRaw(byte[] payload)
        {
            try
            {
                if (closed || payload == null || payload.Length == 0) return;
                string s = Encoding.UTF8.GetString(payload);
                if (Util.ParseKV(s, "t") != "direct") return;
                string g = Util.ParseKV(s, "g") ?? "";
                PeerLink target = null;
                lock (peersLock)
                {
                    foreach (PeerInfo p in peers.Values)
                    {
                        if (p.Link != null && p.Link.Gid == g) { target = p.Link; break; }
                    }
                }
                if (target != null) target.OnPeerDirect();
            }
            catch { }
        }

        public void Dispose()
        {
            if (closed) return;
            closed = true;
            try { bus.PublishText(meshTopic, "t=mbye&v=" + Uri.EscapeDataString(myVip) + "&rn=" + Uri.EscapeDataString(roomNonce)); } catch { }
            if (subMesh != null) { try { bus.Unsubscribe(subMesh); } catch { } subMesh = null; }
            if (subSig != null) { try { bus.Unsubscribe(subSig); } catch { } subSig = null; }
            List<PeerLink> closeList = null;
            lock (peersLock)
            {
                foreach (PeerInfo p in peers.Values) if (p.Link != null) { if (closeList == null) closeList = new List<PeerLink>(); closeList.Add(p.Link); }
                peers.Clear();
            }
            if (closeList != null) foreach (PeerLink l in closeList) { try { l.Close(); } catch { } }
            if (vnic != null) { try { vnic.ClearMeshRoutes(); } catch { } }
        }
    }
}