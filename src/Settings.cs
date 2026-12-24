using System;
using System.IO;
using System.Text;

namespace PlayLink
{
    /// <summary>本地配置读写（D:\PlayLinkData，可用 PLAYLINK_DATA_DIR 覆盖）：自定义信令/中继服务器、预设顺序与最近使用、诊断包/配置导入导出。</summary>
    public static class Settings
    {
        public static string Dir
        {
            get { return PlayPaths.Config; }
        }

        public static string PathOf(string name) { return Path.Combine(Dir, name); }

        public static string ReadText(string name)
        {
            try { string f = PathOf(name); if (File.Exists(f)) return File.ReadAllText(f, Encoding.UTF8); } catch { }
            return "";
        }

        public static bool WriteText(string name, string text)
        {
            try { File.WriteAllText(PathOf(name), text ?? "", new UTF8Encoding(false)); return true; } catch { return false; }
        }

        // ---------------- 自定义信令/中继服务器 ----------------
        // broker.txt 内容：host|port|tls(1/0)，空文件或删除文件=使用内置公共服务器
        public static string BrokerLine { get { return ReadText("broker.txt").Trim(); } }

        public static bool SaveBrokerLine(string line, out string err)
        {
            err = null;
            line = (line ?? "").Trim();
            if (line.Length == 0)
            {
                try { string f = PathOf("broker.txt"); if (File.Exists(f)) File.Delete(f); } catch { }
                return true;
            }
            string host; int port; bool tls;
            if (!MqttBus.TryParseEndpoint(line, out host, out port, out tls))
            {
                err = "格式应为 host:port 或 host:port|tls，例如 broker.example.com:1883 或 mqtt.example.com:8883|tls";
                return false;
            }
            return WriteText("broker.txt", host + "|" + port + "|" + (tls ? "1" : "0"));
        }

        // ---------------- OpenP2P 加速通道（可选） ----------------
        // 可借用的公共节点（来自 OPL 公开节点配置，可能随时失效；也可切换自定义填自己的 Token）
        public const string O2PNodePrimary = "primary";   // api.openp2p.cn（免 Token）
        public const string O2PNodeBackup = "backup";     // p.gldhn.top（免 Token）
        public const string O2PNodeFastP2P = "fastp2p";   // fastp2p.top（实验节点）
        public const string O2PNodeCustom = "custom";     // 自填 Token / 服务器

        public static string OpenP2PMode
        {
            get
            {
                string m = ReadOpenP2PField("mode");
                if (m.Length > 0) return m;
                return OpenP2PToken.Length > 0 ? O2PNodeCustom : O2PNodePrimary;
            }
        }
        public static bool OpenP2PEnabled
        {
            get { return ReadText("openp2p.txt").IndexOf("enabled=1", StringComparison.OrdinalIgnoreCase) >= 0; }
        }
        public static string OpenP2PToken { get { return ReadOpenP2PField("token"); } }
        public static string OpenP2PHost { get { string h = ReadOpenP2PField("host"); return h.Length > 0 ? h : "api.openp2p.cn"; } }
        public static string OpenP2PNode { get { return ReadOpenP2PField("node"); } }

        static string ReadOpenP2PField(string key)
        {
            string t = ReadText("openp2p.txt");
            foreach (string raw in t.Replace("\r", "").Split('\n'))
            {
                int eq = raw.IndexOf('=');
                if (eq > 0 && string.Equals(raw.Substring(0, eq).Trim(), key, StringComparison.OrdinalIgnoreCase))
                    return raw.Substring(eq + 1).Trim();
            }
            return "";
        }

        public static bool SaveOpenP2P(bool enabled, string mode, string token, string host, string node, out string err)
        {
            err = null;
            mode = (mode ?? "").Trim().ToLowerInvariant();
            if (mode != O2PNodePrimary && mode != O2PNodeBackup && mode != O2PNodeFastP2P && mode != O2PNodeCustom) mode = O2PNodePrimary;
            token = (token ?? "").Trim();
            host = (host ?? "").Trim();
            node = (node ?? "").Trim();
            if (host.Length == 0) host = "api.openp2p.cn";
            if (enabled)
            {
                if (mode == O2PNodeCustom)
                {
                    ulong tk;
                    if (!ulong.TryParse(token, out tk) || tk == 0) { err = "自定义节点请填写正确的 OpenP2P Token（纯数字）"; return false; }
                    if (host.Length < 3 || host.IndexOf(' ') >= 0 || host.IndexOf('/') >= 0) { err = "服务器地址格式有误，例如 api.openp2p.cn"; return false; }
                }
                if (node.Length > 0 && (node.Length < 8 || node.Length > 31)) { err = "节点名需为 8~31 个字符，或留空自动生成"; return false; }
            }
            return WriteText("openp2p.txt", "enabled=" + (enabled ? "1" : "0") + "\nmode=" + mode + "\ntoken=" + token + "\nhost=" + host + "\nnode=" + node + "\n");
        }

        // ---------------- EasyTier 虚拟局域网（可选，实验） ----------------
        // easytier.txt 内容：enabled=1/0、peer=公共共享节点（多个用逗号分隔）
        public const string EasyTierDefaultPeer = "tcp://p.gldhn.top:11010";

        public static bool EasyTierEnabled
        {
            get { return ReadText("easytier.txt").IndexOf("enabled=1", StringComparison.OrdinalIgnoreCase) >= 0; }
        }

        public static string EasyTierPeer
        {
            get
            {
                string p = ReadEasyTierField("peer");
                return p.Length > 0 ? p : EasyTierDefaultPeer;
            }
        }

        static string ReadEasyTierField(string key)
        {
            string t = ReadText("easytier.txt");
            foreach (string raw in t.Replace("\r", "").Split('\n'))
            {
                int eq = raw.IndexOf('=');
                if (eq > 0 && string.Equals(raw.Substring(0, eq).Trim(), key, StringComparison.OrdinalIgnoreCase))
                    return raw.Substring(eq + 1).Trim();
            }
            return "";
        }

        public static bool SaveEasyTier(bool enabled, string peer, out string err)
        {
            err = null;
            peer = (peer ?? "").Trim();
            if (peer.Length == 0) peer = EasyTierDefaultPeer;
            if (enabled)
            {
                string[] parts = peer.Split(new char[] { ',', ';', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                int valid = 0;
                for (int i = 0; i < parts.Length; i++)
                {
                    string p = parts[i].Trim();
                    int idx = p.IndexOf("://", StringComparison.Ordinal);
                    if (idx <= 0) continue;
                    string scheme = p.Substring(0, idx).ToLowerInvariant();
                    if (scheme != "tcp" && scheme != "udp" && scheme != "ws" && scheme != "wss" && scheme != "quic" && scheme != "wg") continue;
                    if (p.IndexOf(' ', idx) < 0) valid++;
                }
                if (valid == 0)
                {
                    err = "EasyTier 公共节点格式应类似 tcp://p.gldhn.top:11010（多个可用逗号分隔）";
                    return false;
                }
            }
            return WriteText("easytier.txt", "enabled=" + (enabled ? "1" : "0") + "\npeer=" + peer + "\n");
        }

        // ---------------- 最近使用的预设 ----------------
        public static string LastPreset
        {
            get { return ReadText("last_preset.txt").Trim(); }
            set
            {
                try
                {
                    if (string.IsNullOrEmpty(value)) { string f = PathOf("last_preset.txt"); if (File.Exists(f)) File.Delete(f); }
                    else WriteText("last_preset.txt", value);
                }
                catch { }
            }
        }

        // ---------------- 预设顺序 ----------------
        public static string[] LoadPresetOrder()
        {
            string t = ReadText("preset_order.txt");
            if (t.Length == 0) return new string[0];
            string[] lines = t.Replace("\r", "").Split('\n');
            System.Collections.Generic.List<string> r = new System.Collections.Generic.List<string>();
            foreach (string l in lines) { string s = l.Trim(); if (s.Length > 0) r.Add(s); }
            return r.ToArray();
        }

        public static void SavePresetOrder(string[] names)
        {
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < names.Length; i++) sb.AppendLine(names[i]);
            WriteText("preset_order.txt", sb.ToString());
        }

        // ---------------- 本机联机 ID（白名单用） ----------------
        public static string PeerId
        {
            get
            {
                string id = ReadText("peer_id.txt").Trim();
                if (id.Length >= 4) return id;
                id = "PL" + Util.RandHex(4).ToUpperInvariant();
                WriteText("peer_id.txt", id);
                return id;
            }
        }

        // ---------------- 房主白名单 ----------------
        public static string Whitelist
        {
            get { return ReadText("whitelist.txt").Trim(); }
            set
            {
                try
                {
                    if (string.IsNullOrEmpty(value)) { string f = PathOf("whitelist.txt"); if (File.Exists(f)) File.Delete(f); }
                    else WriteText("whitelist.txt", value.Trim());
                }
                catch { }
            }
        }

        // ---------------- 常用房间列表（每行 CODE|备注） ----------------
        public static System.Collections.Generic.List<string> LoadSavedRooms()
        {
            System.Collections.Generic.List<string> r = new System.Collections.Generic.List<string>();
            string t = ReadText("rooms.txt");
            if (t.Length == 0) return r;
            foreach (string raw in t.Replace("\r", "").Split('\n'))
            {
                string l = raw.Trim();
                if (l.Length > 0) r.Add(l);
            }
            return r;
        }

        public static void SaveSavedRooms(System.Collections.Generic.List<string> rooms)
        {
            StringBuilder sb = new StringBuilder();
            if (rooms != null) foreach (string l in rooms) if (!string.IsNullOrEmpty(l)) sb.AppendLine(l);
            WriteText("rooms.txt", sb.ToString());
        }

        public static string SavedRoomCode(string line)
        {
            if (string.IsNullOrEmpty(line)) return "";
            int bar = line.IndexOf('|');
            return (bar >= 0 ? line.Substring(0, bar) : line).Trim().ToUpperInvariant();
        }

        public static string SavedRoomNote(string line)
        {
            if (string.IsNullOrEmpty(line)) return "";
            int bar = line.IndexOf('|');
            return bar >= 0 && bar + 1 < line.Length ? line.Substring(bar + 1).Trim() : "";
        }

        // ---------------- 应用更新清单地址 ----------------
        public static string UpdateUrl
        {
            get { return ReadText("update_url.txt").Trim(); }
            set
            {
                try
                {
                    if (string.IsNullOrEmpty(value)) { string f = PathOf("update_url.txt"); if (File.Exists(f)) File.Delete(f); }
                    else WriteText("update_url.txt", value.Trim());
                }
                catch { }
            }
        }

        // ---------------- 配置导入 / 导出 ----------------
        // 导出内容为简单分节文本：每节 [名字] 后跟原文（base64 避免换行/分隔符问题）
        public static string ExportConfig()
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("# PlayLink 配置导出 v" + AppInfo.Version);
            AppendSection(sb, "eos_config", ReadText("eos_config.txt"));
            AppendSection(sb, "presets_url", ReadText("presets_url.txt"));
            AppendSection(sb, "presets_cloud", ReadText("presets_cloud.txt"));
            AppendSection(sb, "broker", ReadText("broker.txt"));
            AppendSection(sb, "openp2p", ReadText("openp2p.txt"));
            AppendSection(sb, "easytier", ReadText("easytier.txt"));
            AppendSection(sb, "preset_order", ReadText("preset_order.txt"));
            AppendSection(sb, "last_preset", ReadText("last_preset.txt"));
            AppendSection(sb, "whitelist", ReadText("whitelist.txt"));
            AppendSection(sb, "rooms", ReadText("rooms.txt"));
            AppendSection(sb, "update_url", ReadText("update_url.txt"));
            return sb.ToString();
        }

        static void AppendSection(StringBuilder sb, string name, string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            sb.AppendLine("[" + name + "]");
            sb.AppendLine(Convert.ToBase64String(Encoding.UTF8.GetBytes(text)));
        }

        public static int ImportConfig(string text, out string err)
        {
            err = null;
            if (string.IsNullOrEmpty(text) || text.IndexOf("[", StringComparison.Ordinal) < 0) { err = "不是有效的 PlayLink 配置文件"; return 0; }
            int count = 0;
            string[] lines = text.Replace("\r", "").Split('\n');
            string cur = null;
            StringBuilder buf = new StringBuilder();
            for (int i = 0; i <= lines.Length; i++)
            {
                string line = i < lines.Length ? lines[i].Trim() : "";
                if (i == lines.Length || (line.StartsWith("[") && line.EndsWith("]")))
                {
                    if (cur != null && buf.Length > 0)
                    {
                        try
                        {
                            string decoded = Encoding.UTF8.GetString(Convert.FromBase64String(buf.ToString()));
                            if (cur == "eos_config" || cur == "presets_url" || cur == "presets_cloud" || cur == "broker" || cur == "openp2p" || cur == "easytier" || cur == "preset_order" || cur == "last_preset"
                                || cur == "whitelist" || cur == "rooms" || cur == "update_url")
                            {
                                if (WriteText(cur + ".txt", decoded)) count++;
                            }
                        }
                        catch { }
                    }
                    cur = null; buf.Length = 0;
                    if (i < lines.Length && line.StartsWith("[") && line.EndsWith("]")) cur = line.Substring(1, line.Length - 2).Trim().ToLowerInvariant();
                }
                else if (cur != null && line.Length > 0) buf.Append(line);
            }
            if (count == 0) err = "文件中没有可导入的配置项";
            return count;
        }
    }
}