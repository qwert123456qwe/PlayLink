using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace PlayLink
{
    /// <summary>Epic 网络（EOS）配置：ProductId|SandboxId|DeploymentId|ClientId|ClientSecret</summary>
    public class EosConfig
    {
        public string ProductId = "";
        public string SandboxId = "";
        public string DeploymentId = "";
        public string ClientId = "";
        public string ClientSecret = "";

        public bool IsComplete
        {
            get
            {
                return ProductId.Length > 0 && SandboxId.Length > 0 && DeploymentId.Length > 0 && ClientId.Length > 0 && ClientSecret.Length > 0;
            }
        }

        public string ToLine()
        {
            return ProductId + "|" + SandboxId + "|" + DeploymentId + "|" + ClientId + "|" + ClientSecret;
        }

        public static string ConfigDir
        {
            get { return PlayPaths.Config; }
        }

        public static string ConfigPath
        {
            get { return Path.Combine(ConfigDir, "eos_config.txt"); }
        }

        /// <summary>解析配置串：支持 "pid|sid|did|cid|secret"、逗号/分号/换行分隔，或 key=value 多行格式。</summary>
        public static EosConfig Parse(string s)
        {
            EosConfig c = new EosConfig();
            if (string.IsNullOrEmpty(s)) return c;
            string t = s.Trim();
            // key=value 格式
            if (t.IndexOf('=') >= 0)
            {
                foreach (string raw in t.Split(new char[] { '\r', '\n', ';', '&' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    int eq = raw.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = raw.Substring(0, eq).Trim().ToLowerInvariant().Replace(" ", "").Replace("_", "");
                    string v = raw.Substring(eq + 1).Trim().Trim('"');
                    if (k == "productid" || k == "product") c.ProductId = v;
                    else if (k == "sandboxid" || k == "sandbox") c.SandboxId = v;
                    else if (k == "deploymentid" || k == "deployment") c.DeploymentId = v;
                    else if (k == "clientid" || k == "client") c.ClientId = v;
                    else if (k == "clientsecret" || k == "secret") c.ClientSecret = v;
                }
                if (c.IsComplete) return c;
            }
            string[] parts = t.Split(new char[] { '|', ',', ';', '\n', '\r', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            List<string> vals = new List<string>();
            foreach (string p in parts) { string v = p.Trim(); if (v.Length > 0) vals.Add(v); }
            if (vals.Count >= 5)
            {
                c.ProductId = vals[0]; c.SandboxId = vals[1]; c.DeploymentId = vals[2]; c.ClientId = vals[3]; c.ClientSecret = vals[4];
            }
            return c;
        }

        public static EosConfig Load()
        {
            try
            {
                if (File.Exists(ConfigPath))
                {
                    EosConfig c = Parse(File.ReadAllText(ConfigPath, Encoding.UTF8));
                    if (c.IsComplete) return c;
                }
            }
            catch { }
            try
            {
                string inDir = Path.Combine(Path.GetDirectoryName(System.Windows.Forms.Application.ExecutablePath), "eos_config.txt");
                if (File.Exists(inDir))
                {
                    EosConfig c = Parse(File.ReadAllText(inDir, Encoding.UTF8));
                    if (c.IsComplete) return c;
                }
            }
            catch { }
            return new EosConfig();
        }

        public void Save()
        {
            try
            {
                if (!Directory.Exists(ConfigDir)) Directory.CreateDirectory(ConfigDir);
                File.WriteAllText(ConfigPath,
                    "ProductId=" + ProductId + "\r\nSandboxId=" + SandboxId + "\r\nDeploymentId=" + DeploymentId +
                    "\r\nClientId=" + ClientId + "\r\nClientSecret=" + ClientSecret + "\r\n", Encoding.UTF8);
            }
            catch { }
        }
    }


    /// <summary>
    /// Epic Online Services 运行时：初始化 SDK、匿名 DeviceID 登录、P2P 收发。
    /// 重要：EOS SDK 不是线程安全的——所有对 SDK 的调用（Platform_Tick、登录、发包、收包、
    /// 接受连接等）都只在同一个专用 SDK 线程里执行；外部线程只通过队列提交请求，
    /// 回调里也只记录结果/入队，不在 EOS 回调线程里直接调用 SDK 函数。
    /// </summary>
    public class EosRuntime
    {
        public static readonly EosRuntime Instance = new EosRuntime();

        public const int S_IDLE = 0, S_STARTING = 1, S_READY = 2, S_FAILED = 3;
        const string SocketName = "PlayLink";
        const int MaxPacket = 1170;

        class SendItem { public string Puid; public byte[] Data; }

        volatile int state = S_IDLE;
        public string StatusText = "未配置";
        public string LastError = "";
        public string Puid = "";
        public EosConfig Config;

        public event Action<string> OnLog;
        public event Action OnStateChanged;

        readonly ManualResetEvent readyEvt = new ManualResetEvent(false);
        readonly AutoResetEvent wakeEvt = new AutoResetEvent(false); // 发包/连接请求到来时立刻唤醒 SDK 线程，消除轮询等待
        readonly object lifeLock = new object();
        Thread worker;
        volatile bool stopRequested;

        // 以下句柄/缓冲区只在 SDK 线程里读写
        IntPtr hPlatform = IntPtr.Zero, hConnect = IntPtr.Zero, hP2P = IntPtr.Zero, hLocalUser = IntPtr.Zero, socketIdAddr = IntPtr.Zero;
        bool sdkInited;          // EOS_Initialize 是否已成功（每进程只调用一次）
        bool platformReady;      // 平台是否已创建（常驻本进程，不释放）
        string platformKey = ""; // 创建平台时用的配置串
        IntPtr deviceModelStr = IntPtr.Zero, displayNameStr = IntPtr.Zero, loginCredsPtr = IntPtr.Zero, loginInfoPtr = IntPtr.Zero;
        IntPtr rxBuf = IntPtr.Zero, rxSockOut = IntPtr.Zero, txBuf = IntPtr.Zero;
        ulong notifyId;

        // 回调结果（回调线程只写这两个字段，SDK 线程轮询）
        const int CB_NONE = int.MinValue;
        volatile int cbResult = CB_NONE;
        IntPtr cbUser = IntPtr.Zero;

        // 必须保持委托引用防止被 GC
        EosOnCreateDeviceIdCb createDeviceIdCb;
        EosOnConnectLoginCb loginCb;
        EosOnIncomingConnectionRequestCb incomingCb;

        readonly ConcurrentQueue<SendItem> sendQueue = new ConcurrentQueue<SendItem>();
        int lastTraffic; // 最近一次 P2P 收发时间：联机期间 1ms 高频轮询，空闲 2ms 省 CPU
        readonly ConcurrentQueue<IntPtr> acceptQueue = new ConcurrentQueue<IntPtr>();
        readonly ConcurrentQueue<string> acceptPuidQueue = new ConcurrentQueue<string>();
        readonly HashSet<string> acceptedPuid = new HashSet<string>();
        readonly Dictionary<string, int> acceptRetryAt = new Dictionary<string, int>();
        readonly HashSet<string> connectedPuid = new HashSet<string>();

        readonly object handlerLock = new object();
        readonly Dictionary<string, Action<byte[]>> handlers = new Dictionary<string, Action<byte[]>>();
        readonly Dictionary<string, IntPtr> puidToHandle = new Dictionary<string, IntPtr>();
        readonly Dictionary<IntPtr, string> handleToPuid = new Dictionary<IntPtr, string>();

        int sendFailCount, sendFailLogged;
        [System.Runtime.InteropServices.DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint ms);
        [System.Runtime.InteropServices.DllImport("winmm.dll")] static extern uint timeEndPeriod(uint ms);

        public int State { get { return state; } }
        public bool IsReady { get { return state == S_READY; } }

        void Log(string s)
        {
            Action<string> h = OnLog;
            if (h != null) { try { h(s); } catch { } }
        }

        void SetState(int st, string text)
        {
            state = st;
            StatusText = text;
            Action h = OnStateChanged;
            if (h != null) { try { h(); } catch { } }
        }

        void SetFailed(string why)
        {
            LastError = why;
            Log("[Epic] 登录失败: " + why);
            SetState(S_FAILED, "登录失败: " + why);
            readyEvt.Set();
        }

        public void StartAsync(EosConfig cfg)
        {
            lock (lifeLock)
            {
                if (state == S_STARTING || state == S_READY) return;
                if (cfg == null || !cfg.IsComplete) { SetState(S_IDLE, "未配置"); return; }
                if (platformReady && cfg.ToLine() != platformKey)
                {
                    // EOS SDK 实测不允许在同一进程内释放旧平台后用不同凭据重建平台（会崩溃），需重启程序
                    SetFailed("EOS 配置已修改，请重启 PlayLink 后生效");
                    return;
                }
                Config = cfg;
                LastError = "";
                stopRequested = false;
                readyEvt.Reset();
                SendItem junk;
                while (sendQueue.TryDequeue(out junk)) { }
                IntPtr junk2;
                while (acceptQueue.TryDequeue(out junk2)) { }
                string junk3; while (acceptPuidQueue.TryDequeue(out junk3)) { }
                SetState(S_STARTING, "正在登录 Epic 网络…");
                worker = new Thread(SdkThreadMain);
                Util.BoostNetThread(worker);
                worker.Start();
            }
        }

        public bool WaitReady(int timeoutMs)
        {
            if (state == S_READY) return true;
            if (state == S_IDLE || state == S_FAILED) return false;
            if (!readyEvt.WaitOne(timeoutMs)) return false;
            return state == S_READY;
        }

        public static string ConfigDirEos
        {
            get
            {
                // 可用环境变量 PLAYLINK_EOS_DATA 指定独立的 EOS 数据目录（同一台电脑同时开两个实例自测时用，各自拥有独立设备 ID）
                string o = Environment.GetEnvironmentVariable("PLAYLINK_EOS_DATA");
                if (!string.IsNullOrEmpty(o)) return o;
                return Path.Combine(EosConfig.ConfigDir, "eos");
            }
        }

        static string FindOrExtractDll(out string error)
        {
            error = null;
            string name = "EOSSDK-Win64-Shipping.dll";
            // 1) exe 同目录 / eos 子目录（用户自己放了 SDK 时优先）
            try
            {
                string exeDir = Path.GetDirectoryName(System.Windows.Forms.Application.ExecutablePath);
                string[] candidates = new string[] { Path.Combine(exeDir, name), Path.Combine(Path.Combine(exeDir, "eos"), name) };
                foreach (string c in candidates) { if (File.Exists(c)) return c; }
            }
            catch { }
            // 2) 内嵌在 exe 资源里的 EOS 运行库，释放到 D:\PlayLinkData\eos\
            try
            {
                Assembly asm = Assembly.GetExecutingAssembly();
                using (Stream rs = asm.GetManifestResourceStream("PlayLink.EOSSDK.dll"))
                {
                    if (rs != null)
                    {
                        string dir = ConfigDirEos;
                        if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                        string dest = Path.Combine(dir, name);
                        FileInfo fi = new FileInfo(dest);
                        if (!fi.Exists || fi.Length != rs.Length)
                        {
                            string tmp = dest + ".tmp";
                            using (FileStream fs = new FileStream(tmp, FileMode.Create, FileAccess.Write))
                            {
                                byte[] buf = new byte[81920];
                                int n;
                                while ((n = rs.Read(buf, 0, buf.Length)) > 0) fs.Write(buf, 0, n);
                            }
                            if (File.Exists(dest)) File.Delete(dest);
                            File.Move(tmp, dest);
                        }
                        return dest;
                    }
                }
            }
            catch (Exception ex)
            {
                error = "释放 EOS 运行库失败: " + ex.Message;
                return null;
            }
            // 3) 本机已安装的 Epic Games Launcher 自带运行库（版本可能偏旧，作为兜底）
            try
            {
                string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                string p = Path.Combine(local, "Epic Games", "Launcher", name);
                if (File.Exists(p)) return p;
            }
            catch { }
            error = "找不到 EOS 运行库 " + name + "（exe 内也未内置）";
            return null;
        }

        static IntPtr AllocAnsi(string s)
        {
            return Marshal.StringToHGlobalAnsi(s ?? "");
        }

        static IntPtr AllocSocketId(string name)
        {
            IntPtr p = Marshal.AllocHGlobal(40);
            for (int i = 0; i < 40; i++) Marshal.WriteByte(p, i, 0);
            Marshal.WriteInt32(p, 0, 1); // SOCKETID_API_LATEST = 1
            byte[] nb = Encoding.ASCII.GetBytes(name ?? "");
            int len = Math.Min(nb.Length, 32);
            for (int i = 0; i < len; i++) Marshal.WriteByte(p, 4 + i, nb[i]);
            return p;
        }

        // ---------------- SDK 线程 ----------------

        /// <summary>已用旧凭据创建过 EOS 平台时，换成另一套凭据需要重启程序才能生效。</summary>
        public bool NeedsRestart(EosConfig cfg)
        {
            return platformReady && cfg != null && cfg.IsComplete && cfg.ToLine() != platformKey;
        }

        bool InitSdk()
        {
            if (IntPtr.Size != 8) { SetFailed("Epic 网络需要 64 位 Windows（当前进程为 32 位）"); return false; }

            // 同一套配置的重新登录：直接复用已创建的平台（不释放、不重建，最稳）
            if (platformReady && hPlatform != IntPtr.Zero)
            {
                Log("[Epic] 复用已登录过的 EOS 平台，重新登录…");
                hLocalUser = IntPtr.Zero;
                createDeviceIdCb = OnCreateDeviceId;
                loginCb = OnConnectLogin;
                incomingCb = OnIncomingConnectionRequest;
                return true;
            }

            if (!EosApi.Loaded)
            {
                string err;
                string dllPath = FindOrExtractDll(out err);
                if (dllPath == null) { SetFailed(err ?? "找不到 EOS 运行库"); return false; }
                Log("[Epic] 加载运行库: " + dllPath);
                if (!EosApi.Load(dllPath, out err)) { SetFailed(err); return false; }
            }

            // 1. EOS_Initialize（EOS SDK 实测不支持 Shutdown 后在同一进程重新 Initialize，所以每进程只做一次）
            if (!sdkInited)
            {
                IntPtr pName = AllocAnsi("PlayLink"), pVer = AllocAnsi(AppInfo.Version), pRes = Marshal.AllocHGlobal(8);
                int r;
                try
                {
                    EosInitializeOptions io = new EosInitializeOptions();
                    io.ApiVersion = 5;
                    io.ProductName = pName;
                    io.ProductVersion = pVer;
                    io.Reserved = pRes;
                    Marshal.WriteInt32(pRes, 0, 1); Marshal.WriteInt32(pRes, 4, 1);
                    Log("[Epic] 正在初始化 SDK (EOS_Initialize, ApiVersion=5)…");
                    r = EosApi.Initialize(ref io);
                }
                finally
                {
                    Marshal.FreeHGlobal(pName); Marshal.FreeHGlobal(pVer); Marshal.FreeHGlobal(pRes);
                }
                if (r != 0 && r != 15 /* AlreadyConfigured */)
                {
                    SetFailed("EOS_Initialize 失败: " + EosApi.ResultName(r) + " " + EosApi.ResultHint(r));
                    return false;
                }
                sdkInited = true;
                Log("[Epic] SDK 初始化完成 (结果 " + r + ")，正在创建平台 (EOS_Platform_Create, ApiVersion=15)…");
            }

            // 2. EOS_Platform_Create
            IntPtr pPid = AllocAnsi(Config.ProductId), pSid = AllocAnsi(Config.SandboxId), pDid = AllocAnsi(Config.DeploymentId);
            IntPtr pCid = AllocAnsi(Config.ClientId), pSec = AllocAnsi(Config.ClientSecret);
            string cacheDir = Path.Combine(ConfigDirEos, "cache");
            try { if (!Directory.Exists(cacheDir)) Directory.CreateDirectory(cacheDir); } catch { }
            IntPtr pCache = AllocAnsi(cacheDir);
            try
            {
                EosPlatformOptions po = new EosPlatformOptions();
                po.ApiVersion = 15;
                po.ProductId = pPid;
                po.SandboxId = pSid;
                po.ClientCredentials.ClientId = pCid;
                po.ClientCredentials.ClientSecret = pSec;
                po.DeploymentId = pDid;
                po.IsServer = 0;
                po.TickBudgetInMilliseconds = 0;
                po.CacheDirectory = pCache;
                hPlatform = EosApi.PlatformCreate(ref po);
            }
            finally
            {
                Marshal.FreeHGlobal(pPid); Marshal.FreeHGlobal(pSid); Marshal.FreeHGlobal(pDid);
                Marshal.FreeHGlobal(pCid); Marshal.FreeHGlobal(pSec); Marshal.FreeHGlobal(pCache);
            }
            if (hPlatform == IntPtr.Zero)
            {
                SetFailed("EOS 平台初始化失败：请检查 Product ID / Sandbox ID / Deployment ID / Client ID / Client Secret 是否填写正确");
                return false;
            }
            hConnect = EosApi.GetConnectInterface(hPlatform);
            hP2P = EosApi.GetP2PInterface(hPlatform);
            if (hConnect == IntPtr.Zero || hP2P == IntPtr.Zero) { SetFailed("获取 EOS Connect/P2P 接口失败"); return false; }
            platformReady = true;
            platformKey = Config.ToLine();

            createDeviceIdCb = OnCreateDeviceId;
            loginCb = OnConnectLogin;
            incomingCb = OnIncomingConnectionRequest;
            return true;
        }

        /// <summary>唯一的 SDK 线程：循环 Tick + 收包 + 发包 + 登录状态机；所有 EOS 调用都在这里串行执行。</summary>
        void SdkThreadMain()
        {
            bool timerRes = false;
            try { timerRes = timeBeginPeriod(1) == 0; } catch { } // 让 Sleep(1) 真正 1ms 精度，降低 EOS 收发抖动
            try
            {
                if (!InitSdk()) return;
                int step = 0; // 0 发起 CreateDeviceId / 1 等回调 / 2 发起 Login / 3 等回调 / 4 已就绪
                int deadline = 0;
                while (!stopRequested)
                {
                    bool busy = false;
                    try { EosApi.PlatformTick(hPlatform); } catch { }
                    try { ProcessAccepts(); } catch { }
                    try { busy |= DrainPackets(); } catch { }
                    try { busy |= ProcessSends(); } catch { }
                    int now = Environment.TickCount;
                    try
                    {
                        if (step == 0)
                        {
                            deviceModelStr = AllocAnsi("PlayLink");
                            EosConnectCreateDeviceIdOptions dopt = new EosConnectCreateDeviceIdOptions();
                            dopt.ApiVersion = 1; dopt.DeviceModel = deviceModelStr;
                            cbUser = IntPtr.Zero; cbResult = CB_NONE;
                            EosApi.ConnectCreateDeviceId(hConnect, ref dopt, IntPtr.Zero, createDeviceIdCb);
                            step = 1; deadline = now + 15000;
                        }
                        else if (step == 1)
                        {
                            int r = cbResult;
                            if (r != CB_NONE)
                            {
                                Log("[Epic] CreateDeviceId 结果: " + EosApi.ResultName(r));
                                if (r != 0 && r != 24 && r != 9)
                                {
                                    SetFailed("创建 EOS 设备 ID 失败: " + EosApi.ResultName(r) + " " + EosApi.ResultHint(r));
                                    break;
                                }
                                step = 2;
                            }
                            else if (now - deadline > 0) { SetFailed("创建 EOS 设备 ID 超时（网络无法连接 Epic 服务？）"); break; }
                        }
                        else if (step == 2)
                        {
                            // Connect_Login：匿名 DeviceID 登录，不需要 Epic 账号
                            EosConnectCredentials creds = new EosConnectCredentials();
                            creds.ApiVersion = 1; creds.Token = IntPtr.Zero; creds.Type = 10; // EOS_ECT_DEVICEID_ACCESS_TOKEN
                            loginCredsPtr = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(EosConnectCredentials)));
                            Marshal.StructureToPtr(creds, loginCredsPtr, false);
                            displayNameStr = AllocAnsi("PlayLink" + Util.RandHex(2));
                            EosConnectUserLoginInfo uinfo = new EosConnectUserLoginInfo();
                            uinfo.ApiVersion = 2; uinfo.DisplayName = displayNameStr; uinfo.NsaIdToken = IntPtr.Zero;
                            loginInfoPtr = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(EosConnectUserLoginInfo)));
                            Marshal.StructureToPtr(uinfo, loginInfoPtr, false);
                            EosConnectLoginOptions lopt = new EosConnectLoginOptions();
                            lopt.ApiVersion = 2; lopt.Credentials = loginCredsPtr; lopt.UserLoginInfo = loginInfoPtr;
                            cbUser = IntPtr.Zero; cbResult = CB_NONE;
                            EosApi.ConnectLogin(hConnect, ref lopt, IntPtr.Zero, loginCb);
                            step = 3; deadline = now + 25000;
                        }
                        else if (step == 3)
                        {
                            int r = cbResult;
                            IntPtr u = cbUser;
                            if (r != CB_NONE)
                            {
                                if (r != 0 || u == IntPtr.Zero)
                                {
                                    SetFailed("登录 Epic 网络失败: " + EosApi.ResultName(r) + " " + EosApi.ResultHint(r));
                                    break;
                                }
                                hLocalUser = u;
                                Puid = PuidToString(hLocalUser);
                                if (string.IsNullOrEmpty(Puid)) { SetFailed("登录成功但获取用户 ID 失败"); break; }
                                lock (handlerLock) { puidToHandle[Puid] = hLocalUser; handleToPuid[hLocalUser] = Puid; }

                                // 监听 P2P 连接请求（同一 socket 名，自动接受）
                                socketIdAddr = AllocSocketId(SocketName);
                                EosP2PAddNotifyConnectionRequestOptions nopt = new EosP2PAddNotifyConnectionRequestOptions();
                                nopt.ApiVersion = 1; nopt.LocalUserId = hLocalUser; nopt.SocketId = socketIdAddr;
                                notifyId = EosApi.P2PAddNotifyConnectionRequest(hP2P, ref nopt, IntPtr.Zero, incomingCb);
                                if (rxBuf == IntPtr.Zero) rxBuf = Marshal.AllocHGlobal(2048);
                                if (rxSockOut == IntPtr.Zero) rxSockOut = Marshal.AllocHGlobal(40);
                                if (txBuf == IntPtr.Zero) txBuf = Marshal.AllocHGlobal(2048); // 复用发送缓冲，避免每包 AllocHGlobal/FreeHGlobal

                                Log("[Epic] Epic 网络登录成功，本机用户 ID: " + Puid + "（产品 " + Config.ProductId + "）");
                                SetState(S_READY, "已登录 Epic 网络");
                                readyEvt.Set();
                                step = 4;
                            }
                            else if (now - deadline > 0) { SetFailed("登录 Epic 网络超时（请检查本机网络能否访问 Epic 服务）"); break; }
                        }
                    }
                    catch (Exception ex)
                    {
                        try { Log("[Epic] SDK 线程异常: " + ex.Message); } catch { }
                    }
                    // 就绪后：有收发包时 1ms 立即再轮询；空闲时等待唤醒信号（最多 2ms），发送/连接请求到来零等待
                    if (step == 4)
                    {
                        bool active = busy || !sendQueue.IsEmpty || (Environment.TickCount - lastTraffic) < 1500;
                        int waitMs = active ? 1 : 2;
                        try { wakeEvt.WaitOne(waitMs); } catch { Thread.Sleep(waitMs); }
                    }
                    else Thread.Sleep(8);
                }
            }
            catch (Exception ex)
            {
                try { SetFailed("Epic 网络初始化异常: " + ex.Message); } catch { }
            }
            finally
            {
                CleanupSdk();
                if (timerRes) { try { timeEndPeriod(1); } catch { } }
            }
        }

        /// <summary>
        /// 一次登录会话结束（正常停止或登录失败）：只移除通知、清空用户句柄；
        /// EOS 平台保持常驻不释放，之后同一配置重新登录时直接复用（EOS SDK 1.20 实测：释放平台后用
        /// 不同/失败过的凭据再次创建平台会导致崩溃，Shutdown 后也无法再次 Initialize）。
        /// </summary>
        void CleanupSdk()
        {
            if (!platformReady) return;
            try
            {
                if (notifyId != 0 && hP2P != IntPtr.Zero && EosApi.P2PRemoveNotify != null) EosApi.P2PRemoveNotify(hP2P, notifyId);
            }
            catch { }
            notifyId = 0;
            hLocalUser = IntPtr.Zero;
            acceptedPuid.Clear(); connectedPuid.Clear(); acceptRetryAt.Clear();
            lock (handlerLock) { puidToHandle.Clear(); handleToPuid.Clear(); }
        }

        // ---- 回调（只记录结果 / 入队，不直接调用任何 EOS 函数，防止与 Tick 并发）----
        void OnCreateDeviceId(IntPtr data)
        {
            try { cbResult = Marshal.ReadInt32(data, 0); } catch { }
            try { wakeEvt.Set(); } catch { }
        }

        void OnConnectLogin(IntPtr data)
        {
            try
            {
                int res = Marshal.ReadInt32(data, 0);
                IntPtr user = Marshal.ReadIntPtr(data, 16);
                cbUser = user;
                cbResult = res;
            }
            catch { }
            try { wakeEvt.Set(); } catch { }
        }

        void OnIncomingConnectionRequest(IntPtr data)
        {
            try
            {
                // OnIncomingConnectionRequestInfo: ClientData(0), LocalUserId(8), RemoteUserId(16), SocketId(24)
                IntPtr remote = Marshal.ReadIntPtr(data, 16);
                if (remote != IntPtr.Zero) { acceptQueue.Enqueue(remote); try { wakeEvt.Set(); } catch { } }
            }
            catch { }
        }

        void ProcessAccepts()
        {
            IntPtr remote;
            while (acceptQueue.TryDequeue(out remote))
            {
                if (hLocalUser == IntPtr.Zero || socketIdAddr == IntPtr.Zero || hP2P == IntPtr.Zero) continue;
                EosP2PAcceptConnectionOptions opt = new EosP2PAcceptConnectionOptions();
                opt.ApiVersion = 1; opt.LocalUserId = hLocalUser; opt.RemoteUserId = remote; opt.SocketId = socketIdAddr;
                int r = EosApi.P2PAcceptConnection(hP2P, ref opt);
                string rp = PuidToString(remote);
                if (r == 0) Log("[Epic] 已接受来自 " + ShortId(rp) + " 的 P2P 连接请求");
                else Log("[Epic] 接受 P2P 连接请求返回 " + EosApi.ResultName(r));
            }
            string sp;
            List<string> retry = null;
            int tnow = Environment.TickCount;
            while (acceptPuidQueue.TryDequeue(out sp))
            {
                if (hLocalUser == IntPtr.Zero || socketIdAddr == IntPtr.Zero || hP2P == IntPtr.Zero) continue;
                if (acceptedPuid.Contains(sp)) continue;
                int retryAt;
                if (acceptRetryAt.TryGetValue(sp, out retryAt) && unchecked(tnow - retryAt) < 0)
                {
                    if (retry == null) retry = new List<string>();
                    retry.Add(sp);
                    continue;
                }
                IntPtr rh = GetHandleForPuid(sp);
                if (rh == IntPtr.Zero)
                {
                    acceptRetryAt[sp] = unchecked(tnow + 1500);
                    if (retry == null) retry = new List<string>();
                    retry.Add(sp);
                    continue;
                }
                EosP2PAcceptConnectionOptions opt = new EosP2PAcceptConnectionOptions();
                opt.ApiVersion = 1; opt.LocalUserId = hLocalUser; opt.RemoteUserId = rh; opt.SocketId = socketIdAddr;
                int r = EosApi.P2PAcceptConnection(hP2P, ref opt);
                if (r == 0)
                {
                    acceptedPuid.Add(sp);
                    acceptRetryAt.Remove(sp);
                    Log("[Epic] 已主动接受对端 " + ShortId(sp) + " 的 P2P 连接");
                }
                else
                {
                    bool first = !acceptRetryAt.ContainsKey(sp);
                    acceptRetryAt[sp] = unchecked(tnow + 1500);
                    if (retry == null) retry = new List<string>();
                    retry.Add(sp);
                    if (first) Log("[Epic] 主动接受对端 P2P 连接返回 " + EosApi.ResultName(r) + "，稍后自动重试");
                }
            }
            if (retry != null) foreach (string rs in retry) acceptPuidQueue.Enqueue(rs);
        }

        static string ShortId(string id)
        {
            if (string.IsNullOrEmpty(id)) return "?";
            return id.Length > 8 ? id.Substring(0, 8) + "…" : id;
        }

        string PuidToString(IntPtr id)
        {
            if (id == IntPtr.Zero) return "";
            IntPtr buf = Marshal.AllocHGlobal(64);
            try
            {
                for (int i = 0; i < 64; i++) Marshal.WriteByte(buf, i, 0);
                int len = 64;
                int r = EosApi.ProductUserIdToString(id, buf, ref len);
                if (r != 0) return "";
                return Marshal.PtrToStringAnsi(buf);
            }
            finally { Marshal.FreeHGlobal(buf); }
        }

        bool DrainPackets()
        {
            if (hP2P == IntPtr.Zero || hLocalUser == IntPtr.Zero || rxBuf == IntPtr.Zero) return false;
            bool any = false;
            int guard = 0;
            while (!stopRequested && guard++ < 512)
            {
                EosP2PGetNextPacketSizeOptions g = new EosP2PGetNextPacketSizeOptions();
                g.ApiVersion = 2; g.LocalUserId = hLocalUser; g.RequestedChannel = IntPtr.Zero;
                uint size;
                int r = EosApi.P2PGetNextPacketSize(hP2P, ref g, out size);
                if (r != 0 || size == 0) break;
                if (size > 1600) size = 1600;
                EosP2PReceivePacketOptions ro = new EosP2PReceivePacketOptions();
                ro.ApiVersion = 2; ro.LocalUserId = hLocalUser; ro.MaxDataSizeBytes = 1600; ro.RequestedChannel = IntPtr.Zero;
                IntPtr peerId;
                byte ch;
                uint written;
                int rr = EosApi.P2PReceivePacket(hP2P, ref ro, out peerId, rxSockOut, out ch, rxBuf, out written);
                if (rr != 0) break;
                if (written == 0 || written > 1600) continue;
                any = true;
                lastTraffic = Environment.TickCount;
                string puid = ResolvePuid(peerId);
                if (puid == null) continue;
                connectedPuid.Add(puid);
                byte[] data = new byte[(int)written];
                Marshal.Copy(rxBuf, data, 0, (int)written);
                Action<byte[]> h = null;
                lock (handlerLock) { handlers.TryGetValue(puid, out h); }
                if (h != null) { try { h(data); } catch { } }
            }
            return any;
        }

        string ResolvePuid(IntPtr handle)
        {
            lock (handlerLock)
            {
                string s;
                if (handleToPuid.TryGetValue(handle, out s)) return s;
            }
            string str = PuidToString(handle);
            if (string.IsNullOrEmpty(str)) return null;
            lock (handlerLock) { handleToPuid[handle] = str; puidToHandle[str] = handle; }
            return str;
        }

        IntPtr GetHandleForPuid(string puid)
        {
            if (string.IsNullOrEmpty(puid)) return IntPtr.Zero;
            lock (handlerLock)
            {
                IntPtr h;
                if (puidToHandle.TryGetValue(puid, out h)) return h;
            }
            IntPtr str = AllocAnsi(puid);
            IntPtr handle;
            try { handle = EosApi.ProductUserIdFromString(str); }
            finally { Marshal.FreeHGlobal(str); }
            if (handle == IntPtr.Zero) return IntPtr.Zero;
            if (EosApi.ProductUserIdIsValid != null && EosApi.ProductUserIdIsValid(handle) == 0) return IntPtr.Zero;
            lock (handlerLock) { puidToHandle[puid] = handle; handleToPuid[handle] = puid; }
            return handle;
        }

        bool ProcessSends()
        {
            if (sendQueue.IsEmpty) return false;
            SendItem it;
            if (state != S_READY || hLocalUser == IntPtr.Zero || socketIdAddr == IntPtr.Zero || hP2P == IntPtr.Zero)
            {
                while (sendQueue.TryDequeue(out it)) { }
                return false;
            }
            bool any = false;
            int budget = 256;
            while (budget-- > 0 && sendQueue.TryDequeue(out it))
            {
                any = true;
                IntPtr hRemote = GetHandleForPuid(it.Puid);
                if (hRemote == IntPtr.Zero) continue;
                IntPtr buf = txBuf;
                int r;
                try
                {
                    Marshal.Copy(it.Data, 0, buf, it.Data.Length);
                    EosP2PSendPacketOptions o = new EosP2PSendPacketOptions();
                    o.ApiVersion = 3;
                    o.LocalUserId = hLocalUser;
                    o.RemoteUserId = hRemote;
                    o.SocketId = socketIdAddr;
                    o.Channel = 0;
                    o.DataLengthBytes = (uint)it.Data.Length;
                    o.Data = buf;
                    // 连接已建立时禁止攒包（低延迟）；握手阶段必须允许延迟投递，否则首包会被 EOS 直接丢弃，连接永远建不起来
                    o.AllowDelayedDelivery = connectedPuid.Contains(it.Puid) ? 0 : 1;
                    o.Reliability = 0;
                    o.DisableAutoAcceptConnection = 0;
                    r = EosApi.P2PSendPacket(hP2P, ref o);
                }
                catch { r = -1; }
                if (r != 0)
                {
                    connectedPuid.Remove(it.Puid);
                    sendFailCount++;
                    if (sendFailCount - sendFailLogged >= 100)
                    {
                        sendFailLogged = sendFailCount;
                        Log("[Epic] P2P 发送返回 " + EosApi.ResultName(r) + "（累计 " + sendFailCount + " 次）");
                    }
                }
            }
            return any;
        }

        public void AddPeerHandler(string puid, Action<byte[]> handler)
        {
            if (string.IsNullOrEmpty(puid)) return;
            lock (handlerLock) { handlers[puid] = handler; }
            AcceptPeer(puid);
        }

        /// <summary>主动调用 EOS_P2P_AcceptConnection：EOS P2P 要求双方都接受连接后才能收发数据（仅等回调可能造成双方互等）。</summary>
        public void AcceptPeer(string puid)
        {
            if (string.IsNullOrEmpty(puid) || state != S_READY) return;
            acceptPuidQueue.Enqueue(puid);
            try { wakeEvt.Set(); } catch { }
        }

        public void RemovePeerHandler(string puid)
        {
            if (string.IsNullOrEmpty(puid)) return;
            lock (handlerLock) { handlers.Remove(puid); }
        }

        /// <summary>通过 EOS P2P 发送一个不可靠数据报（≤1170 字节）。线程安全：只是入队，由 SDK 线程真正发出。</summary>
        public bool Send(string remotePuid, byte[] data)
        {
            if (state != S_READY || data == null || data.Length == 0 || data.Length > MaxPacket) return false;
            if (string.IsNullOrEmpty(remotePuid)) return false;
            if (sendQueue.Count > 4096) return false;
            SendItem it = new SendItem();
            it.Puid = remotePuid;
            it.Data = data; // 调用方（ReliableUdpChannel）发送后不再修改该包字节，免去每片一次 Clone 拷贝
            lastTraffic = Environment.TickCount;
            sendQueue.Enqueue(it);
            try { wakeEvt.Set(); } catch { }
            return true;
        }

        /// <summary>重置登录状态（用于修改配置后重新登录）。</summary>
        public void Reset()
        {
            Shutdown();
            Puid = ""; LastError = "";
            lock (handlerLock) { handlers.Clear(); puidToHandle.Clear(); handleToPuid.Clear(); }
            readyEvt.Reset();
            SetState(S_IDLE, "未配置");
        }

        public void Shutdown()
        {
            stopRequested = true;
            Thread t = worker;
            if (t != null && t.IsAlive && t != Thread.CurrentThread)
            {
                try { t.Join(4000); } catch { }
            }
            worker = null;
        }
    }

    /// <summary>运行在 Epic 网络（EOS P2P）之上的可靠帧通道：复用 ReliableUdpChannel 的可靠传输逻辑。</summary>
    public class EosPeerChannel : IFrameChannel
    {
        readonly EosRuntime eos;
        readonly string peerPuid;
        readonly ReliableUdpChannel inner;

        public EosPeerChannel(EosRuntime eos, string peerPuid, SessionCrypto crypto = null)
        {
            this.eos = eos; this.peerPuid = peerPuid;
            inner = new ReliableUdpChannel("eos", delegate (byte[] pkt) { eos.Send(peerPuid, pkt); }, crypto, 60000);
            eos.AddPeerHandler(peerPuid, inner.OnPacketDirect);
        }

        public string Kind { get { return "eos"; } }
        public BlockingCollection<byte[]> Incoming { get { return inner.Incoming; } }
        public int RttMs { get { return inner.RttMs; } }
        public int LossPercent { get { return inner.LossPercent; } }
        public bool IsDead { get { return inner.IsDead; } }

        public void Send(byte[] frame) { inner.Send(frame); }

        public event Action OnDead
        {
            add { inner.OnDead += value; }
            remove { inner.OnDead -= value; }
        }

        public void Close()
        {
            try { eos.RemovePeerHandler(peerPuid); } catch { }
            inner.Close();
        }
    }
}