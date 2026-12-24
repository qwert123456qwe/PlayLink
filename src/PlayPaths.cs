using System;
using System.IO;

namespace PlayLink
{
    /// <summary>
    /// 统一数据目录：默认 D:\PlayLinkData，可用环境变量 PLAYLINK_DATA_DIR 指定其他绝对路径。
    /// 配置、缓存、日志、临时下载、诊断报告全部写在此目录，不再写入 %APPDATA%\PlayLink 或系统 Temp。
    /// 首次运行会把旧 %APPDATA%\PlayLink 中的内容复制到新目录（只补缺失，不删除源文件）。
    /// </summary>
    public static class PlayPaths
    {
        public const string DefaultRoot = @"D:\PlayLinkData";
        public const string EnvVar = "PLAYLINK_DATA_DIR";
        static bool ensured;
        static readonly object sync = new object();

        public static string Root
        {
            get
            {
                try
                {
                    string env = Environment.GetEnvironmentVariable(EnvVar);
                    if (!string.IsNullOrEmpty(env))
                    {
                        env = env.Trim();
                        if (Path.IsPathRooted(env)) return Path.GetFullPath(env).TrimEnd('\\');
                    }
                }
                catch { }
                return DefaultRoot;
            }
        }

        public static string Config { get { Ensure(); return Root; } }
        public static string Cache { get { Ensure(); return Path.Combine(Root, "cache"); } }
        public static string Temp { get { Ensure(); return Path.Combine(Root, "temp"); } }
        public static string Logs { get { Ensure(); return Path.Combine(Root, "logs"); } }
        public static string Diagnostics { get { Ensure(); return Path.Combine(Root, "diagnostics"); } }

        public static string PathOf(string name) { return Path.Combine(Config, name); }

        public static void Ensure()
        {
            if (ensured) return;
            lock (sync)
            {
                if (ensured) return;
                string root = Root;
                string[] dirs = new string[] {
                    root,
                    Path.Combine(root, "cache"),
                    Path.Combine(root, "temp"),
                    Path.Combine(root, "logs"),
                    Path.Combine(root, "diagnostics")
                };
                for (int i = 0; i < dirs.Length; i++)
                {
                    try { if (!Directory.Exists(dirs[i])) Directory.CreateDirectory(dirs[i]); } catch { }
                }
                MigrateLegacy(root);
                ensured = true;
            }
        }

        static void MigrateLegacy(string root)
        {
            try
            {
                string legacy = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PlayLink");
                if (string.IsNullOrEmpty(legacy) || !Directory.Exists(legacy)) return;
                if (string.Equals(Path.GetFullPath(legacy).TrimEnd('\\'), Path.GetFullPath(root).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return;
                CopyMissing(legacy, root);
            }
            catch { }
        }

        static void CopyMissing(string srcDir, string dstDir)
        {
            try
            {
                if (!Directory.Exists(dstDir)) Directory.CreateDirectory(dstDir);
                string[] files = Directory.GetFiles(srcDir);
                for (int i = 0; i < files.Length; i++)
                {
                    try
                    {
                        string dst = Path.Combine(dstDir, Path.GetFileName(files[i]));
                        if (!File.Exists(dst)) File.Copy(files[i], dst, false);
                    }
                    catch { }
                }
                string[] subs = Directory.GetDirectories(srcDir);
                for (int i = 0; i < subs.Length; i++)
                {
                    string name = Path.GetFileName(subs[i]);
                    if (string.Equals(name, "logs", StringComparison.OrdinalIgnoreCase)) continue;
                    CopyMissing(subs[i], Path.Combine(dstDir, name));
                }
            }
            catch { }
        }
    }
}
