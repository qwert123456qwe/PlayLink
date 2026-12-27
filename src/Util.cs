using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace PlayLink
{
    /// <summary>程序名称与版本号的唯一来源（界面标题、头部徽标、CLI、EOS 初始化、程序集属性均引用此处）。</summary>
    public static class AppInfo
    {
        public const string Name = "PlayLink";
        public const string Version = "2.2.1";
        public const string Title = "PlayLink 联机工具";
    }

    /// <summary>把系统定时器精度提高到 1ms（WinMM timeBeginPeriod），让通道线程里的 Thread.Sleep(1) 真正约 1ms 返回，
    /// 避免默认 15.6ms 时钟粒度给 Failover 轮询、UDP 重传定时器带来十几毫秒的抖动。进程退出前恢复。</summary>
    public static class WinTimer
    {
        [DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint ms);
        [DllImport("winmm.dll")] static extern uint timeEndPeriod(uint ms);
        static bool active;

        public static void Begin()
        {
            if (active) return;
            try { timeBeginPeriod(1); active = true; } catch { }
        }

        public static void End()
        {
            if (!active) return;
            try { timeEndPeriod(1); } catch { }
            active = false;
        }
    }

    public class PortMap
    {
        public bool Udp;
        public int Port;
        public PortMap(bool udp, int port) { Udp = udp; Port = port; }
        public string Key { get { return (Udp ? "udp" : "tcp") + ":" + Port; } }
    }

    public static class Util
    {
        static readonly Random rnd = new Random();

        public static string FormatBytes(long b)
        {
            if (b < 0) b = 0;
            if (b < 1024) return b + " B";
            double kb = b / 1024.0;
            if (kb < 1024) return kb.ToString("0.0") + " KB";
            double mb = kb / 1024.0;
            if (mb < 1024) return mb.ToString("0.00") + " MB";
            return (mb / 1024.0).ToString("0.00") + " GB";
        }

        public static int Now()
        {
            return Environment.TickCount;
        }

        /// <summary>把延迟敏感的网络收发/转发线程设为 AboveNormal（后台线程），减少系统繁忙时被普通线程抢占造成的抖动。</summary>
        public static void BoostNetThread(System.Threading.Thread t)
        {
            if (t == null) return;
            try { t.IsBackground = true; } catch { }
            try { t.Priority = System.Threading.ThreadPriority.AboveNormal; } catch { }
        }

        public static string RandHex(int bytes)
        {
            byte[] b = new byte[bytes];
            lock (rnd) { rnd.NextBytes(b); }
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < b.Length; i++) sb.Append(b[i].ToString("x2"));
            return sb.ToString();
        }

        public static string Sha256Hex(string s)
        {
            using (SHA256 h = SHA256.Create())
            {
                byte[] b = h.ComputeHash(Encoding.UTF8.GetBytes(s));
                StringBuilder sb = new StringBuilder();
                for (int i = 0; i < b.Length; i++) sb.Append(b[i].ToString("x2"));
                return sb.ToString();
            }
        }

        public static uint SessionTag(string code, string hostNonce, string guestNonce)
        {
            string hex = Sha256Hex("playlink|" + code + "|" + hostNonce + "|" + guestNonce);
            return Convert.ToUInt32(hex.Substring(0, 8), 16);
        }

        public static string RandomCode()
        {
            const string chars = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
            char[] c = new char[6];
            for (int i = 0; i < 6; i++) lock (rnd) { c[i] = chars[rnd.Next(chars.Length)]; }
            return new string(c);
        }

        public static string NormalizeCode(string s)
        {
            if (s == null) return "";
            StringBuilder sb = new StringBuilder();
            foreach (char ch in s.Trim().ToUpperInvariant())
            {
                if ((ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9')) sb.Append(ch);
            }
            return sb.ToString();
        }

        /// <summary>解析端口配置，例如 "tcp:25565,udp:24642,udp:2456-2458"</summary>
        public static List<PortMap> ParsePorts(string spec, out string error)
        {
            error = null;
            List<PortMap> list = new List<PortMap>();
            if (string.IsNullOrEmpty(spec)) { error = "端口配置为空"; return list; }
            string s = spec.Replace('，', ',').Replace('；', ',').Replace(';', ',').Replace(' ', ',').Replace("\t", ",").Replace("\r", ",").Replace("\n", ",");
            HashSet<string> seen = new HashSet<string>();
            string[] parts = s.Split(new char[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string raw in parts)
            {
                string tok = raw.Trim();
                if (tok.Length == 0) continue;
                bool udp = false;
                bool protoSet = false;
                string rest = tok;
                int ci = tok.IndexOf(':');
                if (ci > 0)
                {
                    string proto = tok.Substring(0, ci).Trim().ToLowerInvariant();
                    rest = tok.Substring(ci + 1);
                    if (proto == "udp") { udp = true; protoSet = true; }
                    else if (proto == "tcp") { udp = false; protoSet = true; }
                    else { error = "无法识别的协议前缀: " + tok; return list; }
                }
                if (!protoSet)
                {
                    // 裸端口号：TCP 与 UDP 同时映射（多数游戏同一端口两种协议都会用到）
                    int p0;
                    if (!int.TryParse(rest, out p0) || p0 < 1 || p0 > 65535) { error = "端口无效: " + tok; return list; }
                    if (seen.Add("tcp:" + p0)) list.Add(new PortMap(false, p0));
                    if (seen.Add("udp:" + p0)) list.Add(new PortMap(true, p0));
                    continue;
                }
                int dash = rest.IndexOf('-');
                int a, b;
                if (dash > 0)
                {
                    if (!int.TryParse(rest.Substring(0, dash), out a) || !int.TryParse(rest.Substring(dash + 1), out b)) { error = "端口范围无效: " + tok; return list; }
                    if (a < 1 || b > 65535 || b < a) { error = "端口范围无效: " + tok; return list; }
                    if (b - a > 32) { error = "端口范围过大(最多 33 个): " + tok; return list; }
                    for (int p = a; p <= b; p++)
                    {
                        string k = (udp ? "udp:" : "tcp:") + p;
                        if (seen.Add(k)) list.Add(new PortMap(udp, p));
                    }
                }
                else
                {
                    if (!int.TryParse(rest, out a) || a < 1 || a > 65535) { error = "端口无效: " + tok; return list; }
                    string k = (udp ? "udp:" : "tcp:") + a;
                    if (seen.Add(k)) list.Add(new PortMap(udp, a));
                }
            }
            if (list.Count == 0 && error == null) error = "端口配置为空";
            if (list.Count > 40) { error = "端口数量过多（最多 40 个）"; }
            return list;
        }

        public static string FormatPorts(List<PortMap> list)
        {
            if (list == null) return "";
            List<string> parts = new List<string>();
            foreach (PortMap p in list) parts.Add(p.Key);
            return string.Join(",", parts.ToArray());
        }

        public static string JoinCands(List<string> cands)
        {
            if (cands == null) return "";
            return string.Join(",", cands.ToArray());
        }

        public static List<string> SplitCands(string s)
        {
            List<string> r = new List<string>();
            if (string.IsNullOrEmpty(s)) return r;
            foreach (string x in s.Split(new char[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string t = x.Trim();
                if (t.Length > 0) r.Add(t);
            }
            return r;
        }

        public static string ParseKV(string s, string key)
        {
            if (string.IsNullOrEmpty(s)) return null;
            foreach (string part in s.Split('&'))
            {
                int eq = part.IndexOf('=');
                if (eq <= 0) continue;
                if (part.Substring(0, eq) == key) return part.Substring(eq + 1);
            }
            return null;
        }
    }
}

