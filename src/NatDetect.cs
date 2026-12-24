using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace PlayLink
{
    /// <summary>
    /// 基于多个 STUN 服务器的 NAT 映射类型粗测：
    /// 同一 UDP 端口访问不同 STUN 得到相同公网映射 → 锥形 NAT（易打洞）；
    /// 映射端口不同 → 对称/严格 NAT（打洞较难，优先 Epic/私有 Relay）；
    /// 全部无响应 → UDP 受限/被防火墙拦截。
    /// </summary>
    public static class NatDetect
    {
        public const int Unknown = 0, Cone = 1, Symmetric = 2, Blocked = 3;
        public static volatile int Type = Unknown;
        public static volatile string Summary = "尚未检测";
        static int running;

        public static void StartBackground(Action<string> log)
        {
            if (Interlocked.CompareExchange(ref running, 1, 0) != 0) return;
            Thread th = new Thread(delegate ()
            {
                try { Detect(log); }
                catch { }
                finally { Interlocked.Exchange(ref running, 0); }
            });
            th.IsBackground = true;
            th.Start();
        }

        public static int Detect(Action<string> log)
        {
            string[] hosts = new string[] { "stun.l.google.com", "stun.cloudflare.com", "stun.qq.com" };
            int[] ports = new int[] { 19302, 3478, 3478 };
            int n = hosts.Length;
            IPAddress[] addrs = new IPAddress[n];
            Thread[] dnsThreads = new Thread[n];
            for (int i = 0; i < n; i++)
            {
                int idx = i;
                Thread th = new Thread(delegate ()
                {
                    try
                    {
                        IPAddress[] all = Dns.GetHostAddresses(hosts[idx]);
                        foreach (IPAddress a in all)
                            if (a.AddressFamily == AddressFamily.InterNetwork) { addrs[idx] = a; break; }
                    }
                    catch { }
                });
                th.IsBackground = true; th.Start();
                dnsThreads[i] = th;
            }
            int dnsUntil = Util.Now() + 900;
            for (int i = 0; i < n; i++) { int r = dnsUntil - Util.Now(); if (r <= 0) break; try { dnsThreads[i].Join(r); } catch { } }

            HashSet<string> mapped = new HashSet<string>();
            Socket sock = null;
            try
            {
                sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                sock.Bind(new IPEndPoint(IPAddress.Any, 0));
                try { sock.IOControl(unchecked((int)0x9800000C), new byte[1], null); } catch { }
                byte[] tx = new byte[12];
                new Random().NextBytes(tx);
                byte[] req = new byte[20];
                req[1] = 1; req[4] = 0x21; req[5] = 0x12; req[6] = 0xA4; req[7] = 0x42;
                Buffer.BlockCopy(tx, 0, req, 8, 12);
                int sent = 0;
                for (int i = 0; i < n; i++)
                {
                    if (addrs[i] == null) continue;
                    try { sock.SendTo(req, new IPEndPoint(addrs[i], ports[i])); sent++; } catch { }
                }
                if (sent == 0) { Type = Blocked; Summary = "UDP 受限/未探测到公网映射（可能被防火墙拦截）"; if (log != null) log("[NAT] " + Summary); return Type; }
                int until = Util.Now() + 1800;
                byte[] buf = new byte[512];
                while (Util.Now() < until && mapped.Count < 2)
                {
                    int remain = until - Util.Now();
                    if (remain <= 0) break;
                    if (!sock.Poll(Math.Min(remain, 150) * 1000, SelectMode.SelectRead)) continue;
                    EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                    int got;
                    try { got = sock.ReceiveFrom(buf, ref from); } catch (SocketException) { continue; } catch { break; }
                    if (got < 20 || buf[0] != 1 || buf[1] != 1) continue;
                    bool txOk = true;
                    for (int k = 0; k < 12; k++) if (buf[k + 8] != tx[k]) { txOk = false; break; }
                    if (!txOk) continue;
                    string ip; int port;
                    if (ParseStunAddr(buf, got, out ip, out port)) mapped.Add(ip + ":" + port);
                }
            }
            catch { }
            finally { try { if (sock != null) sock.Close(); } catch { } }

            if (mapped.Count == 0)
            {
                Type = Blocked;
                Summary = "UDP 受限/未探测到公网映射（可能被严格 NAT/防火墙拦截，优先 Epic 网络或私有 Relay）";
            }
            else if (mapped.Count >= 2)
            {
                // 再比较端口是否一致
                HashSet<string> portsOnly = new HashSet<string>();
                foreach (string ep in mapped)
                {
                    int ci = ep.LastIndexOf(':');
                    if (ci > 0) portsOnly.Add(ep.Substring(ci + 1));
                }
                if (portsOnly.Count <= 1)
                {
                    Type = Cone;
                    Summary = "锥形 NAT（同一公网映射，UDP 打洞成功率较高）";
                }
                else
                {
                    Type = Symmetric;
                    Summary = "对称/严格 NAT（不同服务器映射端口不同，打洞较难，智能选路优先 Epic 网络）";
                }
            }
            else
            {
                Type = Cone;
                Summary = "基本 NAT（可获取公网映射，UDP 打洞通常可行）";
            }
            if (log != null) log("[NAT] " + Summary);
            return Type;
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
                    int p = (buf[i + 6] << 8) | buf[i + 7];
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
    }
}