using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace PlayLink
{
    // 轻量绘图工具 + 原生调用
    static class Gfx
    {
        public static GraphicsPath RoundRect(RectangleF r, float radius)
        {
            GraphicsPath p = new GraphicsPath();
            float d = Math.Min(radius * 2f, Math.Min(r.Width, r.Height));
            if (d <= 1f) { p.AddRectangle(r); return p; }
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        public static Color Blend(Color a, Color b, double t)
        {
            if (t < 0) t = 0; if (t > 1) t = 1;
            return Color.FromArgb(
                (int)(a.A + (b.A - a.A) * t),
                (int)(a.R + (b.R - a.R) * t),
                (int)(a.G + (b.G - a.G) * t),
                (int)(a.B + (b.B - a.B) * t));
        }

        public static Color Lighten(Color c, double f) { return Blend(c, Color.White, f); }
        public static Color Darken(Color c, double f) { return Blend(c, Color.Black, f); }
    }

    static class Native
    {
        public const int EM_GETLINECOUNT = 0x00BA;
        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        public static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int val, int size);

        public static void TryDarkTitleBar(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return;
            try
            {
                int on = 1;
                // 20: Win10 2004+/Win11 沉浸式深色标题栏；19: 更早期 Win10 版本
                if (DwmSetWindowAttribute(hwnd, 20, ref on, 4) != 0) DwmSetWindowAttribute(hwnd, 19, ref on, 4);
                // 33: Win11 窗口圆角（2 = 圆角）
                try { int round = 2; DwmSetWindowAttribute(hwnd, 33, ref round, 4); } catch { }
            }
            catch { }
        }
    }

    // 页面渐变背景接口：让页面里的圆角面板/按钮/复选框清除父背景时能画出连续的背景，不露出纯色直角块
    public interface IBackdropSurface
    {
        void PaintSlice(Graphics g, Rectangle sliceInParent);
    }

    public static class Bg
    {
        public static void FillBehind(Control c, Graphics g)
        {
            Control p = c != null ? c.Parent : null;
            IBackdropSurface bd = p as IBackdropSurface;
            if (bd != null && c.Width > 0 && c.Height > 0)
            {
                bd.PaintSlice(g, new Rectangle(c.Left, c.Top, c.Width, c.Height));
                return;
            }
            Color pb = p != null ? p.BackColor : Color.FromArgb(9, 14, 28);
            if (pb.A == 0) pb = Color.FromArgb(9, 14, 28);
            using (SolidBrush b = new SolidBrush(pb)) g.FillRectangle(b, new Rectangle(0, 0, Math.Max(1, c.Width), Math.Max(1, c.Height)));
        }
    }

    // 统一绘制页面背景：深空蓝纵向渐变 + 青/紫柔光，所有页面共用同一套视觉
    public class GlassPage : Panel, IBackdropSurface
    {
        public GlassPage()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Color.FromArgb(7, 12, 24);
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            PaintSlice(e.Graphics, new Rectangle(0, 0, Width, Height));
        }

        public void PaintSlice(Graphics g, Rectangle sliceInParent)
        {
            int w = Width, h = Height;
            if (w <= 0 || h <= 0) return;
            GraphicsState st = g.Save();
            try
            {
                g.TranslateTransform(-sliceInParent.X, -sliceInParent.Y);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                Rectangle rc = new Rectangle(0, 0, w, h);
                using (LinearGradientBrush bg = new LinearGradientBrush(new Rectangle(0, 0, w, Math.Max(1, h)),
                    Color.FromArgb(12, 21, 41), Color.FromArgb(6, 10, 20), 90f))
                {
                    g.FillRectangle(bg, rc);
                }
                // 左上青色柔光
                using (GraphicsPath gp = new GraphicsPath())
                {
                    gp.AddEllipse(-w / 5, -h / 3, w * 3 / 5, h * 2 / 3);
                    using (PathGradientBrush pg = new PathGradientBrush(gp))
                    {
                        pg.CenterColor = Color.FromArgb(34, 56, 189, 248);
                        pg.SurroundColors = new Color[] { Color.FromArgb(0, 56, 189, 248) };
                        g.FillPath(pg, gp);
                    }
                }
                // 右上紫色柔光
                using (GraphicsPath gp = new GraphicsPath())
                {
                    gp.AddEllipse(w * 3 / 5, -h / 4, w * 3 / 5, h * 3 / 5);
                    using (PathGradientBrush pg = new PathGradientBrush(gp))
                    {
                        pg.CenterColor = Color.FromArgb(26, 139, 124, 246);
                        pg.SurroundColors = new Color[] { Color.FromArgb(0, 139, 124, 246) };
                        g.FillPath(pg, gp);
                    }
                }
                // 底部淡紫氛围光
                using (GraphicsPath gp = new GraphicsPath())
                {
                    gp.AddEllipse(w / 5, h - h / 3, w * 3 / 5, h * 2 / 5);
                    using (PathGradientBrush pg = new PathGradientBrush(gp))
                    {
                        pg.CenterColor = Color.FromArgb(15, 99, 102, 241);
                        pg.SurroundColors = new Color[] { Color.FromArgb(0, 99, 102, 241) };
                        g.FillPath(pg, gp);
                    }
                }
            }
            finally { g.Restore(st); }
        }
    }

    // 圆角面板 / 卡片 / 输入框容器（微渐变 + 细描边）
    public class RoundPanel : Panel, IBackdropSurface
    {
        public int Radius = 12;
        public Color BorderColor = Color.Transparent;
        public bool FlatFill = false;

        public RoundPanel()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Color.FromArgb(16, 25, 45);
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            Bg.FillBehind(this, e.Graphics);
        }

        public void PaintSlice(Graphics g, Rectangle sliceInParent)
        {
            GraphicsState st = g.Save();
            try
            {
                g.TranslateTransform(-sliceInParent.X, -sliceInParent.Y);
                PaintSelf(g);
            }
            finally { g.Restore(st); }
        }

        void PaintSelf(Graphics g)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            RectangleF r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
            if (r.Width <= 0 || r.Height <= 0) return;
            using (GraphicsPath p = Gfx.RoundRect(r, Radius))
            {
                if (FlatFill || Height < 16)
                {
                    using (SolidBrush b = new SolidBrush(BackColor)) g.FillPath(b, p);
                }
                else
                {
                    using (LinearGradientBrush b = new LinearGradientBrush(new RectangleF(0, 0, Math.Max(1, Width), Math.Max(1, Height)),
                        Gfx.Lighten(BackColor, 0.055), Gfx.Darken(BackColor, 0.035), 90f))
                        g.FillPath(b, p);
                }
                if (BorderColor.A > 0)
                {
                    using (Pen pen = new Pen(BorderColor, 1f)) g.DrawPath(pen, p);
                }
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            PaintSelf(e.Graphics);
        }
    }

    // 圆角按钮（渐变填充 + 悬停高亮 / 按下反馈）
    public class RoundButton : Button
    {
        public int Radius = 9;
        bool hover, down;

        public RoundButton()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            UseVisualStyleBackColor = false;
            Cursor = Cursors.Hand;
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; down = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { down = true; Invalidate(); base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { down = false; Invalidate(); base.OnMouseUp(e); }
        protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }
        protected override void OnTextChanged(EventArgs e) { Invalidate(); base.OnTextChanged(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Color parentBg = Parent != null ? Parent.BackColor : Color.FromArgb(9, 14, 28);
            Bg.FillBehind(this, g);

            Color baseCol = BackColor;
            if (baseCol.A == 0) baseCol = Color.FromArgb(22, 34, 60);
            Color top = baseCol, bottom = baseCol;
            if (!Enabled) { top = bottom = Gfx.Blend(baseCol, parentBg, 0.55); }
            else if (down) { top = Gfx.Darken(baseCol, 0.04); bottom = Gfx.Darken(baseCol, 0.16); }
            else if (hover) { top = Gfx.Lighten(baseCol, 0.19); bottom = Gfx.Lighten(baseCol, 0.02); }
            else { top = Gfx.Lighten(baseCol, 0.09); bottom = Gfx.Darken(baseCol, 0.07); }

            RectangleF r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
            if (r.Width <= 0 || r.Height <= 0) return;
            using (GraphicsPath p = Gfx.RoundRect(r, Radius))
            {
                using (LinearGradientBrush b = new LinearGradientBrush(new RectangleF(0, 0, Math.Max(1, Width), Math.Max(1, Height)), top, bottom, 90f))
                    g.FillPath(b, p);
                // 顶部高光细线
                using (Pen sheen = new Pen(Color.FromArgb(Enabled ? 42 : 18, 255, 255, 255), 1f))
                {
                    PointF[] pts = new PointF[] { new PointF(Radius * 0.8f, 1.5f), new PointF(Math.Max(Radius * 0.8f + 1, Width - Radius * 0.8f), 1.5f) };
                    g.DrawLines(sheen, pts);
                }
                Color edge;
                if (!Enabled) edge = Color.FromArgb(18, 255, 255, 255);
                else if (hover) edge = Color.FromArgb(110, Gfx.Lighten(baseCol, 0.55));
                else edge = Color.FromArgb(40, 255, 255, 255);
                using (Pen pen = new Pen(edge, 1f)) g.DrawPath(pen, p);
            }

            Color tc = Enabled ? ForeColor : Gfx.Blend(ForeColor, parentBg, 0.5);
            int ty = down ? 1 : 0;
            TextRenderer.DrawText(g, Text, Font, new Rectangle(0, ty, Width, Height), tc,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
        }
    }

    // 自绘复选框
    public class RoundCheck : CheckBox
    {
        public Color AccentColor = Color.FromArgb(56, 189, 248);
        bool hover;

        public RoundCheck()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            ForeColor = Color.FromArgb(178, 193, 216);
            Cursor = Cursors.Hand;
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnCheckedChanged(EventArgs e) { Invalidate(); base.OnCheckedChanged(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Color bg = Parent != null ? Parent.BackColor : Color.FromArgb(11, 19, 37);
            if (bg.A == 0) bg = Color.FromArgb(11, 19, 37);
            Bg.FillBehind(this, g);

            float s = g.DpiX / 96f;
            if (s <= 0) s = 1f;
            int bs = (int)Math.Round(17 * s);
            int y = Math.Max(0, (Height - bs) / 2);
            RectangleF box = new RectangleF(1.5f, y + 0.5f, bs - 2f, bs - 2f);
            using (GraphicsPath p = Gfx.RoundRect(box, 5f * s))
            {
                Color fill = Checked ? AccentColor : Color.FromArgb(11, 19, 36);
                if (!Enabled) fill = Gfx.Blend(fill, bg, 0.5);
                using (SolidBrush b = new SolidBrush(fill)) g.FillPath(b, p);
                Color border = Checked ? AccentColor : Gfx.Blend(AccentColor, bg, hover ? 0.45 : 0.72);
                if (!Enabled) border = Gfx.Blend(border, bg, 0.5);
                using (Pen pen = new Pen(border, 1.4f * s)) g.DrawPath(pen, p);
            }
            if (Checked)
            {
                using (Pen pen = new Pen(Color.FromArgb(6, 16, 30), 2.2f * s))
                {
                    pen.StartCap = LineCap.Round; pen.EndCap = LineCap.Round; pen.LineJoin = LineJoin.Round;
                    PointF[] pts = new PointF[]
                    {
                        new PointF(1.5f + bs * 0.24f, y + bs * 0.52f),
                        new PointF(1.5f + bs * 0.43f, y + bs * 0.72f),
                        new PointF(1.5f + bs * 0.78f, y + bs * 0.30f)
                    };
                    g.DrawLines(pen, pts);
                }
            }
            int tx = bs + (int)Math.Round(8 * s);
            Color tc = Enabled ? ForeColor : Gfx.Blend(ForeColor, bg, 0.5);
            TextRenderer.DrawText(g, Text, Font, new Rectangle(tx, 0, Math.Max(0, Width - tx), Height), tc,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
        }
    }

    // 深色下拉框：自绘右侧箭头区
    public class DarkCombo : ComboBox
    {
        public Color ArrowBg = Color.FromArgb(10, 17, 33);
        public Color ArrowColor = Color.FromArgb(150, 168, 198);

        public DarkCombo()
        {
            FlatStyle = FlatStyle.Flat;
            DrawMode = DrawMode.OwnerDrawFixed;
        }

        protected override void OnDrawItem(DrawItemEventArgs e)
        {
            if (e.Index < 0 || e.Index >= Items.Count) return;
            bool sel = (e.State & DrawItemState.Selected) != 0;
            Color bg = sel ? Color.FromArgb(30, 58, 95) : Color.FromArgb(13, 22, 42);
            using (SolidBrush b = new SolidBrush(bg)) e.Graphics.FillRectangle(b, e.Bounds);
            Color fg = sel ? Color.FromArgb(96, 205, 255) : Color.FromArgb(226, 235, 250);
            Rectangle r = new Rectangle(e.Bounds.X + 8, e.Bounds.Y, Math.Max(0, e.Bounds.Width - 16), e.Bounds.Height);
            TextRenderer.DrawText(e.Graphics, GetItemText(Items[e.Index]), Font, r, fg,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
        }

        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            if (m.Msg == 0x000F) // WM_PAINT：覆盖系统绘制的浅色箭头区
            {
                try
                {
                    using (Graphics g = Graphics.FromHwnd(Handle))
                    {
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        int bw = SystemInformation.VerticalScrollBarWidth + 1;
                        int x = Width - bw;
                        if (x > 0)
                        {
                            using (SolidBrush b = new SolidBrush(ArrowBg)) g.FillRectangle(b, x, 2, Width - x - 1, Height - 4);
                            float cx = x + bw / 2f - 1f, cy = Height / 2f;
                            using (Pen p = new Pen(ArrowColor, 1.6f))
                            {
                                p.StartCap = LineCap.Round; p.EndCap = LineCap.Round; p.LineJoin = LineJoin.Round;
                                g.DrawLines(p, new PointF[] { new PointF(cx - 4f, cy - 2f), new PointF(cx, cy + 2f), new PointF(cx + 4f, cy - 2f) });
                            }
                            using (Pen edge = new Pen(Color.FromArgb(63, 63, 63), 1f)) g.DrawRectangle(edge, x, 1, Width - x - 2, Height - 3);
                        }
                    }
                }
                catch { }
            }
        }
    }

    // 文本框占位提示（EM_SETCUEBANNER）
    public static class CueBanner
    {
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, string lParam);
        const int EM_SETCUEBANNER = 0x1501;

        static void Apply(TextBox tb, string text)
        {
            try { if (tb != null && tb.IsHandleCreated) SendMessage(tb.Handle, EM_SETCUEBANNER, (IntPtr)1, text ?? ""); } catch { }
        }

        public static void Attach(TextBox tb, string text)
        {
            if (tb == null) return;
            Apply(tb, text);
            tb.HandleCreated += delegate { Apply(tb, text); };
        }
    }

    // 托盘右键菜单深色配色
    public class TrayColors : ProfessionalColorTable
    {
        static readonly Color bg = Color.FromArgb(16, 27, 50);
        static readonly Color sel = Color.FromArgb(30, 60, 98);
        static readonly Color line = Color.FromArgb(44, 66, 108);
        public override Color ToolStripDropDownBackground { get { return bg; } }
        public override Color ImageMarginGradientBegin { get { return bg; } }
        public override Color ImageMarginGradientMiddle { get { return bg; } }
        public override Color ImageMarginGradientEnd { get { return bg; } }
        public override Color MenuBorder { get { return line; } }
        public override Color MenuItemBorder { get { return Color.FromArgb(70, 56, 189, 248); } }
        public override Color MenuItemSelected { get { return sel; } }
        public override Color MenuItemSelectedGradientBegin { get { return sel; } }
        public override Color MenuItemSelectedGradientEnd { get { return sel; } }
        public override Color SeparatorDark { get { return line; } }
        public override Color SeparatorLight { get { return line; } }
    }

    // 顶栏：多层渐变 + 柔光 + 装饰光环 + 应用徽标
    public class HeaderPanel : Panel, IBackdropSurface
    {
        public string Badge = "PL";
        public Color Accent = Color.FromArgb(56, 189, 248);
        public Color Accent2 = Color.FromArgb(139, 124, 246);

        public HeaderPanel()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Color.FromArgb(9, 14, 28);
        }

        public void PaintSlice(Graphics g, Rectangle sliceInParent)
        {
            GraphicsState st = g.Save();
            try
            {
                g.TranslateTransform(-sliceInParent.X, -sliceInParent.Y);
                PaintHeader(g, Width, Height);
            }
            finally { g.Restore(st); }
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            PaintSlice(e.Graphics, new Rectangle(0, 0, Width, Height));
        }

        void PaintHeader(Graphics g, int w, int h)
        {
            Rectangle rc = new Rectangle(0, 0, w, h);
            if (rc.Width <= 0 || rc.Height <= 0) return;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (LinearGradientBrush bg = new LinearGradientBrush(new Rectangle(-1, -1, rc.Width + 2, rc.Height + 2),
                Color.FromArgb(19, 34, 66), Color.FromArgb(8, 14, 28), 90f))
            {
                g.FillRectangle(bg, rc);
            }
            // 左上角青色柔光
            using (GraphicsPath gp = new GraphicsPath())
            {
                gp.AddEllipse(100, -130, 520, 300);
                using (PathGradientBrush pg = new PathGradientBrush(gp))
                {
                    pg.CenterColor = Color.FromArgb(46, Accent.R, Accent.G, Accent.B);
                    pg.SurroundColors = new Color[] { Color.FromArgb(0, Accent.R, Accent.G, Accent.B) };
                    g.FillPath(pg, gp);
                }
            }
            // 右上角紫色柔光
            using (GraphicsPath gp = new GraphicsPath())
            {
                gp.AddEllipse(rc.Width - 420, -150, 500, 280);
                using (PathGradientBrush pg = new PathGradientBrush(gp))
                {
                    pg.CenterColor = Color.FromArgb(40, Accent2.R, Accent2.G, Accent2.B);
                    pg.SurroundColors = new Color[] { Color.FromArgb(0, Accent2.R, Accent2.G, Accent2.B) };
                    g.FillPath(pg, gp);
                }
            }
            // 右侧装饰同心弧线
            using (Pen arc = new Pen(Color.FromArgb(16, 160, 190, 255), 1.2f))
            {
                int cx = rc.Width - 120, cy = -40;
                g.DrawEllipse(arc, cx - 150, cy - 60, 300, 200);
                g.DrawEllipse(arc, cx - 110, cy - 30, 220, 160);
                g.DrawEllipse(arc, cx - 70, cy, 140, 120);
            }
            // 顶部亮线（青 → 紫 → 透明）
            using (LinearGradientBrush line = new LinearGradientBrush(new Rectangle(0, 0, Math.Max(1, rc.Width), 3),
                Accent, Accent2, 0f))
            {
                ColorBlend cb = new ColorBlend();
                cb.Colors = new Color[] { Color.FromArgb(0, Accent), Accent, Accent2, Color.FromArgb(0, Accent2) };
                cb.Positions = new float[] { 0f, 0.12f, 0.72f, 1f };
                line.InterpolationColors = cb;
                g.FillRectangle(line, 0, 0, rc.Width, 2);
            }
            // 底部分隔线
            using (Pen sep = new Pen(Color.FromArgb(70, 72, 104, 160), 1f))
                g.DrawLine(sep, 0, rc.Height - 1, rc.Width, rc.Height - 1);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            Rectangle rc = ClientRectangle;
            if (rc.Width <= 0 || rc.Height <= 0) return;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            // 应用徽标：外发光 + 渐变圆角方块
            int s = (int)Math.Round(43f * g.DpiX / 96f);
            RectangleF glow = new RectangleF(20 - 4, (rc.Height - s) / 2f - 4, s + 8, s + 8);
            using (GraphicsPath gp = Gfx.RoundRect(glow, s * 0.34f))
            {
                using (SolidBrush sb = new SolidBrush(Color.FromArgb(42, Accent.R, Accent.G, Accent.B))) g.FillPath(sb, gp);
            }
            RectangleF badge = new RectangleF(20, (rc.Height - s) / 2f, s, s);
            using (GraphicsPath bp = Gfx.RoundRect(badge, s * 0.28f))
            {
                using (LinearGradientBrush bgb = new LinearGradientBrush(badge, Accent, Accent2, 48f))
                    g.FillPath(bgb, bp);
                using (Pen edge = new Pen(Color.FromArgb(95, 255, 255, 255), 1f)) g.DrawPath(edge, bp);
                using (Font bf = new Font("Segoe UI", s * 0.34f, FontStyle.Bold))
                    TextRenderer.DrawText(g, Badge, bf, Rectangle.Round(badge), Color.FromArgb(5, 12, 26),
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            }
        }
    }

    // 胶囊标签（版本号等）：半透明着色底 + 细描边，贴合 Header/页面渐变背景
    public class PillLabel : Label
    {
        public Color PillBack = Color.FromArgb(34, 56, 189, 248);
        public Color PillBorder = Color.FromArgb(90, 56, 189, 248);

        public PillLabel()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
        }

        protected override void OnPaintBackground(PaintEventArgs e) { Bg.FillBehind(this, e.Graphics); }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            RectangleF r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
            if (r.Width > 0 && r.Height > 0)
            {
                using (GraphicsPath p = Gfx.RoundRect(r, r.Height / 2f))
                {
                    using (SolidBrush b = new SolidBrush(PillBack)) g.FillPath(b, p);
                    using (Pen pen = new Pen(PillBorder, 1f)) g.DrawPath(pen, p);
                }
            }
            TextRenderer.DrawText(g, Text, Font, new Rectangle(0, 0, Width, Height), ForeColor,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }
    }

    // 顶栏网络状态胶囊：彩色呼吸圆点 + 状态文字（Text 里开头的「● 」会自动去掉，由圆点代替）
    public class NetPill : Label
    {
        public NetPill()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Regular);
            Size = new Size(330, 30);
        }

        protected override void OnPaintBackground(PaintEventArgs e) { Bg.FillBehind(this, e.Graphics); }
        protected override void OnTextChanged(EventArgs e) { Invalidate(); base.OnTextChanged(e); }
        protected override void OnForeColorChanged(EventArgs e) { Invalidate(); base.OnForeColorChanged(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            RectangleF r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
            if (r.Width <= 0 || r.Height <= 0) return;
            Color dot = ForeColor;
            using (GraphicsPath p = Gfx.RoundRect(r, r.Height / 2f))
            {
                using (SolidBrush b = new SolidBrush(Color.FromArgb(150, 10, 19, 38))) g.FillPath(b, p);
                using (Pen pen = new Pen(Color.FromArgb(80, dot.R, dot.G, dot.B), 1f)) g.DrawPath(pen, p);
            }
            float cx = 17f, cy = Height / 2f;
            using (SolidBrush halo = new SolidBrush(Color.FromArgb(55, dot.R, dot.G, dot.B))) g.FillEllipse(halo, cx - 7f, cy - 7f, 14f, 14f);
            using (SolidBrush core = new SolidBrush(dot)) g.FillEllipse(core, cx - 4f, cy - 4f, 8f, 8f);
            string txt = (Text ?? "").TrimStart('●', ' ');
            Color tc = Color.FromArgb(222, 232, 248);
            TextRenderer.DrawText(g, txt, Font, new Rectangle(29, 0, Math.Max(0, Width - 39), Height), tc,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
        }
    }
}