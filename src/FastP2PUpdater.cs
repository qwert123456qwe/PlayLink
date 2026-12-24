using System;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace PlayLink
{
    public class FastP2PUpdateInfo
    {
        public string Version = "";
        public string Url = "";
        public string Sha256 = "";
        public bool HasUpdate;
    }

    /// <summary>
    /// FastP2P 实验核心独立更新：读取 OPL 公开更新清单（fpversion / fpurl / fpsha256），
    /// 下载 zip、解压 fastp2p.exe、校验 SHA-256 后保存到 %APPDATA%\PlayLink\fastp2p\，
    /// 下次启动加速时优先使用比内置版本更新的核心，不需要更新 PlayLink 本体。
    /// </summary>
    public static class FastP2PUpdater
    {
        public const string DefaultManifestUrl = "https://file.gldhn.top/file/json/update.json";

        public static string ResolveManifestUrl()
        {
            try
            {
                string env = Environment.GetEnvironmentVariable("PLAYLINK_FASTP2P_UPDATE_URL");
                if (!string.IsNullOrEmpty(env)) return env.Trim();
            }
            catch { }
            return DefaultManifestUrl;
        }

        public static string CoreDir
        {
            get { return Path.Combine(Settings.Dir, "fastp2p"); }
        }

        static bool IsValidExe(string path)
        {
            try
            {
                if (!File.Exists(path)) return false;
                FileInfo fi = new FileInfo(path);
                if (fi.Length < 5000000) return false;
                using (FileStream fs = File.OpenRead(path))
                {
                    int a = fs.ReadByte(), b = fs.ReadByte();
                    return a == 'M' && b == 'Z';
                }
            }
            catch { return false; }
        }

        static string NormalizeVersion(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = s.Trim().TrimStart('v', 'V');
            Version v;
            if (!Version.TryParse(s, out v)) return "";
            return v.ToString();
        }

        /// <summary>当前实际生效的 FastP2P 版本：已下载的更高版本优先，否则为内置基准版本。</summary>
        public static string GetActiveVersion(string embeddedVersion)
        {
            string best = NormalizeVersion(embeddedVersion);
            if (best.Length == 0) best = embeddedVersion;
            Version bestV;
            if (!Version.TryParse(best, out bestV)) return embeddedVersion;
            try
            {
                if (!Directory.Exists(CoreDir)) return bestV.ToString();
                foreach (string file in Directory.GetFiles(CoreDir, "fastp2p-*.exe"))
                {
                    string name = Path.GetFileName(file);
                    if (name.Length <= 12 || !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
                    string verText = name.Substring(8, name.Length - 12);
                    Version v;
                    if (!Version.TryParse(verText, out v)) continue;
                    if (v <= bestV) continue;
                    if (!IsValidExe(file)) continue;
                    bestV = v;
                }
            }
            catch { }
            return bestV.ToString();
        }

        /// <summary>解析 OPL 公开更新清单，检查 FastP2P 核心是否有新版本。</summary>
        public static FastP2PUpdateInfo Check(string currentVersion, out string err)
        {
            err = null;
            try
            {
                string body = Updater.Fetch(ResolveManifestUrl(), 10000);
                FastP2PUpdateInfo info = new FastP2PUpdateInfo();
                string rawVer = Updater.Field(body, "fpversion");
                info.Version = NormalizeVersion(rawVer);
                info.Url = Updater.Field(body, "fpurl");
                info.Sha256 = Updater.Field(body, "fpsha256").Trim();
                if (info.Version.Length == 0) { err = "FastP2P 更新清单缺少 fpversion 字段"; return null; }
                Version cur, next;
                if (!Version.TryParse(NormalizeVersion(currentVersion), out cur)) cur = new Version(0, 0);
                if (!Version.TryParse(info.Version, out next)) { err = "FastP2P 版本号无效: " + rawVer; return null; }
                info.HasUpdate = next > cur;
                if (info.HasUpdate)
                {
                    if (info.Url.Length == 0) { err = "FastP2P 更新清单缺少 fpurl 字段"; return null; }
                    if (!info.Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
                        !info.Url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                    { err = "FastP2P 下载地址无效"; return null; }
                    if (!Regex.IsMatch(info.Sha256, "^[0-9a-fA-F]{64}$"))
                    { err = "FastP2P 更新清单缺少有效的 fpsha256 校验值"; return null; }
                }
                return info;
            }
            catch (Exception ex) { err = ex.Message; return null; }
        }

        static void DownloadFile(string url, string dst)
        {
            ServicePointManager.SecurityProtocol = (SecurityProtocolType)12288 | (SecurityProtocolType)3072 | (SecurityProtocolType)768;
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "GET";
            req.Timeout = 30000;
            req.ReadWriteTimeout = 30000;
            req.Proxy = null;
            req.UserAgent = "PlayLink/" + AppInfo.Version;
            req.CachePolicy = new System.Net.Cache.RequestCachePolicy(System.Net.Cache.RequestCacheLevel.NoCacheNoStore);
            using (WebResponse resp = req.GetResponse())
            using (Stream rs = resp.GetResponseStream())
            using (FileStream fs = new FileStream(dst, FileMode.Create, FileAccess.Write))
            {
                byte[] buf = new byte[65536];
                int n;
                while ((n = rs.Read(buf, 0, buf.Length)) > 0) fs.Write(buf, 0, n);
            }
        }

        /// <summary>下载 FastP2P 更新包，解压并校验 SHA-256，安装为 fastp2p-版本号.exe；返回是否成功。</summary>
        public static bool Install(FastP2PUpdateInfo info, out string installedPath, out string err, Action<string> log)
        {
            installedPath = null; err = null;
            string zipPath = null, tmpExe = null;
            try
            {
                if (info == null) { err = "缺少更新信息"; return false; }
                string ver = NormalizeVersion(info.Version);
                if (ver.Length == 0) { err = "FastP2P 版本号无效"; return false; }
                if (string.IsNullOrEmpty(info.Url)) { err = "缺少下载地址"; return false; }
                if (!Regex.IsMatch(info.Sha256 ?? "", "^[0-9a-fA-F]{64}$")) { err = "缺少有效的 SHA-256 校验值"; return false; }
                zipPath = Path.Combine(PlayPaths.Temp, "PlayLink_fastp2p_" + ver + ".zip");
                tmpExe = Path.Combine(PlayPaths.Temp, "PlayLink_fastp2p_" + ver + "_" + Guid.NewGuid().ToString("N") + ".exe");
                try { if (File.Exists(zipPath)) File.Delete(zipPath); } catch { }
                if (log != null) log("[FastP2P] 开始下载核心 v" + ver + "：" + info.Url);
                DownloadFile(info.Url, zipPath);
                long zlen = new FileInfo(zipPath).Length;
                if (zlen < 1024 * 100) { err = "下载的 FastP2P 更新包过小"; return false; }
                using (ZipArchive za = ZipFile.OpenRead(zipPath))
                {
                    ZipArchiveEntry target = null;
                    foreach (ZipArchiveEntry e in za.Entries)
                    {
                        if (e.FullName.EndsWith("fastp2p.exe", StringComparison.OrdinalIgnoreCase))
                        { target = e; break; }
                    }
                    if (target == null) { err = "FastP2P 更新包内未找到 fastp2p.exe"; return false; }
                    target.ExtractToFile(tmpExe, true);
                }
                if (!IsValidExe(tmpExe)) { err = "解压出的 fastp2p.exe 无效或体积异常"; return false; }
                string got = Updater.Sha256File(tmpExe);
                if (!string.Equals(got, info.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
                { err = "FastP2P 核心校验失败（SHA-256 不匹配）"; return false; }
                Directory.CreateDirectory(CoreDir);
                string dst = Path.Combine(CoreDir, "fastp2p-" + ver + ".exe");
                try
                {
                    if (File.Exists(dst)) File.Delete(dst);
                    File.Move(tmpExe, dst);
                }
                catch
                {
                    // 目标文件可能正被占用；先把本次校验通过的文件放进会话目录也可，但为保持简单直接报错
                    throw;
                }
                tmpExe = null;
                installedPath = dst;
                if (log != null) log("[FastP2P] 核心 v" + ver + " 下载完成，SHA-256 校验通过，已安装到: " + dst);
                return true;
            }
            catch (Exception ex)
            {
                err = "更新 FastP2P 核心失败: " + ex.Message;
                return false;
            }
            finally
            {
                try { if (zipPath != null && File.Exists(zipPath)) File.Delete(zipPath); } catch { }
                try { if (tmpExe != null && File.Exists(tmpExe)) File.Delete(tmpExe); } catch { }
            }
        }
    }
}