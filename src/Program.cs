using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;

[assembly: AssemblyTitle("PlayLink 联机工具")]
[assembly: AssemblyProduct("PlayLink")]
[assembly: AssemblyDescription("异地局域网联机工具（P2P 直连 / 服务器中继 / Epic 网络）")]
[assembly: AssemblyVersion("1.8.0.0")]
[assembly: AssemblyFileVersion("1.8.0.0")]
[assembly: AssemblyInformationalVersion("1.8.0")]

namespace PlayLink
{
    static class Program
    {
        [DllImport("kernel32.dll")]
        static extern bool AttachConsole(int pid);

        /// <summary>由 --eos-login 启动时，窗口显示后自动用已保存的 Epic 配置登录（配置变更后重启进程用）。</summary>
        public static bool AutoEosLogin;

        static bool HasArg(string[] args, string name)
        {
            for (int i = 0; i < args.Length; i++) if (args[i] == name) return true;
            return false;
        }

        [STAThread]
        static int Main(string[] args)
        {
            if (HasArg(args, "--version") || HasArg(args, "-v"))
            {
                try { AttachConsole(-1); } catch { }
                Console.WriteLine(AppInfo.Name + " " + AppInfo.Version);
                return 0;
            }
            if (HasArg(args, "--update-presets"))
            {
                try { AttachConsole(-1); } catch { }
                return Cli.RunUpdatePresets(args);
            }
            if (HasArg(args, "--diagnose"))
            {
                try { AttachConsole(-1); } catch { }
                return Cli.RunDiagnose(args);
            }
            if (HasArg(args, "--cli") || HasArg(args, "--help") || HasArg(args, "-h"))
            {
                try { AttachConsole(-1); } catch { }
                if (HasArg(args, "--help") || HasArg(args, "-h"))
                {
                    Console.WriteLine(Cli.HelpText);
                    return 0;
                }
                return Cli.Run(args);
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            AppDomain.CurrentDomain.UnhandledException += delegate (object s, UnhandledExceptionEventArgs e)
            {
                try
                {
                    string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PlayLink");
                    if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                    File.AppendAllText(Path.Combine(dir, "crash.log"), DateTime.Now + " " + e.ExceptionObject + "\r\n");
                }
                catch { }
            };
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += delegate (object s, System.Threading.ThreadExceptionEventArgs e)
            {
                try
                {
                    string log = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "playlink_error.log");
                    File.AppendAllText(log, DateTime.Now + " " + e.Exception + "\r\n");
                }
                catch { }
                MessageBox.Show("程序遇到异常: " + e.Exception.Message, "PlayLink", MessageBoxButtons.OK, MessageBoxIcon.Error);
            };
            AutoEosLogin = HasArg(args, "--eos-login");
            WinTimer.Begin();
            try { Application.Run(new MainForm()); }
            finally { WinTimer.End(); }
            return 0;
        }
    }
}

