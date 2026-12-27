using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

namespace PlayLink
{
    /// <summary>命令行模式（便于自动化测试 / 无界面运行 / 服务器核心）。</summary>
    public static class Cli
    {
        public static readonly string HelpText =
            AppInfo.Name + " 联机工具 v" + AppInfo.Version + " - 命令行模式\r\n" +
            "用法:\r\n" +
            "  创建房间: PlayLink.exe --cli host --code ABC123 --ports tcp:25565,udp:24642 [--target 127.0.0.1] [--relay-only] [--duration 秒]\r\n" +
            "  加入房间: PlayLink.exe --cli join --code ABC123 [--bind 127.0.0.1] [--relay-only] [--duration 秒]\r\n" +
            "  Epic 网络(可选): 追加 --eos \"ProductId|SandboxId|DeploymentId|ClientId|ClientSecret\" 或 --eos-config 路径\r\n" +
            "  （双方都配置了同一串 EOS 配置时会优先走 Epic 网络；--no-eos 可强制关闭）\r\n" +
            "  虚拟网卡(可选，需管理员): 追加 --vnic （虚拟局域网 10.77.0.0/24，房主 10.77.0.1，朋友 10.77.0.2…；双方都要加）\r\n" +
            "  --vnic-name 名称 可指定虚拟网卡名字（默认 PlayLink，同一台电脑测试两个实例时用不同名字）\r\n" +
            "  预设更新: PlayLink.exe --update-presets [URL]  从云端地址下载预设列表并缓存（不填 URL 时用已保存的地址）\r\n" +
            "  网络诊断: PlayLink.exe --diagnose [--out 报告文件]  检测本机网卡/IPv6、STUN、UPnP、服务器连通性\r\n" +
            "  房间密码: 创建/加入房间可追加 --password 密码（房主设了密码时，朋友必须填相同密码）\r\n" +
            "  白名单: 创建房间可追加 --whitelist ID1,ID2（只允许这些联机 ID 加入，ID 见朋友加入日志）\r\n" +
            "  --version 显示版本号；--help 显示本帮助。\r\n" +
            "  不带 --cli 参数直接运行进入图形界面。\r\n";

        static StreamWriter fileLog;
        static readonly object logLock = new object();

        static void Log(string s)
        {
            string line = DateTime.Now.ToString("HH:mm:ss.fff") + "  " + s;
            lock (logLock)
            {
                try { Console.WriteLine(line); } catch { }
                if (fileLog != null) { try { fileLog.WriteLine(line); } catch { } }
            }
        }

        static string Opt(string[] args, string name)
        {
            for (int i = 0; i < args.Length - 1; i++) if (args[i] == name) return args[i + 1];
            return null;
        }

        static bool Flag(string[] args, string name)
        {
            for (int i = 0; i < args.Length; i++) if (args[i] == name) return true;
            return false;
        }

        public static int Run(string[] args)
        {
            WinTimer.Begin();
            try
            {
                string logfile = Opt(args, "--logfile");
                if (!string.IsNullOrEmpty(logfile))
                {
                    try { fileLog = new StreamWriter(logfile, true, new UTF8Encoding(false)); fileLog.AutoFlush = true; } catch { }
                }
                string mode = null;
                for (int i = 0; i < args.Length - 1; i++) if (args[i] == "--cli") { mode = args[i + 1]; break; }
                if (mode == "host") return RunHost(args);
                if (mode == "join") return RunJoin(args);
                Log(HelpText);
                return 1;
            }
            catch (Exception ex)
            {
                Log("运行异常: " + ex);
                return 9;
            }
            finally
            {
                try { if (fileLog != null) fileLog.Close(); } catch { }
                WinTimer.End();
            }
        }

        /// <summary>--update-presets [url]：下载并校验云端预设，写入本地缓存供界面下次启动/刷新使用。</summary>
        public static int RunUpdatePresets(string[] args)
        {
            string url = null;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--update-presets" && i + 1 < args.Length && !args[i + 1].StartsWith("--")) { url = args[i + 1]; break; }
            }
            if (string.IsNullOrEmpty(url)) url = PresetCloud.ResolveUrl(null);
            if (string.IsNullOrEmpty(url))
            {
                Log("[PRESETS] 更新失败: 未提供预设更新地址（用法: PlayLink.exe --update-presets http://.../presets.txt）");
                return 2;
            }
            string err;
            int n = PresetCloud.Update(url, out err);
            if (n > 0)
            {
                Log("[PRESETS] 已从云端更新 " + n + " 条预设，缓存: " + PresetCloud.CacheFile);
                return 0;
            }
            Log("[PRESETS] 更新失败: " + (err ?? "未知错误"));
            return 1;
        }

        /// <summary>--diagnose：输出网络诊断报告到控制台及可选文件。</summary>
        public static int RunDiagnose(string[] args)
        {
            WinTimer.Begin();
            try
            {
                string report = NetDiag.Run(delegate (string s) { try { Console.WriteLine(s); } catch { } });
                string outp = Opt(args, "--out");
                if (!string.IsNullOrEmpty(outp))
                {
                    try { File.WriteAllText(outp, report, new UTF8Encoding(false)); Log("[DIAG] 报告已保存: " + outp); }
                    catch (Exception ex) { Log("[DIAG] 保存报告失败: " + ex.Message); }
                }
                try { Console.WriteLine(report); } catch { }
                return 0;
            }
            finally { WinTimer.End(); }
        }

        static void StartEosFromArgs(string[] args)
        {
            if (Flag(args, "--no-eos")) return;
            string line = Opt(args, "--eos");
            string cfgPath = Opt(args, "--eos-config");
            EosConfig cfg = null;
            if (!string.IsNullOrEmpty(cfgPath))
            {
                try { cfg = EosConfig.Parse(File.ReadAllText(cfgPath)); }
                catch { Log("[EOS] 读取 EOS 配置文件失败: " + cfgPath); }
            }
            else if (!string.IsNullOrEmpty(line)) cfg = EosConfig.Parse(line);
            else cfg = EosConfig.Load();
            if (cfg == null || !cfg.IsComplete)
            {
                if (!string.IsNullOrEmpty(cfgPath) || !string.IsNullOrEmpty(line)) Log("[EOS] EOS 配置不完整，已忽略（需要 ProductId|SandboxId|DeploymentId|ClientId|ClientSecret 共 5 段）");
                return;
            }
            EosRuntime e = EosRuntime.Instance;
            e.OnLog += Log;
            e.StartAsync(cfg);
            Log("[EOS] 正在登录 Epic 网络...");
            if (e.WaitReady(30000)) Log("[EOS] Epic 网络已就绪，ProductUserId=" + e.Puid);
            else Log("[EOS] Epic 网络不可用: " + e.LastError + "，继续使用普通模式");
        }

        static int DurationSeconds(string[] args, int def)
        {
            string d = Opt(args, "--duration");
            int v;
            if (d != null && int.TryParse(d, out v) && v > 0) return v;
            return def;
        }

        static int RunHost(string[] args)
        {
            string code = Util.NormalizeCode(Opt(args, "--code"));
            if (code.Length != 6) code = Util.RandomCode();
            string portSpec = Opt(args, "--ports") ?? "tcp:25565";
            string err;
            List<PortMap> ports = Util.ParsePorts(portSpec, out err);
            if (ports.Count == 0) { Log("端口配置错误: " + err); return 2; }
            string target = Opt(args, "--target") ?? "127.0.0.1";
            bool relayOnly = Flag(args, "--relay-only");
            int duration = DurationSeconds(args, 3600);

            MqttBus bus = new MqttBus();
            bus.OnLog += Log;
            if (!bus.Connect()) return 3;
            UdpHub hub = new UdpHub();
            hub.OnLog += Log;
            hub.Discover();
            hub.Start();

            StartEosFromArgs(args);
            HostEngine eng = new HostEngine(bus, hub, code, Util.FormatPorts(ports), ports, target, relayOnly, Log);
            eng.EosPuid = EosRuntime.Instance.IsReady ? EosRuntime.Instance.Puid : "";
            if (Flag(args, "--vnic")) eng.UseVnic = true;
            string vn = Opt(args, "--vnic-name"); if (!string.IsNullOrEmpty(vn)) eng.VnicAdapterName = vn;
            eng.OpenP2PEnabled = Flag(args, "--openp2p");
            string o2pn = Opt(args, "--openp2p-node"); if (!string.IsNullOrEmpty(o2pn)) eng.OpenP2PNode = o2pn;
            string pw = Opt(args, "--password"); if (!string.IsNullOrEmpty(pw)) eng.Password = pw;
            string wl = Opt(args, "--whitelist");
            if (!string.IsNullOrEmpty(wl))
            {
                foreach (string w in wl.Split(new char[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries)) eng.Whitelist.Add(w.Trim());
            }
            string last = "";
            eng.OnChanged += delegate
            {
                string s = eng.Summary();
                if (s != last) { last = s; Log("[STATUS] " + s); }
            };
            eng.Start();
            Log("[ROOM] code=" + code + " ports=" + Util.FormatPorts(ports) + " target=" + target + " eos=" + (eng.EosPuid.Length > 0 ? "on" : "off")
                + " vnic=" + (eng.VnicActive ? VnicHost.HostIp : (eng.UseVnic ? "failed:" + eng.VnicError : "off")));
            int end = Util.Now() + duration * 1000;
            while (Util.Now() < end) Thread.Sleep(200);
            eng.Stop();
            bus.Close();
            hub.Close();
            return 0;
        }

        static int RunJoin(string[] args)
        {
            string code = Util.NormalizeCode(Opt(args, "--code"));
            if (code.Length != 6) { Log("缺少 --code 房间码"); return 2; }
            string bind = Opt(args, "--bind") ?? "127.0.0.1";
            bool relayOnly = Flag(args, "--relay-only");
            int duration = DurationSeconds(args, 30);

            MqttBus bus = new MqttBus();
            bus.OnLog += Log;
            if (!bus.Connect()) return 3;
            UdpHub hub = new UdpHub();
            hub.OnLog += Log;
            hub.Discover();
            hub.Start();

            StartEosFromArgs(args);
            GuestEngine eng = new GuestEngine(bus, hub, bind, relayOnly, Log);
            eng.EosPuid = EosRuntime.Instance.IsReady ? EosRuntime.Instance.Puid : "";
            if (Flag(args, "--vnic")) eng.UseVnic = true;
            string vn = Opt(args, "--vnic-name"); if (!string.IsNullOrEmpty(vn)) eng.VnicAdapterName = vn;
            eng.OpenP2PEnabled = Flag(args, "--openp2p");
            string pw = Opt(args, "--password"); if (!string.IsNullOrEmpty(pw)) eng.Password = pw;
            string lastState = "";
            eng.OnChanged += delegate
            {
                string s = eng.State + "|" + eng.StateText;
                if (s != lastState)
                {
                    lastState = s;
                    Log("[STATE] " + eng.State + " " + eng.StateText + (eng.State == 3 ? " ports=" + Util.FormatPorts(eng.Ports) + " transport=" + eng.Transport + (eng.VnicActive ? " vip=" + eng.Vip : "") : ""));
                }
            };
            eng.Join(code);
            int end = Util.Now() + duration * 1000;
            bool ok = false;
            bool failed = false;
            while (Util.Now() < end)
            {
                Thread.Sleep(100);
                if (eng.State == 3) ok = true;
                if (eng.State == 4 && !ok) { failed = true; break; }
            }
            if (!failed) { Thread.Sleep(200); }
            Log("[RESULT] ok=" + ok + " transport=" + eng.Transport);
            eng.Stop();
            bus.Close();
            hub.Close();
            return ok ? 0 : 4;
        }
    }
}