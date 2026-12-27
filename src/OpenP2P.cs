using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;

namespace PlayLink
{
    /// <summary>
    /// OpenP2P 加速通道（可选）：内嵌官方 openp2p.exe 与 FastP2P 实验核心，按房间临时生成配置，
    /// 房主运行节点守护进程，朋友侧把每个游戏端口映射到房主 127.0.0.1 同端口。
    /// 支持公共主节点 / 备用节点 / FastP2P 实验节点 / 自定义节点；仅端口转发模式可用。
    /// </summary>
    public class OpenP2PManager : IDisposable
    {
        public const string Version = "3.25.11";
        public const string FastVersion = "2.0.222";
        // 公共节点配置借鉴自 OPL-WpfApp 公开配置；第三方公共服务可能随时失效
        public const string PrimaryHost = "api.openp2p.cn";
        public const string PrimaryToken = "11602319472897248650";
        public const string BackupHost = "p.gldhn.top";
        public const string BackupToken = "7646326351251388417";
        public const string FastHost = "fastp2p.top";
        public const string FastToken = "2115392132806551";

        readonly string workDir;
        readonly Action<string> log;
        readonly Action onExited;
        readonly string logTag;
        Process proc;
        volatile bool disposed;
        bool started;
        volatile bool readyOk;

        OpenP2PManager(string workDir, string logTag, Action<string> log, Action onExited)
        {
            this.workDir = workDir; this.logTag = logTag; this.log = log; this.onExited = onExited;
        }

        void Log(string s) { Action<string> h = log; if (h != null) { try { h("[" + logTag + "] " + s); } catch { } } }

        /// <summary>当前 OpenP2P 配置指纹（模式+服务器+Token），用于提前发现双方配置不一致。</summary>
        public static string ConfigFingerprint()
        {
            string host; int port; string token;
            ResolveEndpoint(out host, out port, out token);
            return Util.Sha256Hex((Settings.OpenP2PMode ?? "") + "|" + host + "|" + port + "|" + (token ?? "").Trim()).Substring(0, 8);
        }

        /// <summary>等待 OpenP2P 核心真正登录上线（实测 NAT 探测需要约 10~20 秒）。</summary>
        public bool WaitReady(int timeoutMs, out string error)
        {
            error = null;
            int until = Util.Now() + timeoutMs;
            string logFile = Path.Combine(workDir, "log", "openp2p.log");
            while (Util.Now() < until)
            {
                if (disposed) { error = "OpenP2P 已停止"; return false; }
                if (readyOk) return true;
                Process p = proc;
                if (p != null && p.HasExited) { error = "OpenP2P 进程已退出（请检查 Token、服务器地址或网络）"; return false; }
                try
                {
                    if (File.Exists(logFile))
                    {
                        using (FileStream fs = new FileStream(logFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                        using (StreamReader sr = new StreamReader(fs, Encoding.UTF8))
                        {
                            string txt = sr.ReadToEnd();
                            if (txt.IndexOf("login ok", StringComparison.OrdinalIgnoreCase) >= 0 || txt.IndexOf("登录成功", StringComparison.Ordinal) >= 0)
                            {
                                readyOk = true;
                                return true;
                            }
                        }
                    }
                }
                catch { }
                Thread.Sleep(150);
            }
            error = "等待 OpenP2P 登录上线超时（请检查 Token、服务器地址和网络）";
            return false;
        }

        public static string ModeDisplayName(string mode)
        {
            switch ((mode ?? "").ToLowerInvariant())
            {
                case Settings.O2PNodePrimary: return "主节点";
                case Settings.O2PNodeBackup: return "备用节点";
                case Settings.O2PNodeFastP2P: return "FastP2P 实验节点";
                case Settings.O2PNodeCustom: return "自定义节点";
                default: return "主节点";
            }
        }

        public static string CurrentMode { get { return Settings.OpenP2PMode; } }
        public static bool IsFastP2P { get { return Settings.OpenP2PMode == Settings.O2PNodeFastP2P; } }

        /// <summary>当前实际生效的 FastP2P 核心版本（外部已下载的更高版本优先于内置基准版本）。</summary>
        public static string ActiveFastVersion
        {
            get { return FastP2PUpdater.GetActiveVersion(FastVersion); }
        }

        // 解析当前线路对应的服务器、端口与 Token
        public static void ResolveEndpoint(out string host, out int port, out string token)
        {
            string mode = Settings.OpenP2PMode;
            if (mode == Settings.O2PNodeBackup) { host = BackupHost; port = 27183; token = BackupToken; }
            else if (mode == Settings.O2PNodeFastP2P) { host = FastHost; port = 27183; token = FastToken; }
            else if (mode == Settings.O2PNodeCustom)
            {
                host = Settings.OpenP2PHost; port = 27183; token = Settings.OpenP2PToken;
                int ci = host.LastIndexOf(':');
                if (ci > 0)
                {
                    int p;
                    if (int.TryParse(host.Substring(ci + 1), out p) && p > 0 && p < 65536)
                    {
                        port = p; host = host.Substring(0, ci);
                    }
                }
            }
            else { host = PrimaryHost; port = 27183; token = PrimaryToken; }
        }

        static readonly string sessionSuffix = Util.RandHex(2);

        /// <summary>
        /// 生成本次进程唯一的 OpenP2P 节点名：同一账号下节点名不能重复，
        /// 若两台电脑共用同一份数据目录或都填了同一个自定义节点名，会被服务端互踢/映射到错误节点。
        /// </summary>
        public static string BuildUniqueNodeName(string custom)
        {
            string c = (custom ?? "").Trim();
            string baseName = (c.Length >= 8 && c.Length <= 31) ? c : ("PlayLink-" + Settings.PeerId);
            if (baseName.Length > 26) baseName = baseName.Substring(0, 26);
            return baseName + "-" + sessionSuffix;
        }

        public static string DefaultNodeName
        {
            get { return BuildUniqueNodeName(Settings.OpenP2PNode); }
        }

        /// <summary>等待朋友侧的端口映射真正开始监听（OpenP2P 登录后约 1~5 秒才启动应用监听）。</summary>
        public bool WaitPortsReady(List<PortMap> ports, int timeoutMs, out string error)
        {
            error = null;
            if (ports == null || ports.Count == 0) return true;
            int until = Util.Now() + timeoutMs;
            string logFile = Path.Combine(workDir, "log", "openp2p.log");
            while (Util.Now() < until)
            {
                if (disposed) { error = "OpenP2P 已停止"; return false; }
                Process p = proc;
                if (p != null && p.HasExited) { error = "OpenP2P 进程已退出（端口映射未生效）"; return false; }
                string txt = "";
                try
                {
                    if (File.Exists(logFile))
                    {
                        using (FileStream fs = new FileStream(logFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                        using (StreamReader sr = new StreamReader(fs, Encoding.UTF8))
                            txt = sr.ReadToEnd();
                    }
                }
                catch { }
                if (txt.Length > 0)
                {
                    int found = 0;
                    for (int i = 0; i < ports.Count; i++)
                    {
                        PortMap pm = ports[i];
                        string proto = pm.Udp ? "udp" : "tcp";
                        string needle = "LISTEN ON PORT " + proto + ":" + pm.Port + " START";
                        if (txt.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0) found++;
                    }
                    if (found >= ports.Count)
                    {
                        Thread.Sleep(450); // 监听已建立，留一点时间让首个数据包通道完成握手
                        error = null;
                        return true;
                    }
                }
                Thread.Sleep(150);
            }
            error = "等待 OpenP2P 端口映射生效超时（" + Util.FormatPorts(ports) + "；请检查双方线路/Token 是否一致、防火墙或安全软件是否拦截 OpenP2P）";
            return false;
        }

        static int PickFreeUdpPort(int avoid)
        {
            for (int i = 0; i < 24; i++)
            {
                try
                {
                    using (Socket sk = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
                    {
                        sk.Bind(new IPEndPoint(IPAddress.Any, 0));
                        int port = ((IPEndPoint)sk.LocalEndPoint).Port;
                        if (port != avoid && port != 27182 && port != 27183 && port >= 10000 && port <= 60000)
                            return port;
                    }
                }
                catch { }
            }
            return avoid == 0 ? 27192 : 27193;
        }

        /// <summary>为该 OpenP2P 实例挑选空闲的本地 UDP 端口，避免与本机已安装的 OpenP2P 服务或其他实例抢占 27182/27183。</summary>
        static void PickFreeUdpPorts(out int udp1, out int udp2)
        {
            udp1 = PickFreeUdpPort(0);
            udp2 = PickFreeUdpPort(udp1);
        }

        /// <summary>把本次 OpenP2P 日志复制到 logs 目录，会话结束清理临时目录后仍可排查。</summary>
        void SaveLogSnapshot()
        {
            try
            {
                string src = Path.Combine(workDir, "log", "openp2p.log");
                if (!File.Exists(src)) return;
                string dir = PlayPaths.Logs;
                string name = "openp2p_" + Path.GetFileName(workDir) + ".log";
                File.Copy(src, Path.Combine(dir, name), true);
            }
            catch { }
        }

        static string FindOrExtractExe(bool fastP2P, out string error)
        {
            error = null;
            try
            {
                string dir = Path.Combine(Settings.Dir, fastP2P ? "fastp2p" : "openp2p");
                Directory.CreateDirectory(dir);
                if (fastP2P)
                {
                    string active = FastP2PUpdater.GetActiveVersion(FastVersion);
                    System.Version builtinV, activeV;
                    if (System.Version.TryParse(FastVersion, out builtinV) && System.Version.TryParse(active, out activeV) && activeV > builtinV)
                    {
                        string updatedPath = Path.Combine(dir, "fastp2p-" + active + ".exe");
                        if (File.Exists(updatedPath) && new FileInfo(updatedPath).Length > 5000000) return updatedPath;
                    }
                }
                string name = fastP2P ? ("fastp2p-" + FastVersion + ".exe") : ("openp2p-" + Version + ".exe");
                string path = Path.Combine(dir, name);
                if (File.Exists(path) && new FileInfo(path).Length > 5000000) return path;
                string resName = fastP2P ? "PlayLink.fastp2p.exe" : "PlayLink.openp2p.exe";
                Assembly asm = Assembly.GetExecutingAssembly();
                using (Stream rs = asm.GetManifestResourceStream(resName))
                {
                    if (rs != null)
                    {
                        string tmp = path + ".tmp";
                        using (FileStream fs = new FileStream(tmp, FileMode.Create, FileAccess.Write))
                            rs.CopyTo(fs);
                        if (File.Exists(path)) File.Delete(path);
                        File.Move(tmp, path);
                        return path;
                    }
                }
                error = fastP2P ? "程序内未找到 FastP2P 实验核心" : "程序内未找到 OpenP2P 运行文件";
                return null;
            }
            catch (Exception ex)
            {
                error = "释放运行文件失败: " + ex.Message;
                return null;
            }
        }

        static string JsonStr(string s)
        {
            if (s == null) s = "";
            StringBuilder sb = new StringBuilder();
            sb.Append('"');
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '\\' || c == '"') { sb.Append('\\'); sb.Append(c); }
                else if (c == '\r') sb.Append("\\r");
                else if (c == '\n') sb.Append("\\n");
                else if (c == '\t') sb.Append("\\t");
                else if (c < 32) sb.Append("\\u").Append(((int)c).ToString("x4"));
                else sb.Append(c);
            }
            sb.Append('"');
            return sb.ToString();
        }

        static string CleanDirName(string s)
        {
            StringBuilder sb = new StringBuilder();
            if (s != null) foreach (char c in s) if (char.IsLetterOrDigit(c) || c == '_' || c == '-') sb.Append(c);
            return sb.Length > 0 ? sb.ToString() : "room";
        }

        static string BuildOpenP2PConfig(string node, string token, string host, int port, string hostNode, List<PortMap> ports, int udp1, int udp2)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("{");
            sb.AppendLine("  \"network\": {");
            sb.AppendLine("    \"Node\": " + JsonStr(node) + ",");
            sb.AppendLine("    \"Token\": " + token + ",");
            sb.AppendLine("    \"ShareBandwidth\": 0,");
            sb.AppendLine("    \"ServerHost\": " + JsonStr(host) + ",");
            sb.AppendLine("    \"ServerPort\": " + port + ",");
            sb.AppendLine("    \"UDPPort1\": " + udp1 + ",");
            sb.AppendLine("    \"UDPPort2\": " + udp2);
            sb.AppendLine("  },");
            sb.AppendLine("  \"apps\": [");
            if (ports != null)
            {
                int n = 0;
                foreach (PortMap pm in ports)
                {
                    string proto = pm.Udp ? "udp" : "tcp";
                    sb.AppendLine("    {");
                    sb.AppendLine("      \"AppName\": " + JsonStr("PL_" + proto + "_" + pm.Port) + ",");
                    sb.AppendLine("      \"Protocol\": \"" + proto + "\",");
                    sb.AppendLine("      \"UnderlayProtocol\": \"kcp\",");
                    sb.AppendLine("      \"PunchPriority\": 0,");
                    sb.AppendLine("      \"SrcPort\": " + pm.Port + ",");
                    sb.AppendLine("      \"PeerNode\": " + JsonStr(hostNode) + ",");
                    sb.AppendLine("      \"DstPort\": " + pm.Port + ",");
                    sb.AppendLine("      \"DstHost\": \"127.0.0.1\",");
                    sb.AppendLine("      \"Enabled\": 1");
                    n++;
                    sb.AppendLine(n < ports.Count ? "    }," : "    }");
                }
            }
            sb.AppendLine("  ]");
            sb.AppendLine("}");
            return sb.ToString();
        }

        static string BuildFastP2PConfig(string node, string token, string host, int port, string hostNode, List<PortMap> ports)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("{");
            sb.AppendLine("  \"network\": {");
            sb.AppendLine("    \"Node\": " + JsonStr(node) + ",");
            sb.AppendLine("    \"AutoNode\": false,");
            sb.AppendLine("    \"Token\": " + token + ",");
            sb.AppendLine("    \"ServerHost\": " + JsonStr(host) + ",");
            sb.AppendLine("    \"ServerPort\": " + port + ",");
            sb.AppendLine("    \"AutoPortMapping\": true");
            sb.AppendLine("  },");
            sb.AppendLine("  \"apps\": [");
            if (ports != null)
            {
                int n = 0;
                foreach (PortMap pm in ports)
                {
                    string proto = pm.Udp ? "udp" : "tcp";
                    sb.AppendLine("    {");
                    sb.AppendLine("      \"AppName\": " + JsonStr("PL_" + proto + "_" + pm.Port) + ",");
                    sb.AppendLine("      \"Protocol\": \"" + proto + "\",");
                    sb.AppendLine("      \"BindIP\": \"127.0.0.1\",");
                    sb.AppendLine("      \"SrcPort\": " + pm.Port + ",");
                    sb.AppendLine("      \"PeerNode\": " + JsonStr(hostNode) + ",");
                    sb.AppendLine("      \"DstPort\": " + pm.Port + ",");
                    sb.AppendLine("      \"DstHost\": \"127.0.0.1\",");
                    sb.AppendLine("      \"UnderlayProtocol\": \"quic\",");
                    sb.AppendLine("      \"Enabled\": 1");
                    n++;
                    sb.AppendLine(n < ports.Count ? "    }," : "    }");
                }
            }
            sb.AppendLine("  ]");
            sb.AppendLine("}");
            return sb.ToString();
        }

        static OpenP2PManager StartInternal(string role, string code, string node, string hostNode, List<PortMap> ports, Action<string> log, Action onExited, out string err)
        {
            err = null;
            try
            {
                string host;
                int port;
                string token;
                ResolveEndpoint(out host, out port, out token);
                bool fast = IsFastP2P;
                ulong tk;
                if (!ulong.TryParse((token ?? "").Trim(), out tk) || tk == 0)
                {
                    err = "OpenP2P Token 无效（自定义节点需填写纯数字 Token）";
                    return null;
                }
                node = (node ?? "").Trim();
                if (node.Length < 8 || node.Length > 31) { err = "OpenP2P 节点名需为 8~31 个字符"; return null; }
                if (role == "guest" && string.IsNullOrEmpty((hostNode ?? "").Trim())) { err = "房主节点名无效"; return null; }
                string srcExe = FindOrExtractExe(fast, out err);
                if (srcExe == null) return null;

                string dir = Path.Combine(Settings.Dir, fast ? "fastp2p_sessions" : "openp2p_sessions", CleanDirName(code) + "_" + role);
                try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
                Directory.CreateDirectory(dir);
                string exeName = fast ? "fastp2p.exe" : "openp2p.exe";
                string exe = Path.Combine(dir, exeName);
                File.Copy(srcExe, exe, true);
                string cfgPath = Path.Combine(dir, "config.json");
                string cfg;
                if (fast) cfg = BuildFastP2PConfig(node, tk.ToString(), host, port, hostNode, ports);
                else
                {
                    int udp1, udp2;
                    PickFreeUdpPorts(out udp1, out udp2);
                    cfg = BuildOpenP2PConfig(node, tk.ToString(), host, port, hostNode, ports, udp1, udp2);
                }
                File.WriteAllText(cfgPath, cfg, new UTF8Encoding(false));

                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = exe;
                psi.WorkingDirectory = dir;
                if (fast)
                {
                    psi.Arguments = "run --config \"" + cfgPath + "\" --identity-file \"" + Path.Combine(dir, "fastp2p.identity") + "\"";
                }
                else
                {
                    psi.Arguments = "-d -nv";
                }
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                try { psi.StandardOutputEncoding = Encoding.UTF8; psi.StandardErrorEncoding = Encoding.UTF8; } catch { }

                string logTag = fast ? "FastP2P" : "OpenP2P";
                OpenP2PManager mgr = new OpenP2PManager(dir, logTag, log, onExited);
                Process p = new Process();
                p.StartInfo = psi;
                p.EnableRaisingEvents = true;
                p.OutputDataReceived += delegate (object s, DataReceivedEventArgs e)
                {
                    if (!string.IsNullOrEmpty(e.Data)) { string line = e.Data.Trim(); if (line.IndexOf("login ok", StringComparison.OrdinalIgnoreCase) >= 0) mgr.readyOk = true; mgr.Log(line); }
                };
                p.ErrorDataReceived += delegate (object s, DataReceivedEventArgs e)
                {
                    if (!string.IsNullOrEmpty(e.Data)) { string line = e.Data.Trim(); if (line.IndexOf("login ok", StringComparison.OrdinalIgnoreCase) >= 0) mgr.readyOk = true; mgr.Log(line); }
                };
                p.Exited += delegate
                {
                    if (mgr.disposed || !mgr.started) return;
                    mgr.started = false;
                    mgr.Log("进程已退出（端口映射已停止）");
                    Action h = mgr.onExited;
                    if (h != null) { try { h(); } catch { } }
                };
                mgr.proc = p;
                if (!p.Start()) { err = logTag + " 启动失败"; return null; }
                mgr.started = true;
                try { p.BeginOutputReadLine(); p.BeginErrorReadLine(); } catch { }
                Thread.Sleep(400);
                if (p.HasExited)
                {
                    err = logTag + " 启动后立即退出（请检查节点线路、Token、节点名或防火墙）";
                    mgr.Dispose();
                    return null;
                }
                return mgr;
            }
            catch (Exception ex)
            {
                err = "启动加速核心失败: " + ex.Message;
                return null;
            }
        }

        public static OpenP2PManager StartHost(string code, string node, Action<string> log, Action onExited, out string err)
        {
            return StartInternal("host", code, node, "", null, log, onExited, out err);
        }

        public static OpenP2PManager StartGuest(string code, string node, string hostNode, List<PortMap> ports, Action<string> log, Action onExited, out string err)
        {
            return StartInternal("guest", code, node, hostNode, ports ?? new List<PortMap>(), log, onExited, out err);
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            started = false;
            Process p = proc; proc = null;
            if (p != null)
            {
                try
                {
                    if (!p.HasExited)
                    {
                        // 守护/子进程模式使用 taskkill /T 整棵进程树一起结束
                        ProcessStartInfo k = new ProcessStartInfo("taskkill.exe", "/PID " + p.Id + " /T /F");
                        k.UseShellExecute = false; k.CreateNoWindow = true;
                        try
                        {
                            Process kp = Process.Start(k);
                            if (kp != null) kp.WaitForExit(2000);
                        }
                        catch { }
                        try { if (!p.HasExited) p.Kill(); } catch { }
                    }
                }
                catch { }
                try { p.Dispose(); } catch { }
            }
            SaveLogSnapshot();
            try { if (Directory.Exists(workDir)) Directory.Delete(workDir, true); } catch { }
        }
    }
}