using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace PlayLink
{
    /// <summary>Wintun 驱动（WireGuard 官方开源 TUN 驱动，wintun.dll 内嵌在 exe 里）的 P/Invoke 绑定。</summary>
    static class WintunApi
    {
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern IntPtr LoadLibraryExW(string path, IntPtr file, uint flags);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Ansi)]
        static extern IntPtr GetProcAddress(IntPtr mod, string name);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool SetDllDirectoryW(string dir);

        delegate IntPtr CreateAdapterFn([MarshalAs(UnmanagedType.LPWStr)] string name, [MarshalAs(UnmanagedType.LPWStr)] string tunnelType, IntPtr requestedGuid);
        delegate IntPtr OpenAdapterFn([MarshalAs(UnmanagedType.LPWStr)] string name);
        delegate void CloseAdapterFn(IntPtr adapter);
        delegate void GetAdapterLuidFn(IntPtr adapter, IntPtr luid);
        delegate IntPtr StartSessionFn(IntPtr adapter, uint capacity);
        delegate void EndSessionFn(IntPtr session);
        delegate IntPtr GetReadWaitEventFn(IntPtr session);
        delegate IntPtr ReceivePacketFn(IntPtr session, out uint packetSize);
        delegate void ReleaseReceivePacketFn(IntPtr session, IntPtr packet);
        delegate IntPtr AllocateSendPacketFn(IntPtr session, uint packetSize);
        delegate void SendPacketFn(IntPtr session, IntPtr packet);

        static CreateAdapterFn _createAdapter;
        static OpenAdapterFn _openAdapter;
        static CloseAdapterFn _closeAdapter;
        static GetAdapterLuidFn _getAdapterLuid;
        static StartSessionFn _startSession;
        static EndSessionFn _endSession;
        static GetReadWaitEventFn _getReadWaitEvent;
        static ReceivePacketFn _receivePacket;
        static ReleaseReceivePacketFn _releaseReceivePacket;
        static AllocateSendPacketFn _allocateSendPacket;
        static SendPacketFn _sendPacket;
        static IntPtr mod;

        public static bool Loaded { get { return mod != IntPtr.Zero; } }

        static T Bind<T>(IntPtr m, string name) where T : class
        {
            IntPtr p = GetProcAddress(m, name);
            if (p == IntPtr.Zero) throw new Exception("wintun.dll 缺少导出函数: " + name);
            return (T)(object)Marshal.GetDelegateForFunctionPointer(p, typeof(T));
        }

        public static bool EnsureLoaded(out string err)
        {
            err = null;
            if (mod != IntPtr.Zero) return true;
            if (IntPtr.Size != 8) { err = "虚拟网卡只支持 64 位 Windows"; return false; }
            string dllPath = FindOrExtractDll(out err);
            if (dllPath == null) return false;
            try { SetDllDirectoryW(Path.GetDirectoryName(dllPath)); } catch { }
            mod = LoadLibraryExW(dllPath, IntPtr.Zero, 0x00000008 /* LOAD_WITH_ALTERED_SEARCH_PATH */);
            if (mod == IntPtr.Zero)
            {
                int e = Marshal.GetLastWin32Error();
                err = "加载 wintun.dll 失败（错误码 " + e + "）：" + dllPath;
                return false;
            }
            try
            {
                _createAdapter = Bind<CreateAdapterFn>(mod, "WintunCreateAdapter");
                _openAdapter = Bind<OpenAdapterFn>(mod, "WintunOpenAdapter");
                _closeAdapter = Bind<CloseAdapterFn>(mod, "WintunCloseAdapter");
                _getAdapterLuid = Bind<GetAdapterLuidFn>(mod, "WintunGetAdapterLUID");
                _startSession = Bind<StartSessionFn>(mod, "WintunStartSession");
                _endSession = Bind<EndSessionFn>(mod, "WintunEndSession");
                _getReadWaitEvent = Bind<GetReadWaitEventFn>(mod, "WintunGetReadWaitEvent");
                _receivePacket = Bind<ReceivePacketFn>(mod, "WintunReceivePacket");
                _releaseReceivePacket = Bind<ReleaseReceivePacketFn>(mod, "WintunReleaseReceivePacket");
                _allocateSendPacket = Bind<AllocateSendPacketFn>(mod, "WintunAllocateSendPacket");
                _sendPacket = Bind<SendPacketFn>(mod, "WintunSendPacket");
            }
            catch (Exception ex) { err = ex.Message; return false; }
            return true;
        }

        static string FindOrExtractDll(out string error)
        {
            error = null;
            string exeDir = Path.GetDirectoryName(System.Windows.Forms.Application.ExecutablePath);
            string[] cands = new string[] {
                Path.Combine(exeDir, "wintun.dll"),
                Path.Combine(exeDir, "wintun\\wintun.dll")
            };
            for (int i = 0; i < cands.Length; i++) if (File.Exists(cands[i])) return cands[i];

            string dstDir = Path.Combine(EosConfig.ConfigDir, "wintun");
            string dst = Path.Combine(dstDir, "wintun.dll");
            try
            {
                if (File.Exists(dst) && new FileInfo(dst).Length > 300000) return dst;
                System.Reflection.Assembly asm = typeof(WintunApi).Assembly;
                using (Stream s = asm.GetManifestResourceStream("PlayLink.wintun.dll"))
                {
                    if (s == null) { error = "exe 内未内置 wintun.dll，请把 wintun.dll 放在 PlayLink.exe 同目录"; return null; }
                    Directory.CreateDirectory(dstDir);
                    string tmp = dst + ".tmp";
                    using (FileStream fs = new FileStream(tmp, FileMode.Create, FileAccess.Write)) { s.CopyTo(fs); }
                    if (File.Exists(dst)) File.Delete(dst);
                    File.Move(tmp, dst);
                }
                return dst;
            }
            catch (Exception ex) { error = "释放 wintun.dll 失败: " + ex.Message; return null; }
        }

        public static IntPtr CreateAdapter(string name, Guid guid)
        {
            IntPtr pg = Marshal.AllocHGlobal(16);
            try
            {
                byte[] b = guid.ToByteArray();
                Marshal.Copy(b, 0, pg, 16);
                return _createAdapter(name, "PlayLink", pg);
            }
            finally { Marshal.FreeHGlobal(pg); }
        }
        public static IntPtr OpenAdapter(string name) { return _openAdapter(name); }
        public static void CloseAdapter(IntPtr a) { if (a != IntPtr.Zero) _closeAdapter(a); }
        public static IntPtr StartSession(IntPtr a, uint cap) { return _startSession(a, cap); }
        public static void EndSession(IntPtr s) { if (s != IntPtr.Zero) _endSession(s); }
        public static IntPtr GetReadWaitEvent(IntPtr s) { return _getReadWaitEvent(s); }
        public static IntPtr ReceivePacket(IntPtr s, out uint size) { return _receivePacket(s, out size); }
        public static void ReleaseReceivePacket(IntPtr s, IntPtr p) { _releaseReceivePacket(s, p); }
        public static IntPtr AllocateSendPacket(IntPtr s, uint size) { return _allocateSendPacket(s, size); }
        public static void SendPacket(IntPtr s, IntPtr p) { _sendPacket(s, p); }

        [DllImport("kernel32.dll")]
        public static extern uint WaitForSingleObject(IntPtr h, uint ms);
    }

    /// <summary>一块 Wintun 虚拟网卡：创建适配器、配置 IPv4、收发 IP 数据包。</summary>
    public class TunAdapter : IDisposable
    {
        IntPtr adapter, session, waitEvent;
        Thread rxThread;
        volatile bool closed;
        public string Name;
        public string Ip;
        public Action<byte[]> OnPacket;
        public string LastError = "";
        long rxCount, txCount;
        public long RxCount { get { return Interlocked.Read(ref rxCount); } }
        public long TxCount { get { return Interlocked.Read(ref txCount); } }

        TunAdapter() { }

        public static TunAdapter Open(string name, string ip, string mask, out string err)
        {
            err = null;
            if (!WintunApi.EnsureLoaded(out err)) return null;
            if (!IsAdmin()) { err = "虚拟网卡需要管理员权限：请右键 PlayLink.exe →「以管理员身份运行」"; return null; }

            // 由网卡名派生固定 GUID：同一网卡名每次都映射到同一个 GUID（Windows 会记住这个网络，不会重复弹防火墙询问），
            // 不同名字（如同一台电脑上测试用的 PlayLinkH / PlayLinkG）GUID 不同，可同时存在互不冲突
            Guid guid;
            using (System.Security.Cryptography.MD5 md5 = System.Security.Cryptography.MD5.Create())
            {
                byte[] h = md5.ComputeHash(System.Text.Encoding.UTF8.GetBytes("PlayLink.Vnic|" + name.ToLowerInvariant()));
                guid = new Guid(new byte[] { h[0], h[1], h[2], h[3], h[4], h[5], (byte)((h[6] & 0x0F) | 0x40), h[7], (byte)((h[8] & 0x3F) | 0x80), h[9], h[10], h[11], h[12], h[13], h[14], h[15] });
            }
            IntPtr adapter = WintunApi.OpenAdapter(name);
            if (adapter == IntPtr.Zero)
            {
                adapter = WintunApi.CreateAdapter(name, guid);
                if (adapter == IntPtr.Zero)
                {
                    int code = Marshal.GetLastWin32Error();
                    if (code == 5) err = "创建虚拟网卡被拒绝（错误码 5）：请以管理员身份运行 PlayLink";
                    else if (code == 577) err = "加载 Wintun 驱动失败（错误码 577，驱动签名被系统拒绝）";
                    else err = "创建虚拟网卡失败（错误码 " + code + "）";
                    return null;
                }
            }
            IntPtr session = IntPtr.Zero;
            try
            {
                session = WintunApi.StartSession(adapter, 0x40000 /* 256 KiB */);
                if (session == IntPtr.Zero)
                {
                    err = "启动虚拟网卡会话失败（错误码 " + Marshal.GetLastWin32Error() + "）";
                    WintunApi.CloseAdapter(adapter);
                    return null;
                }
                TunAdapter t = new TunAdapter();
                t.adapter = adapter; t.session = session; t.Name = name; t.Ip = ip;
                t.waitEvent = WintunApi.GetReadWaitEvent(session);
                // 等适配器出现在系统里，再配置 IP（ConfigureIp 内部会重试）
                string cfgErr = "";
                bool ok = ConfigureIp(name, ip, mask, out cfgErr);
                if (!ok)
                {
                    err = "配置虚拟网卡 IP 失败: " + cfgErr;
                    t.Dispose();
                    return null;
                }
                // 把这块虚拟网络设为「专用网络」（后台执行，不阻塞）
                SetProfilePrivateAsync(name);
                return t;
            }
            catch (Exception ex)
            {
                err = ex.Message;
                if (session != IntPtr.Zero) WintunApi.EndSession(session);
                WintunApi.CloseAdapter(adapter);
                return null;
            }
        }

        public static bool IsAdmin()
        {
            try
            {
                System.Security.Principal.WindowsIdentity id = System.Security.Principal.WindowsIdentity.GetCurrent();
                System.Security.Principal.WindowsPrincipal p = new System.Security.Principal.WindowsPrincipal(id);
                return p.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }

        static bool HasIp(string name, string ip)
        {
            try
            {
                System.Net.NetworkInformation.NetworkInterface[] nis = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces();
                for (int i = 0; i < nis.Length; i++)
                {
                    if (!string.Equals(nis[i].Name, name, StringComparison.OrdinalIgnoreCase)) continue;
                    foreach (System.Net.NetworkInformation.UnicastIPAddressInformation ua in nis[i].GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.ToString() == ip) return true;
                    }
                }
            }
            catch { }
            return false;
        }

        static bool ConfigureIp(string name, string ip, string mask, out string err)
        {
            err = "";
            // netsh 子命令关键字在各语言 Windows 下通用；反复设置并用 .NET 网卡枚举确认 IP 已经真正生效
            for (int i = 0; i < 8; i++)
            {
                RunHidden("netsh", "interface ipv4 set address name=\"" + name + "\" source=static addr=" + ip + " mask=" + mask + " gateway=none");
                for (int j = 0; j < 12; j++)
                {
                    if (HasIp(name, ip))
                    {
                        RunHidden("netsh", "interface ipv4 set subinterface \"" + name + "\" mtu=1400 store=active");
                        RunHidden("netsh", "interface ipv4 set interface \"" + name + "\" metric=10");
                        return true;
                    }
                    Thread.Sleep(250);
                }
            }
            err = "设置 IP " + ip + " 未生效";
            return false;
        }

        // 把虚拟网络设为「专用网络」：游戏弹窗允许「专用网络」访问时，虚拟网卡上的流量才能放行。
        // PowerShell 首次加载网络模块较慢（约 10 秒），放后台执行，不阻塞建房/加入。
        static void SetProfilePrivateAsync(string name)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("powershell",
                    "-NoProfile -WindowStyle Hidden -Command \"Set-NetConnectionProfile -InterfaceAlias '" + name + "' -NetworkCategory Private -ErrorAction SilentlyContinue\"");
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.WindowStyle = ProcessWindowStyle.Hidden;
                Process.Start(psi);
            }
            catch { }
        }

        static string RunHidden(string exe, string args)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(exe, args);
                psi.UseShellExecute = false; psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true; psi.RedirectStandardError = true;
                using (Process p = Process.Start(psi))
                {
                    string o = p.StandardOutput.ReadToEnd();
                    p.WaitForExit(4000);
                    return o;
                }
            }
            catch { return null; }
        }

        /// <summary>开始读取虚拟网卡上"本机要发出去"的 IP 包（操作系统写进来的）。</summary>
        public void StartReceive()
        {
            rxThread = new Thread(RxLoop);
            rxThread.IsBackground = true;
            rxThread.Start();
        }

        void RxLoop()
        {
            while (!closed)
            {
                bool got = false;
                try
                {
                    uint size;
                    IntPtr p = WintunApi.ReceivePacket(session, out size);
                    if (p != IntPtr.Zero)
                    {
                        got = true;
                        byte[] buf = new byte[size];
                        Marshal.Copy(p, buf, 0, (int)size);
                        WintunApi.ReleaseReceivePacket(session, p);
                        Interlocked.Increment(ref rxCount);
                        Action<byte[]> h = OnPacket;
                        if (h != null) { try { h(buf); } catch { } }
                        if (size > 0) continue; // 可能还有包，继续读
                    }
                }
                catch { }
                if (!got)
                {
                    try { WintunApi.WaitForSingleObject(waitEvent, 5); } catch { Thread.Sleep(2); }
                }
            }
        }

        /// <summary>把收到的 IP 包注入虚拟网卡（本机程序看到像是从虚拟局域网收到）。</summary>
        public bool WritePacket(byte[] pkt)
        {
            return pkt != null && WritePacket(pkt, 0, pkt.Length);
        }

        /// <summary>直接从帧缓冲区 [off, off+len) 注入 IP 包，免去中间 byte[] 分配与拷贝。</summary>
        public bool WritePacket(byte[] pkt, int off, int len)
        {
            if (closed || session == IntPtr.Zero || pkt == null || len < 20 || off < 0 || off + len > pkt.Length) return false;
            try
            {
                IntPtr p = WintunApi.AllocateSendPacket(session, (uint)len);
                if (p == IntPtr.Zero) return false;
                Marshal.Copy(pkt, off, p, len);
                WintunApi.SendPacket(session, p);
                Interlocked.Increment(ref txCount);
                return true;
            }
            catch { return false; }
        }

        public void Dispose()
        {
            if (closed) return;
            closed = true;
            try { if (session != IntPtr.Zero) WintunApi.EndSession(session); } catch { }
            session = IntPtr.Zero;
            try { if (adapter != IntPtr.Zero) WintunApi.CloseAdapter(adapter); } catch { }
            adapter = IntPtr.Zero;
        }
    }

    /// <summary>
    /// 虚拟局域网（房主侧）：本机虚拟 IP 10.77.0.1，朋友依次分配 10.77.0.2、10.77.0.3…
    /// 房主在这里做 IP 包转发：本机↔朋友、朋友↔朋友，广播/组播泛洪给所有朋友。
    /// </summary>
    public class VnicHost : IDisposable
    {
        public const string HostIp = "10.77.0.1";
        public const string Mask = "255.255.255.0";
        const int MaxPacket = 1600;

        class GuestEntry
        {
            public uint Ip;      // 朋友虚拟 IP（网络字节序的 uint，免去每包拼字符串）
            public StreamManager Sm;
            public BlockingCollection<byte[]> TxQueue; // 房主转发优化：每位朋友独立发送队列，慢朋友不阻塞其他人
            public volatile bool Removed;
            public Thread TxThread;
        }

        const uint HostIpNum = 0x0A4D0001u; // 10.77.0.1
        readonly TunAdapter tun;
        readonly Dictionary<uint, GuestEntry> guests = new Dictionary<uint, GuestEntry>();
        readonly object lockObj = new object();
        volatile bool closed;
        public readonly string AdapterName;
        public readonly string Ip;
        bool disposing;

        VnicHost(TunAdapter t, string adapterName, string ip) { tun = t; AdapterName = adapterName; Ip = ip; }

        internal static bool TryIp4(string s, out uint v)
        {
            v = 0;
            IPAddress a;
            if (string.IsNullOrEmpty(s) || !IPAddress.TryParse(s, out a)) return false;
            byte[] b = a.GetAddressBytes();
            if (b.Length != 4) return false;
            v = ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
            return true;
        }

        public static VnicHost Start(string adapterName, out string err)
        {
            string name = string.IsNullOrEmpty(adapterName) ? "PlayLink" : adapterName;
            TunAdapter t = TunAdapter.Open(name, HostIp, Mask, out err);
            if (t == null) return null;
            VnicHost h = new VnicHost(t, name, HostIp);
            t.OnPacket = h.OnLocalOutbound;
            t.StartReceive();
            return h;
        }

        /// <summary>登记一位朋友：把对方虚拟 IP 与隧道绑定；之后双向转发 IP 包。</summary>
        public bool AddGuest(string vip, StreamManager sm)
        {
            if (closed || tun == null || sm == null || string.IsNullOrEmpty(vip)) return false;
            uint vipNum;
            if (!TryIp4(vip, out vipNum)) return false;
            GuestEntry e = new GuestEntry(); e.Ip = vipNum; e.Sm = sm;
            e.TxQueue = new BlockingCollection<byte[]>(256);
            e.TxThread = new Thread(delegate ()
            {
                while (!closed && !e.Removed)
                {
                    byte[] frame;
                    try { if (!e.TxQueue.TryTake(out frame, 300)) continue; }
                    catch { break; }
                    if (frame == null) continue;
                    try { e.Sm.SendIpFrame(frame); } catch { }
                }
            });
            e.TxThread.IsBackground = true; e.TxThread.Name = "vnic-tx";
            GuestEntry old;
            lock (lockObj) { guests.TryGetValue(vipNum, out old); guests[vipNum] = e; }
            if (old != null) { old.Removed = true; try { old.TxQueue.CompleteAdding(); } catch { } }
            e.TxThread.Start();
            sm.ExtraFrameHandler = delegate (byte[] f)
            {
                if (closed || e.Removed || f == null || f.Length < 21 || f[0] != Frame.IPPKT) return;
                OnFromGuest(vipNum, f, 1, f.Length - 1);
            };
            return true;
        }

        public void RemoveGuest(string vip)
        {
            uint v;
            if (!TryIp4(vip, out v)) return;
            GuestEntry old = null;
            lock (lockObj) { if (guests.TryGetValue(v, out old)) guests.Remove(v); }
            if (old != null) { old.Removed = true; try { old.TxQueue.CompleteAdding(); } catch { } }
        }

        internal static uint Ip4(byte[] p, int o) { return ((uint)p[o] << 24) | ((uint)p[o + 1] << 16) | ((uint)p[o + 2] << 8) | p[o + 3]; }

        internal static bool IsFlood(byte[] p, int o)
        {
            if (p.Length - o < 20 || ((p[o] >> 4) != 4)) return false;
            uint d = Ip4(p, o + 16);
            if (d == 0xFFFFFFFFu) return true;           // 255.255.255.255
            if ((d & 0xFFu) == 0xFFu) return true;        // 任意子网定向广播（如 192.168.1.255 / 10.77.0.255 / 10.77.0.255 等）——纯广播大厅类游戏常用
            if ((d & 0xF0000000u) == 0xE0000000u) return true; // 224.0.0.0/4 组播
            return false;
        }

        // ---------- L2 广播大厅兼容：把子网定向广播改写为 255.255.255.255，并增量修正 IP/UDP/TCP 校验和 ----------
        // Wintun 是三层网卡收不到原始以太网帧，但多数“局域网大厅”游戏只依赖 IPv4 广播/组播发现房间；
        // 把游戏硬编码的 x.x.x.255 广播归一化为受限广播后，Windows 各网卡上的游戏都能收到，跨虚拟局域网可正常搜房。
        static ushort Read16(byte[] b, int o) { return (ushort)((b[o] << 8) | b[o + 1]); }
        static void Write16(byte[] b, int o, ushort v) { b[o] = (byte)(v >> 8); b[o + 1] = (byte)v; }

        static ushort UpdateCksum(ushort oldCk, ushort oldHi, ushort oldLo)
        {
            uint sum = (uint)(~oldCk & 0xFFFF);
            sum += (uint)(~oldHi & 0xFFFF) + 0xFFFFu;
            sum += (uint)(~oldLo & 0xFFFF) + 0xFFFFu;
            while ((sum >> 16) != 0) sum = (sum & 0xFFFF) + (sum >> 16);
            return (ushort)(~sum & 0xFFFF);
        }

        static byte[] RewriteDirectedBroadcast(byte[] p, int o, int len)
        {
            if (len < 20 || ((p[o] >> 4) != 4)) return null;
            int ihl = (p[o] & 0x0F) * 4;
            if (ihl < 20 || ihl > len) return null;
            uint d = Ip4(p, o + 16);
            if (d == 0xFFFFFFFFu || (d & 0xFFu) != 0xFFu) return null;
            byte[] b = new byte[len];
            Buffer.BlockCopy(p, o, b, 0, len);
            ushort oldHi = (ushort)(d >> 16), oldLo = (ushort)(d & 0xFFFF);
            Write16(b, 10, UpdateCksum(Read16(b, 10), oldHi, oldLo));
            b[16] = 255; b[17] = 255; b[18] = 255; b[19] = 255;
            byte proto = b[9];
            int l4ck = -1;
            if (proto == 17 && len >= ihl + 8) { if (Read16(b, ihl + 6) != 0) l4ck = ihl + 6; }
            else if (proto == 6 && len >= ihl + 20) l4ck = ihl + 16;
            if (l4ck >= 0) Write16(b, l4ck, UpdateCksum(Read16(b, l4ck), oldHi, oldLo));
            return b;
        }

        // 非阻塞入队：虚拟网卡流量允许丢弃（TCP 自行重传），队列满时丢新包而不是卡住转发线程
        void EnqueueFrame(GuestEntry g, byte[] frame)
        {
            if (g == null || frame == null || g.Removed) return;
            try { g.TxQueue.TryAdd(frame); } catch { }
        }

        void SendToGuest(GuestEntry g, byte[] pkt)
        {
            if (g == null || g.Removed) return;
            EnqueueFrame(g, Frame.IpPkt(pkt));
        }

        // 房主本机游戏发给虚拟局域网（操作系统送进 TUN）
        void OnLocalOutbound(byte[] pkt)
        {
            if (closed || pkt == null || pkt.Length > MaxPacket || pkt.Length < 20) return;
            if ((pkt[0] >> 4) != 4) return;
            uint d = Ip4(pkt, 16);
            bool flood = IsFlood(pkt, 0);
            if (flood)
            {
                byte[] rw = RewriteDirectedBroadcast(pkt, 0, pkt.Length);
                if (rw != null) pkt = rw;
            }
            List<GuestEntry> targets = null;   // 泛洪目标快照
            GuestEntry unicast = null;
            lock (lockObj)
            {
                if (guests.Count == 0) return;
                if (flood)
                {
                    targets = new List<GuestEntry>(guests.Values);
                }
                else if (!guests.TryGetValue(d, out unicast)) return;
            }
            // 发送/发布可能阻塞（尤其服务器中继），放在锁外做，避免卡住房主自己的虚拟网卡收包线程
            if (targets != null)
            {
                byte[] frame = null;
                for (int i = 0; i < targets.Count; i++)
                {
                    if (frame == null) frame = Frame.IpPkt(pkt);
                    EnqueueFrame(targets[i], frame);
                }
            }
            else if (unicast != null) SendToGuest(unicast, pkt);
        }

        // 从某位朋友收到的 IP 包（f[off..off+len) 为纯 IP 包；直接复用通道帧缓冲区，不再整包拷贝）
        void OnFromGuest(uint fromIp, byte[] f, int off, int len)
        {
            if (closed) return;
            if (len > MaxPacket || len < 20) return;
            if ((f[off] >> 4) != 4) return;
            uint d = Ip4(f, off + 16);
            bool flood = IsFlood(f, off);
            bool rewritten = false;
            if (flood)
            {
                byte[] rw = RewriteDirectedBroadcast(f, off, len);
                if (rw != null) { f = rw; off = 0; rewritten = true; }
            }
            bool toLocal = false;
            List<GuestEntry> targets = null;
            GuestEntry unicast = null;
            lock (lockObj)
            {
                if (flood)
                {
                    toLocal = true;
                    targets = new List<GuestEntry>();
                    foreach (GuestEntry g in guests.Values) if (g.Ip != fromIp) targets.Add(g);
                }
                else if (d == HostIpNum) toLocal = true;
                else if (guests.TryGetValue(d, out unicast))
                {
                    if (unicast.Ip == fromIp) unicast = null; // 不回发给来源朋友
                }
            }
            if (toLocal)
            {
                try
                {
                    if (rewritten) tun.WritePacket(f, 0, len);
                    else tun.WritePacket(f, off, len);
                }
                catch { }
            }
            if (targets != null)
            {
                byte[] fwdFrame = rewritten ? Frame.IpPkt(f) : null;
                for (int i = 0; i < targets.Count; i++)
                {
                    EnqueueFrame(targets[i], fwdFrame != null ? fwdFrame : f);
                }
            }
            else if (unicast != null)
            {
                EnqueueFrame(unicast, rewritten ? Frame.IpPkt(f) : f);
            }
        }

        public void Dispose()
        {
            if (disposing) return;
            disposing = true; closed = true;
            lock (lockObj) { foreach (GuestEntry g in guests.Values) { g.Removed = true; try { g.TxQueue.CompleteAdding(); } catch { } } guests.Clear(); }
            try { tun.Dispose(); } catch { }
        }
    }

    /// <summary>虚拟局域网（朋友侧）：本机虚拟 IP 由房主分配（10.77.0.2…），所有 IP 包经房主转发。</summary>
    public class VnicGuest : IDisposable
    {
        TunAdapter tun;
        StreamManager sm;
        class MeshRoute
        {
            public string Vip = "";
            public uint Ip;
            public StreamManager Sm;
            public string Transport = "";
        }
        readonly Dictionary<uint, MeshRoute> meshRoutes = new Dictionary<uint, MeshRoute>();
        readonly object meshLock = new object();
        volatile bool closed;
        bool disposing;
        public string Vip = "";
        public string AdapterName = "";
        public long RxCount { get { return tun != null ? tun.RxCount : 0; } }
        public long TxCount { get { return tun != null ? tun.TxCount : 0; } }

        public static VnicGuest Start(string adapterName, string vip, out string err)
        {
            err = null;
            string name = string.IsNullOrEmpty(adapterName) ? "PlayLink" : adapterName;
            TunAdapter t = TunAdapter.Open(name, vip, VnicHost.Mask, out err);
            if (t == null) return null;
            VnicGuest g = new VnicGuest();
            g.tun = t; g.Vip = vip; g.AdapterName = name;
            t.OnPacket = g.OnLocalOutbound;
            t.StartReceive();
            return g;
        }

        void OnLocalOutbound(byte[] pkt)
        {
            if (closed || pkt == null || pkt.Length < 20 || pkt.Length > 1600) return;
            if ((pkt[0] >> 4) != 4) return;
            // 广播/组播统一走房主转发（由房主复制给所有朋友），避免朋友间 Mesh 重复投递
            if (!VnicHost.IsFlood(pkt, 0))
            {
                uint d = VnicHost.Ip4(pkt, 16);
                MeshRoute mr = null;
                lock (meshLock) meshRoutes.TryGetValue(d, out mr);
                if (mr != null)
                {
                    try { mr.Sm.SendIpPacket(pkt); return; } catch { }
                }
            }
            StreamManager s = sm;
            if (s == null) return;
            try { s.SendIpPacket(pkt); } catch { }
        }

        void WriteIncomingIp(byte[] f)
        {
            if (closed || f == null || f.Length < 21 || f[0] != Frame.IPPKT) return;
            TunAdapter t = tun;
            if (t != null) t.WritePacket(f, 1, f.Length - 1);
        }

        /// <summary>朋友间 Mesh 隧道就绪：发往该虚拟 IP 的单播优先走直连隧道，广播仍走房主。</summary>
        public bool AddMeshRoute(string vip, StreamManager streamMgr, string transport)
        {
            if (closed || tun == null || streamMgr == null || string.IsNullOrEmpty(vip)) return false;
            uint ip;
            if (!VnicHost.TryIp4(vip, out ip)) return false;
            MeshRoute r = new MeshRoute(); r.Vip = vip; r.Ip = ip; r.Sm = streamMgr; r.Transport = transport ?? "";
            streamMgr.ExtraFrameHandler = delegate (byte[] f) { WriteIncomingIp(f); };
            lock (meshLock) { meshRoutes[ip] = r; }
            return true;
        }

        public void RemoveMeshRoute(string vip)
        {
            uint ip;
            if (!VnicHost.TryIp4(vip, out ip)) return;
            MeshRoute old = null;
            lock (meshLock) { if (meshRoutes.TryGetValue(ip, out old)) meshRoutes.Remove(ip); }
            if (old != null) { try { old.Sm.ExtraFrameHandler = null; } catch { } }
        }

        public void ClearMeshRoutes()
        {
            lock (meshLock)
            {
                foreach (MeshRoute r in meshRoutes.Values) { try { r.Sm.ExtraFrameHandler = null; } catch { } }
                meshRoutes.Clear();
            }
        }

        /// <summary>隧道建好后绑定：收到的 IP 包写进本机虚拟网卡，本机发往虚拟局域网的包发到隧道。</summary>
        public void Attach(StreamManager streamMgr)
        {
            sm = streamMgr;
            if (streamMgr == null) return;
            streamMgr.ExtraFrameHandler = delegate (byte[] f)
            {
                if (closed || f == null || f.Length < 21 || f[0] != Frame.IPPKT) return;
                TunAdapter t = tun;
                if (t != null) t.WritePacket(f, 1, f.Length - 1);
            };
        }

        public void Dispose()
        {
            if (disposing) return;
            disposing = true; closed = true;
            sm = null;
            ClearMeshRoutes();
            try { if (tun != null) tun.Dispose(); } catch { }
        }
    }
}