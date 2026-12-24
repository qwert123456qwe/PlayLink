using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Security.Principal;
using System.Text;
using System.Threading;

namespace PlayLink
{
    /// <summary>
    /// EasyTier 虚拟局域网（可选，实验）：内嵌 EasyTier 2.6.4 发布包，按 6 位房间码自动生成网络名/密钥，
    /// 房主固定 10.126.126.1、朋友依次 10.126.126.2+，通过公共共享节点组网；本机需要管理员权限创建 TUN 网卡。
    /// 网络配置思路参考 EasyTier 官方文档与 OPL 公开用法，不复制 GPL 代码。
    /// </summary>
    public class EasyTierManager : IDisposable
    {
        public const string Version = "2.6.4";
        public const string HostVip = "10.126.126.1";
        public const string DefaultPeer = "tcp://p.gldhn.top:11010";
        public const string AdapterName = "PlayLinkET";

        static readonly string[] RequiredFiles = new string[]
        {
            "easytier-core.exe", "easytier-cli.exe", "wintun.dll", "Packet.dll", "WinDivert64.sys"
        };

        readonly Action<string> log;
        readonly Action onExited;
        Process proc;
        volatile bool disposed;
        volatile bool started;

        EasyTierManager(Action<string> log, Action onExited)
        {
            this.log = log; this.onExited = onExited;
        }

        void Log(string s)
        {
            Action<string> h = log;
            if (h != null) { try { h("[EasyTier] " + s); } catch { } }
        }

        /// <summary>子进程是否仍在运行（用于启动后确认没有立即退出）。</summary>
        public bool IsAlive
        {
            get
            {
                Process p = proc;
                try { return p != null && !disposed && !p.HasExited; } catch { return false; }
            }
        }

        public static string ExtractDir
        {
            get { return Path.Combine(Settings.Dir, "easytier"); }
        }

        public static bool IsAdministrator()
        {
            try
            {
                using (WindowsIdentity id = WindowsIdentity.GetCurrent())
                    return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }

        static bool FilesReady(string dir)
        {
            for (int i = 0; i < RequiredFiles.Length; i++)
            {
                string p = Path.Combine(dir, RequiredFiles[i]);
                if (!File.Exists(p)) return false;
                long min = RequiredFiles[i] == "easytier-core.exe" ? 20000000L : 1L;
                try { if (new FileInfo(p).Length < min) return false; } catch { return false; }
            }
            return true;
        }

        /// <summary>把内嵌的 easytier.zip 解压到 %APPDATA%\PlayLink\easytier（按版本号缓存，已解压则直接复用）。</summary>
        static string FindOrExtract(out string error)
        {
            error = null;
            string dir = ExtractDir;
            string marker = Path.Combine(dir, ".version");
            try
            {
                if (File.Exists(marker) && File.ReadAllText(marker).Trim() == Version && FilesReady(dir)) return dir;
                Directory.CreateDirectory(dir);
                Assembly asm = Assembly.GetExecutingAssembly();
                using (Stream rs = asm.GetManifestResourceStream("PlayLink.easytier.zip"))
                {
                    if (rs == null) { error = "程序内未找到 EasyTier 运行包"; return null; }
                    string tmpZip = Path.Combine(PlayPaths.Temp, "PlayLink_easytier_" + Guid.NewGuid().ToString("N") + ".zip");
                    try
                    {
                        using (FileStream fs = new FileStream(tmpZip, FileMode.Create, FileAccess.Write))
                            rs.CopyTo(fs);
                        using (ZipArchive za = ZipFile.OpenRead(tmpZip))
                        {
                            foreach (ZipArchiveEntry e in za.Entries)
                            {
                                string name = Path.GetFileName(e.FullName);
                                if (string.IsNullOrEmpty(name) || e.Length <= 0) continue;
                                bool wanted = false;
                                for (int i = 0; i < RequiredFiles.Length; i++)
                                    if (string.Equals(name, RequiredFiles[i], StringComparison.OrdinalIgnoreCase)) { wanted = true; break; }
                                if (!wanted) continue;
                                string dst = Path.Combine(dir, name);
                                try { if (File.Exists(dst)) File.Delete(dst); } catch { }
                                e.ExtractToFile(dst, true);
                            }
                        }
                        File.WriteAllText(marker, Version, new UTF8Encoding(false));
                    }
                    finally
                    {
                        try { if (File.Exists(tmpZip)) File.Delete(tmpZip); } catch { }
                    }
                }
                if (!FilesReady(dir)) { error = "EasyTier 运行文件解压不完整"; return null; }
                return dir;
            }
            catch (Exception ex) { error = "释放 EasyTier 运行文件失败: " + ex.Message; return null; }
        }

        static string Q(string s)
        {
            return "\"" + (s ?? "").Replace("\"", "") + "\"";
        }

        static string NormalizePeers(string raw)
        {
            List<string> list = new List<string>();
            string s = (raw ?? "").Trim();
            if (s.Length == 0) s = DefaultPeer;
            foreach (string part in s.Split(new char[] { ',', ';', ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string p = part.Trim();
                if (p.IndexOf("://", StringComparison.Ordinal) <= 0) continue;
                string scheme = p.Substring(0, p.IndexOf("://", StringComparison.Ordinal)).ToLowerInvariant();
                if (scheme != "tcp" && scheme != "udp" && scheme != "ws" && scheme != "wss" && scheme != "quic" && scheme != "wg") continue;
                if (!list.Contains(p)) list.Add(p);
            }
            if (list.Count == 0) list.Add(DefaultPeer);
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < list.Count; i++) { if (i > 0) sb.Append(' '); sb.Append(Q(list[i])); }
            return sb.ToString();
        }

        static bool ValidVip(string vip)
        {
            IPAddress ip;
            if (!IPAddress.TryParse(vip ?? "", out ip)) return false;
            string s = ip.ToString();
            return s.StartsWith("10.126.126.", StringComparison.Ordinal) && s != "10.126.126.0" && s != "10.126.126.255";
        }

        public static EasyTierManager StartHost(string code, string peer, Action<string> log, Action onExited, out string err)
        {
            return Start(code, true, HostVip, HostVip, peer, log, onExited, out err);
        }

        public static EasyTierManager StartGuest(string code, string localVip, string hostVip, string peer, Action<string> log, Action onExited, out string err)
        {
            return Start(code, false, localVip, hostVip, peer, log, onExited, out err);
        }

        static EasyTierManager Start(string code, bool host, string localVip, string hostVip, string peer, Action<string> log, Action onExited, out string err)
        {
            err = null;
            try
            {
                if (!IsAdministrator())
                {
                    err = "EasyTier 需要管理员权限创建虚拟网卡，请右键以管理员身份运行 PlayLink";
                    return null;
                }
                string key = (code ?? "").Trim().ToUpperInvariant();
                if (key.Length == 0) { err = "房间码无效"; return null; }
                if (!ValidVip(localVip) || !ValidVip(hostVip)) { err = "EasyTier 虚拟 IP 无效"; return null; }
                string dir, xerr;
                dir = FindOrExtract(out xerr);
                if (dir == null) { err = xerr ?? "EasyTier 运行文件准备失败"; return null; }
                string core = Path.Combine(dir, "easytier-core.exe");
                string netName = "PL-" + key;
                string netSecret = "PlayLink-ET-" + key + "-2026";
                string hostName = host ? ("pl-host-" + key.ToLowerInvariant())
                                       : ("pl-guest-" + localVip.Replace(".", "-"));
                StringBuilder a = new StringBuilder();
                a.Append("--network-name ").Append(Q(netName));
                a.Append(" --network-secret ").Append(Q(netSecret));
                a.Append(" -i ").Append(Q(localVip + "/24"));
                a.Append(" -p ").Append(NormalizePeers(peer));
                a.Append(" --hostname ").Append(Q(hostName));
                a.Append(" --multi-thread");
                a.Append(" --enable-kcp-proxy");
                a.Append(" --use-smoltcp");
                a.Append(" --enable-quic-proxy");
                a.Append(" --need-p2p");
                a.Append(" --enable-udp-broadcast-relay true");
                a.Append(" --dev-name ").Append(Q(AdapterName));

                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = core;
                psi.Arguments = a.ToString();
                psi.WorkingDirectory = dir;
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                try { psi.StandardOutputEncoding = Encoding.UTF8; psi.StandardErrorEncoding = Encoding.UTF8; } catch { }

                EasyTierManager mgr = new EasyTierManager(log, onExited);
                Process p = new Process();
                p.StartInfo = psi;
                p.EnableRaisingEvents = true;
                DataReceivedEventHandler h = delegate (object s, DataReceivedEventArgs e)
                {
                    if (string.IsNullOrEmpty(e.Data)) return;
                    string msg = e.Data.Trim();
                    if (msg.Length == 0) return;
                    // EasyTier 启动时会打印大段配置和监听清单，只转发关键日志，避免刷屏
                    if (msg.StartsWith("[") || msg.StartsWith("-") || msg.Contains("new listener added")) return;
                    bool keyLine = msg.Contains("tun device ready") || msg.Contains("new peer") || msg.Contains("connecting to peer")
                        || msg.Contains("connect to peer error") || msg.Contains("ERROR") || msg.Contains("WARN") || msg.Contains("panic");
                    if (!keyLine) return;
                    if (msg.Length > 260) msg = msg.Substring(0, 260) + "…";
                    mgr.Log(msg);
                };
                p.OutputDataReceived += h;
                p.ErrorDataReceived += h;
                p.Exited += delegate
                {
                    if (mgr.disposed || !mgr.started) return;
                    mgr.started = false;
                    Action cb = mgr.onExited;
                    if (cb != null) { try { cb(); } catch { } }
                };
                mgr.proc = p;
                if (!p.Start()) { err = "EasyTier 启动失败"; return null; }
                mgr.started = true;
                try { p.BeginOutputReadLine(); p.BeginErrorReadLine(); } catch { }
                if (p.WaitForExit(450))
                {
                    err = "EasyTier 启动后立即退出（请确认以管理员身份运行，或更换 EasyTier 公共节点）";
                    mgr.Dispose();
                    return null;
                }
                return mgr;
            }
            catch (Exception ex)
            {
                err = "启动 EasyTier 失败: " + ex.Message;
                return null;
            }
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
                        ProcessStartInfo k = new ProcessStartInfo("taskkill.exe", "/PID " + p.Id + " /T /F");
                        k.UseShellExecute = false; k.CreateNoWindow = true;
                        try
                        {
                            Process kp = Process.Start(k);
                            if (kp != null) kp.WaitForExit(2500);
                        }
                        catch { }
                        try { if (!p.HasExited) p.Kill(); } catch { }
                    }
                }
                catch { }
                try { p.Dispose(); } catch { }
            }
        }
    }
}