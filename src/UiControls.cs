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

    // 圆角面板 / 卡片 / 输入框容器
    public class RoundPanel : Panel
    {
        public int Radius = 12;
        public Color BorderColor = Color.Transparent;

        public RoundPanel()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Color.FromArgb(16, 25, 45);
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            Color pb = Parent != null ? Parent.BackColor : BackColor;
            if (pb.A == 0) pb = Color.FromArgb(9, 14, 28);
            using (SolidBrush b = new SolidBrush(pb)) e.Graphics.FillRectangle(b, ClientRectangle);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            RectangleF r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
            using (GraphicsPath p = Gfx.RoundRect(r, Radius))
            {
                using (SolidBrush b = new SolidBrush(BackColor)) g.FillPath(b, p);
                if (BorderColor.A > 0)
                {
                    using (Pen pen = new Pen(BorderColor, 1f)) g.DrawPath(pen, p);
                }
            }
        }
    }

    // 圆角按钮（带悬停/按下反馈）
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

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Color parentBg = Parent != null ? Parent.BackColor : Color.FromArgb(9, 14, 28);
            using (SolidBrush bg = new SolidBrush(parentBg)) g.FillRectangle(bg, ClientRectangle);

            Color baseCol = BackColor;
            if (baseCol.A == 0) baseCol = Color.FromArgb(22, 34, 60);
            Color fill = baseCol;
            if (!Enabled) fill = Gfx.Blend(baseCol, parentBg, 0.55);
            else if (down) fill = Gfx.Darken(baseCol, 0.14);
            else if (hover) fill = Gfx.Lighten(baseCol, 0.13);

            RectangleF r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
            using (GraphicsPath p = Gfx.RoundRect(r, Radius))
            {
                using (SolidBrush b = new SolidBrush(fill)) g.FillPath(b, p);
                Color edge = Enabled ? Color.FromArgb(34, 255, 255, 255) : Color.FromArgb(18, 255, 255, 255);
                using (Pen pen = new Pen(edge, 1f)) g.DrawPath(pen, p);
            }

            Color tc = Enabled ? ForeColor : Gfx.Blend(ForeColor, parentBg, 0.5);
            TextRenderer.DrawText(g, Text, Font, new Rectangle(0, 0, Width, Height), tc,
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
            Color bg = Parent != null ? Parent.BackColor : Color.FromArgb(9, 14, 28);
            if (bg.A == 0) bg = Color.FromArgb(9, 14, 28);
            using (SolidBrush b = new SolidBrush(bg)) g.FillRectangle(b, ClientRectangle);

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

    // 顶栏：渐变背景 + 四角应用图标
    public class HeaderPanel : Panel
    {
        public string Badge = "PL";
        public Color Accent = Color.FromArgb(56, 189, 248);
        public Color Accent2 = Color.FromArgb(129, 140, 248);

        public HeaderPanel()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Color.FromArgb(9, 14, 28);
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            Rectangle rc = ClientRectangle;
            if (rc.Width <= 0 || rc.Height <= 0) return;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (LinearGradientBrush bg = new LinearGradientBrush(new Rectangle(-1, -1, rc.Width + 2, rc.Height + 2),
                Color.FromArgb(18, 30, 58), Color.FromArgb(9, 14, 28), 90f))
            {
                g.FillRectangle(bg, rc);
            }
            // 左上角柔光
            using (GraphicsPath gp = new GraphicsPath())
            {
                gp.AddEllipse(160, -110, 420, 260);
                using (PathGradientBrush pg = new PathGradientBrush(gp))
                {
                    pg.CenterColor = Color.FromArgb(34, Accent.R, Accent.G, Accent.B);
                    pg.SurroundColors = new Color[] { Color.FromArgb(0, Accent.R, Accent.G, Accent.B) };
                    g.FillPath(pg, gp);
                }
            }
            // 顶部细亮线
            using (LinearGradientBrush line = new LinearGradientBrush(new Rectangle(0, 0, Math.Max(1, rc.Width), 2),
                Color.FromArgb(0, Accent.R, Accent.G, Accent.B), Accent, 0f))
            {
                g.FillRectangle(line, 0, 0, rc.Width, 2);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            Rectangle rc = ClientRectangle;
            if (rc.Width <= 0 || rc.Height <= 0) return;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            // 应用徽标
            int s = (int)Math.Round(40f * g.DpiX / 96f);
            RectangleF badge = new RectangleF(22, (rc.Height - s) / 2f, s, s);
            using (GraphicsPath bp = Gfx.RoundRect(badge, s * 0.28f))
            {
                using (LinearGradientBrush bgb = new LinearGradientBrush(badge, Accent, Accent2, 45f))
                    g.FillPath(bgb, bp);
                using (Font bf = new Font("Segoe UI", s * 0.34f, FontStyle.Bold))
                    TextRenderer.DrawText(g, Badge, bf, Rectangle.Round(badge), Color.FromArgb(6, 14, 28),
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            }
        }
    }
}