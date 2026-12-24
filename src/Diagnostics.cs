using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace PlayLink
{
    /// <summary>一键网络诊断：本机网卡/IPv6、网关、STUN 公网映射、UPnP/NAT-PMP、各信令/中继服务器 TCP 连通性与延迟。
    /// 全部只做只读探测，不修改系统网络设置。</summary>
    public static class NetDiag
    {
        public static string Run(Action<string> log)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("PlayLink 网络诊断 v" + AppInfo.Version + "  " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            sb.AppendLine("────────────────────────────────────────");
            sb.AppendLine("【本机网卡】");
            List<string> ipv6 = new List<string>();
            try
            {
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    List<string> ips = new List<string>();
                    foreach (UnicastIPAddressInformation ua in ni.GetIPProperties().UnicastAddresses)
                    {
                        string ip = ua.Address.ToString();
                        if (ua.Address.AddressFamily == AddressFamily.InterNetwork)
                        {
                            if (!ip.StartsWith("169.254.")) ips.Add(ip);
                        }
                        else if (ua.Address.AddressFamily == AddressFamily.InterNetworkV6)
                        {
                            if (!IPAddress.IsLoopback(ua.Address) && !ua.Address.IsIPv6LinkLocal)
                            {
                                ips.Add(ip);
                                if (ua.Address.IsIPv6SiteLocal || !ua.Address.IsIPv6Multicast) ipv6.Add(ip);
                            }
                        }
                    }
                    if (ips.Count > 0) sb.AppendLine("  " + ni.Name + " (" + ni.NetworkInterfaceType + "): " + string.Join(", ", ips.ToArray()));
                }
            }
            catch (Exception ex) { sb.AppendLine("  读取网卡失败: " + ex.Message); }
            sb.AppendLine("  IPv6 全局地址: " + (ipv6.Count > 0 ? string.Join(", ", ipv6.ToArray()) + "（支持 IPv6 的网络可尝试直连）" : "无（当前仅 IPv4）"));

            sb.AppendLine();
            sb.AppendLine("【STUN 公网映射 / 路由器端口映射】");
            UdpHub probe = null;
            List<string> probeLogs = new List<string>();
            try
            {
                probe = new UdpHub();
                probe.OnLog += delegate (string s) { lock (probeLogs) probeLogs.Add(s); if (log != null) log("[诊断] " + s); };
                probe.Discover();
                Thread.Sleep(4200); // 等待 NAT-PMP / UPnP 后台结果（最多约 3~4 秒）
                for (int i = 0; i < probe.Cands.Count; i++)
                    sb.AppendLine("  候选地址: " + probe.Cands[i]);
            }
            catch (Exception ex) { sb.AppendLine("  STUN 探测失败: " + ex.Message); }
            finally { try { if (probe != null) probe.Close(); } catch { } }
            bool mapped = false, stunOk = false;
            lock (probeLogs)
            {
                foreach (string s in probeLogs)
                {
                    if (s.IndexOf("端口映射] NAT-PMP", StringComparison.Ordinal) >= 0 || s.IndexOf("端口映射] UPnP", StringComparison.Ordinal) >= 0) { mapped = true; sb.AppendLine("  路由器映射: " + s); }
                    if (s.IndexOf("STUN(", StringComparison.Ordinal) >= 0) { stunOk = true; }
                }
            }
            sb.AppendLine("  STUN: " + (stunOk ? "可用（能探测到公网映射，打洞/直连通常可行）" : "未探测到公网映射（可能被严格 NAT/防火墙拦截，将更多依赖中继/Epic 网络）"));
            if (!mapped) sb.AppendLine("  路由器映射: 未启用或不支持 UPnP/NAT-PMP（不影响中继联机）");

            sb.AppendLine();
            sb.AppendLine("【NAT 类型检测 / 智能选路】");
            int natType = NatDetect.Unknown;
            try { natType = NatDetect.Detect(log); } catch { }
            sb.AppendLine("  检测结果: " + NatDetect.Summary);
            if (natType == NatDetect.Blocked)
                sb.AppendLine("  智能选路建议: UDP 受限，双方均已登录 Epic 时跳过 UDP 打洞直接走 Epic 网络；没有 Epic 则自动使用私有 Relay/服务器中继");
            else if (natType == NatDetect.Symmetric)
                sb.AppendLine("  智能选路建议: 对称 NAT 下仍会尝试 UDP 直连，失败后自动改用 Epic 网络/私有 Relay");
            else
                sb.AppendLine("  智能选路建议: 优先尝试 UDP P2P 直连，超时自动改用 Epic 网络/服务器中继");

            sb.AppendLine();
            sb.AppendLine("【私有 Relay / 信令服务器 TCP 连通性】");
            List<string> eps = new List<string>();
            try
            {
                string bl = Settings.BrokerLine;
                string[] p = bl.Split('|');
                if (p.Length == 3) eps.Add("自定义服务器 " + p[0] + ":" + p[1] + "|tls=" + (p[2] == "1" ? "1" : "0"));
            }
            catch { }
            string[] defs = new string[] {
                "broker.emqx.io:8883|tls=1", "broker.emqx.io:1883|tls=0",
                "test.mosquitto.org:8883|tls=1", "test.mosquitto.org:1883|tls=0",
                "mqtt.eclipseprojects.io:8883|tls=1", "mqtt.eclipseprojects.io:1883|tls=0"
            };
            for (int i = 0; i < defs.Length; i++) eps.Add("公共 " + defs[i]);
            int best = -1; string bestName = "";
            foreach (string epLine in eps)
            {
                string name = epLine;
                int bar = epLine.IndexOf('|');
                string hostPort = bar > 0 ? epLine.Substring(0, bar) : epLine;
                int colon = hostPort.LastIndexOf(':');
                int sp = hostPort.IndexOf(' ');
                string host = hostPort.Substring(sp + 1, colon - sp - 1);
                int port = int.Parse(hostPort.Substring(colon + 1));
                int ms = TcpProbe(host, port, 2500);
                if (log != null) log("[诊断] " + name + " → " + (ms >= 0 ? ms + " ms" : "不可达"));
                sb.AppendLine("  " + name + ": " + (ms >= 0 ? "可达 " + ms + " ms" : "不可达/超时"));
                if (ms >= 0 && (best < 0 || ms < best)) { best = ms; bestName = name; }
            }
            if (best >= 0) sb.AppendLine("  最快服务器: " + bestName + "（" + best + " ms）");
            else sb.AppendLine("  所有默认公共服务器均不可达：请检查网络/防火墙，或在「高级」页配置自建 MQTT 服务器");

            sb.AppendLine();
            sb.AppendLine("【结论建议】");
            if (stunOk && mapped) sb.AppendLine("  直连成功率较高：STUN 与路由器端口映射均正常。");
            else if (stunOk && natType == NatDetect.Symmetric) sb.AppendLine("  对称 NAT：打洞成功率较低，建议双方启用 Epic 网络，或配置延迟更低的私有 Relay 节点。");
            else if (stunOk) sb.AppendLine("  P2P 打洞通常可用；若双方都是严格 NAT，可配置 Epic 网络或使用中继。");
            else sb.AppendLine("  直连可能较难：建议双方配置 Epic 网络，或使用中继（如公共服务器延迟高，可自建 MQTT 服务器）。");
            if (best >= 0 && best > 300) sb.AppendLine("  信令/中继服务器延迟较高（" + best + " ms），可尝试在「高级」页换用更近的自建服务器。");
            return sb.ToString();
        }

        static int TcpProbe(string host, int port, int timeoutMs)
        {
            Stopwatch sw = Stopwatch.StartNew();
            TcpClient c = new TcpClient();
            try
            {
                IAsyncResult ar = c.BeginConnect(host, port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(timeoutMs)) return -1;
                c.EndConnect(ar);
                sw.Stop();
                return (int)sw.ElapsedMilliseconds;
            }
            catch { return -1; }
            finally { try { c.Close(); } catch { } }
        }
    }
}