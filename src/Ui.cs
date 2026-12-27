using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace PlayLink
{
    public class MainForm : Form
    {
        static readonly Color CBg = Color.FromArgb(7, 12, 24);
        static readonly Color CPanel = Color.FromArgb(16, 27, 50);
        static readonly Color CPanel2 = Color.FromArgb(10, 18, 36);
        static readonly Color CLine = Color.FromArgb(36, 55, 90);
        static readonly Color CText = Color.FromArgb(236, 243, 253);
        static readonly Color CMuted = Color.FromArgb(148, 166, 198);
        static readonly Color CAccent = Color.FromArgb(56, 189, 248);
        static readonly Color CAccent2 = Color.FromArgb(139, 124, 246);
        static readonly Color CGood = Color.FromArgb(52, 211, 153);
        static readonly Color CWarn = Color.FromArgb(251, 191, 36);
        static readonly Color CBad = Color.FromArgb(251, 113, 133);
        static readonly Color CLogBg = Color.FromArgb(5, 10, 20);
        static readonly Color CLogFg = Color.FromArgb(160, 180, 208);

        Icon appIcon;
        NotifyIcon trayIcon;
        ContextMenuStrip trayMenu;
        bool trayHintShown;
        volatile bool reallyExit;

        // 圆角容器
        Panel hostPorts, hostLog, hostJoinCode, hostJoinLog, hostJoinInfo, hostPreset, hostGuide, hostEosHelp, hostEosCfg;

        MqttBus bus;
        UdpHub hub;
        HostEngine host;
        GuestEngine guest;
        volatile bool netStarting;

        Label lblNet;
        Button[] tabBtns = new Button[6];
        Panel[] pages = new Panel[6];
        bool[] pageBuilt = new bool[6]; // 页面按需构建：启动时只建创建/加入两页，其余页首次点开时再建，缩短启动时间

        // 房主页
        ComboBox cmbPreset;
        TextBox txtPresetSearch;
        Panel searchHost;
        readonly List<int> cmbPresetMap = new List<int>();
        bool presetFilterBusy;
        Label lblPresetTip;
        TextBox txtPorts;
        Button btnCreate, btnStop, btnCopyCode, btnDetect;
        Label lblCode, lblHostStatus, lblDetect;
        CheckBox chkAutoDetect;
        Thread detectThread;
        volatile bool autoDetectEnabled = true;
        volatile bool detectForce = true;
        volatile bool detectLoopClosed;
        volatile bool portScanPending;   // 还没读到游戏实际监听端口时置位，检测线程每 3 秒补扫一次
        TextBox txtHostLog;
        TextBox txtPassword;
        TextBox txtWhitelist;
        Label lblWhitelistHint;
        ComboBox cmbGuests;
        Button btnKick;
        long lastHostUp, lastHostDown, lastGuestUp, lastGuestDown;
        int lastRateTick;
        bool rateInit;
        bool autoUpdateChecked;
        bool autoPresetSynced;
        // 高级设置页
        TextBox txtBroker, txtDiag;
        TextBox txtO2PToken, txtO2PNode, txtO2PHost;
        CheckBox chkOpenP2P;
        CheckBox chkEasyTier;
        TextBox txtEtPeer;
        Label lblEtStatus;
        ComboBox cmbO2PMode;
        Button btnBrokerSave, btnBrokerClear, btnDiagRun, btnDiagSave, btnBundle, btnCfgExport, btnCfgImport, btnCheckUpdate, btnO2PSave, btnFastUpdate;
        Label lblBrokerStatus, lblUpdateStatus, lblO2PStatus;
        readonly object updateLock = new object();
        // 预设页排序
        Button btnPresetTop, btnPresetUp, btnPresetDown;

        // Epic 网络页
        TextBox txtEosCfg;
        Button btnEosSave, btnEosCopy;
        Label lblEosStatus, lblEosDetail;

        // 加入页
        TextBox txtCode;
        TextBox txtPasswordJoin;
        ComboBox cmbSavedRooms;
        Button btnSaveRoom, btnDelRoom;
        Button btnJoin, btnDisconnect;
        Label lblJoinStatus;
        CheckBox chkLanShare, chkVnicJoin, chkVnicHost;
        TextBox txtJoinInfo, txtJoinLog;
        Button btnLanFound, btnLobby;
        LanRoomListener lanListener;
        readonly Dictionary<string, LobbyRoom> lobbyRooms = new Dictionary<string, LobbyRoom>();
        readonly object lobbyLock = new object();
        System.Windows.Forms.Timer qualityTimer;
        TextBox txtPresetTable;
        Button btnPresetUpdate;
        Label lblPresetCloud;
        volatile bool hostStarting, closingWindow;

        public MainForm()
        {
            Text = AppInfo.Title + " v" + AppInfo.Version + " - 异地局域网联机";
            ClientSize = new Size(980, 700);
            FormBorderStyle = FormBorderStyle.Sizable;
            MaximizeBox = true; MinimumSize = new Size(880, 580);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = CBg;
            ForeColor = CText;
            Font = new Font("Microsoft YaHei UI", 9.5f);
            try { appIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            try { Icon = appIcon; } catch { }
            DoubleBuffered = true;
            HandleCreated += delegate { Native.TryDarkTitleBar(Handle); };

            BuildUi();
            InitTray();
            // 最小化时隐藏到系统托盘，联机/房间在后台继续运行
            Resize += delegate
            {
                if (WindowState == FormWindowState.Minimized && Visible && !reallyExit) HideToTray();
            };
            // 启动时窗口若超出屏幕工作区（小屏 / 高缩放），自动缩到能完整显示的大小并居中
            Load += delegate
            {
                Rectangle wa = Screen.FromControl(this).WorkingArea;
                int w = Math.Min(Width, wa.Width - 16), h = Math.Min(Height, wa.Height - 16);
                if (w < MinimumSize.Width) w = Math.Min(MinimumSize.Width, wa.Width);
                if (h < MinimumSize.Height) h = Math.Min(MinimumSize.Height, wa.Height);
                if (w != Width || h != Height || !wa.Contains(Bounds))
                {
                    Size = new Size(w, h);
                    Location = new Point(wa.Left + Math.Max(0, (wa.Width - w) / 2), wa.Top + Math.Max(0, (wa.Height - h) / 2));
                }
            };
            EosRuntime.Instance.OnLog += delegate (string s) { AppendLog(txtHostLog, s); AppendLog(txtJoinLog, s); };
            EosRuntime.Instance.OnStateChanged += delegate { UiInvoke(RefreshEosUi); };
            FormClosing += OnFormClosing;
            Shown += delegate
            {
                AppendLog(txtHostLog, "欢迎使用 PlayLink v" + AppInfo.Version + "。先在「创建房间」选游戏并建房间，或到「加入房间」输入朋友的房间码。");
                AppendLog(txtHostLog, "已开启「自动检测运行中的游戏」：先打开你的联机游戏（进入主菜单/建好房间），这里会自动选好预设、读取游戏实际监听端口并校正端口、按需勾选虚拟网卡；也可随时点「检测游戏」。");
                AppendLog(txtJoinLog, "我的联机 ID：" + Settings.PeerId + "（房主开启白名单时把这个 ID 发给房主添加）");
                StartDetectLoop();
                // 启动即在后台预热 Epic 网络登录（已保存配置时），延后约 1 秒错开首屏绘制，避免启动瞬间抢占 CPU；点创建/加入时若还没预热完会自动接着等
                Thread eosWarm = new Thread(delegate ()
                {
                    for (int i = 0; i < 12 && !closingWindow; i++) Thread.Sleep(100);
                    if (closingWindow) return;
                    try { UiInvoke(AutoStartEosLogin); } catch { }
                });
                eosWarm.IsBackground = true;
                eosWarm.Start();
                // 局域网自动发现：监听同一网络下房主广播的房间
                try
                {
                    lanListener = new LanRoomListener();
                    lanListener.Changed += delegate { UiInvoke(RefreshLanFound); };
                }
                catch { }
                RefreshLanFound();
                // 连接质量面板：每秒刷新延迟 / 丢包率显示
                qualityTimer = new System.Windows.Forms.Timer();
                qualityTimer.Interval = 1000;
                qualityTimer.Tick += delegate { RefreshQuality(); RefreshLanFound(); };
                qualityTimer.Start();
                // 启动后在后台自动检查 GitHub 上的软件更新与云端预设（不阻塞界面）
                StartAutoUpdateCheck();
                StartAutoPresetSync();
                // 后台预热 NAT 类型检测，供智能选路和诊断面板使用
                NatDetect.StartBackground(delegate (string s) { AppendLog(txtHostLog, s); AppendLog(txtJoinLog, s); });
            };
        }

        // ---------------- 小工具 ----------------
        static Color Dark(Color c, double f) { return Color.FromArgb((int)(c.R * f), (int)(c.G * f), (int)(c.B * f)); }

        Label MkLabel(string text, float size, FontStyle style, Color color)
        {
            Label l = new Label();
            l.Text = text; l.Font = new Font("Microsoft YaHei UI", size, style);
            l.ForeColor = color; l.BackColor = Color.Transparent; l.AutoSize = true;
            return l;
        }

        Button MkBtn(string text, Color back, Color fore)
        {
            RoundButton b = new RoundButton();
            b.Text = text; b.BackColor = back; b.ForeColor = fore;
            b.Font = new Font("Microsoft YaHei UI", 10f, FontStyle.Bold);
            b.Cursor = Cursors.Hand;
            return b;
        }

        CheckBox MkCheck(string text)
        {
            RoundCheck c = new RoundCheck();
            c.Text = text; c.AccentColor = CAccent; c.ForeColor = CMuted;
            c.Font = new Font("Microsoft YaHei UI", 9.5f);
            return c;
        }

        TextBox MkLog()
        {
            TextBox t = new TextBox();
            t.Multiline = true; t.ReadOnly = true; t.BorderStyle = BorderStyle.None;
            t.ScrollBars = ScrollBars.None; // 由 RefreshScrollBar 按内容是否溢出动态显示/隐藏
            t.WordWrap = true; // 长日志自动换行完整显示，配合末尾自动滚动
            t.BackColor = CLogBg; t.ForeColor = CLogFg;
            t.Font = new Font("Consolas", 9.5f);
            HookScroll(t);
            return t;
        }

        Panel MkCard()
        {
            RoundPanel p = new RoundPanel();
            p.Radius = 12;
            p.BackColor = CPanel;
            p.BorderColor = CLine;
            return p;
        }

        // 给文本框套一个圆角边框容器（内部 TextBox 无边框，通过容器绘制圆角/聚焦高亮）
        Panel WrapInput(TextBox tb, Color bg, Color border, int padL, int padT, int padR, int padB, bool focusGlow, int radius)
        {
            RoundPanel host = new RoundPanel();
            host.Radius = radius;
            host.BackColor = bg; host.BorderColor = border;
            host.Location = tb.Location; host.Size = tb.Size;
            host.Padding = new Padding(padL, padT, padR, padB);
            host.Cursor = Cursors.IBeam;
            tb.BorderStyle = BorderStyle.None;
            tb.BackColor = bg;
            tb.Dock = DockStyle.Fill;
            host.Controls.Add(tb);
            host.Click += delegate { tb.Focus(); };
            if (focusGlow)
            {
                tb.Enter += delegate { host.BorderColor = CAccent; host.Invalidate(); };
                tb.Leave += delegate { host.BorderColor = border; host.Invalidate(); };
            }
            return host;
        }

        readonly Dictionary<TextBox, bool> scrollPending = new Dictionary<TextBox, bool>();

        // 延迟刷新滚动条：避免在窗口句柄创建/首次设置文本过程中修改 ScrollBars（会触发重建句柄导致异常）
        void QueueScrollRefresh(TextBox t)
        {
            if (t == null || t.IsDisposed || !t.IsHandleCreated) return;
            if (scrollPending.ContainsKey(t)) return;
            scrollPending[t] = true;
            try
            {
                t.BeginInvoke((Action)delegate
                {
                    scrollPending.Remove(t);
                    RefreshScrollBar(t);
                });
            }
            catch { scrollPending.Remove(t); }
        }

        void HookScroll(TextBox t)
        {
            t.HandleCreated += delegate { QueueScrollRefresh(t); };
            t.Resize += delegate { QueueScrollRefresh(t); };
            t.TextChanged += delegate { QueueScrollRefresh(t); };
        }

        // 内容完整显示时隐藏右侧滚动条，内容溢出时自动出现；不改变日志/文本内容
        void RefreshScrollBar(TextBox t)
        {
            if (t == null || t.IsDisposed || !t.IsHandleCreated) return;
            bool need;
            try
            {
                int lineH = t.Font.Height + 2;
                if (t.Lines.Length > 1)
                {
                    int i2 = t.GetFirstCharIndexFromLine(1);
                    if (i2 > 0)
                    {
                        int y0 = t.GetPositionFromCharIndex(0).Y;
                        int y1 = t.GetPositionFromCharIndex(i2).Y;
                        if (y1 > y0) lineH = y1 - y0;
                    }
                }
                int total = (int)Native.SendMessage(t.Handle, Native.EM_GETLINECOUNT, IntPtr.Zero, IntPtr.Zero);
                if (total < 1) total = 1;
                need = total * lineH > t.ClientSize.Height + 1;
            }
            catch { need = true; }
            ScrollBars want = need ? ScrollBars.Vertical : ScrollBars.None;
            if (t.ScrollBars != want)
            {
                try { t.ScrollBars = want; } catch { }
            }
        }

        void UiInvoke(Action a)
        {
            if (IsDisposed || !IsHandleCreated) return;
            try
            {
                if (InvokeRequired) BeginInvoke(a);
                else a();
            }
            catch { }
        }

        readonly object logLock = new object();
        readonly Queue<KeyValuePair<TextBox, string>> logQueue = new Queue<KeyValuePair<TextBox, string>>();
        bool logFlushPending;

        // 日志合并批量刷新：同一瞬间的多条日志合并成一次跨线程调用 + 一次 AppendText，减少界面线程开销
        void AppendLog(TextBox box, string s)
        {
            if (IsDisposed || !IsHandleCreated || box == null) return;
            string line = "[" + DateTime.Now.ToString("HH:mm:ss") + "] " + s + "\r\n";
            bool schedule = false;
            lock (logLock)
            {
                logQueue.Enqueue(new KeyValuePair<TextBox, string>(box, line));
                if (!logFlushPending) { logFlushPending = true; schedule = true; }
            }
            if (schedule) UiInvoke(FlushLogs);
        }

        void FlushLogs()
        {
            if (IsDisposed) return;
            StringBuilder hostSb = null, joinSb = null;
            lock (logLock)
            {
                logFlushPending = false;
                while (logQueue.Count > 0)
                {
                    KeyValuePair<TextBox, string> kv = logQueue.Dequeue();
                    if (kv.Key == txtHostLog) { if (hostSb == null) hostSb = new StringBuilder(); hostSb.Append(kv.Value); }
                    else if (kv.Key == txtJoinLog) { if (joinSb == null) joinSb = new StringBuilder(); joinSb.Append(kv.Value); }
                    else if (!kv.Key.IsDisposed) { try { kv.Key.AppendText(kv.Value); } catch { } }
                }
            }
            AppendBatch(txtHostLog, hostSb);
            AppendBatch(txtJoinLog, joinSb);
        }

        void AppendBatch(TextBox box, StringBuilder sb)
        {
            if (sb == null || box == null || box.IsDisposed) return;
            bool trim = false;
            try
            {
                if (box.TextLength + sb.Length > 280000) trim = true;
                if (trim)
                {
                    // 日志过长：只保留最近约 12 万字符（从换行处截断），避免整框清空丢失上下文和频繁重排卡顿
                    string all = box.Text + sb.ToString();
                    int cut = all.Length - 150000;
                    int nl = cut > 0 ? all.IndexOf('\n', cut) : -1;
                    box.Text = nl > 0 && nl + 1 < all.Length ? all.Substring(nl + 1) : all;
                }
                else box.AppendText(sb.ToString());
                RefreshScrollBar(box); // 内容超出才显示右侧滚动条
                box.SelectionStart = box.TextLength;
                box.SelectionLength = 0;
                box.ScrollToCaret(); // 自动滚动到最新一行
            }
            catch { }
        }

        void HostLog(string s) { AppendLog(txtHostLog, s); }
        void JoinLog(string s) { AppendLog(txtJoinLog, s); }

        void SetNetStatus(string text, Color color)
        {
            UiInvoke(delegate { lblNet.Text = text; lblNet.ForeColor = color; });
        }

        // ---------------- 系统托盘：后台运行 ----------------
        void InitTray()
        {
            trayMenu = new ContextMenuStrip();
            trayMenu.BackColor = CPanel; trayMenu.ForeColor = CText;
            trayMenu.Renderer = new ToolStripProfessionalRenderer(new TrayColors());
            trayMenu.ShowImageMargin = false; trayMenu.Font = new Font("Microsoft YaHei UI", 9.5f);
            ToolStripMenuItem miShow = new ToolStripMenuItem("打开 PlayLink 主界面");
            miShow.Font = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Bold);
            miShow.Click += delegate { RestoreFromTray(); };
            ToolStripMenuItem miHost = new ToolStripMenuItem("创建房间（房主）");
            miHost.Click += delegate { RestoreFromTray(); SwitchPage(0); };
            ToolStripMenuItem miJoin = new ToolStripMenuItem("加入房间（朋友）");
            miJoin.Click += delegate { RestoreFromTray(); SwitchPage(1); };
            ToolStripMenuItem miExit = new ToolStripMenuItem("退出 PlayLink（断开联机）");
            miExit.ForeColor = CBad;
            miExit.Click += delegate
            {
                reallyExit = true;
                Close();
            };
            trayMenu.Items.Add(miShow);
            trayMenu.Items.Add(miHost);
            trayMenu.Items.Add(miJoin);
            trayMenu.Items.Add(new ToolStripSeparator());
            trayMenu.Items.Add(miExit);

            trayIcon = new NotifyIcon();
            trayIcon.Icon = appIcon != null ? appIcon : SystemIcons.Application;
            trayIcon.Text = "PlayLink 联机工具";
            trayIcon.ContextMenuStrip = trayMenu;
            trayIcon.Visible = true;
            trayIcon.DoubleClick += delegate { RestoreFromTray(); };
        }

        void HideToTray()
        {
            if (reallyExit || closingWindow) return;
            try
            {
                ShowInTaskbar = false;
                Hide();
                if (!trayHintShown && trayIcon != null)
                {
                    trayHintShown = true;
                    try { trayIcon.ShowBalloonTip(2800, "PlayLink 正在后台运行", "房间和联机不会中断。点击右下角托盘图标恢复窗口，右键托盘图标可退出。", ToolTipIcon.Info); } catch { }
                }
            }
            catch { }
        }

        void RestoreFromTray()
        {
            try
            {
                if (InvokeRequired) { BeginInvoke((Action)RestoreFromTray); return; }
                ShowInTaskbar = true;
                if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
                if (!Visible) Show();
                WindowState = FormWindowState.Normal;
                Activate(); BringToFront();
            }
            catch { }
        }

        void OnFormClosing(object sender, FormClosingEventArgs e)
        {
            // 点窗口右上角 ×（普通关闭）时改为最小化到托盘后台运行；只有托盘菜单「退出」或系统关机才真正退出
            if (!reallyExit && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                HideToTray();
                return;
            }
            Cleanup();
        }

        void Cleanup()
        {
            closingWindow = true;
            detectLoopClosed = true;
            try { if (trayIcon != null) { trayIcon.Visible = false; trayIcon.Dispose(); trayIcon = null; } } catch { }
            try { if (trayMenu != null) { trayMenu.Dispose(); trayMenu = null; } } catch { }
            try { if (host != null) host.Stop(); } catch { }
            try { if (guest != null) guest.Stop(); } catch { }
            try { if (qualityTimer != null) { qualityTimer.Stop(); qualityTimer.Dispose(); } } catch { }
            try { if (lanListener != null) lanListener.Dispose(); } catch { }
            try { if (bus != null) bus.Close(); } catch { }
            try { if (hub != null) hub.Close(); } catch { }
            try { EosRuntime.Instance.Shutdown(); } catch { }
        }

        // ---------------- 界面搭建 ----------------
        void BuildUi()
        {
            // 顶栏（渐变背景 + 柔光 + 应用徽标）
            HeaderPanel header = new HeaderPanel();
            header.Dock = DockStyle.Top; header.Height = 74; header.BackColor = CBg;
            header.Accent = CAccent; header.Accent2 = CAccent2; header.Badge = "PL";
            Label title = MkLabel(AppInfo.Title, 17.5f, FontStyle.Bold, CText);
            title.Location = new Point(76, 11);
            PillLabel ver = new PillLabel();
            ver.Text = "v" + AppInfo.Version;
            ver.Font = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Bold);
            ver.ForeColor = CAccent;
            ver.PillBack = Color.FromArgb(36, 56, 189, 248);
            ver.PillBorder = Color.FromArgb(96, 56, 189, 248);
            ver.Size = new Size(54, 22);
            ver.Location = new Point(76 + title.PreferredWidth + 10, 24);
            Label sub = MkLabel("异地局域网联机 · TCP + UDP 多端口 · 房间码一键开黑 · 无需公网 IP / 端口映射", 9f, FontStyle.Regular, CMuted);
            sub.Location = new Point(78, 46);
            lblNet = new NetPill();
            lblNet.Text = "● 未连接服务器";
            lblNet.ForeColor = CMuted;
            lblNet.Size = new Size(340, 30);
            header.Controls.Add(title); header.Controls.Add(ver); header.Controls.Add(sub); header.Controls.Add(lblNet);
            // 窗口变窄时让网络状态胶囊贴着右上角，不被裁掉
            header.Resize += delegate { lblNet.Location = new Point(Math.Max(0, header.ClientSize.Width - lblNet.Width - 22), 22); };
            lblNet.Location = new Point(header.ClientSize.Width - lblNet.Width - 22, 22);

            // 页签（圆角胶囊按钮，选中项高亮渐变）
            Panel tabs = new Panel();
            tabs.Dock = DockStyle.Top; tabs.Height = 52; tabs.BackColor = CBg;
            tabs.Paint += delegate (object s, PaintEventArgs pe)
            {
                using (Pen sep = new Pen(Color.FromArgb(60, 60, 90, 150), 1f))
                    pe.Graphics.DrawLine(sep, 18, tabs.Height - 2, tabs.Width - 18, tabs.Height - 2);
            };
            string[] names = new string[] { "创建房间（房主）", "加入房间（朋友）", "游戏端口预设", "Epic 网络", "高级设置", "使用说明" };
            for (int i = 0; i < 6; i++)
            {
                RoundButton b = (RoundButton)MkBtn(names[i], CPanel, CMuted);
                b.Radius = 11;
                b.Size = new Size(150, 36);
                b.Location = new Point(18 + i * 156, 8);
                b.Font = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Bold);
                int idx = i;
                b.Click += delegate { SwitchPage(idx); };
                tabs.Controls.Add(b);
                tabBtns[i] = b;
            }

            // 内容区（统一渐变柔光背景）
            Panel content = new Panel();
            content.Dock = DockStyle.Fill; content.BackColor = CBg;
            for (int i = 0; i < 6; i++)
            {
                GlassPage p = new GlassPage();
                p.Dock = DockStyle.Fill; p.Visible = (i == 0);
                content.Controls.Add(p);
                pages[i] = p;
            }
            BuildHostPage(pages[0]);
            BuildJoinPage(pages[1]);
            pageBuilt[0] = true; pageBuilt[1] = true;

            Controls.Add(content);
            Controls.Add(tabs);
            Controls.Add(header);
            SwitchPage(0);
        }

        void EnsurePageBuilt(int idx)
        {
            if (idx < 0 || idx >= pages.Length || pageBuilt[idx]) return;
            pageBuilt[idx] = true;
            Panel p = pages[idx];
            p.SuspendLayout();
            try
            {
                if (idx == 2) BuildPresetPage(p);
                else if (idx == 3) BuildEosPage(p);
                else if (idx == 4) BuildAdvancedPage(p);
                else if (idx == 5) BuildGuidePage(p);
            }
            finally { p.ResumeLayout(false); }
        }

        void SwitchPage(int idx)
        {
            if (idx < 0 || idx >= pages.Length) return;
            EnsurePageBuilt(idx);
            for (int i = 0; i < 6; i++)
            {
                pages[i].Visible = (i == idx);
                tabBtns[i].BackColor = (i == idx) ? CAccent : CPanel;
                tabBtns[i].ForeColor = (i == idx) ? Color.FromArgb(6, 14, 28) : CMuted;
            }
        }

        void BuildHostPage(Panel p)
        {
            Label l1 = MkLabel("搜索游戏", 9f, FontStyle.Regular, CMuted);
            l1.Location = new Point(20, 12);
            txtPresetSearch = new TextBox();
            txtPresetSearch.Location = new Point(86, 8); txtPresetSearch.Size = new Size(180, 23);
            txtPresetSearch.ForeColor = CText; txtPresetSearch.BackColor = CPanel2;
            txtPresetSearch.Font = new Font("Microsoft YaHei UI", 9f);
            searchHost = WrapInput(txtPresetSearch, CPanel2, CLine, 8, 3, 6, 3, true, 8);
            txtPresetSearch.TextChanged += delegate { ApplyPresetFilter(null); };
            cmbPreset = new DarkCombo();
            cmbPreset.DropDownStyle = ComboBoxStyle.DropDownList;
            cmbPreset.Location = new Point(20, 32); cmbPreset.Size = new Size(246, 30); cmbPreset.DropDownWidth = 460;
            cmbPreset.Font = new Font("Microsoft YaHei UI", 10f);
            cmbPreset.BackColor = CPanel2; cmbPreset.ForeColor = CText;
            cmbPreset.ItemHeight = 24;
            cmbPreset.DrawItem += delegate (object s, DrawItemEventArgs e)
            {
                if (e.Index < 0) return;
                bool edit = (e.State & DrawItemState.ComboBoxEdit) == DrawItemState.ComboBoxEdit;
                bool sel = !edit && (e.State & DrawItemState.Selected) == DrawItemState.Selected;
                Color bg = sel ? CAccent : CPanel2;
                using (SolidBrush b = new SolidBrush(bg)) e.Graphics.FillRectangle(b, e.Bounds);
                Color fg = sel ? Color.FromArgb(6, 14, 28) : CText;
                Rectangle tr = new Rectangle(e.Bounds.X + 8, e.Bounds.Y, e.Bounds.Width - 10, e.Bounds.Height);
                TextRenderer.DrawText(e.Graphics, cmbPreset.Items[e.Index].ToString(), cmbPreset.Font, tr, fg,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
            };
            foreach (Preset ps in Presets.All)
            {
                cmbPresetMap.Add(cmbPreset.Items.Count);
                cmbPreset.Items.Add(PresetAliases.DisplayName(ps.Name));
            }
            int initSel = 1; // 默认 Minecraft Java
            string lastPreset = Settings.LastPreset;
            if (!string.IsNullOrEmpty(lastPreset))
            {
                for (int i = 0; i < Presets.All.Count; i++)
                    if (string.Equals(Presets.All[i].Name, lastPreset, StringComparison.OrdinalIgnoreCase)) { initSel = i; break; }
            }
            if (initSel >= cmbPreset.Items.Count) initSel = 0;
            cmbPreset.SelectedIndex = initSel;
            cmbPreset.SelectedIndexChanged += delegate { OnPresetChanged(); };

            btnDetect = MkBtn("检测游戏", Dark(CAccent, 0.25), CAccent);
            btnDetect.Location = new Point(272, 31); btnDetect.Size = new Size(88, 28);
            btnDetect.Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);
            btnDetect.Click += delegate { DetectNow(); };

            Label l2 = MkLabel("端口配置（可手动修改）", 9f, FontStyle.Regular, CMuted);
            l2.Location = new Point(366, 10);
            txtPorts = new TextBox();
            txtPorts.Location = new Point(366, 32); txtPorts.Size = new Size(514, 30);
            txtPorts.ForeColor = CText;
            txtPorts.Font = new Font("Consolas", 11f);
            hostPorts = WrapInput(txtPorts, CPanel2, CLine, 10, 5, 8, 4, true, 9);
            Label hint = MkLabel("格式: tcp:25565,udp:24642,udp:2456-2458（只写数字 = 同时映射 TCP+UDP）", 8.5f, FontStyle.Regular, CMuted);
            hint.Location = new Point(366, 62);

            lblPresetTip = MkLabel("", 9f, FontStyle.Regular, CAccent);
            lblPresetTip.Location = new Point(20, 118);

            chkVnicHost = MkCheck("启用虚拟网卡（虚拟局域网 10.77.0.0/24，房主 10.77.0.1，朋友 10.77.0.2…；适合只认局域网/广播的游戏，需管理员权限）");
            chkVnicHost.Location = new Point(20, 142); chkVnicHost.Size = new Size(860, 24);

            btnCreate = MkBtn("创建房间", CAccent, Color.FromArgb(6, 14, 28));
            btnCreate.Location = new Point(20, 76); btnCreate.Size = new Size(140, 38);
            btnCreate.Click += delegate { CreateRoom(); };

            btnStop = MkBtn("停止房间", Color.FromArgb(64, 30, 34), CBad);
            btnStop.Location = new Point(172, 76); btnStop.Size = new Size(110, 38);
            btnStop.Visible = false;
            btnStop.Click += delegate { StopHost(); };

            chkAutoDetect = MkCheck("自动监听运行中的游戏：自动选预设、读取游戏实际监听端口并按需校正、勾选虚拟网卡（推荐）");
            chkAutoDetect.Location = new Point(300, 86); chkAutoDetect.Size = new Size(580, 22);
            chkAutoDetect.Checked = true;
            chkAutoDetect.CheckedChanged += delegate
            {
                autoDetectEnabled = chkAutoDetect.Checked;
                detectForce = true;
                if (!autoDetectEnabled)
                {
                    if (lblDetect != null) { lblDetect.Text = "自动监听已关闭（可点「检测游戏」手动检测一次）"; lblDetect.ForeColor = CMuted; }
                }
            };

            lblDetect = MkLabel("正在监听运行中的游戏…", 9f, FontStyle.Regular, CMuted);
            lblDetect.AutoSize = false; lblDetect.Size = new Size(860, 20); lblDetect.AutoEllipsis = true;
            // 宽度由 LayoutHostPage 按页面实际尺寸计算，避免 DPI 缩放下 Anchor 左右拉伸越界把长日志/卡片裁掉
            lblDetect.Location = new Point(20, 172);

            Label lp = MkLabel("房间密码（可选，留空=不设密码）", 9f, FontStyle.Regular, CMuted);
            lp.Location = new Point(20, 198);
            txtPassword = new TextBox();
            txtPassword.Location = new Point(238, 195); txtPassword.Size = new Size(140, 26);
            txtPassword.MaxLength = 32; txtPassword.ForeColor = CText; txtPassword.BackColor = CPanel2;
            p.Controls.Add(WrapInput(txtPassword, CPanel2, CLine, 8, 2, 6, 2, true, 8));
            Label lg = MkLabel("房间内朋友（可选中后踢出）：", 9f, FontStyle.Regular, CMuted);
            lg.Location = new Point(396, 198);
            cmbGuests = new DarkCombo();
            cmbGuests.DropDownStyle = ComboBoxStyle.DropDownList;
            cmbGuests.Location = new Point(590, 195); cmbGuests.Size = new Size(180, 26); cmbGuests.DropDownWidth = 300;
            cmbGuests.BackColor = CPanel2; cmbGuests.ForeColor = CText; cmbGuests.Font = new Font("Microsoft YaHei UI", 9f);
            cmbGuests.ItemHeight = 22;
            cmbGuests.DrawItem += delegate (object s, DrawItemEventArgs e)
            {
                if (e.Index < 0) return;
                bool edit = (e.State & DrawItemState.ComboBoxEdit) == DrawItemState.ComboBoxEdit;
                bool sel = !edit && (e.State & DrawItemState.Selected) == DrawItemState.Selected;
                Color bg = sel ? CAccent : CPanel2;
                using (SolidBrush b = new SolidBrush(bg)) e.Graphics.FillRectangle(b, e.Bounds);
                Color fg = sel ? Color.FromArgb(6, 14, 28) : CText;
                string txt = cmbGuests.Items[e.Index].ToString();
                int bar = txt.IndexOf('|');
                if (bar >= 0) txt = txt.Substring(bar + 1);
                Rectangle tr = new Rectangle(e.Bounds.X + 6, e.Bounds.Y, e.Bounds.Width - 8, e.Bounds.Height);
                TextRenderer.DrawText(e.Graphics, txt, cmbGuests.Font, tr, fg,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
            };
            btnKick = MkBtn("踢出", Color.FromArgb(64, 30, 34), CBad);
            btnKick.Location = new Point(778, 194); btnKick.Size = new Size(60, 28);
            btnKick.Enabled = false;
            btnKick.Click += delegate
            {
                if (host == null || cmbGuests.SelectedItem == null) return;
                string gid = cmbGuests.SelectedItem as string;
                // ComboBox 里存的是「Gid|显示文字」合并串，取 Gid 部分
                if (!string.IsNullOrEmpty(gid)) { int bar = gid.IndexOf('|'); if (bar > 0) gid = gid.Substring(0, bar); }
                if (!string.IsNullOrEmpty(gid))
                {
                    if (MessageBox.Show("确定把选中的朋友移出房间吗？", "PlayLink", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                    {
                        host.Kick(gid);
                        AppendLog(txtHostLog, "已将该朋友移出房间");
                    }
                }
            };
            p.Controls.Add(lp); p.Controls.Add(lg); p.Controls.Add(cmbGuests); p.Controls.Add(btnKick);

            Label lwl = MkLabel("白名单（可选）：", 9f, FontStyle.Regular, CMuted);
            lwl.Location = new Point(20, 232);
            txtWhitelist = new TextBox();
            txtWhitelist.Location = new Point(132, 229); txtWhitelist.Size = new Size(400, 26);
            txtWhitelist.ForeColor = CText; txtWhitelist.Font = new Font("Consolas", 9.5f);
            txtWhitelist.Text = Settings.Whitelist;
            p.Controls.Add(WrapInput(txtWhitelist, CPanel2, CLine, 8, 2, 6, 2, true, 8));
            lblWhitelistHint = MkLabel("只允许这些联机 ID 加入（逗号分隔，留空=不限制；朋友 ID 见其加入页日志）", 8.5f, FontStyle.Regular, CMuted);
            lblWhitelistHint.AutoSize = false; lblWhitelistHint.AutoEllipsis = true;
            lblWhitelistHint.Location = new Point(544, 232); lblWhitelistHint.Size = new Size(336, 20);
            p.Controls.Add(lwl); p.Controls.Add(lblWhitelistHint);

            Panel card = MkCard();
            card.Location = new Point(20, 268); card.Size = new Size(860, 146);
            Label lc = MkLabel("房间码（把 6 位房间码发给朋友）", 9f, FontStyle.Regular, CMuted);
            lc.Location = new Point(18, 8);
            lblCode = new Label();
            lblCode.Text = "— — — — — —";
            lblCode.Font = new Font("Consolas", 30f, FontStyle.Bold);
            lblCode.ForeColor = CText; lblCode.AutoSize = true; lblCode.Location = new Point(16, 24);
            btnCopyCode = MkBtn("复制房间码", Dark(CAccent, 0.22), CAccent);
            btnCopyCode.Location = new Point(372, 34); btnCopyCode.Size = new Size(110, 34);
            btnCopyCode.Font = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Regular);
            btnCopyCode.Visible = false;
            btnCopyCode.Click += delegate
            {
                try { if (host != null) { Clipboard.SetText(host.Code); btnCopyCode.Text = "已复制"; } } catch { btnCopyCode.Text = "复制失败"; }
            };
            lblHostStatus = MkLabel("", 10.5f, FontStyle.Bold, CAccent);
            lblHostStatus.AutoSize = false;
            lblHostStatus.Location = new Point(510, 28);
            lblHostStatus.Size = new Size(332, 62);
            lblHostStatus.TextAlign = ContentAlignment.MiddleLeft;
            lblHostStatus.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            Label lInfo = MkLabel("朋友那边：打开本工具 →「加入房间」→ 输入房间码即可，不用填端口；连上后按提示在游戏里连接 127.0.0.1", 9f, FontStyle.Regular, CMuted);
            lInfo.Location = new Point(18, 116);
            card.Controls.Add(lc); card.Controls.Add(lblCode); card.Controls.Add(btnCopyCode); card.Controls.Add(lblHostStatus); card.Controls.Add(lInfo);
            cardHost = card;

            txtHostLog = MkLog();
            txtHostLog.Location = new Point(20, 422); txtHostLog.Size = new Size(860, 120);
            hostLog = WrapInput(txtHostLog, CLogBg, Color.FromArgb(30, 44, 70), 10, 7, 4, 7, false, 10);

            p.Controls.Add(l1); p.Controls.Add(searchHost); p.Controls.Add(cmbPreset); p.Controls.Add(btnDetect); p.Controls.Add(l2); p.Controls.Add(hostPorts); p.Controls.Add(hint);
            p.Controls.Add(lblPresetTip); p.Controls.Add(chkVnicHost); p.Controls.Add(chkAutoDetect); p.Controls.Add(lblDetect);
            p.Controls.Add(btnCreate); p.Controls.Add(btnStop); p.Controls.Add(card); p.Controls.Add(hostLog);

            EventHandler lay = delegate { LayoutHostPage(p); };
            p.Resize += lay;
            p.VisibleChanged += delegate { if (p.Visible) lay(p, EventArgs.Empty); };
            lay(p, EventArgs.Empty);

            OnPresetChanged();
        }

        // 创建房间页自适应布局：右侧控件宽度始终贴合页面边界，日志框随高度伸缩并自动换行 + 自动滚动
        void LayoutHostPage(Panel p)
        {
            int w = p.ClientSize.Width, h = p.ClientSize.Height;
            if (w < 100 || h < 100 || txtHostLog == null || hostPorts == null || hostLog == null) return;
            int m = 20;
            hostPorts.Width = Math.Max(180, w - hostPorts.Left - m);
            lblDetect.Width = Math.Max(200, w - 2 * m);
            chkVnicHost.Width = Math.Max(200, w - 2 * m);
            chkAutoDetect.Width = Math.Max(160, w - chkAutoDetect.Left - m);
            if (lblWhitelistHint != null) lblWhitelistHint.SetBounds(544, 232, Math.Max(120, w - 544 - m), 20);
            if (lblPresetTip != null) lblPresetTip.MaximumSize = new Size(Math.Max(200, w - 2 * m), 0);
            cardHost.Width = Math.Max(320, w - 2 * m);
            int logTop = hostLog.Top;
            hostLog.SetBounds(m, logTop, Math.Max(200, w - 2 * m), Math.Max(60, h - logTop - 16));
            RefreshScrollBar(txtHostLog);
        }

        Panel cardHost;

        // ---------------- 自动检测运行中的游戏 ----------------
        void StartDetectLoop()
        {
            detectLoopClosed = false;
            detectThread = new Thread(DetectLoop);
            detectThread.IsBackground = true;
            try { detectThread.Priority = ThreadPriority.BelowNormal; } catch { }
            detectThread.Start();
        }

        void DetectLoop()
        {
            string lastKey = "";
            int lastPortScan = 0;
            int lastKeyLen = 0;
            // 启动后先等窗口首屏稳定再做第一轮进程扫描，避免和界面绘制抢 CPU（仅延迟不到 1 秒）
            for (int k = 0; k < 8 && !detectLoopClosed && !closingWindow; k++) Thread.Sleep(100);
            while (!detectLoopClosed && !closingWindow)
            {
                try
                {
                    if (detectForce) { detectForce = false; lastKey = ""; }
                    if (autoDetectEnabled)
                    {
                        string desc; int idx = -1, pid = 0;
                        List<PortMap> detected = new List<PortMap>();
                        Preset ps = Presets.DetectRunning(out desc, out idx, out pid);
                        bool unknown = false;
                        if (ps != null)
                        {
                            // 读出该游戏进程实际监听的端口（TCP 监听 + UDP 端点），用于和预设端口比对
                            if (pid > 0) detected = NetPorts.ForProcess(pid);
                        }
                        else
                        {
                            // 已知预设都没匹配上：看前台窗口（通常是玩家正在看的游戏）是否在监听端口
                            desc = Presets.DetectUnknownGame(out pid, out detected);
                            if (desc != null) { unknown = true; }
                            else { pid = 0; detected = new List<PortMap>(); }
                        }
                        string key = (ps == null && !unknown) ? "" : ((unknown ? "u" : "k") + idx + "|" + pid + "|" + desc);
                        lastKeyLen = key.Length;
                        if (key != lastKey)
                        {
                            lastKey = key; lastPortScan = Util.Now();
                            string d = desc; int i2 = idx, p2 = pid; List<PortMap> dp = detected; bool u2 = unknown;
                            UiInvoke(delegate { if (u2) OnUnknownDetected(d, dp, false); else OnDetectedChanged(i2, d, false, p2, dp); });
                        }
                        else if (key.Length > 0 && !unknown && portScanPending && Util.Now() - lastPortScan > 3000)
                        {
                            // 游戏刚启动时联机端口还没开始监听：每隔 3 秒补扫一次，读到实际端口后自动校正
                            lastPortScan = Util.Now();
                            string d = desc; int i2 = idx; List<PortMap> dp = detected;
                            UiInvoke(delegate { OnDetectedPorts(i2, d, dp); });
                        }
                    }
                }
                catch { }
                // 检测到游戏时 2 秒一轮；空闲时放宽到 3.5 秒，降低后台进程扫描的 CPU 占用（关窗时仍能迅速退出）
                int waitTicks = lastKeyLen > 0 ? 20 : 35;
                for (int k = 0; k < waitTicks && !detectLoopClosed && !closingWindow; k++) Thread.Sleep(100);
            }
        }

        void DetectNow()
        {
            if (btnDetect != null) btnDetect.Enabled = false;
            Thread th = new Thread(delegate ()
            {
                string desc = null; int idx = -1, pid = 0;
                List<PortMap> detected = new List<PortMap>();
                bool unknown = false;
                try
                {
                    Presets.DetectRunning(out desc, out idx, out pid);
                    if (idx >= 0)
                    {
                        if (pid > 0) detected = NetPorts.ForProcess(pid);
                    }
                    else
                    {
                        desc = Presets.DetectUnknownGame(out pid, out detected);
                        unknown = desc != null;
                        if (!unknown) { pid = 0; detected = new List<PortMap>(); }
                    }
                }
                catch { desc = null; idx = -1; }
                string d = desc; int i2 = idx; int p2 = pid; List<PortMap> dp = detected; bool u2 = unknown;
                UiInvoke(delegate
                {
                    if (btnDetect != null) btnDetect.Enabled = true;
                    if (u2) OnUnknownDetected(d, dp, true);
                    else OnDetectedChanged(i2, d, true, p2, dp);
                });
            });
            th.IsBackground = true;
            th.Start();
        }

        string PortsLabelText()
        {
            string s = txtPorts == null ? "" : txtPorts.Text.Trim();
            return s.Length > 0 ? s : "需手动填写";
        }

        /// <summary>
        /// 把游戏实际监听的端口与预设端口比对：不一致就按实际端口改，没有预设就直接填实际端口。
        /// 返回给状态行用的补充说明（为空表示无需说明）。
        /// </summary>
        string ApplyDetectedPorts(Preset ps, List<PortMap> detected, bool manual)
        {
            if (detected == null || detected.Count == 0) return "";
            string detSpec = Util.FormatPorts(detected);
            string err;
            List<PortMap> preset = Util.ParsePorts(ps.Ports, out err);
            if (preset.Count == 0)
            {
                if (txtPorts.Text.Trim() != detSpec)
                {
                    txtPorts.Text = detSpec;
                    AppendLog(txtHostLog, "「" + ps.Name + "」没有预设端口，已按游戏实际监听自动填写：" + detSpec);
                }
                NoteActualPorts(ps, detected);
                return "（已按实际监听 " + detSpec + " 自动填写）";
            }
            int matched = 0;
            foreach (PortMap p in preset)
            {
                foreach (PortMap q in detected)
                {
                    if (q.Port == p.Port && q.Udp == p.Udp) { matched++; break; }
                }
            }
            if (matched == preset.Count)
            {
                if (manual) AppendLog(txtHostLog, "端口校验通过：预设端口（" + ps.Ports + "）与游戏实际监听一致。");
                return "";
            }
            if (matched > 0)
            {
                if (manual) AppendLog(txtHostLog, "端口校验：预设端口（" + ps.Ports + "）与游戏实际监听（" + detSpec + "）部分一致，保留预设端口。");
                return "（游戏实际还监听了 " + detSpec + "）";
            }
            // 预设端口全都不匹配：游戏的联机端口被改过（或预设过时），按实际监听端口自动修改
            if (txtPorts.Text.Trim() != detSpec)
            {
                txtPorts.Text = detSpec;
                AppendLog(txtHostLog, "端口校验：预设端口（" + ps.Ports + "）与游戏实际监听（" + detSpec + "）不一致，已自动改为 " + detSpec + "。");
            }
            NoteActualPorts(ps, detected);
            return "（与预设 " + ps.Ports + " 不一致，已改为实际端口）";
        }

        /// <summary>端口被自动校正后，把「游戏内连接方式」提示里的端口号也换成实际端口，避免照着老端口填。</summary>
        void NoteActualPorts(Preset ps, List<PortMap> detected)
        {
            if (lblPresetTip == null || lblPresetTip.IsDisposed) return;
            if (ps.Tip == null || ps.Tip.Length == 0) return;
            if (detected == null || detected.Count == 0) return;
            string err;
            List<PortMap> pre = Util.ParsePorts(ps.Ports, out err);
            if (pre.Count == 0) return;
            int oldPort = pre[0].Port;
            int newPort = detected[0].Port;
            foreach (PortMap q in detected) { if (q.Port == oldPort) { newPort = oldPort; break; } } // 端口没变就不改
            if (newPort == oldPort) { lblPresetTip.Text = "游戏内连接方式 → " + ps.Tip; return; }
            lblPresetTip.Text = "游戏内连接方式 → " + ps.Tip.Replace(oldPort.ToString(), newPort.ToString());
        }

        void OnDetectedChanged(int idx, string desc, bool manual, int pid, List<PortMap> detected)
        {
            if (lblDetect == null || lblDetect.IsDisposed) return;
            if (idx < 0 || idx >= Presets.All.Count)
            {
                portScanPending = false;
                lblDetect.Text = autoDetectEnabled
                    ? "未检测到已支持的联机游戏（持续监听中；先启动游戏，进入主菜单后再看这里）"
                    : "未检测到已支持的联机游戏（可手动选择预设）";
                lblDetect.ForeColor = CMuted;
                if (manual) AppendLog(txtHostLog, "未检测到已支持的联机游戏；请确认游戏已真正启动（部分游戏仅停在启动器时识别不到），也可以手动选择预设。");
                return;
            }
            Preset ps = Presets.All[idx];
            if (host != null || hostStarting)
            {
                portScanPending = false;
                lblDetect.Text = "检测到 " + desc + "（房间正在运行，停止房间后会自动应用预设「" + ps.Name + "」并按实际端口校正）";
                lblDetect.ForeColor = CWarn;
                if (manual) AppendLog(txtHostLog, "检测到运行中的游戏：" + desc + "；当前房间正在运行，停止房间后会自动应用预设「" + ps.Name + "」。");
                return;
            }
            if (SelectedPresetIndex() == idx && cmbPreset.SelectedIndex >= 0) OnPresetChanged();
            else SelectPresetByAllIndex(idx);
            if (ps.Ports.Length > 0) txtPorts.Text = ps.Ports;
            if (chkVnicHost != null) chkVnicHost.Checked = ps.NeedVnic;
            if (chkVnicJoin != null && guest == null) chkVnicJoin.Checked = ps.NeedVnic;
            portScanPending = (pid > 0 && (detected == null || detected.Count == 0));
            string note = ApplyDetectedPorts(ps, detected, manual);
            lblDetect.Text = "● 检测到运行中的游戏：" + desc + " → 预设「" + ps.Name + "」，端口 " + PortsLabelText() + note +
                (ps.NeedVnic ? "，已勾选虚拟网卡" : "");
            lblDetect.ForeColor = CGood;
            AppendLog(txtHostLog, "检测到运行中的游戏：" + desc + "，已自动选择「" + ps.Name + "」，端口 " + PortsLabelText() + note +
                (ps.NeedVnic ? "，并勾选虚拟网卡（创建/加入页面均已勾选；请以管理员身份运行，并让朋友也在加入页勾选）" : ""));
            if (portScanPending) AppendLog(txtHostLog, "游戏还没开始监听联机端口（可能停在主菜单），继续每 3 秒复查一次，开始联机后自动校正端口。");
        }

        /// <summary>同一个游戏运行中、只是端口后到时的补扫回调：只更新端口，不重新应用预设。</summary>
        void OnDetectedPorts(int idx, string desc, List<PortMap> detected)
        {
            if (lblDetect == null || lblDetect.IsDisposed) return;
            if (idx < 0 || idx >= Presets.All.Count) return;
            if (host != null || hostStarting) { portScanPending = false; return; }
            if (detected == null || detected.Count == 0) return;
            Preset ps = Presets.All[idx];
            portScanPending = false;
            string note = ApplyDetectedPorts(ps, detected, false);
            lblDetect.Text = "● 检测到运行中的游戏：" + desc + " → 预设「" + ps.Name + "」，端口 " + PortsLabelText() + note +
                (ps.NeedVnic ? "，已勾选虚拟网卡" : "");
            lblDetect.ForeColor = CGood;
        }

        /// <summary>检测到未收录的游戏（没有预设）：直接按它实际监听的端口填好，预设下拉框保持用户选择。</summary>
        void OnUnknownDetected(string desc, List<PortMap> ports, bool manual)
        {
            if (lblDetect == null || lblDetect.IsDisposed) return;
            portScanPending = false;
            if (desc == null || ports == null || ports.Count == 0) return;
            if (host != null || hostStarting) return;
            string spec = Util.FormatPorts(ports);
            // 没有对应预设：下拉框切到「自定义」，避免沿用别的游戏的端口提示
            if (cmbPreset != null) SelectPresetByAllIndex(0);
            bool changed = txtPorts.Text.Trim() != spec;
            if (changed) txtPorts.Text = spec;
            lblDetect.Text = "● 检测到未收录的游戏/程序：" + desc + " → 已按实际监听自动填端口 " + spec + "（没有对应预设，可手动改成「自定义」）";
            lblDetect.ForeColor = CWarn;
            if (changed || manual) AppendLog(txtHostLog, "检测到未收录的游戏/程序：" + desc + "，按它实际监听的端口自动填写：" + spec +
                "。若这不是游戏，请手动改回端口或取消「自动监听运行中的游戏」。");
        }

        int SelectedPresetIndex()
        {
            if (cmbPreset == null) return -1;
            int i = cmbPreset.SelectedIndex;
            if (i < 0 || i >= cmbPresetMap.Count) return -1;
            int idx = cmbPresetMap[i];
            return (idx >= 0 && idx < Presets.All.Count) ? idx : -1;
        }

        string SelectedPresetName()
        {
            int idx = SelectedPresetIndex();
            return idx >= 0 ? Presets.All[idx].Name : "";
        }

        void SelectPresetByAllIndex(int idx)
        {
            if (cmbPreset == null || idx < 0 || idx >= Presets.All.Count) return;
            if (txtPresetSearch != null && txtPresetSearch.TextLength > 0)
            {
                presetFilterBusy = true;
                txtPresetSearch.Text = "";
                presetFilterBusy = false;
                ApplyPresetFilter(Presets.All[idx].Name);
                return;
            }
            int pos = cmbPresetMap.IndexOf(idx);
            if (pos < 0) return;
            if (cmbPreset.SelectedIndex == pos) OnPresetChanged();
            else cmbPreset.SelectedIndex = pos;
        }

        // 按搜索框内容筛选预设（同时匹配中文名、英文名），selectName 不为空时优先选中它
        void ApplyPresetFilter(string selectName)
        {
            if (presetFilterBusy || cmbPreset == null) return;
            string cur = !string.IsNullOrEmpty(selectName) ? selectName : SelectedPresetName();
            string q = txtPresetSearch != null ? txtPresetSearch.Text.Trim() : "";
            cmbPreset.BeginUpdate();
            cmbPreset.Items.Clear();
            cmbPresetMap.Clear();
            int sel = -1, first = -1;
            for (int i = 0; i < Presets.All.Count; i++)
            {
                if (!PresetAliases.Matches(Presets.All[i].Name, q)) continue;
                int pos = cmbPreset.Items.Count;
                cmbPresetMap.Add(i);
                cmbPreset.Items.Add(PresetAliases.DisplayName(Presets.All[i].Name));
                if (first < 0) first = pos;
                if (cur.Length > 0 && string.Equals(Presets.All[i].Name, cur, StringComparison.OrdinalIgnoreCase)) sel = pos;
            }
            if (sel < 0) sel = first;
            cmbPreset.SelectedIndex = sel;
            cmbPreset.EndUpdate();
            OnPresetChanged();
        }

        void OnPresetChanged()
        {
            int i = SelectedPresetIndex();
            if (i < 0)
            {
                if (lblPresetTip != null)
                    lblPresetTip.Text = (txtPresetSearch != null && txtPresetSearch.Text.Trim().Length > 0) ? "未找到匹配的游戏，请换个关键词" : "";
                return;
            }
            Preset ps = Presets.All[i];
            if (ps.Ports.Length > 0) txtPorts.Text = ps.Ports;
            lblPresetTip.Text = ps.Ports.Length > 0 ? ("游戏内连接方式 → " + ps.Tip) : "请按游戏实际端口手动填写";
            // 靠局域网广播搜房的游戏（如 DuneCrawl）选中预设时自动勾选「启用虚拟网卡」，换别的游戏再自动取消；加入页同步
            if (chkVnicHost != null && host == null && !hostStarting) chkVnicHost.Checked = ps.NeedVnic;
            if (chkVnicJoin != null && guest == null) chkVnicJoin.Checked = ps.NeedVnic;
        }

        void BuildJoinPage(Panel p)
        {
            Label l1 = MkLabel("房间码", 9f, FontStyle.Regular, CMuted);
            l1.Location = new Point(20, 10);
            txtCode = new TextBox();
            txtCode.Location = new Point(20, 34); txtCode.Size = new Size(220, 44);
            txtCode.Font = new Font("Consolas", 24f, FontStyle.Bold);
            txtCode.MaxLength = 6; txtCode.CharacterCasing = CharacterCasing.Upper;
            txtCode.ForeColor = CText;
            txtCode.TextAlign = HorizontalAlignment.Center;
            hostJoinCode = WrapInput(txtCode, CPanel2, CLine, 10, 2, 10, 0, true, 10);
            txtCode.KeyPress += delegate (object s, KeyPressEventArgs e)
            {
                if (!char.IsControl(e.KeyChar) && !(e.KeyChar >= 'A' && e.KeyChar <= 'Z') && !(e.KeyChar >= 'a' && e.KeyChar <= 'z') && !(e.KeyChar >= '0' && e.KeyChar <= '9')) e.Handled = true;
            };
            txtCode.KeyDown += delegate (object s, KeyEventArgs e) { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; JoinRoom(); } };

            btnJoin = MkBtn("加入房间", CAccent, Color.FromArgb(6, 14, 28));
            btnJoin.Location = new Point(256, 34); btnJoin.Size = new Size(130, 42);
            btnJoin.Click += delegate { JoinRoom(); };

            btnDisconnect = MkBtn("断开", Color.FromArgb(64, 30, 34), CBad);
            btnDisconnect.Location = new Point(398, 34); btnDisconnect.Size = new Size(90, 42);
            btnDisconnect.Visible = false;
            btnDisconnect.Click += delegate { Disconnect(); };

            lblJoinStatus = MkLabel("输入朋友给的 6 位房间码，点「加入房间」", 11f, FontStyle.Bold, CMuted);
            lblJoinStatus.AutoSize = false;
            lblJoinStatus.Location = new Point(504, 30);
            lblJoinStatus.Size = new Size(456, 50);
            lblJoinStatus.TextAlign = ContentAlignment.MiddleLeft;
            // 状态文字宽度由 LayoutJoinPage 按页面实际宽度计算，长状态自动换行完整显示

            txtPasswordJoin = new TextBox();
            txtPasswordJoin.Location = new Point(20, 86); txtPasswordJoin.Size = new Size(158, 26);
            txtPasswordJoin.MaxLength = 32; txtPasswordJoin.ForeColor = CText; txtPasswordJoin.BackColor = CPanel2;
            txtPasswordJoin.KeyDown += delegate (object s, KeyEventArgs e) { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; JoinRoom(); } };
            Panel joinPwWrap = WrapInput(txtPasswordJoin, CPanel2, CLine, 8, 2, 6, 2, true, 8);
            Label lpw = MkLabel("房间密码（可选）", 8.5f, FontStyle.Regular, CMuted);
            lpw.Location = new Point(20, 90);
            joinPwWrap.Location = new Point(lpw.Right + 6, 86); // 标签在前、输入框在后，避免标签夹在两个输入框之间

            Label lsr = MkLabel("常用房间：", 8.5f, FontStyle.Regular, CMuted);
            lsr.Location = new Point(296, 90);
            cmbSavedRooms = new DarkCombo();
            cmbSavedRooms.DropDownStyle = ComboBoxStyle.DropDownList;
            cmbSavedRooms.Location = new Point(366, 86); cmbSavedRooms.Size = new Size(170, 26); cmbSavedRooms.DropDownWidth = 260;
            cmbSavedRooms.BackColor = CPanel2; cmbSavedRooms.ForeColor = CText; cmbSavedRooms.Font = new Font("Microsoft YaHei UI", 9f);
            cmbSavedRooms.ItemHeight = 22;
            cmbSavedRooms.DrawItem += delegate (object s, DrawItemEventArgs e)
            {
                if (e.Index < 0) return;
                bool edit = (e.State & DrawItemState.ComboBoxEdit) == DrawItemState.ComboBoxEdit;
                bool sel = !edit && (e.State & DrawItemState.Selected) == DrawItemState.Selected;
                using (SolidBrush b = new SolidBrush(sel ? CAccent : CPanel2)) e.Graphics.FillRectangle(b, e.Bounds);
                string txt = cmbSavedRooms.Items[e.Index].ToString().Replace("|", "  ");
                TextRenderer.DrawText(e.Graphics, txt, cmbSavedRooms.Font, new Rectangle(e.Bounds.X + 6, e.Bounds.Y, e.Bounds.Width - 8, e.Bounds.Height),
                    sel ? Color.FromArgb(6, 14, 28) : CText, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
            };
            cmbSavedRooms.SelectedIndexChanged += delegate
            {
                if (cmbSavedRooms.SelectedIndex >= 0)
                {
                    string code = Settings.SavedRoomCode(cmbSavedRooms.SelectedItem.ToString());
                    if (code.Length == 6) txtCode.Text = code;
                }
            };
            btnSaveRoom = MkBtn("收藏", Dark(CAccent, 0.2), CAccent);
            btnSaveRoom.Location = new Point(542, 85); btnSaveRoom.Size = new Size(66, 28);
            btnSaveRoom.Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);
            btnSaveRoom.Click += delegate { SaveCurrentRoom(); };
            btnDelRoom = MkBtn("删除", CPanel2, CMuted);
            btnDelRoom.Location = new Point(614, 85); btnDelRoom.Size = new Size(62, 28);
            btnDelRoom.Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Regular);
            btnDelRoom.Click += delegate { DeleteSelectedRoom(); };
            RefreshSavedRooms("");

            chkLanShare = MkCheck("允许同一局域网的其它设备共用此连接（监听 0.0.0.0，默认只监听本机 127.0.0.1）");
            chkLanShare.Location = new Point(20, 120); chkLanShare.Size = new Size(600, 24);

            chkVnicJoin = MkCheck("启用虚拟网卡（虚拟局域网 10.77.0.0/24 · 房主也要勾选；需管理员权限）");
            chkVnicJoin.Location = new Point(20, 146); chkVnicJoin.Size = new Size(700, 24);

            btnLanFound = MkBtn("局域网发现：暂未发现同一网络下的房间", Dark(CAccent, 0.2), CAccent);
            btnLanFound.Location = new Point(20, 174); btnLanFound.Size = new Size(420, 28);
            btnLanFound.Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);
            btnLanFound.Enabled = false;
            btnLanFound.Click += delegate
            {
                string rc = btnLanFound.Tag as string;
                if (string.IsNullOrEmpty(rc)) return;
                if (guest != null && (guest.State == 1 || guest.State == 2)) return; // 正在连接中，避免误触重复加入
                txtCode.Text = rc;
                JoinRoom();
            };
            btnLobby = MkBtn("大厅 / 房间列表", Dark(CAccent2, 0.22), CAccent2);
            btnLobby.Location = new Point(450, 174); btnLobby.Size = new Size(150, 28);
            btnLobby.Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);
            btnLobby.Click += delegate { ShowLobbyDialog(); };

            Panel card = MkCard();
            card.Location = new Point(20, 210); card.Size = new Size(860, 130);
            Label lt = MkLabel("连上后，在游戏里连接这些本机地址（和跟房主处于同一局域网时完全一样）：", 9f, FontStyle.Regular, CMuted);
            lt.Location = new Point(16, 8);
            txtJoinInfo = new TextBox();
            txtJoinInfo.Multiline = true; txtJoinInfo.ReadOnly = true; txtJoinInfo.BorderStyle = BorderStyle.None;
            txtJoinInfo.ForeColor = CAccent; txtJoinInfo.Font = new Font("Consolas", 11f, FontStyle.Bold); txtJoinInfo.ScrollBars = ScrollBars.None; txtJoinInfo.WordWrap = true;
            txtJoinInfo.Location = new Point(16, 32); txtJoinInfo.Size = new Size(830, 90);
            txtJoinInfo.TabStop = false;
            HookScroll(txtJoinInfo);
            hostJoinInfo = WrapInput(txtJoinInfo, CPanel2, Color.FromArgb(26, 40, 66), 12, 8, 4, 8, false, 10);
            card.Controls.Add(lt); card.Controls.Add(hostJoinInfo);
            cardJoin = card;

            txtJoinLog = MkLog();
            txtJoinLog.Location = new Point(20, 348); txtJoinLog.Size = new Size(860, 170);
            hostJoinLog = WrapInput(txtJoinLog, CLogBg, Color.FromArgb(30, 44, 70), 10, 7, 4, 7, false, 10);

            p.Controls.Add(l1); p.Controls.Add(hostJoinCode); p.Controls.Add(btnJoin); p.Controls.Add(btnDisconnect);
            p.Controls.Add(joinPwWrap); p.Controls.Add(lpw); p.Controls.Add(lsr); p.Controls.Add(cmbSavedRooms); p.Controls.Add(btnSaveRoom); p.Controls.Add(btnDelRoom);
            p.Controls.Add(lblJoinStatus); p.Controls.Add(chkLanShare); p.Controls.Add(chkVnicJoin); p.Controls.Add(btnLanFound); p.Controls.Add(btnLobby);
            p.Controls.Add(card); p.Controls.Add(hostJoinLog);

            EventHandler jlay = delegate
            {
                int w = p.ClientSize.Width, h = p.ClientSize.Height;
                if (w < 100 || h < 100 || hostJoinLog == null || hostJoinInfo == null) return;
                int m = 20;
                lblJoinStatus.Width = Math.Max(160, w - lblJoinStatus.Left - m);
                chkLanShare.Width = Math.Max(200, w - 2 * m);
                chkVnicJoin.Width = Math.Max(200, w - 2 * m);
                if (btnLanFound != null) btnLanFound.Width = Math.Min(420, Math.Max(200, w - 2 * m - 170));
                if (btnLobby != null) btnLobby.Left = btnLanFound.Right + 8;
                cardJoin.Width = Math.Max(320, w - 2 * m);
                hostJoinInfo.Width = Math.Max(200, cardJoin.Width - 32);
                int logTop = hostJoinLog.Top;
                hostJoinLog.SetBounds(m, logTop, Math.Max(200, w - 2 * m), Math.Max(60, h - logTop - 16));
                RefreshScrollBar(txtJoinLog);
                RefreshScrollBar(txtJoinInfo);
            };
            p.Resize += jlay;
            p.VisibleChanged += delegate { if (p.Visible) jlay(p, EventArgs.Empty); };
            jlay(p, EventArgs.Empty);
        }

        Panel cardJoin;

        void RefreshCloudLabel()
        {
            if (lblPresetCloud == null) return;
            string last = Settings.LastPreset;
            lblPresetCloud.Text = "内置 " + Presets.BuiltinPresetCount + " 个游戏 · 云端 " + Presets.CloudPresetCount() + " 个（同名覆盖、新预设追加 · 预设源：GitHub）"
                + (last.Length > 0 ? " · 最近使用：" + last : "");
        }

        void RefreshPresetCombo(string selectName)
        {
            if (cmbPreset == null) return;
            if (txtPresetSearch != null && txtPresetSearch.TextLength > 0)
            {
                presetFilterBusy = true;
                txtPresetSearch.Text = "";
                presetFilterBusy = false;
            }
            ApplyPresetFilter(selectName);
        }

        void RefreshPresetTable()
        {
            if (txtPresetTable == null) return;
            txtPresetTable.Text = Presets.TableText().Replace("\r", "").Replace("\n", "\r\n");
            RefreshScrollBar(txtPresetTable);
            RefreshCloudLabel();
        }

        // mode: 0 置顶, -1 上移, +1 下移
        void MovePreset(int mode)
        {
            int i = SelectedPresetIndex();
            if (cmbPreset == null || i < 1 || Presets.All.Count < 3) return;
            int j = mode == 0 ? 1 : i + mode;
            if (j < 1 || j >= Presets.All.Count) return;
            string name = Presets.All[i].Name;
            List<string> names = new List<string>();
            for (int k = 1; k < Presets.All.Count; k++) names.Add(Presets.All[k].Name);
            int idx = i - 1;
            names.RemoveAt(idx);
            int target = Math.Max(0, Math.Min(names.Count, j - 1));
            names.Insert(target, name);
            Presets.SaveOrder(names);
            Presets.ReloadCloud();
            RefreshPresetCombo(name);
            RefreshPresetTable();
            AppendLog(txtHostLog, "[预设] 已调整「" + name + "」顺序并保存到本机");
        }

        string PromptText(string title, string label, string def)
        {
            using (Form f = new Form())
            {
                f.Text = title;
                f.ClientSize = new Size(480, 140);
                f.StartPosition = FormStartPosition.CenterParent;
                f.FormBorderStyle = FormBorderStyle.FixedDialog;
                f.MaximizeBox = false; f.MinimizeBox = false;
                f.BackColor = CBg; f.ForeColor = CText;
                Label lb = new Label();
                lb.Text = label;
                lb.Location = new Point(16, 12); lb.Size = new Size(448, 36);
                lb.ForeColor = CMuted; lb.BackColor = Color.Transparent;
                TextBox tb = new TextBox();
                tb.Location = new Point(16, 52); tb.Size = new Size(448, 28);
                tb.Text = def ?? "";
                Button ok = new Button(); ok.Text = "确定"; ok.DialogResult = DialogResult.OK;
                ok.Location = new Point(284, 96); ok.Size = new Size(84, 28);
                Button cancel = new Button(); cancel.Text = "取消"; cancel.DialogResult = DialogResult.Cancel;
                cancel.Location = new Point(380, 96); cancel.Size = new Size(84, 28);
                f.Controls.Add(lb); f.Controls.Add(tb); f.Controls.Add(ok); f.Controls.Add(cancel);
                f.AcceptButton = ok; f.CancelButton = cancel;
                if (f.ShowDialog(this) == DialogResult.OK) return tb.Text.Trim();
                return null;
            }
        }

        void RefreshSavedRooms(string selectCode)
        {
            if (cmbSavedRooms == null) return;
            List<string> rooms = Settings.LoadSavedRooms();
            cmbSavedRooms.BeginUpdate();
            cmbSavedRooms.Items.Clear();
            int sel = -1;
            for (int i = 0; i < rooms.Count; i++)
            {
                string line = rooms[i];
                string code = Settings.SavedRoomCode(line);
                string note = Settings.SavedRoomNote(line);
                cmbSavedRooms.Items.Add(code + "|" + (note.Length > 0 ? note : "常用房间"));
                if (!string.IsNullOrEmpty(selectCode) && code == selectCode.Trim().ToUpperInvariant()) sel = i;
            }
            if (cmbSavedRooms.Items.Count > 0) cmbSavedRooms.SelectedIndex = sel >= 0 ? sel : 0;
            cmbSavedRooms.EndUpdate();
        }

        void SaveCurrentRoom()
        {
            string code = Util.NormalizeCode(txtCode.Text);
            if (code.Length != 6) { MessageBox.Show("请先输入 6 位房间码再收藏。", "PlayLink", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
            string note = PromptText("收藏常用房间", "给房间 " + code + " 起个备注（可留空，例如：好友开黑房）：", "");
            if (note == null) return;
            List<string> rooms = Settings.LoadSavedRooms();
            for (int i = rooms.Count - 1; i >= 0; i--) if (Settings.SavedRoomCode(rooms[i]) == code) rooms.RemoveAt(i);
            rooms.Insert(0, code + (note.Length > 0 ? "|" + note.Replace("|", "/") : ""));
            if (rooms.Count > 30) rooms.RemoveRange(30, rooms.Count - 30);
            Settings.SaveSavedRooms(rooms);
            RefreshSavedRooms(code);
            AppendLog(txtJoinLog, "已收藏房间 " + code + (note.Length > 0 ? "（" + note + "）" : ""));
        }

        void DeleteSelectedRoom()
        {
            if (cmbSavedRooms == null || cmbSavedRooms.SelectedIndex < 0) return;
            string code = Settings.SavedRoomCode(cmbSavedRooms.SelectedItem.ToString());
            List<string> rooms = Settings.LoadSavedRooms();
            for (int i = rooms.Count - 1; i >= 0; i--) if (Settings.SavedRoomCode(rooms[i]) == code) rooms.RemoveAt(i);
            Settings.SaveSavedRooms(rooms);
            RefreshSavedRooms("");
            AppendLog(txtJoinLog, "已从常用房间删除 " + code);
        }

        string PromptPresetUrl()
        {
            using (Form f = new Form())
            {
                f.Text = "预设云端更新地址";
                f.ClientSize = new Size(540, 150);
                f.StartPosition = FormStartPosition.CenterParent;
                f.FormBorderStyle = FormBorderStyle.FixedDialog;
                f.MaximizeBox = false; f.MinimizeBox = false;
                f.BackColor = CBg; f.ForeColor = CText;
                Label lb = new Label();
                lb.Text = "请输入预设列表的 HTTP(S) 地址（纯文本，每行格式：名称|端口|提示|虚拟网卡0/1|进程名|窗口标题关键字）：";
                lb.Location = new Point(16, 12); lb.Size = new Size(508, 40);
                lb.ForeColor = CMuted; lb.BackColor = Color.Transparent;
                TextBox tb = new TextBox();
                tb.Multiline = true; tb.BorderStyle = BorderStyle.FixedSingle;
                tb.Location = new Point(16, 54); tb.Size = new Size(508, 46);
                tb.Text = PresetCloud.DefaultUrl;
                Button ok = new Button(); ok.Text = "确定"; ok.DialogResult = DialogResult.OK;
                ok.Location = new Point(346, 108); ok.Size = new Size(84, 28);
                Button cancel = new Button(); cancel.Text = "取消"; cancel.DialogResult = DialogResult.Cancel;
                cancel.Location = new Point(440, 108); cancel.Size = new Size(84, 28);
                f.Controls.Add(lb); f.Controls.Add(tb); f.Controls.Add(ok); f.Controls.Add(cancel);
                f.AcceptButton = ok; f.CancelButton = cancel;
                if (f.ShowDialog(this) == DialogResult.OK) return tb.Text.Trim();
                return null;
            }
        }

        void UpdatePresetsFromCloud()
        {
            if (btnPresetUpdate == null || !btnPresetUpdate.Enabled) return;
            string url = PresetCloud.ResolveUrl(null);
            if (string.IsNullOrEmpty(url)) url = PromptPresetUrl();
            if (string.IsNullOrEmpty(url)) return;
            btnPresetUpdate.Enabled = false;
            btnPresetUpdate.Text = "更新中…";
            AppendLog(txtHostLog, "[预设] 正在从云端下载预设：" + url);
            Thread th = new Thread(delegate ()
            {
                string err;
                int n = PresetCloud.Update(url.Trim(), out err);
                UiInvoke(delegate
                {
                    if (btnPresetUpdate != null) { btnPresetUpdate.Enabled = true; btnPresetUpdate.Text = "从云端更新预设"; }
                    if (n <= 0)
                    {
                        string msg = string.IsNullOrEmpty(err) ? "更新失败" : err;
                        AppendLog(txtHostLog, "[预设] 云端更新失败：" + msg);
                        MessageBox.Show("预设更新失败：" + msg, "PlayLink", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return;
                    }
                    string curName = SelectedPresetName();
                    Presets.ReloadCloud();
                    RefreshPresetCombo(curName);
                    if (txtPresetTable != null)
                    {
                        txtPresetTable.Text = Presets.TableText().Replace("\r", "").Replace("\n", "\r\n");
                        RefreshScrollBar(txtPresetTable);
                    }
                    RefreshCloudLabel();
                    AppendLog(txtHostLog, "[预设] 已从云端更新 " + n + " 条预设（已合并到预设列表）");
                    MessageBox.Show("已从云端更新 " + n + " 条预设（同名覆盖，新预设追加到列表末尾）。", "PlayLink", MessageBoxButtons.OK, MessageBoxIcon.Information);
                });
            });
            th.IsBackground = true;
            th.Start();
        }

        void BuildPresetPage(Panel p)
        {
            Label l = MkLabel("常见联机游戏端口预设", 12f, FontStyle.Bold, CText);
            l.Location = new Point(20, 12);
            lblPresetCloud = MkLabel("", 9f, FontStyle.Regular, CMuted);
            lblPresetCloud.AutoEllipsis = true; lblPresetCloud.AutoSize = false; lblPresetCloud.Size = new Size(720, 20);
            lblPresetCloud.Location = new Point(20, 44);
            btnPresetUpdate = MkBtn("从云端更新预设", Dark(CAccent, 0.22), CAccent);
            btnPresetUpdate.Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);
            btnPresetUpdate.Location = new Point(770, 8); btnPresetUpdate.Size = new Size(170, 30);
            btnPresetUpdate.Click += delegate { UpdatePresetsFromCloud(); };
            btnPresetTop = MkBtn("置顶", Dark(CAccent, 0.18), CAccent);
            btnPresetTop.Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);
            btnPresetUp = MkBtn("上移", Dark(CAccent, 0.18), CAccent);
            btnPresetUp.Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);
            btnPresetDown = MkBtn("下移", Dark(CAccent, 0.18), CAccent);
            btnPresetDown.Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);
            btnPresetTop.Location = new Point(770, 42); btnPresetTop.Size = new Size(60, 26);
            btnPresetUp.Location = new Point(834, 42); btnPresetUp.Size = new Size(60, 26);
            btnPresetDown.Location = new Point(898, 42); btnPresetDown.Size = new Size(60, 26);
            btnPresetTop.Click += delegate { MovePreset(0); };
            btnPresetUp.Click += delegate { MovePreset(-1); };
            btnPresetDown.Click += delegate { MovePreset(1); };
            txtPresetTable = new TextBox();
            txtPresetTable.Multiline = true; txtPresetTable.ReadOnly = true; txtPresetTable.ScrollBars = ScrollBars.None; txtPresetTable.BorderStyle = BorderStyle.None;
            txtPresetTable.BackColor = CPanel; txtPresetTable.ForeColor = CText; txtPresetTable.Font = new Font("Consolas", 10f);
            txtPresetTable.Location = new Point(20, 78); txtPresetTable.Size = new Size(860, 342);
            txtPresetTable.Text = Presets.TableText().Replace("\r", "").Replace("\n", "\r\n");
            HookScroll(txtPresetTable);
            hostPreset = WrapInput(txtPresetTable, CPanel, CLine, 12, 10, 4, 10, false, 12);
            RefreshCloudLabel();
            p.Controls.Add(l); p.Controls.Add(lblPresetCloud); p.Controls.Add(btnPresetUpdate);
            p.Controls.Add(btnPresetTop); p.Controls.Add(btnPresetUp); p.Controls.Add(btnPresetDown); p.Controls.Add(hostPreset);
            EventHandler play = delegate
            {
                int w = p.ClientSize.Width, h = p.ClientSize.Height;
                if (w < 100 || h < 100 || hostPreset == null) return;
                int bw = Math.Min(190, Math.Max(120, w / 4));
                btnPresetUpdate.SetBounds(Math.Max(20, w - 20 - bw), 8, bw, 30);
                btnPresetTop.SetBounds(Math.Max(20, w - 20 - 190), 42, 60, 26);
                btnPresetUp.SetBounds(Math.Max(84, w - 20 - 126), 42, 60, 26);
                btnPresetDown.SetBounds(Math.Max(148, w - 20 - 60), 42, 60, 26);
                lblPresetCloud.SetBounds(20, 44, Math.Max(120, w - 20 - 20 - 205), 20);
                hostPreset.SetBounds(20, 78, Math.Max(200, w - 40), Math.Max(80, h - 90));
                RefreshScrollBar(txtPresetTable);
            };
            p.Resize += play;
            p.VisibleChanged += delegate { if (p.Visible) { play(p, EventArgs.Empty); RefreshCloudLabel(); } };
            play(p, EventArgs.Empty);
        }

        // ---------------- Epic 网络页 ----------------
        void BuildEosPage(Panel p)
        {
            Label l = MkLabel("Epic 网络（Epic Online Services P2P，可选增强）", 12f, FontStyle.Bold, CText);
            l.Location = new Point(20, 12);
            TextBox help = new TextBox();
            help.Multiline = true; help.ReadOnly = true; help.ScrollBars = ScrollBars.None; help.BorderStyle = BorderStyle.None;
            help.BackColor = CPanel; help.ForeColor = CText; help.Font = new Font("Microsoft YaHei UI", 9f);
            help.Text = EosHelpText().Replace("\r", "").Replace("\n", "\r\n");
            HookScroll(help);
            hostEosHelp = WrapInput(help, CPanel, CLine, 12, 10, 4, 10, false, 12);

            Label l2 = MkLabel("EOS 配置串（ProductId|SandboxId|DeploymentId|ClientId|ClientSecret）", 9f, FontStyle.Regular, CMuted);
            txtEosCfg = new TextBox();
            txtEosCfg.ForeColor = CText;
            txtEosCfg.Font = new Font("Consolas", 9.5f);
            hostEosCfg = WrapInput(txtEosCfg, CPanel2, CLine, 10, 5, 8, 4, true, 9);
            EosConfig saved = EosConfig.Load();
            if (saved.IsComplete) txtEosCfg.Text = saved.ToLine();

            btnEosSave = MkBtn("保存并登录", CAccent, Color.FromArgb(6, 14, 28));
            btnEosSave.Size = new Size(130, 38);
            btnEosSave.Click += delegate { SaveEosCfg(); };
            btnEosCopy = MkBtn("复制配置串", Dark(CAccent, 0.22), CAccent);
            btnEosCopy.Size = new Size(120, 38);
            btnEosCopy.Font = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Regular);
            btnEosCopy.Click += delegate
            {
                try { if (txtEosCfg.Text.Trim().Length > 0) { Clipboard.SetText(txtEosCfg.Text.Trim()); btnEosCopy.Text = "已复制"; } } catch { btnEosCopy.Text = "复制失败"; }
            };
            lblEosStatus = MkLabel("", 10.5f, FontStyle.Bold, CMuted);
            lblEosStatus.AutoSize = false; lblEosStatus.Size = new Size(560, 26);
            lblEosDetail = MkLabel("", 9f, FontStyle.Regular, CMuted);
            lblEosDetail.AutoSize = false;

            p.Controls.Add(l); p.Controls.Add(hostEosHelp); p.Controls.Add(l2); p.Controls.Add(hostEosCfg);
            p.Controls.Add(btnEosSave); p.Controls.Add(btnEosCopy); p.Controls.Add(lblEosStatus); p.Controls.Add(lblEosDetail);

            hintBox = help; lblEosCfgTitle = l2;
            LayoutEosPage(p, 900, 430);
            p.Resize += delegate { LayoutEosPage(p, p.ClientSize.Width, p.ClientSize.Height); };
            p.VisibleChanged += delegate { if (p.Visible) { LayoutEosPage(p, p.ClientSize.Width, p.ClientSize.Height); ScrollBoxToTop(hintBox); } };
            RefreshEosUi();
        }

        // 上部帮助文档随窗口高度伸缩；底部配置输入区固定在页底，任何窗口尺寸都完整可见
        void LayoutEosPage(Panel p, int w, int h)
        {
            if (w < 100 || h < 100 || hintBox == null || hostEosHelp == null || hostEosCfg == null) return;
            int m = 20;
            const int footerH = 172;
            int footY = h - footerH;
            if (footY < 60) footY = 60;
            hostEosHelp.SetBounds(m, 40, w - 2 * m, Math.Max(60, footY - 40 - 8));
            RefreshScrollBar(hintBox);
            lblEosCfgTitle.Location = new Point(m, footY + 4);
            hostEosCfg.SetBounds(m, footY + 26, w - 2 * m, 34);
            btnEosSave.Location = new Point(m, footY + 64);
            btnEosCopy.Location = new Point(m + 142, footY + 64);
            lblEosStatus.Location = new Point(m + 280, footY + 71);
            lblEosDetail.SetBounds(m, footY + 110, w - 2 * m, 54);
        }

        TextBox hintBox;
        Label lblEosCfgTitle;

        static void ScrollBoxToTop(TextBox t)
        {
            if (t == null || t.IsDisposed || !t.IsHandleCreated) return;
            try
            {
                t.SelectionStart = 0; t.SelectionLength = 0;
                t.ScrollToCaret();
            }
            catch { }
        }

        static string EosHelpText()
        {
            return
"【Epic 网络是做什么的】\n" +
"Epic Online Services（EOS）是 Epic 官方提供的免费联机网络，自带 NAT 穿透 + 全球中继服务器。配置后：\n" +
"双方都登录成功时，PlayLink 会优先走 Epic 网络传输游戏数据（状态显示「Epic 网络」），严格 NAT / 公司 / 校园网下比普通打洞更容易连通；\n" +
"Epic 网络不可用时会自动退回 P2P 打洞 / 公共服务器中继。不配置也能照常使用。\n" +
"\n" +
"【一次性准备（免费，约 5 分钟）】\n" +
"1. 打开 https://dev.epicgames.com/portal ，用 Epic 账号登录（没有就注册一个）。\n" +
"2. 新建一个组织（Organization）和一个产品（Product）。\n" +
"3. 进入该产品的「Epic Online Services」设置，找到 Product ID（产品 ID）与 Sandbox ID（沙盒 ID）；Deployment 用默认的即可得到 Deployment ID。\n" +
"4. 在产品设置里新建一个 Client（客户端，权限选 GameClient，至少勾选 Connect 与 P2P），得到 Client ID 与 Client Secret。\n" +
"5. 把这 5 个值按顺序用竖线拼成一串：ProductId|SandboxId|DeploymentId|ClientId|ClientSecret ，粘贴到下面输入框 → 点「保存并登录」。\n" +
"6. 点「复制配置串」把这串发给一起玩的朋友，对方粘贴保存一次即可（房主和朋友必须使用同一串配置）。\n" +
"\n" +
"【说明】\n" +
"· 首次保存后程序会在后台自动匿名登录 Epic 网络（设备 ID 登录，不需要 Epic 账号也能连），登录成功状态会变成「已登录 Epic 网络」。\n" +
"· 配置保存在 %APPDATA%\\PlayLink\\eos_config.txt；程序已内置 EOS 运行库（EOSSDK-Win64-Shipping.dll），无需另外安装。\n" +
"· Client Secret 只用于本机登录，只保存在你自己的电脑上。若登录失败，状态栏会给出具体原因（常见：某个 ID 填错、Client 权限不够、网络无法访问 Epic 服务）。";
        }

        void SaveEosCfg()
        {
            EosConfig cfg = EosConfig.Parse(txtEosCfg.Text);
            if (!cfg.IsComplete)
            {
                MessageBox.Show("EOS 配置串不完整。\r\n需要 5 段：ProductId|SandboxId|DeploymentId|ClientId|ClientSecret", "PlayLink", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            cfg.Save();
            txtEosCfg.Text = cfg.ToLine();
            EosRuntime rt = EosRuntime.Instance;
            if (rt.NeedsRestart(cfg))
            {
                // 本进程已用旧凭据创建过 EOS 平台：SDK 不允许同进程内更换凭据重建平台，
                // 保存配置后自动重启程序（--eos-login），新进程会用新配置直接登录。
                AppendLog(txtHostLog, "[Epic] 配置已变更，正在重启 PlayLink 以应用新的 EOS 配置...");
                try { Process.Start(new ProcessStartInfo(Application.ExecutablePath, "--eos-login")); } catch { }
                Close();
                return;
            }
            rt.Reset();
            rt.StartAsync(cfg);
            RefreshEosUi();
            AppendLog(txtHostLog, "[Epic] 已保存 EOS 配置，开始登录 Epic 网络...");
        }

        void AutoStartEosLogin()
        {
            EosConfig cfg = EosConfig.Load();
            if (!cfg.IsComplete) return;
            EosRuntime rt = EosRuntime.Instance;
            if (rt.State == EosRuntime.S_READY || rt.State == EosRuntime.S_STARTING) return;
            rt.Reset();
            rt.StartAsync(cfg);
            RefreshEosUi();
            AppendLog(txtHostLog, "[Epic] 已用保存的配置自动登录 Epic 网络...");
        }

        void RefreshEosUi()
        {
            if (lblEosStatus == null || lblEosStatus.IsDisposed) return;
            EosRuntime rt = EosRuntime.Instance;
            int st = rt.State;
            lblEosStatus.Text = "状态: " + rt.StatusText;
            if (st == EosRuntime.S_READY) lblEosStatus.ForeColor = CGood;
            else if (st == EosRuntime.S_STARTING) lblEosStatus.ForeColor = CWarn;
            else if (st == EosRuntime.S_FAILED) lblEosStatus.ForeColor = CBad;
            else lblEosStatus.ForeColor = CMuted;
            if (st == EosRuntime.S_READY)
                lblEosDetail.Text = "已登录 Epic 网络，本机 EOS 用户 ID: " + rt.Puid + "\r\n之后创建/加入房间时，只要对方也登录了 Epic 网络，就会自动优先走 Epic 网络。";
            else if (st == EosRuntime.S_FAILED)
                lblEosDetail.Text = "原因: " + rt.LastError + "\r\n修正后重新点「保存并登录」。不修复也不影响普通模式（P2P 打洞 / 服务器中继）。";
            else if (st == EosRuntime.S_IDLE)
                lblEosDetail.Text = "尚未配置 Epic 网络（可选）。不配置时使用 P2P 打洞 + 公共服务器中继。";
            else
                lblEosDetail.Text = "正在登录 Epic 网络，请稍候…";
            if (bus != null && hub != null)
            {
                if (st == EosRuntime.S_READY) SetNetStatus("● 服务器已连接 · Epic 网络已就绪", CGood);
                else if (st == EosRuntime.S_STARTING) SetNetStatus("● 服务器已连接 · Epic 登录中…", CWarn);
                else if (st == EosRuntime.S_FAILED) SetNetStatus("● 服务器已连接（Epic 未启用）", CGood);
            }
        }

        // ---------------- 高级设置页（自定义服务器 / 配置导入导出 / 一键网络诊断） ----------------
        static string BrokerDisplayText()
        {
            string bl = Settings.BrokerLine;
            string[] p = bl.Split('|');
            if (p.Length == 3) return p[0] + ":" + p[1] + (p[2] == "1" ? "|tls" : "");
            return "";
        }

        static int O2PModeIndex(string mode)
        {
            string m = (mode ?? "").ToLowerInvariant();
            if (m == Settings.O2PNodeBackup) return 1;
            if (m == Settings.O2PNodeFastP2P) return 2;
            if (m == Settings.O2PNodeCustom) return 3;
            return 0;
        }

        static string O2PModeKey(int idx)
        {
            if (idx == 1) return Settings.O2PNodeBackup;
            if (idx == 2) return Settings.O2PNodeFastP2P;
            if (idx == 3) return Settings.O2PNodeCustom;
            return Settings.O2PNodePrimary;
        }

        static string O2PModeLabel(int idx)
        {
            if (idx == 1) return "备用节点";
            if (idx == 2) return "FastP2P 实验节点";
            if (idx == 3) return "自定义节点";
            return "主节点";
        }

        void BuildAdvancedPage(Panel p)
        {
            Label l = MkLabel("高级设置 · 网络诊断 · 配置管理", 12f, FontStyle.Bold, CText);
            l.Location = new Point(20, 12);

            Label lb1 = MkLabel("私有 Relay 节点（自建 MQTT 信令/中继服务器，可选；双方填同一地址，留空使用公共中继）", 9.5f, FontStyle.Bold, CAccent);
            lb1.Location = new Point(20, 48);
            txtBroker = new TextBox();
            txtBroker.Location = new Point(20, 74); txtBroker.Size = new Size(620, 30);
            txtBroker.ForeColor = CText; txtBroker.Font = new Font("Consolas", 10f);
            txtBroker.Text = BrokerDisplayText();
            Panel brokerWrap = WrapInput(txtBroker, CPanel2, CLine, 10, 4, 8, 3, true, 9);
            btnBrokerSave = MkBtn("保存服务器", Dark(CAccent, 0.22), CAccent);
            btnBrokerSave.Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);
            btnBrokerSave.Click += delegate
            {
                string err;
                if (!Settings.SaveBrokerLine(txtBroker.Text, out err))
                {
                    MessageBox.Show("服务器地址有误：" + err, "PlayLink", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                bool cleared = txtBroker.Text.Trim().Length == 0;
                lblBrokerStatus.Text = cleared ? "已恢复使用内置公共服务器（重启软件或重连后生效）" : "已保存，重启软件或重连服务器后生效";
                lblBrokerStatus.ForeColor = CGood;
                AppendLog(txtHostLog, "[设置] " + (cleared ? "已清除自定义服务器，使用内置公共服务器" : "已保存自定义信令/中继服务器: " + txtBroker.Text.Trim() + "（重启后生效）"));
            };
            btnBrokerClear = MkBtn("恢复默认", CPanel2, CMuted);
            btnBrokerClear.Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Regular);
            btnBrokerClear.Click += delegate
            {
                string err;
                Settings.SaveBrokerLine("", out err);
                txtBroker.Text = "";
                lblBrokerStatus.Text = "已恢复使用内置公共服务器（重启软件或重连后生效）";
                lblBrokerStatus.ForeColor = CGood;
                AppendLog(txtHostLog, "[设置] 已恢复使用内置公共服务器");
            };
            lblBrokerStatus = MkLabel("私有 Relay 支持 host:port 或 host:port|tls（例如 mqtt.example.com:8883|tls）；双方填写同一节点可降低中继延迟、避免公共服务器波动", 8.5f, FontStyle.Regular, CMuted);
            lblBrokerStatus.AutoEllipsis = true; lblBrokerStatus.AutoSize = false;

            Label lbO2P = MkLabel("OpenP2P 加速通道（可选；双方选择同一线路，仅端口转发模式生效，虚拟网卡模式自动跳过）", 9.5f, FontStyle.Bold, CAccent);
            lbO2P.Location = new Point(20, 132);
            chkOpenP2P = new CheckBox();
            chkOpenP2P.Text = "启用 OpenP2P 加速";
            chkOpenP2P.AutoSize = false;
            chkOpenP2P.ForeColor = CText; chkOpenP2P.BackColor = Color.Transparent;
            chkOpenP2P.Font = new Font("Microsoft YaHei UI", 9f);
            chkOpenP2P.Checked = Settings.OpenP2PEnabled;
            cmbO2PMode = new DarkCombo();
            cmbO2PMode.Items.Add("主节点（免 Token）");
            cmbO2PMode.Items.Add("备用节点（免 Token）");
            cmbO2PMode.Items.Add("FastP2P 实验节点");
            cmbO2PMode.Items.Add("自定义 Token/服务器");
            cmbO2PMode.SelectedIndex = O2PModeIndex(Settings.OpenP2PMode);
            txtO2PToken = new TextBox();
            txtO2PToken.Location = new Point(20, 154); txtO2PToken.Size = new Size(220, 30);
            txtO2PToken.ForeColor = CText; txtO2PToken.Font = new Font("Consolas", 10f);
            txtO2PToken.Text = Settings.OpenP2PToken;
            Panel o2pTokenWrap = WrapInput(txtO2PToken, CPanel2, CLine, 10, 4, 8, 3, true, 9);
            txtO2PHost = new TextBox();
            txtO2PHost.Location = new Point(20, 154); txtO2PHost.Size = new Size(150, 30);
            txtO2PHost.ForeColor = CText; txtO2PHost.Font = new Font("Consolas", 10f);
            txtO2PHost.Text = Settings.OpenP2PHost;
            Panel o2pHostWrap = WrapInput(txtO2PHost, CPanel2, CLine, 10, 4, 8, 3, true, 9);
            txtO2PNode = new TextBox();
            txtO2PNode.Location = new Point(20, 154); txtO2PNode.Size = new Size(150, 30);
            txtO2PNode.ForeColor = CText; txtO2PNode.Font = new Font("Consolas", 10f);
            txtO2PNode.Text = Settings.OpenP2PNode;
            CueBanner.Attach(txtO2PToken, "Token（纯数字）");
            CueBanner.Attach(txtO2PHost, "服务器地址（默认 api.openp2p.cn）");
            CueBanner.Attach(txtO2PNode, "节点名（留空自动生成）");
            Panel o2pNodeWrap = WrapInput(txtO2PNode, CPanel2, CLine, 10, 4, 8, 3, true, 9);
            btnO2PSave = MkBtn("保存加速设置", Dark(CAccent2, 0.22), CAccent2);
            btnO2PSave.Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);
            lblO2PStatus = MkLabel("", 8.5f, FontStyle.Regular, CMuted);
            lblO2PStatus.AutoEllipsis = true; lblO2PStatus.AutoSize = false;
            btnFastUpdate = MkBtn("检查 FastP2P 更新", Dark(CAccent, 0.16), CAccent);
            btnFastUpdate.Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Regular);
            btnFastUpdate.Click += delegate { CheckFastP2PUpdateUi(); };

            Label lbEt = MkLabel("EasyTier 虚拟局域网（可选，实验；与内置虚拟网卡二选一，需右键以管理员身份运行）", 9.5f, FontStyle.Bold, CAccent);
            chkEasyTier = new CheckBox();
            chkEasyTier.Text = "启用 EasyTier 虚拟局域网";
            chkEasyTier.AutoSize = false;
            chkEasyTier.ForeColor = CText; chkEasyTier.BackColor = Color.Transparent;
            chkEasyTier.Font = new Font("Microsoft YaHei UI", 9f);
            chkEasyTier.Checked = Settings.EasyTierEnabled;
            txtEtPeer = new TextBox();
            txtEtPeer.Location = new Point(20, 154); txtEtPeer.Size = new Size(220, 30);
            txtEtPeer.ForeColor = CText; txtEtPeer.Font = new Font("Consolas", 10f);
            txtEtPeer.Text = Settings.EasyTierPeer;
            CueBanner.Attach(txtEtPeer, "公共节点（默认 tcp://p.gldhn.top:11010）");
            Panel etPeerWrap = WrapInput(txtEtPeer, CPanel2, CLine, 10, 4, 8, 3, true, 9);
            Button btnEtSave = MkBtn("保存 EasyTier 设置", Dark(CAccent2, 0.22), CAccent2);
            btnEtSave.Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);
            lblEtStatus = MkLabel("", 8.5f, FontStyle.Regular, CMuted);
            lblEtStatus.AutoEllipsis = true; lblEtStatus.AutoSize = false;
            Action syncEtUi = delegate
            {
                if (!chkEasyTier.Checked)
                    lblEtStatus.Text = "未启用 EasyTier！";
                else if (!EasyTierManager.IsAdministrator())
                    lblEtStatus.Text = "已勾选 EasyTier：当前不是管理员身份，启动房间时会失败并回退原有通道；请右键「以管理员身份运行」";
                else
                    lblEtStatus.Text = "EasyTier v" + EasyTierManager.Version + "：房主 10.126.126.1、朋友 10.126.126.2+，双方启用后加入房间自动组网（游戏内连 10.126.126.1:端口）；启用时跳过 OpenP2P";
                if (!chkEasyTier.Checked) lblEtStatus.Text = "未启用 EasyTier 虚拟局域网";
            };
            chkEasyTier.CheckedChanged += delegate { syncEtUi(); };
            syncEtUi();
            btnEtSave.Click += delegate
            {
                string eerr;
                if (!Settings.SaveEasyTier(chkEasyTier.Checked, txtEtPeer.Text, out eerr))
                {
                    MessageBox.Show("EasyTier 设置有误：" + eerr, "PlayLink", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                syncEtUi();
                if (chkEasyTier.Checked)
                {
                    lblEtStatus.Text = "已保存并启用 EasyTier（公共节点: " + Settings.EasyTierPeer + "）；双方创建/加入房间后自动组网，需管理员权限";
                    AppendLog(txtHostLog, "[设置] 已启用 EasyTier 虚拟局域网（公共节点: " + Settings.EasyTierPeer + "）");
                }
                else
                {
                    lblEtStatus.Text = "已关闭 EasyTier 虚拟局域网";
                    AppendLog(txtHostLog, "[设置] 已关闭 EasyTier 虚拟局域网");
                }
                lblEtStatus.ForeColor = CGood;
            };

            Action syncO2PUi = delegate
            {
                bool custom = O2PModeKey(cmbO2PMode.SelectedIndex) == Settings.O2PNodeCustom;
                txtO2PToken.Enabled = custom;
                txtO2PHost.Enabled = custom;
                if (!chkOpenP2P.Checked)
                    lblO2PStatus.Text = "未启用 OpenP2P，继续使用原有直连 / Epic / 中继通道";
                else if (custom)
                    lblO2PStatus.Text = "自定义节点：填写自己的 OpenP2P Token（console.openp2p.cn「我的」获取）和服务器地址（默认 api.openp2p.cn）";
                else if (O2PModeKey(cmbO2PMode.SelectedIndex) == Settings.O2PNodeFastP2P)
                    lblO2PStatus.Text = "FastP2P 实验节点：当前核心 v" + OpenP2PManager.ActiveFastVersion + "（内置基准 v" + OpenP2PManager.FastVersion + "），双方必须选择同一线路；不稳定时可切回主节点";
                else
                    lblO2PStatus.Text = "当前线路：" + O2PModeLabel(cmbO2PMode.SelectedIndex) + "（借用 OPL 公开节点，免填 Token；双方必须选择同一线路，节点名 8~31 字符，留空自动生成）";
            };
            cmbO2PMode.SelectedIndexChanged += delegate { syncO2PUi(); };
            chkOpenP2P.CheckedChanged += delegate { syncO2PUi(); };
            syncO2PUi();

            btnO2PSave.Click += delegate
            {
                string mode = O2PModeKey(cmbO2PMode.SelectedIndex);
                string oerr;
                if (!Settings.SaveOpenP2P(chkOpenP2P.Checked, mode, txtO2PToken.Text, txtO2PHost.Text, txtO2PNode.Text, out oerr))
                {
                    MessageBox.Show("OpenP2P 设置有误：" + oerr, "PlayLink", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                syncO2PUi();
                if (chkOpenP2P.Checked)
                {
                    string node = OpenP2PManager.DefaultNodeName;
                    lblO2PStatus.Text = "已保存并启用：" + OpenP2PManager.ModeDisplayName(mode) + "，本机节点名 " + node + "（双方需选择同一线路；创建/加入房间后生效）";
                    AppendLog(txtHostLog, "[设置] 已启用 OpenP2P 加速（" + OpenP2PManager.ModeDisplayName(mode) + "），本机节点名: " + node);
                }
                else
                {
                    lblO2PStatus.Text = "已关闭 OpenP2P 加速，继续使用原有直连 / Epic / 中继通道";
                    AppendLog(txtHostLog, "[设置] 已关闭 OpenP2P 加速");
                }
                lblO2PStatus.ForeColor = CGood;
            };

            btnCheckUpdate = MkBtn("检查更新", Dark(CAccent2, 0.22), CAccent2);
            btnCheckUpdate.Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);
            btnCheckUpdate.Click += delegate { CheckForUpdatesUi(); };
            lblUpdateStatus = MkLabel("应用更新：当前版本 v" + AppInfo.Version + "（启动时自动检测 GitHub 更新并询问是否更新）", 8.5f, FontStyle.Regular, CMuted);
            lblUpdateStatus.AutoEllipsis = true; lblUpdateStatus.AutoSize = false;

            Label lb2 = MkLabel("配置导入 / 导出 / 诊断包", 9.5f, FontStyle.Bold, CAccent);
            lb2.Location = new Point(20, 250);
            btnCfgExport = MkBtn("导出配置", CPanel2, CText);
            btnCfgExport.Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Regular);
            btnCfgExport.Click += delegate
            {
                using (SaveFileDialog dlg = new SaveFileDialog())
                {
                    dlg.Filter = "PlayLink 配置 (*.plcfg)|*.plcfg|文本文件 (*.txt)|*.txt";
                    dlg.InitialDirectory = PlayPaths.Diagnostics;
                    dlg.FileName = "PlayLink_config_" + DateTime.Now.ToString("yyyyMMdd") + ".plcfg";
                    if (dlg.ShowDialog(this) != DialogResult.OK) return;
                    try
                    {
                        System.IO.File.WriteAllText(dlg.FileName, Settings.ExportConfig(), new UTF8Encoding(false));
                        AppendLog(txtHostLog, "[配置] 已导出到 " + dlg.FileName);
                    }
                    catch (Exception ex) { MessageBox.Show("导出失败：" + ex.Message, "PlayLink", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
                }
            };
            btnCfgImport = MkBtn("导入配置", CPanel2, CText);
            btnCfgImport.Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Regular);
            btnCfgImport.Click += delegate
            {
                using (OpenFileDialog dlg = new OpenFileDialog())
                {
                    dlg.Filter = "PlayLink 配置 (*.plcfg;*.txt)|*.plcfg;*.txt|所有文件 (*.*)|*.*";
                    if (dlg.ShowDialog(this) != DialogResult.OK) return;
                    try
                    {
                        string err;
                        int n = Settings.ImportConfig(System.IO.File.ReadAllText(dlg.FileName, Encoding.UTF8), out err);
                        if (n <= 0) { MessageBox.Show("导入失败：" + (err ?? "未知错误"), "PlayLink", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
                        Presets.ReloadCloud();
                        string cur = SelectedPresetName();
                        RefreshPresetCombo(cur);
                        RefreshPresetTable();
                        txtBroker.Text = BrokerDisplayText();
                        chkOpenP2P.Checked = Settings.OpenP2PEnabled;
                        cmbO2PMode.SelectedIndex = O2PModeIndex(Settings.OpenP2PMode);
                        txtO2PToken.Text = Settings.OpenP2PToken;
                        txtO2PHost.Text = Settings.OpenP2PHost;
                        txtO2PNode.Text = Settings.OpenP2PNode;
                        chkEasyTier.Checked = Settings.EasyTierEnabled;
                        txtEtPeer.Text = Settings.EasyTierPeer;
                        AppendLog(txtHostLog, "[配置] 已导入 " + n + " 项配置（预设已立即刷新；EOS/服务器/OpenP2P/EasyTier 等其余配置重启软件后生效）");
                        MessageBox.Show("已导入 " + n + " 项配置。预设列表已立即刷新；EOS 配置与自定义服务器请重启软件后生效。", "PlayLink", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    }
                    catch (Exception ex) { MessageBox.Show("导入失败：" + ex.Message, "PlayLink", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
                }
            };
            btnBundle = MkBtn("导出诊断包（日志+状态）", Dark(CAccent, 0.16), CAccent);
            btnBundle.Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Regular);
            btnBundle.Click += delegate { ExportDiagBundle(); };

            Label lb3 = MkLabel("一键网络诊断（本机网卡/IPv6、STUN、NAT 类型、UPnP/NAT-PMP、私有 Relay/公共服务器延迟）", 9.5f, FontStyle.Bold, CAccent);
            lb3.Location = new Point(20, 312);
            btnDiagRun = MkBtn("开始诊断", CAccent, Color.FromArgb(6, 14, 28));
            btnDiagRun.Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);
            btnDiagRun.Click += delegate { RunDiagnosticsUi(); };
            btnDiagSave = MkBtn("保存诊断报告", CPanel2, CText);
            btnDiagSave.Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Regular);
            btnDiagSave.Click += delegate
            {
                if (txtDiag.Text.Trim().Length == 0) return;
                using (SaveFileDialog dlg = new SaveFileDialog())
                {
                    dlg.Filter = "文本文件 (*.txt)|*.txt";
                    dlg.InitialDirectory = PlayPaths.Diagnostics;
                    dlg.FileName = "PlayLink_diag_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".txt";
                    if (dlg.ShowDialog(this) != DialogResult.OK) return;
                    try { System.IO.File.WriteAllText(dlg.FileName, txtDiag.Text, new UTF8Encoding(false)); AppendLog(txtHostLog, "[诊断] 报告已保存: " + dlg.FileName); }
                    catch (Exception ex) { MessageBox.Show("保存失败：" + ex.Message, "PlayLink", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
                }
            };
            txtDiag = new TextBox();
            txtDiag.Multiline = true; txtDiag.ReadOnly = true; txtDiag.ScrollBars = ScrollBars.None; txtDiag.BorderStyle = BorderStyle.None;
            txtDiag.BackColor = CPanel; txtDiag.ForeColor = CText; txtDiag.Font = new Font("Consolas", 9.5f);
            txtDiag.Text = "点击「开始诊断」检测当前网络环境（含 NAT 类型与私有 Relay 延迟，约 8~12 秒）。";
            HookScroll(txtDiag);
            Panel diagWrap = WrapInput(txtDiag, CPanel, CLine, 12, 10, 4, 10, false, 12);
            diagWrap.Name = "diagWrap";

            p.Controls.Add(l); p.Controls.Add(lb1); p.Controls.Add(brokerWrap); p.Controls.Add(btnBrokerSave); p.Controls.Add(btnBrokerClear);
            p.Controls.Add(lblBrokerStatus);
            p.Controls.Add(lbO2P); p.Controls.Add(chkOpenP2P); p.Controls.Add(cmbO2PMode); p.Controls.Add(o2pTokenWrap); p.Controls.Add(o2pHostWrap); p.Controls.Add(o2pNodeWrap); p.Controls.Add(btnO2PSave); p.Controls.Add(lblO2PStatus); p.Controls.Add(btnFastUpdate);
            p.Controls.Add(lbEt); p.Controls.Add(chkEasyTier); p.Controls.Add(etPeerWrap); p.Controls.Add(btnEtSave); p.Controls.Add(lblEtStatus);
            p.Controls.Add(btnCheckUpdate); p.Controls.Add(lblUpdateStatus);
            p.Controls.Add(lb2); p.Controls.Add(btnCfgExport); p.Controls.Add(btnCfgImport); p.Controls.Add(btnBundle);
            p.Controls.Add(lb3); p.Controls.Add(btnDiagRun); p.Controls.Add(btnDiagSave); p.Controls.Add(diagWrap);

            EventHandler lay = delegate
            {
                int w = p.ClientSize.Width, h = p.ClientSize.Height;
                if (w < 100 || h < 100 || txtDiag == null) return;
                int m = 20;
                // 全部从上往下按控件实际文字高度顺序排版：不同 DPI/字体缩放下都不会重叠
                int y = 40;
                lb1.SetBounds(m, y, Math.Max(200, w - 2 * m), lb1.Height);
                y = lb1.Bottom + 6;
                int saveW = 108;
                int bw = Math.Max(220, w - 2 * m - saveW - 108 - 16);
                brokerWrap.SetBounds(m, y, bw, 34);
                btnBrokerSave.SetBounds(m + bw + 8, y - 1, saveW, 34);
                btnBrokerClear.SetBounds(m + bw + 8 + saveW + 8, y - 1, 100, 34);
                y += 38;
                int bsH = Math.Max(20, lblBrokerStatus.PreferredHeight);
                lblBrokerStatus.SetBounds(m, y, Math.Max(200, w - 2 * m), bsH);
                y += bsH + 12;
                lbO2P.SetBounds(m, y, Math.Max(200, w - 2 * m), lbO2P.Height);
                y = lbO2P.Bottom + 6;
                int o2pSaveW = 110;
                int boxStart = m + 172 + 175 + 8;
                int boxEnd = w - m - o2pSaveW - 8;
                int boxAvail = Math.Max(220, boxEnd - boxStart);
                int hostW = Math.Max(90, boxAvail * 26 / 100);
                int nodeW = Math.Max(95, boxAvail * 19 / 100);
                int tokenW = Math.Max(110, boxAvail - hostW - nodeW - 16);
                chkOpenP2P.SetBounds(m, y + 4, 168, 26);
                cmbO2PMode.SetBounds(m + 172, y, 175, 34);
                o2pTokenWrap.SetBounds(boxStart, y, tokenW, 34);
                o2pHostWrap.SetBounds(boxStart + tokenW + 8, y, hostW, 34);
                o2pNodeWrap.SetBounds(boxStart + tokenW + hostW + 16, y, nodeW, 34);
                btnO2PSave.SetBounds(w - m - o2pSaveW, y, o2pSaveW, 34);
                y += 38;
                int fastBtnW = 152;
                int osH = Math.Max(20, lblO2PStatus.PreferredHeight);
                lblO2PStatus.SetBounds(m, y + 6, Math.Max(200, w - 2 * m - fastBtnW - 12), osH);
                btnFastUpdate.SetBounds(w - m - fastBtnW, y, fastBtnW, 32);
                y += Math.Max(osH + 6, 32) + 12;
                lbEt.SetBounds(m, y, Math.Max(200, w - 2 * m), lbEt.Height);
                y = lbEt.Bottom + 6;
                int etSaveW = 138;
                chkEasyTier.SetBounds(m, y + 4, 190, 26);
                etPeerWrap.SetBounds(m + 196, y, Math.Max(180, w - 2 * m - 196 - etSaveW - 28), 34);
                btnEtSave.SetBounds(w - m - etSaveW - 20, y, etSaveW, 34);
                y += 38;
                int esH = Math.Max(20, lblEtStatus.PreferredHeight);
                lblEtStatus.SetBounds(m, y, Math.Max(200, w - 2 * m), esH);
                y += esH + 10;
                btnCheckUpdate.SetBounds(m, y, 120, 32);
                lblUpdateStatus.SetBounds(m + 130, y + Math.Max(0, (32 - Math.Max(20, lblUpdateStatus.PreferredHeight)) / 2), Math.Max(120, w - 2 * m - 130), Math.Max(20, lblUpdateStatus.PreferredHeight));
                y += 32 + 12;
                lb2.SetBounds(m, y, Math.Max(200, w - 2 * m), lb2.Height);
                y = lb2.Bottom + 6;
                btnCfgExport.SetBounds(m, y, 120, 32);
                btnCfgImport.SetBounds(m + 130, y, 120, 32);
                btnBundle.SetBounds(m + 260, y, 210, 32);
                y += 32 + 12;
                lb3.SetBounds(m, y, Math.Max(200, w - 2 * m), lb3.Height);
                y = lb3.Bottom + 6;
                btnDiagRun.SetBounds(m, y, 130, 32);
                btnDiagSave.SetBounds(m + 140, y, 140, 32);
                y += 32 + 8;
                diagWrap.SetBounds(m, y, Math.Max(200, w - 2 * m), Math.Max(38, h - y - 10));
                RefreshScrollBar(txtDiag);
            };
            p.Resize += lay;
            p.VisibleChanged += delegate { if (p.Visible) lay(p, EventArgs.Empty); };
            lay(p, EventArgs.Empty);
        }

        void RunDiagnosticsUi()
        {
            if (btnDiagRun == null || !btnDiagRun.Enabled) return;
            btnDiagRun.Enabled = false; btnDiagRun.Text = "诊断中…";
            txtDiag.Text = "正在诊断（STUN / NAT 类型 / UPnP / 私有 Relay 连通性，约 8~12 秒）…\r\n";
            AppendLog(txtHostLog, "[诊断] 开始网络诊断…");
            Thread th = new Thread(delegate ()
            {
                string rep = "";
                try { rep = NetDiag.Run(delegate (string s) { AppendLog(txtHostLog, s); }); }
                catch (Exception ex) { rep = "诊断异常: " + ex.Message; }
                UiInvoke(delegate
                {
                    if (btnDiagRun != null) { btnDiagRun.Enabled = true; btnDiagRun.Text = "开始诊断"; }
                    txtDiag.Text = rep.Replace("\r", "").Replace("\n", "\r\n");
                    RefreshScrollBar(txtDiag);
                    txtDiag.SelectionStart = 0; txtDiag.SelectionLength = 0; txtDiag.ScrollToCaret();
                    AppendLog(txtHostLog, "[诊断] 诊断完成，报告已显示在「高级设置」页");
                });
            });
            th.IsBackground = true;
            th.Start();
        }

        void BeginDownloadUpdate(UpdateInfo info)
        {
            if (btnCheckUpdate != null) { btnCheckUpdate.Enabled = false; btnCheckUpdate.Text = "下载中…"; }
            if (lblUpdateStatus != null) { lblUpdateStatus.Text = "正在下载 v" + info.Version + "…"; lblUpdateStatus.ForeColor = CWarn; }
            AppendLog(txtHostLog, "[更新] 开始下载 v" + info.Version + "：" + info.Url);
            Thread dl = new Thread(delegate ()
            {
                string path, derr;
                bool ok = Updater.Download(info, out path, out derr);
                UiInvoke(delegate
                {
                    if (!ok)
                    {
                        if (btnCheckUpdate != null) { btnCheckUpdate.Enabled = true; btnCheckUpdate.Text = "检查更新"; }
                        if (lblUpdateStatus != null) { lblUpdateStatus.Text = "下载更新失败：" + (derr ?? "未知错误"); lblUpdateStatus.ForeColor = CBad; }
                        AppendLog(txtHostLog, "[更新] 下载失败：" + (derr ?? "未知错误"));
                        return;
                    }
                    if (!string.IsNullOrEmpty(info.Sha256)) AppendLog(txtHostLog, "[更新] 更新包 SHA-256 校验通过");
                    string rerr;
                    if (!Updater.LaunchReplace(path, out rerr))
                    {
                        if (btnCheckUpdate != null) { btnCheckUpdate.Enabled = true; btnCheckUpdate.Text = "检查更新"; }
                        if (lblUpdateStatus != null) { lblUpdateStatus.Text = "启动更新失败：" + (rerr ?? "未知错误"); lblUpdateStatus.ForeColor = CBad; }
                        AppendLog(txtHostLog, "[更新] 启动替换失败：" + (rerr ?? "未知错误"));
                        return;
                    }
                    if (lblUpdateStatus != null) { lblUpdateStatus.Text = "下载完成，正在重启并应用 v" + info.Version + "…"; lblUpdateStatus.ForeColor = CGood; }
                    AppendLog(txtHostLog, "[更新] 下载完成，正在重启应用新版本 v" + info.Version);
                    MessageBox.Show("更新包已下载并校验通过。点击「确定」后软件将自动关闭、替换为新版本并重启。", "PlayLink 应用更新", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    Close();
                });
            });
            dl.IsBackground = true;
            dl.Start();
        }

        void PromptAndMaybeDownloadUpdate(UpdateInfo info, bool auto)
        {
            if (lblUpdateStatus != null)
            {
                lblUpdateStatus.Text = (auto ? "自动检测到新版本 v" : "发现新版本 v") + info.Version + "（当前 v" + AppInfo.Version + "）";
                lblUpdateStatus.ForeColor = CWarn;
            }
            AppendLog(txtHostLog, "[更新] " + (auto ? "自动检测到新版本 v" : "发现新版本 v") + info.Version + "（当前 v" + AppInfo.Version + "）");
            string msg = (auto ? "自动检测到 PlayLink 新版本 v" : "发现新版本 v") + info.Version + "（当前 v" + AppInfo.Version + "）";
            if (!string.IsNullOrEmpty(info.Notes)) msg += "\r\n\r\n更新说明：\r\n" + info.Notes;
            msg += "\r\n\r\n是否立即下载并自动重启更新？\r\n（选择「否」将继续使用当前版本）";
            if (MessageBox.Show(msg, "PlayLink 应用更新", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            {
                AppendLog(txtHostLog, "[更新] 已跳过 v" + info.Version + "，继续使用当前版本");
                return;
            }
            BeginDownloadUpdate(info);
        }

        void StartAutoUpdateCheck()
        {
            if (autoUpdateChecked) return;
            autoUpdateChecked = true;
            Thread th = new Thread(delegate ()
            {
                Thread.Sleep(1500);
                string err;
                UpdateInfo info = Updater.Check(Updater.ResolveUrl(), out err);
                UiInvoke(delegate
                {
                    if (info == null)
                    {
                        AppendLog(txtHostLog, "[更新] 自动检查更新失败（不影响使用）：" + (err ?? "网络不可用"));
                        return;
                    }
                    if (!info.HasUpdate)
                    {
                        if (lblUpdateStatus != null)
                        {
                            lblUpdateStatus.Text = "当前已是最新版本 v" + AppInfo.Version + "（启动自动检测：" + DateTime.Now.ToString("HH:mm") + "）";
                            lblUpdateStatus.ForeColor = CGood;
                        }
                        AppendLog(txtHostLog, "[更新] 启动自动检查：当前已是最新版本 v" + AppInfo.Version);
                        return;
                    }
                    PromptAndMaybeDownloadUpdate(info, true);
                });
            });
            th.IsBackground = true;
            th.Start();
            Thread fth = new Thread(delegate ()
            {
                Thread.Sleep(4500); // 错峰：避免和启动更新/预设同步/Epic 登录同时抢资源
                string ferr;
                string fcur = OpenP2PManager.ActiveFastVersion;
                FastP2PUpdateInfo fi = FastP2PUpdater.Check(fcur, out ferr);
                if (fi == null)
                {
                    AppendLog(txtHostLog, "[FastP2P] 启动自动检查核心更新失败（不影响使用）：" + (ferr ?? "网络不可用"));
                    return;
                }
                if (!fi.HasUpdate) return;
                UiInvoke(delegate () { PromptAndInstallFastP2PUpdate(fi, fcur, true); });
            });
            fth.IsBackground = true;
            fth.Start();
        }

        void StartAutoPresetSync()
        {
            if (autoPresetSynced) return;
            autoPresetSynced = true;
            Thread th = new Thread(delegate ()
            {
                Thread.Sleep(2400); // 错峰：等窗口首屏与 Epic 登录先完成
                string url = PresetCloud.ResolveUrl(null);
                if (string.IsNullOrEmpty(url)) return;
                string err;
                int n = PresetCloud.Update(url, out err);
                UiInvoke(delegate
                {
                    if (n <= 0)
                    {
                        AppendLog(txtHostLog, "[预设] 启动自动同步失败（使用内置/上次缓存）：" + (err ?? "网络不可用"));
                        return;
                    }
                    string curName = SelectedPresetName();
                    Presets.ReloadCloud();
                    RefreshPresetCombo(curName);
                    RefreshPresetTable();
                    RefreshCloudLabel();
                    AppendLog(txtHostLog, "[预设] 已自动从 GitHub 同步 " + n + " 条预设");
                });
            });
            th.IsBackground = true;
            th.Start();
        }

        void PromptAndInstallFastP2PUpdate(FastP2PUpdateInfo info, string cur, bool auto)
        {
            if (info == null) return;
            if (lblO2PStatus != null)
            {
                lblO2PStatus.Text = (auto ? "启动自动检测到" : "发现") + " FastP2P 核心新版本 v" + info.Version + "（当前 v" + cur + "）";
                lblO2PStatus.ForeColor = CWarn;
            }
            AppendLog(txtHostLog, "[FastP2P] " + (auto ? "启动自动检测到" : "发现") + "核心新版本 v" + info.Version + "（当前 v" + cur + "）");
            string msg = (auto ? "启动自动检测到 FastP2P 核心新版本 v" : "发现 FastP2P 核心新版本 v") + info.Version + "（当前 v" + cur + "）。\r\n\r\n是否立即下载并安装？\r\n（仅更新 FastP2P 加速核心，不改动 PlayLink 本体；下次创建/加入房间时自动使用新核心）";
            if (MessageBox.Show(msg, "FastP2P 核心更新", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            {
                AppendLog(txtHostLog, "[FastP2P] 已跳过核心 v" + info.Version);
                if (lblO2PStatus != null) { lblO2PStatus.Text = "已跳过 FastP2P 核心 v" + info.Version + "，继续使用当前 v" + cur; lblO2PStatus.ForeColor = CMuted; }
                return;
            }
            if (btnFastUpdate != null) { btnFastUpdate.Enabled = false; btnFastUpdate.Text = "下载中…"; }
            if (lblO2PStatus != null) { lblO2PStatus.Text = "正在下载 FastP2P 核心 v" + info.Version + "…"; lblO2PStatus.ForeColor = CWarn; }
            Thread dl = new Thread(delegate ()
            {
                string path, derr;
                bool ok = FastP2PUpdater.Install(info, out path, out derr, delegate (string s) { AppendLog(txtHostLog, s); });
                UiInvoke(delegate ()
                {
                    if (btnFastUpdate != null) { btnFastUpdate.Enabled = true; btnFastUpdate.Text = "检查 FastP2P 更新"; }
                    if (!ok)
                    {
                        if (lblO2PStatus != null) { lblO2PStatus.Text = "FastP2P 核心更新失败：" + (derr ?? "未知错误"); lblO2PStatus.ForeColor = CBad; }
                        AppendLog(txtHostLog, "[FastP2P] 核心更新失败：" + (derr ?? "未知错误"));
                        return;
                    }
                    string now = OpenP2PManager.ActiveFastVersion;
                    if (lblO2PStatus != null) { lblO2PStatus.Text = "FastP2P 核心已更新到 v" + now + "（下次创建/加入房间自动生效）"; lblO2PStatus.ForeColor = CGood; }
                    AppendLog(txtHostLog, "[FastP2P] 核心已更新到 v" + now + "，下次创建/加入房间自动生效");
                    MessageBox.Show("FastP2P 核心 v" + now + " 已下载并校验通过。\r\n下次创建或加入房间时会自动使用新核心。", "FastP2P 核心更新", MessageBoxButtons.OK, MessageBoxIcon.Information);
                });
            });
            dl.IsBackground = true;
            dl.Start();
        }

        void CheckFastP2PUpdateUi()
        {
            if (btnFastUpdate == null || !btnFastUpdate.Enabled) return;
            btnFastUpdate.Enabled = false; btnFastUpdate.Text = "检查中…";
            if (lblO2PStatus != null) { lblO2PStatus.Text = "正在检查 FastP2P 核心更新…"; lblO2PStatus.ForeColor = CMuted; }
            Thread th = new Thread(delegate ()
            {
                string cur = OpenP2PManager.ActiveFastVersion;
                string err;
                FastP2PUpdateInfo info = FastP2PUpdater.Check(cur, out err);
                UiInvoke(delegate ()
                {
                    if (btnFastUpdate != null) { btnFastUpdate.Enabled = true; btnFastUpdate.Text = "检查 FastP2P 更新"; }
                    if (info == null)
                    {
                        if (lblO2PStatus != null) { lblO2PStatus.Text = "FastP2P 核心检查更新失败：" + (err ?? "网络不可用"); lblO2PStatus.ForeColor = CBad; }
                        AppendLog(txtHostLog, "[FastP2P] 检查核心更新失败：" + (err ?? "网络不可用"));
                        return;
                    }
                    if (!info.HasUpdate)
                    {
                        if (lblO2PStatus != null) { lblO2PStatus.Text = "FastP2P 核心 v" + cur + " 已是最新版本（内置基准 v" + OpenP2PManager.FastVersion + "）"; lblO2PStatus.ForeColor = CGood; }
                        AppendLog(txtHostLog, "[FastP2P] 核心已是最新版本 v" + cur + "（清单版本 v" + info.Version + "）");
                        return;
                    }
                    PromptAndInstallFastP2PUpdate(info, cur, false);
                });
            });
            th.IsBackground = true;
            th.Start();
        }

        void CheckForUpdatesUi()
        {
            if (btnCheckUpdate == null || !btnCheckUpdate.Enabled) return;
            string url = Updater.ResolveUrl();
            if (string.IsNullOrEmpty(url))
            {
                url = PromptText("应用更新清单地址",
                    "请输入更新清单地址（文本或 JSON：version=新版本号、url=PlayLink.exe 下载地址、sha256=可选校验值、notes=更新说明）：",
                    "https://");
                if (string.IsNullOrEmpty(url)) return;
                Settings.UpdateUrl = url;
            }
            btnCheckUpdate.Enabled = false; btnCheckUpdate.Text = "检查中…";
            lblUpdateStatus.Text = "正在检查更新…"; lblUpdateStatus.ForeColor = CMuted;
            string useUrl = url;
            Thread th = new Thread(delegate ()
            {
                string err;
                UpdateInfo info = Updater.Check(useUrl, out err);
                UiInvoke(delegate
                {
                    btnCheckUpdate.Enabled = true; btnCheckUpdate.Text = "检查更新";
                    if (info == null)
                    {
                        lblUpdateStatus.Text = "检查更新失败：" + (err ?? "未知错误");
                        lblUpdateStatus.ForeColor = CBad;
                        AppendLog(txtHostLog, "[更新] 检查失败：" + (err ?? "未知错误"));
                        return;
                    }
                    if (!info.HasUpdate)
                    {
                        lblUpdateStatus.Text = "当前已是最新版本 v" + AppInfo.Version + "（最新 v" + info.Version + "）";
                        lblUpdateStatus.ForeColor = CGood;
                        AppendLog(txtHostLog, "[更新] 当前已是最新版本 v" + AppInfo.Version);
                        return;
                    }
                    PromptAndMaybeDownloadUpdate(info, false);
                });
            });
            th.IsBackground = true;
            th.Start();
        }

        void ExportDiagBundle()
        {
            using (SaveFileDialog dlg = new SaveFileDialog())
            {
                dlg.Filter = "文本文件 (*.txt)|*.txt";
                dlg.InitialDirectory = PlayPaths.Diagnostics;
                dlg.FileName = "PlayLink_bundle_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".txt";
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("PlayLink 诊断包 v" + AppInfo.Version + "  " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                sb.AppendLine("OS: " + Environment.OSVersion + " / .NET " + Environment.Version);
                sb.AppendLine("EOS: ready=" + EosRuntime.Instance.IsReady + " puid=" + EosRuntime.Instance.Puid + " err=" + EosRuntime.Instance.LastError);
                sb.AppendLine("Bus: connected=" + (bus != null && bus.Connected) + " broker=" + (bus != null ? bus.BrokerName : ""));
                sb.AppendLine("Host: active=" + (host != null) + (host != null ? " code=" + host.Code + " ports=" + host.PortSpec + " vnic=" + host.VnicActive + " eos=" + (host.EosPuid.Length > 0) + " connected=" + host.ConnectedCount + " quality=" + host.QualitySummary() : ""));
                sb.AppendLine("Guest: state=" + (guest != null ? guest.State + " " + guest.StateText + " transport=" + guest.Transport + " vnic=" + guest.VnicActive : "idle"));
                sb.AppendLine("──────────────── 房主日志 ────────────────");
                sb.AppendLine(txtHostLog != null ? txtHostLog.Text : "");
                sb.AppendLine("──────────────── 加入日志 ────────────────");
                sb.AppendLine(txtJoinLog != null ? txtJoinLog.Text : "");
                try
                {
                    System.IO.File.WriteAllText(dlg.FileName, sb.ToString(), new UTF8Encoding(false));
                    AppendLog(txtHostLog, "[诊断] 诊断包已导出到 " + dlg.FileName);
                    MessageBox.Show("诊断包已导出，可发给朋友或开发者协助排查。", "PlayLink", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                catch (Exception ex) { MessageBox.Show("导出失败：" + ex.Message, "PlayLink", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
            }
        }

        void BuildGuidePage(Panel p)
        {
            Label l = MkLabel("使用说明", 12f, FontStyle.Bold, CText);
            l.Location = new Point(20, 12);
            TextBox t = new TextBox();
            t.Multiline = true; t.ReadOnly = true; t.ScrollBars = ScrollBars.None; t.BorderStyle = BorderStyle.None;
            t.BackColor = CPanel; t.ForeColor = CText; t.Font = new Font("Microsoft YaHei UI", 9f);
            t.WordWrap = true;
            t.Text = GuideText().Replace("\r", "").Replace("\n", "\r\n");
            HookScroll(t);
            hostGuide = WrapInput(t, CPanel, CLine, 12, 8, 4, 8, false, 12);
            p.Controls.Add(l); p.Controls.Add(hostGuide);
            EventHandler lay = delegate
            {
                if (p.ClientSize.Width < 100 || p.ClientSize.Height < 100 || hostGuide == null) return;
                hostGuide.SetBounds(20, 40, Math.Max(200, p.ClientSize.Width - 40), Math.Max(80, p.ClientSize.Height - 50));
                RefreshScrollBar(t);
                ScrollBoxToTop(t);
            };
            p.Resize += lay;
            lay(p, EventArgs.Empty);
            // 页签首次显示时父容器尺寸才确定，这里再补一次布局并回到顶部
            p.VisibleChanged += delegate { if (p.Visible) lay(p, EventArgs.Empty); };
        }

        static string GuideText()
        {
            return
"【它解决什么问题】\n" +
"很多联机游戏只支持「局域网联机」或「直连 IP」，不在同一个路由器下就互相看不到。\n" +
"PlayLink 把两个人之间的游戏端口打通：朋友那边的游戏连接本机 127.0.0.1，就等于连到了房主的游戏。\n" +
"支持 TCP + UDP，一个房间可以同时映射多个端口 / 端口范围，覆盖大多数局域网/直连联机游戏。\n" +
"\n" +
"【怎么用（三步）】\n" +
"1. 房主：先在游戏里创建房间/开好本地主机（游戏开始监听端口）。\n" +
"2. 房主：打开 PlayLink →「创建房间（房主）」→ 选游戏（默认自动检测运行中的游戏：自动选预设、填端口、按需勾虚拟网卡；不对可手动改）→ 点「创建房间」→ 得到 6 位房间码，发给朋友。\n" +
"3. 朋友：打开 PlayLink →「加入房间（朋友）」→ 输入房间码 → 点「加入房间」。状态变成「已连接」后，\n" +
"   在游戏里把联机地址填成面板上显示的 127.0.0.1:端口（例如 Minecraft 直接连接 127.0.0.1:25565）即可。\n" +
"\n" +
"【多人一起玩】\n" +
"房主房间码可以同时给多个朋友，每个人各自输入同一个房间码加入即可；房间码即凭证，只适合朋友之间临时开黑。\n" +
"\n" +
"【连接方式】\n" +
"· Epic 网络（可选，推荐）：在「Epic 网络」页填入 EOS 配置串并登录，双方都登录时自动优先走 Epic 官方 P2P 网络（自带穿透与全球中继）。\n" +
"· P2P 直连：未配置 Epic 网络或对方未登录时，先尝试 UDP 打洞直连（显示「P2P 直连」），延迟最低。\n" +
"· 服务器中继：打洞 / Epic 网络都不可用（严格 NAT / 公司网络等）时自动改走公共服务器中继（显示「服务器中继」），能连上、可用，延迟略高。\n" +
"\n" +
"【常见问题】\n" +
"· 提示端口被占用：关掉占用该端口的程序后重试；Windows 防火墙弹窗请勾选「专用网络」并允许。\n" +
"· 打不开 / 连不上：确认房主已点「创建房间」且没关窗口、双方都能上网；公司/校园网可能屏蔽公共服务器，可换手机热点试试。\n" +
"· 只认「局域网广播」而没地方填 IP 的游戏：在「创建房间」和「加入房间」里都勾选「启用虚拟网卡」（需以管理员身份运行 PlayLink），\n" +
"  会创建虚拟局域网 10.77.0.0/24（房主 10.77.0.1，朋友 10.77.0.2 起），游戏里选「局域网」即可看到房间、能走广播发现；不想用时仍可端口转发（127.0.0.1）。\n" +
"· 自动检测游戏：默认每 2 秒扫描运行中的游戏，自动选预设、勾虚拟网卡，并读取游戏实际监听的端口：\n" +
"  与预设一致就保持不变，不一致自动改成实际端口，没有预设的游戏也自动填端口（读不到时每 3 秒复查）。点「检测游戏」可手动检测，取消勾选可关闭监听。\n" +
"· IPv6 直连优先：双方都有公网 IPv6 地址时优先直接连通，无需 NAT 打洞；没有 IPv6 时自动回退 IPv4 直连/打洞。\n" +
            "· 定向广播兼容：虚拟网卡会把 x.x.x.255 广播改写为 255.255.255.255 转发，兼容只靠局域网广播搜房的游戏。";
        }

        // ---------------- 网络生命周期 ----------------
        void EnsureNet(Action onReady, Action onFail)
        {
            if (bus != null && hub != null) { onReady(); return; }
            if (netStarting) { AppendLog(txtHostLog, "正在准备通信组件，请稍候…"); return; }
            netStarting = true;
            SetNetStatus("● 正在连接服务器…", CWarn);
            Thread th = new Thread(delegate ()
            {
                MqttBus b = new MqttBus();
                b.OnLog += delegate (string s) { AppendLog(txtHostLog, s); AppendLog(txtJoinLog, s); };
                UdpHub h = new UdpHub();
                h.OnLog += delegate (string s) { AppendLog(txtHostLog, s); AppendLog(txtJoinLog, s); };
                // 连接信令服务器与探测本机 UDP 候选地址 / STUN 公网映射互不依赖，并行执行以缩短准备时间
                bool mqttOk = false;
                Thread tm = new Thread(delegate () { mqttOk = b.Connect(); });
                Thread td = new Thread(delegate () { try { h.Discover(); } catch { } });
                tm.IsBackground = true; td.IsBackground = true;
                tm.Start(); td.Start();
                tm.Join(); td.Join();
                if (!mqttOk)
                {
                    try { h.Close(); } catch { }
                    netStarting = false;
                    SetNetStatus("● 连接服务器失败", CBad);
                    UiInvoke(delegate { if (onFail != null) onFail(); });
                    return;
                }
                h.Start();
                // 可选：登录 Epic 网络（配置了 EOS 配置串时；失败不阻塞普通模式）
                // 启动时已在后台预热登录；这里若仍在登录中，最多等 4 秒（原 12 秒），超时就直接走 P2P/中继
                EosRuntime er = EosRuntime.Instance;
                EosConfig cfg = EosConfig.Load();
                if (cfg.IsComplete && !er.NeedsRestart(cfg))
                {
                    if (er.State == EosRuntime.S_FAILED || er.State == EosRuntime.S_IDLE)
                    {
                        er.Reset();
                        er.StartAsync(cfg);
                    }
                    if (er.State == EosRuntime.S_STARTING)
                    {
                        AppendLog(txtHostLog, "正在登录 Epic 网络（最多等 4 秒；失败会自动改用普通模式）...");
                        er.WaitReady(4000);
                    }
                }
                UiInvoke(delegate
                {
                    bus = b; hub = h; netStarting = false;
                    try { b.Subscribe(LobbyProtocol.Topic, OnLobbyMessage); } catch { }
                    if (er.IsReady) SetNetStatus("● 服务器已连接 · Epic 网络已就绪", CGood);
                    else SetNetStatus("● 服务器已连接", CGood);
                    RefreshEosUi();
                    onReady();
                });
            });
            th.IsBackground = true;
            th.Start();
        }

        // 创建/加入房间时以界面上当前勾选状态为准，并自动保存（避免取消勾选但没点“保存加速设置”导致仍走 OpenP2P）
        bool TryApplyO2PFromUi(out bool enabled)
        {
            enabled = chkOpenP2P != null && chkOpenP2P.Checked;
            if (chkOpenP2P == null) return true;
            string oerr;
            string mode = O2PModeKey(cmbO2PMode.SelectedIndex);
            if (!Settings.SaveOpenP2P(enabled, mode, txtO2PToken.Text, txtO2PHost.Text, txtO2PNode.Text, out oerr))
            {
                MessageBox.Show("OpenP2P 设置有误：" + oerr, "PlayLink", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }
            return true;
        }

        // ---------------- 房主 ----------------
        void CreateRoom()
        {
            if (host != null || hostStarting) return;
            bool o2pOn;
            if (!TryApplyO2PFromUi(out o2pOn)) return;
            string err;
            List<PortMap> ports = Util.ParsePorts(txtPorts.Text, out err);
            if (ports.Count == 0)
            {
                MessageBox.Show("端口配置有误：" + err + "\r\n正确示例：tcp:25565,udp:24642,udp:2456-2458", "PlayLink", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            btnCreate.Enabled = false;
            EnsureNet(delegate
            {
                if (host != null || hostStarting) { btnCreate.Enabled = (host == null); return; }
                string code = Util.RandomCode();
                bool useVnic = chkVnicHost.Checked;
                HostEngine h = new HostEngine(bus, hub, code, Util.FormatPorts(ports), ports, "127.0.0.1", false, HostLog);
                h.RoomLabel = SelectedPresetName();
                h.EosPuid = EosRuntime.Instance.IsReady ? EosRuntime.Instance.Puid : "";
                h.UseVnic = useVnic;
            h.OpenP2PEnabled = o2pOn;
            h.OpenP2PNode = Settings.OpenP2PNode;
            h.EasyTierEnabled = Settings.EasyTierEnabled;
            if (Settings.EasyTierEnabled && useVnic) AppendLog(txtHostLog, "[EasyTier] 当前使用内置虚拟网卡，EasyTier 本次自动跳过（两者二选一）");
            if (Settings.EasyTierEnabled && !useVnic && !EasyTierManager.IsAdministrator()) AppendLog(txtHostLog, "[EasyTier] 当前不是管理员身份，EasyTier 可能启动失败并自动回退原有通道（请右键以管理员身份运行）");
            if (o2pOn && useVnic) AppendLog(txtHostLog, "[OpenP2P] 当前使用虚拟网卡模式，OpenP2P 加速仅支持端口转发，本次自动跳过");
                h.Password = txtPassword.Text.Trim();
                if (!string.IsNullOrEmpty(h.Password)) AppendLog(txtHostLog, "已设置房间密码：朋友加入时需要填写相同密码");
                string wlRaw = txtWhitelist != null ? txtWhitelist.Text.Trim() : "";
                Settings.Whitelist = wlRaw;
                h.Whitelist = new List<string>();
                if (wlRaw.Length > 0)
                {
                    foreach (string wpart in wlRaw.Replace('，', ',').Replace(' ', ',').Replace(';', ',').Replace("\r", ",").Replace("\n", ",").Split(new char[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        string idt = wpart.Trim();
                        if (idt.Length > 0) h.Whitelist.Add(idt);
                    }
                    if (h.Whitelist.Count > 0) AppendLog(txtHostLog, "已启用白名单：只允许 " + string.Join(", ", h.Whitelist.ToArray()) + " 加入");
                }
                try
                {
                    if (!string.IsNullOrEmpty(SelectedPresetName())) Settings.LastPreset = SelectedPresetName();
                }
                catch { }
                h.OnChanged += delegate { UiInvoke(RefreshHostUi); };
                // 创建虚拟网卡需要 2~4 秒，放到后台线程做，避免界面「卡住」不动
                hostStarting = true;
                btnCreate.Text = "创建中…";
                cmbPreset.Enabled = false; txtPorts.Enabled = false; chkVnicHost.Enabled = false; if (txtPassword != null) txtPassword.Enabled = false; if (txtWhitelist != null) txtWhitelist.Enabled = false; if (txtPresetSearch != null) txtPresetSearch.Enabled = false;
                AppendLog(txtHostLog, useVnic ? "正在创建房间和虚拟网卡（约 2~4 秒），请稍候…" : "正在创建房间…");
                Thread th = new Thread(delegate ()
                {
                    bool okStart = true;
                    try { h.Start(); }
                    catch (Exception ex) { okStart = false; AppendLog(txtHostLog, "创建房间失败：" + ex.Message); }
                    if (closingWindow)
                    {
                        try { h.Stop(); } catch { }
                        return;
                    }
                    UiInvoke(delegate
                    {
                        hostStarting = false;
                        btnCreate.Text = "创建房间";
                        if (!okStart)
                        {
                            try { h.Stop(); } catch { }
                            btnCreate.Enabled = true;
                            cmbPreset.Enabled = true; txtPorts.Enabled = true; chkVnicHost.Enabled = true; if (txtPresetSearch != null) txtPresetSearch.Enabled = true;
                            return;
                        }
                        host = h;
                        lblCode.Text = Spaced(code);
                        btnCopyCode.Visible = true; btnCopyCode.Text = "复制房间码";
                        btnStop.Visible = true; btnCreate.Visible = false; btnCreate.Enabled = true;
                        cmbPreset.Enabled = false; txtPorts.Enabled = false; chkVnicHost.Enabled = false; if (txtPassword != null) txtPassword.Enabled = false; if (txtWhitelist != null) txtWhitelist.Enabled = false; if (txtPresetSearch != null) txtPresetSearch.Enabled = false;
                        lastHostUp = 0; lastHostDown = 0; rateInit = false;
                        AppendLog(txtHostLog, "房间已创建：房间码 " + code + "，端口 " + Util.FormatPorts(ports));
                        if (host.VnicActive)
                        {
                            AppendLog(txtHostLog, "虚拟网卡已就绪：本机虚拟 IP 10.77.0.1。朋友加入后自动分配 10.77.0.2、10.77.0.3…");
                            AppendLog(txtHostLog, "游戏内直接选「局域网」即可（局域网广播会经虚拟网卡自动发现）；也可直接连接 10.77.0.1 或朋友的虚拟 IP。");
                        }
                        else if (useVnic)
                        {
                            AppendLog(txtHostLog, "虚拟网卡未能启用：" + host.VnicError + "；本次仍可使用端口转发模式（朋友连 127.0.0.1）。");
                        }
                        AppendLog(txtHostLog, "请先确保游戏里已经开好本地房间/主机；朋友加入后在游戏里连接 127.0.0.1:<端口>。");
                        AppendLog(txtHostLog, host.EosPuid.Length > 0
                            ? "Epic 网络: 已登录，将优先使用（朋友未登录 Epic 网络时自动改用打洞/中继）。"
                            : "Epic 网络: 未启用（未配置或登录失败），使用 P2P 打洞 + 服务器中继。");
                        RefreshHostUi();
                    });
                });
                th.IsBackground = true;
                th.Start();
            }, delegate
            {
                btnCreate.Enabled = true;
                btnCreate.Text = "创建房间";
                cmbPreset.Enabled = true; txtPorts.Enabled = true; chkVnicHost.Enabled = true; if (txtPresetSearch != null) txtPresetSearch.Enabled = true;
            });
        }

        static string Spaced(string code)
        {
            char[] cs = new char[code.Length * 2 - 1];
            for (int i = 0; i < code.Length; i++) { cs[i * 2] = code[i]; if (i < code.Length - 1) cs[i * 2 + 1] = ' '; }
            return new string(cs);
        }

        static string QualityText(int rtt, int loss)
    {
        List<string> parts = new List<string>();
        if (rtt >= 0) parts.Add("延迟 " + rtt + " ms");
        if (loss >= 0) parts.Add("丢包 " + loss + "%");
        return string.Join(" · ", parts.ToArray());
    }

    void RefreshHostUi()
        {
            if (host == null) { lblHostStatus.Text = ""; if (cmbGuests != null) cmbGuests.Items.Clear(); if (btnKick != null) btnKick.Enabled = false; return; }
            string line3 = TrafficLine(true);
            lblHostStatus.Text = host.Summary() + (line3.Length > 0 ? "\r\n" + line3 : "");
            lblHostStatus.ForeColor = host.ConnectedCount > 0 ? CGood : CAccent;
            RefreshGuestCombo();
        }

        void RefreshGuestCombo()
        {
            if (cmbGuests == null || host == null) return;
            string prev = cmbGuests.SelectedItem as string;
            List<GuestInfo> list = host.SnapshotGuests();
            List<string> items = new List<string>();
            int n = 0;
            foreach (GuestInfo gi in list)
            {
                n++;
                string tr = string.IsNullOrEmpty(gi.Transport) ? "连接中" : PeerLink.TransportName(gi.Transport);
                string lab = gi.Gid + "|朋友" + n + (gi.Vip.Length > 0 ? " [" + gi.Vip + "]" : "") + " · " + tr + (gi.Connected ? "" : "（建立中）");
                items.Add(lab);
            }
            bool same = items.Count == cmbGuests.Items.Count;
            if (same) for (int i = 0; i < items.Count; i++) if (cmbGuests.Items[i].ToString() != items[i]) { same = false; break; }
            if (!same)
            {
                cmbGuests.BeginUpdate();
                cmbGuests.Items.Clear();
                foreach (string it in items) cmbGuests.Items.Add(it);
                if (prev != null && cmbGuests.Items.Contains(prev)) cmbGuests.SelectedItem = prev;
                else if (cmbGuests.Items.Count > 0) cmbGuests.SelectedIndex = 0;
                cmbGuests.EndUpdate();
            }
            if (btnKick != null) btnKick.Enabled = items.Count > 0;
        }

        // 每秒刷新连接质量（延迟 / 丢包率）与流量速率、局域网发现列表
        void RefreshQuality()
        {
            int now = Util.Now();
            int dt = rateInit ? now - lastRateTick : 1000;
            if (dt < 200) dt = 200;
            double sec = dt / 1000.0;
            if (host != null)
            {
                string q = host.QualitySummary();
                string tl = TrafficLine(false, sec);
                string want = host.Summary() + (q.Length > 0 ? "\r\n" + q : "") + (tl.Length > 0 ? "\r\n" + tl : "");
                if (lblHostStatus.Text != want) lblHostStatus.Text = want;
                lastHostUp = host.BytesUp; lastHostDown = host.BytesDown;
            }
            if (guest != null && guest.State == 3)
            {
                string q = QualityText(guest.RttMs, guest.LossPercent);
                long gu = guest.BytesUp, gd = guest.BytesDown;
                long du = Math.Max(0, gu - lastGuestUp), dd = Math.Max(0, gd - lastGuestDown);
                long ru = (long)(du / sec), rd = (long)(dd / sec);
                string q2 = q + (q.Length > 0 ? " · " : "") + "↑" + Util.FormatBytes(ru) + "/s ↓" + Util.FormatBytes(rd) + "/s";
                string want = guest.StateText + (q2.Length > 0 ? "\r\n" + q2 : "");
                if (lblJoinStatus.Text != want) lblJoinStatus.Text = want;
                lastGuestUp = gu; lastGuestDown = gd;
            }
            lastRateTick = now; rateInit = true;
        }

        // 流量行：累计 ↑/↓ + 实时速率
        string TrafficLine(bool forUiRefresh) { return TrafficLine(forUiRefresh, 1.0); }
        string TrafficLine(bool unused, double sec)
        {
            if (host == null) return "";
            long up = host.BytesUp, down = host.BytesDown;
            if (!rateInit) return "流量 ↑" + Util.FormatBytes(up) + " ↓" + Util.FormatBytes(down);
            long ru = (long)(Math.Max(0, up - lastHostUp) / sec), rd = (long)(Math.Max(0, down - lastHostDown) / sec);
            return "流量 ↑" + Util.FormatBytes(up) + " ↓" + Util.FormatBytes(down) + "（" + Util.FormatBytes(ru) + "/s · " + Util.FormatBytes(rd) + "/s）";
        }

        void RefreshLanFound()
        {
            if (btnLanFound == null || lanListener == null) return;
            try
            {
                if (btnLobby != null)
                {
                    List<LobbyRoom> lr = SnapshotLobbyRooms();
                    string lt = "大厅 / 房间列表（" + lr.Count + "）";
                    if (btnLobby.Text != lt) btnLobby.Text = lt;
                }
            }
            catch { }
            List<LanRoomListener.Room> list = lanListener.Snapshot();
            string myCode = host != null ? host.Code : null;
            LanRoomListener.Room found = null;
            int count = 0;
            foreach (LanRoomListener.Room r in list)
            {
                if (myCode != null && r.Code == myCode) continue;
                if (found == null) found = r;
                count++;
            }
            if (found == null)
            {
                btnLanFound.Tag = null;
                btnLanFound.Enabled = false;
                string txt = "局域网发现：暂未发现同一网络下的房间";
                if (btnLanFound.Text != txt) btnLanFound.Text = txt;
                return;
            }
            string text = "局域网发现房间 " + found.Code + "（点击一键加入）" + (count > 1 ? "  +" + (count - 1) : "");
            btnLanFound.Tag = found.Code;
            btnLanFound.Enabled = !(guest != null && (guest.State == 1 || guest.State == 2));
            if (btnLanFound.Text != text) btnLanFound.Text = text;
        }

        void OnLobbyMessage(byte[] payload)
        {
            try
            {
                if (payload == null || payload.Length == 0) return;
                string s = Encoding.UTF8.GetString(payload);
                LobbyRoom r = new LobbyRoom();
                bool bye;
                if (!LobbyProtocol.TryParse(s, r, out bye)) return;
                lock (lobbyLock)
                {
                    if (bye)
                    {
                        LobbyRoom old;
                        if (lobbyRooms.TryGetValue(r.Code, out old) && (string.IsNullOrEmpty(r.HostId) || old.HostId == r.HostId)) lobbyRooms.Remove(r.Code);
                    }
                    else
                    {
                        r.LastSeen = Util.Now();
                        lobbyRooms[r.Code] = r;
                    }
                }
                UiInvoke(RefreshLanFound);
            }
            catch { }
        }

        List<LobbyRoom> SnapshotLobbyRooms()
        {
            List<LobbyRoom> list = new List<LobbyRoom>();
            Dictionary<string, bool> seen = new Dictionary<string, bool>();
            string myCode = host != null ? host.Code : null;
            if (lanListener != null)
            {
                List<LanRoomListener.Room> lans = lanListener.Snapshot();
                for (int i = 0; i < lans.Count; i++)
                {
                    LanRoomListener.Room lr = lans[i];
                    if (myCode != null && lr.Code == myCode) continue;
                    LobbyRoom r = new LobbyRoom();
                    r.Code = lr.Code; r.Name = "局域网房间"; r.Ports = lr.Ports ?? ""; r.LastSeen = lr.LastSeen; r.FromLan = true;
                    list.Add(r); seen[r.Code] = true;
                }
            }
            lock (lobbyLock)
            {
                int now = Util.Now();
                List<string> expired = null;
                foreach (KeyValuePair<string, LobbyRoom> kv in lobbyRooms)
                {
                    if (now - kv.Value.LastSeen > 8000) { if (expired == null) expired = new List<string>(); expired.Add(kv.Key); continue; }
                    if (myCode != null && kv.Key == myCode) continue;
                    if (seen.ContainsKey(kv.Key)) continue;
                    LobbyRoom c = new LobbyRoom();
                    c.Code = kv.Value.Code; c.Name = kv.Value.Name; c.Ports = kv.Value.Ports; c.HostId = kv.Value.HostId;
                    c.HasPassword = kv.Value.HasPassword; c.Vnic = kv.Value.Vnic; c.LastSeen = kv.Value.LastSeen; c.FromLan = false;
                    list.Add(c); seen[c.Code] = true;
                }
                if (expired != null) for (int i = 0; i < expired.Count; i++) lobbyRooms.Remove(expired[i]);
            }
            list.Sort(delegate (LobbyRoom a, LobbyRoom b) { return b.LastSeen.CompareTo(a.LastSeen); });
            return list;
        }

        void ShowLobbyDialog()
        {
            List<LobbyRoom> rooms = SnapshotLobbyRooms();
            using (Form dlg = new Form())
            {
                dlg.Text = "PlayLink 大厅 / 房间列表";
                dlg.StartPosition = FormStartPosition.CenterParent;
                dlg.ClientSize = new Size(560, 400);
                dlg.MinimumSize = new Size(420, 300);
                dlg.BackColor = CBg; dlg.ForeColor = CText;
                dlg.ShowInTaskbar = false;
                Label tip = new Label();
                tip.Text = "同一局域网或公共大厅中正在开放的房间（双击或选中后点「加入房间」）";
                tip.AutoSize = false; tip.ForeColor = CMuted; tip.BackColor = CBg;
                tip.SetBounds(16, 12, 520, 24); tip.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
                ListBox lb = new ListBox();
                lb.BackColor = CPanel2; lb.ForeColor = CText; lb.BorderStyle = BorderStyle.None;
                lb.Font = new Font("Microsoft YaHei UI", 10f);
                lb.IntegralHeight = false;
                lb.SetBounds(16, 42, 528, 290); lb.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
                Action refresh = delegate
                {
                    rooms = SnapshotLobbyRooms();
                    lb.Items.Clear();
                    for (int i = 0; i < rooms.Count; i++)
                    {
                        LobbyRoom r = rooms[i];
                        string line = (r.FromLan ? "[局域网] " : "[大厅] ") + r.Code + "  ·  " + (r.Name ?? "") + "  ·  " + (r.Ports ?? "") +
                            (r.HasPassword ? "  ·  有密码" : "") + (r.Vnic ? "  ·  虚拟网卡" : "");
                        lb.Items.Add(line);
                    }
                    if (rooms.Count == 0) lb.Items.Add("暂未发现开放中的房间（请确认房主已创建房间，或对方也在线）");
                };
                refresh();
                Button btnJoinSel = new Button();
                btnJoinSel.Text = "加入选中房间"; btnJoinSel.SetBounds(16, 346, 140, 36);
                btnJoinSel.BackColor = CAccent; btnJoinSel.ForeColor = Color.FromArgb(6, 14, 28); btnJoinSel.FlatStyle = FlatStyle.Flat; btnJoinSel.FlatAppearance.BorderSize = 0;
                btnJoinSel.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
                Button btnRefresh = new Button();
                btnRefresh.Text = "刷新"; btnRefresh.SetBounds(166, 346, 90, 36);
                btnRefresh.BackColor = CPanel2; btnRefresh.ForeColor = CText; btnRefresh.FlatStyle = FlatStyle.Flat; btnRefresh.FlatAppearance.BorderColor = CLine;
                btnRefresh.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
                Button btnClose = new Button();
                btnClose.Text = "关闭"; btnClose.SetBounds(456, 346, 88, 36);
                btnClose.BackColor = CPanel2; btnClose.ForeColor = CMuted; btnClose.FlatStyle = FlatStyle.Flat; btnClose.FlatAppearance.BorderColor = CLine;
                btnClose.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
                Action joinSelected = delegate
                {
                    int idx = lb.SelectedIndex;
                    if (idx < 0 || idx >= rooms.Count) return;
                    if (guest != null && (guest.State == 1 || guest.State == 2)) return;
                    string code = rooms[idx].Code;
                    dlg.DialogResult = DialogResult.OK;
                    txtCode.Text = code;
                    dlg.Close();
                    JoinRoom();
                };
                btnJoinSel.Click += delegate { joinSelected(); };
                btnRefresh.Click += delegate { refresh(); };
                btnClose.Click += delegate { dlg.Close(); };
                lb.DoubleClick += delegate { joinSelected(); };
                dlg.Controls.Add(tip); dlg.Controls.Add(lb); dlg.Controls.Add(btnJoinSel); dlg.Controls.Add(btnRefresh); dlg.Controls.Add(btnClose);
                dlg.AcceptButton = btnJoinSel;
                dlg.ShowDialog(this);
            }
        }

        void StopHost()
        {
            if (host == null) return;
            try { host.Stop(); } catch { }
            host = null;
            lblCode.Text = "— — — — — —";
            if (btnCopyCode != null) btnCopyCode.Visible = false; btnStop.Visible = false; btnCreate.Visible = true;
            cmbPreset.Enabled = true; txtPorts.Enabled = true;
            if (txtPresetSearch != null) txtPresetSearch.Enabled = true;
            chkVnicHost.Enabled = true; if (txtPassword != null) txtPassword.Enabled = true; if (txtWhitelist != null) txtWhitelist.Enabled = true;
            lblHostStatus.Text = "";
            if (cmbGuests != null) { cmbGuests.Items.Clear(); }
            if (btnKick != null) btnKick.Enabled = false;
            lastHostUp = 0; lastHostDown = 0; rateInit = false;
            detectForce = true; // 停止房间后立即重新检测，应用等待中的游戏预设
            if (autoDetectEnabled) { lblDetect.Text = "正在监听运行中的游戏…"; lblDetect.ForeColor = CMuted; }
            AppendLog(txtHostLog, "房间已关闭");
        }

        // ---------------- 朋友 ----------------
        void JoinRoom()
        {
            string code = Util.NormalizeCode(txtCode.Text);
            if (code.Length != 6)
            {
                lblJoinStatus.Text = "请输入 6 位房间码（字母和数字）";
                lblJoinStatus.ForeColor = CBad;
                return;
            }
            bool o2pOn;
            if (!TryApplyO2PFromUi(out o2pOn)) return;
            if (guest != null) { try { guest.Stop(); } catch { } guest = null; }
            lastGuestUp = 0; lastGuestDown = 0; rateInit = false;
            btnJoin.Enabled = false;
            EnsureNet(delegate
            {
                string bind = chkLanShare.Checked ? "0.0.0.0" : "127.0.0.1";
                guest = new GuestEngine(bus, hub, bind, false, JoinLog);
                guest.EosPuid = EosRuntime.Instance.IsReady ? EosRuntime.Instance.Puid : "";
                guest.Password = txtPasswordJoin.Text.Trim();
                guest.UseVnic = chkVnicJoin.Checked;
            guest.OpenP2PEnabled = o2pOn;
            guest.EasyTierEnabled = Settings.EasyTierEnabled;
                guest.OnChanged += delegate { UiInvoke(RefreshJoinUi); };
                guest.Join(code);
                chkVnicJoin.Enabled = false;
                btnDisconnect.Visible = true;
                btnDisconnect.Enabled = true;
                RefreshJoinUi();
            }, delegate { btnJoin.Enabled = true; });
        }

        void Disconnect()
        {
            if (guest != null) { try { guest.Stop(); } catch { } }
            btnDisconnect.Visible = false;
            btnJoin.Enabled = true;
            chkVnicJoin.Enabled = true;
            lblJoinStatus.Text = "已断开。重新输入房间码可再次加入";
            lblJoinStatus.ForeColor = CMuted;
            txtJoinInfo.Text = "";
            AppendLog(txtJoinLog, "已断开连接");
        }

        void RefreshJoinUi()
        {
            if (guest == null)
            {
                btnJoin.Enabled = true;
                btnDisconnect.Visible = false;
                return;
            }
            int st = guest.State;
            string qline = st == 3 ? QualityText(guest.RttMs, guest.LossPercent) : "";
            if (st == 3)
            {
                long gu = guest.BytesUp, gd = guest.BytesDown;
                qline += (qline.Length > 0 ? " · " : "") + "↑" + Util.FormatBytes(gu) + " ↓" + Util.FormatBytes(gd);
            }
            lblJoinStatus.Text = guest.StateText + (qline.Length > 0 ? "\r\n" + qline : "");
            if (st == 1) lblJoinStatus.ForeColor = CWarn;
            else if (st == 2) lblJoinStatus.ForeColor = CAccent;
            else if (st == 3) lblJoinStatus.ForeColor = CGood;
            else if (st == 4) lblJoinStatus.ForeColor = CBad;
            else lblJoinStatus.ForeColor = CMuted;

            btnJoin.Enabled = !(st == 1 || st == 2);
            btnDisconnect.Visible = (st == 1 || st == 2 || st == 3);

            if (st == 3 && guest.Transport == "easytier" && guest.EtVip.Length > 0)
            {
                // EasyTier 虚拟局域网通道：没有 127.0.0.1 端口映射，游戏内直接连房主虚拟 IP 或局域网刷房
                System.Text.StringBuilder et = new System.Text.StringBuilder();
                et.Append("EasyTier 虚拟局域网已连通（网络生效约需 3~8 秒）\r\n");
                et.Append("你的虚拟 IP：" + guest.EtVip + "\r\n");
                et.Append("房主虚拟 IP：" + EasyTierManager.HostVip + "\r\n");
                et.Append("\r\n游戏里直接连接 " + EasyTierManager.HostVip + "（端口用游戏默认端口），或选择「局域网」刷新房间即可。");
                txtJoinInfo.Text = et.ToString();
                RefreshScrollBar(txtJoinInfo);
                txtJoinInfo.SelectionStart = 0;
                txtJoinInfo.SelectionLength = 0;
                txtJoinInfo.ScrollToCaret();
            }
            else if (st == 3)
            {
                System.Text.StringBuilder sb = new System.Text.StringBuilder();
                foreach (PortMap pm in guest.Ports)
                {
                    sb.Append("127.0.0.1:" + pm.Port + "    " + (pm.Udp ? "UDP" : "TCP") + "\r\n");
                }
                sb.Append("\r\n在游戏里把联机地址填成上面这个即可");
                if (chkLanShare.Checked) sb.Append("（已允许局域网共用）");
                if (guest.VnicActive)
                {
                    sb.Append("\r\n\r\n虚拟网卡已就绪：你的虚拟 IP " + guest.Vip + "，房主虚拟 IP " + VnicHost.HostIp + "\r\n");
                    sb.Append("在游戏里选「局域网」即可看到房主的房间（广播自动发现）；\r\n也可以直接连接 " + VnicHost.HostIp + "（端口用游戏默认端口）。");
                    string msum = guest.MeshSummary();
                    if (msum.Length > 0) sb.Append("\r\n" + msum);
                }
                else if (chkVnicJoin.Checked && guest.VnicError.Length > 0)
                {
                    sb.Append("\r\n\r\n虚拟网卡未启用：" + guest.VnicError);
                }
                txtJoinInfo.Text = sb.ToString();
                RefreshScrollBar(txtJoinInfo);
                txtJoinInfo.SelectionStart = 0;
                txtJoinInfo.SelectionLength = 0;
                txtJoinInfo.ScrollToCaret();
            }
            else
            {
                // 未连接时清空旧的连接信息，避免断开/失败后仍显示过期内容
                if (txtJoinInfo.Text.Length > 0) txtJoinInfo.Text = "";
            }
        }
    }
}