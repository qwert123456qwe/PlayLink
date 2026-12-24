using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace PlayLink
{
    public class UpdateInfo
    {
        public string Version = "";
        public string Url = "";
        public string Sha256 = "";
        public string Notes = "";
        public bool HasUpdate;
    }

    /// <summary>应用内更新：从清单地址读取最新版本信息（支持 key=value 文本或简单 JSON），下载校验 SHA-256 后自动替换并重启。</summary>
    public static class Updater
    {
        /// <summary>默认更新清单地址（托管在 GitHub 仓库 main 分支）。</summary>
        public const string DefaultUrl = "https://raw.githubusercontent.com/qwert123456qwe/PlayLink/main/update.txt";
        public const string FallbackUrl = "https://cdn.jsdelivr.net/gh/qwert123456qwe/PlayLink@main/update.txt";

        public static string ResolveUrl()
        {
            try
            {
                string env = Environment.GetEnvironmentVariable("PLAYLINK_UPDATE_URL");
                if (!string.IsNullOrEmpty(env)) return env.Trim();
            }
            catch { }
            try
            {
                string u = Settings.UpdateUrl;
                if (!string.IsNullOrEmpty(u)) return u;
            }
            catch { }
            return DefaultUrl;
        }

        internal static string Fetch(string url, int timeoutMs)
        {
            ServicePointManager.SecurityProtocol = (SecurityProtocolType)12288 | (SecurityProtocolType)3072 | (SecurityProtocolType)768;
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "GET";
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = timeoutMs;
            req.Proxy = null;
            req.UserAgent = "PlayLink/" + AppInfo.Version;
            req.CachePolicy = new System.Net.Cache.RequestCachePolicy(System.Net.Cache.RequestCacheLevel.NoCacheNoStore);
            using (WebResponse resp = req.GetResponse())
            using (Stream s = resp.GetResponseStream())
            using (StreamReader r = new StreamReader(s, Encoding.UTF8))
                return r.ReadToEnd();
        }

        internal static string Field(string text, string key)
        {
            // key=value 行格式
            foreach (string raw in text.Replace("\r", "").Split('\n'))
            {
                string line = raw.Trim();
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                if (string.Equals(line.Substring(0, eq).Trim(), key, StringComparison.OrdinalIgnoreCase))
                    return line.Substring(eq + 1).Trim();
            }
            // 简单 JSON 字段
            Match m = Regex.Match(text, "\"" + Regex.Escape(key) + "\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"", RegexOptions.IgnoreCase);
            if (m.Success) return Regex.Unescape(m.Groups[1].Value).Trim();
            return "";
        }

        static bool TryVersion(string s, out Version v)
        {
            v = null;
            if (string.IsNullOrEmpty(s)) return false;
            s = s.Trim().TrimStart('v', 'V');
            return Version.TryParse(s, out v);
        }

        public static UpdateInfo Check(string url, out string err)
        {
            err = null;
            try
            {
                string body = null;
                try { body = Fetch(url, 10000); }
                catch
                {
                    // 默认 GitHub raw 在部分网络下访问较慢，失败时自动尝试 jsDelivr 镜像
                    if (string.Equals(url, DefaultUrl, StringComparison.OrdinalIgnoreCase)) body = Fetch(FallbackUrl, 10000);
                    else throw;
                }
                UpdateInfo info = new UpdateInfo();
                info.Version = Field(body, "version").TrimStart('v', 'V');
                info.Url = Field(body, "url");
                info.Sha256 = Field(body, "sha256");
                info.Notes = Field(body, "notes").Replace("\\n", "\n");
                if (info.Version.Length == 0) { err = "更新清单缺少 version 字段"; return null; }
                Version cur, next;
                if (!TryVersion(AppInfo.Version, out cur)) cur = new Version(0, 0);
                if (!TryVersion(info.Version, out next)) { err = "更新清单的版本号无效: " + info.Version; return null; }
                info.HasUpdate = next > cur;
                if (info.HasUpdate && info.Url.Length == 0) { err = "更新清单缺少 url 字段"; return null; }
                return info;
            }
            catch (Exception ex) { err = ex.Message; return null; }
        }

        internal static string Sha256File(string path)
        {
            using (SHA256 sha = SHA256.Create())
            using (FileStream fs = File.OpenRead(path))
            {
                byte[] h = sha.ComputeHash(fs);
                StringBuilder sb = new StringBuilder();
                for (int i = 0; i < h.Length; i++) sb.Append(h[i].ToString("x2"));
                return sb.ToString();
            }
        }

        public static bool Download(UpdateInfo info, out string localPath, out string err)
        {
            localPath = null; err = null;
            try
            {
                string dst = Path.Combine(PlayPaths.Temp, "PlayLink_update_" + info.Version + ".exe");
                if (File.Exists(dst)) File.Delete(dst);
                ServicePointManager.SecurityProtocol = (SecurityProtocolType)12288 | (SecurityProtocolType)3072 | (SecurityProtocolType)768;
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(info.Url);
                req.Method = "GET";
                req.Timeout = 60000;
                req.ReadWriteTimeout = 60000;
                req.Proxy = null;
                req.UserAgent = "PlayLink/" + AppInfo.Version;
                using (WebResponse resp = req.GetResponse())
                using (Stream rs = resp.GetResponseStream())
                using (FileStream fs = new FileStream(dst, FileMode.Create, FileAccess.Write))
                {
                    byte[] buf = new byte[65536];
                    int n;
                    while ((n = rs.Read(buf, 0, buf.Length)) > 0) fs.Write(buf, 0, n);
                }
                FileInfo fi = new FileInfo(dst);
                if (fi.Length < 1024 * 1024) { err = "下载的更新文件过小，可能不是有效的 PlayLink.exe"; try { File.Delete(dst); } catch { } return false; }
                byte[] head = new byte[2];
                using (FileStream fs = File.OpenRead(dst)) fs.Read(head, 0, 2);
                if (head[0] != 'M' || head[1] != 'Z') { err = "下载的文件不是有效的 Windows 可执行文件"; try { File.Delete(dst); } catch { } return false; }
                if (!string.IsNullOrEmpty(info.Sha256))
                {
                    string got = Sha256File(dst);
                    if (!string.Equals(got, info.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        err = "更新文件校验失败（SHA-256 不匹配）";
                        try { File.Delete(dst); } catch { }
                        return false;
                    }
                }
                localPath = dst;
                return true;
            }
            catch (Exception ex) { err = ex.Message; return false; }
        }

        /// <summary>写一个延迟替换脚本并退出当前进程：等本进程退出后覆盖旧 exe 并重新启动。</summary>
        public static bool LaunchReplace(string downloadedExe, out string err)
        {
            err = null;
            try
            {
                string curExe = Process.GetCurrentProcess().MainModule.FileName;
                string bat = Path.Combine(PlayPaths.Temp, "playlink_apply_update.bat");
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("@echo off");
                sb.AppendLine("chcp 65001 >nul");
                sb.AppendLine("ping -n 3 127.0.0.1 >nul");
                sb.AppendLine("taskkill /f /im \"" + Path.GetFileName(curExe) + "\" >nul 2>nul");
                sb.AppendLine("move /y \"" + downloadedExe + "\" \"" + curExe + "\" >nul");
                sb.AppendLine("start \"\" \"" + curExe + "\"");
                sb.AppendLine("del \"%~f0\" >nul 2>nul");
                File.WriteAllText(bat, sb.ToString(), Encoding.UTF8);
                ProcessStartInfo psi = new ProcessStartInfo("cmd.exe", "/c \"" + bat + "\"");
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.WindowStyle = ProcessWindowStyle.Hidden;
                Process.Start(psi);
                return true;
            }
            catch (Exception ex) { err = ex.Message; return false; }
        }
    }
}