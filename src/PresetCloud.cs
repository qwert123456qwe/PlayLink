using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;

namespace PlayLink
{
    /// <summary>预设云端更新：从 HTTP(S) 地址下载文本格式预设列表（每行：名称|端口|提示|虚拟网卡0/1|进程名|窗口标题关键字），
    /// 校验后缓存到 %APPDATA%\PlayLink\presets_cloud.txt，启动时与内置预设合并（同名覆盖，新名称追加）。
    /// 更新地址保存在 %APPDATA%\PlayLink\presets_url.txt（也可由界面输入或 --update-presets 参数指定）。</summary>
    public static class PresetCloud
    {
        /// <summary>默认云端预设地址（GitHub 仓库中的 presets_cloud.txt）。</summary>
        public const string DefaultUrl = "https://raw.githubusercontent.com/qwert123456qwe/PlayLink/main/presets_cloud.txt";
        public const string FallbackUrl = "https://cdn.jsdelivr.net/gh/qwert123456qwe/PlayLink@main/presets_cloud.txt";
        public static string UrlFile { get { return Path.Combine(EosConfig.ConfigDir, "presets_url.txt"); } }
        public static string CacheFile { get { return Path.Combine(EosConfig.ConfigDir, "presets_cloud.txt"); } }

        public static string ResolveUrl(string given)
        {
            if (!string.IsNullOrEmpty(given)) return given.Trim();
            try
            {
                string env = Environment.GetEnvironmentVariable("PLAYLINK_PRESETS_URL");
                if (!string.IsNullOrEmpty(env)) return env.Trim();
                if (File.Exists(UrlFile))
                {
                    foreach (string ln in File.ReadAllLines(UrlFile, Encoding.UTF8))
                    {
                        string s = ln.Trim();
                        if (s.Length > 0 && !s.StartsWith("#")) return s;
                    }
                }
            }
            catch { }
            return DefaultUrl;
        }

        public static void SaveUrl(string url)
        {
            try
            {
                if (!Directory.Exists(EosConfig.ConfigDir)) Directory.CreateDirectory(EosConfig.ConfigDir);
                File.WriteAllText(UrlFile, (url ?? "").Trim() + "\r\n", new UTF8Encoding(false));
            }
            catch { }
        }

        /// <summary>解析一行预设定义；格式不合法或端口校验失败返回 null。以 # 开头视为注释。</summary>
        public static Preset ParseLine(string line)
        {
            if (string.IsNullOrEmpty(line)) return null;
            string s = line.Trim();
            if (s.Length == 0 || s.StartsWith("#")) return null;
            if (s[0] == '\uFEFF') s = s.Substring(1).Trim();
            string[] p = s.Split('|');
            if (p.Length < 3) return null;
            string name = p[0].Trim();
            string ports = p[1].Trim();
            string tip = p[2].Trim();
            if (name.Length == 0 || ports.Length == 0) return null;
            string err;
            List<PortMap> ps = Util.ParsePorts(ports, out err);
            if (ps.Count == 0 || err != null) return null;
            bool vnic = p.Length > 3 && (p[3].Trim() == "1" || p[3].Trim().Equals("true", StringComparison.OrdinalIgnoreCase));
            string exes = p.Length > 4 ? p[4].Trim() : "";
            string title = p.Length > 5 ? p[5].Trim() : "";
            ports = Util.FormatPorts(ps);
            return new Preset(name, ports, tip, vnic, exes, title.Length > 0 ? title : null);
        }

        public static List<Preset> ParseText(string text)
        {
            List<Preset> list = new List<Preset>();
            if (string.IsNullOrEmpty(text)) return list;
            foreach (string ln in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
            {
                Preset p = ParseLine(ln);
                if (p != null) list.Add(p);
            }
            return list;
        }

        public static List<Preset> LoadCached()
        {
            try { if (File.Exists(CacheFile)) return ParseText(File.ReadAllText(CacheFile, Encoding.UTF8)); }
            catch { }
            return new List<Preset>();
        }

        public static string Download(string url, out string err)
        {
            err = null;
            try
            {
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                req.Proxy = null;
                req.Method = "GET";
                req.Timeout = 8000;
                req.ReadWriteTimeout = 8000;
                req.UserAgent = "PlayLink/" + AppInfo.Version;
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    return sr.ReadToEnd();
            }
            catch (Exception ex) { err = ex.Message; return null; }
        }

        /// <summary>从 URL 下载并更新本地缓存；成功返回新增/覆盖的预设数量（至少 1 条合法预设才算成功）。</summary>
        public static int Update(string url, out string err)
        {
            err = null;
            if (string.IsNullOrEmpty(url)) { err = "未配置预设更新地址"; return 0; }
            string origUrl = url;
            string text = Download(url, out err);
            if (text == null && string.Equals(url, DefaultUrl, StringComparison.OrdinalIgnoreCase))
            {
                text = Download(FallbackUrl, out err);
            }
            if (text == null) return 0;
            List<Preset> list = ParseText(text);
            if (list.Count == 0) { err = "下载内容中没有合法的预设行（格式：名称|端口|提示|虚拟网卡|进程名|窗口关键字）"; return 0; }
            try
            {
                if (!Directory.Exists(EosConfig.ConfigDir)) Directory.CreateDirectory(EosConfig.ConfigDir);
                File.WriteAllText(CacheFile, text, new UTF8Encoding(false));
                SaveUrl(origUrl); // 即使本次走了镜像，也保留原始地址（默认 GitHub），下次仍优先尝试 GitHub
            }
            catch (Exception ex) { err = "写入缓存失败: " + ex.Message; return 0; }
            return list.Count;
        }
    }
}