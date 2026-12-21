using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace XiaoXiDeltaGC
{
    internal static class Theme
    {
        // Layered Tactical Dark Telemetry Palette (v3.0 refined hierarchy)
        public static readonly Color BgDark = Color.FromArgb(11, 15, 23);          // #0B0F17 Deep Obsidian Canvas
        public static readonly Color BgNavRail = Color.FromArgb(14, 20, 30);       // #0E141E Left Navigation Rail
        public static readonly Color CardBg = Color.FromArgb(20, 28, 40);          // #141C28 Primary Card Surface
        public static readonly Color CardBgAlt = Color.FromArgb(27, 38, 54);       // #1B2636 Elevated Surface / Header
        public static readonly Color SurfaceHover = Color.FromArgb(34, 47, 66);    // #222F42 Row / Control Hover
        public static readonly Color SurfaceSelected = Color.FromArgb(36, 56, 82); // #243852 Selected Row
        public static readonly Color CardBorder = Color.FromArgb(33, 46, 64);      // #212E40 Subtle Card Border
        public static readonly Color BorderStrong = Color.FromArgb(52, 72, 96);    // #344860 Focus / Hover Border

        public static readonly Color TextPrimary = Color.FromArgb(241, 245, 249);   // #F1F5F9
        public static readonly Color TextSecondary = Color.FromArgb(148, 163, 184); // #94A3B8
        public static readonly Color TextMuted = Color.FromArgb(100, 116, 139);     // #64748B

        public static readonly Color AccentGreen = Color.FromArgb(34, 197, 94);     // #22C55E
        public static readonly Color AccentGreenHover = Color.FromArgb(22, 163, 74);
        public static readonly Color AccentCyan = Color.FromArgb(56, 189, 248);     // #38BDF8
        public static readonly Color AccentCyanHover = Color.FromArgb(14, 165, 233);
        public static readonly Color AccentPurple = Color.FromArgb(167, 139, 250);  // #A78BFA (AI Copilot)
        public static readonly Color WarnAmber = Color.FromArgb(245, 158, 11);      // #F59E0B
        public static readonly Color DangerRed = Color.FromArgb(239, 68, 68);       // #EF4444

        // Soft semantic badge backgrounds (high readability, zero visual glare)
        public static readonly Color SoftGreenBg = Color.FromArgb(19, 46, 35);
        public static readonly Color SoftCyanBg = Color.FromArgb(17, 42, 60);
        public static readonly Color SoftPurpleBg = Color.FromArgb(38, 28, 62);
        public static readonly Color SoftAmberBg = Color.FromArgb(54, 38, 16);
        public static readonly Color SoftRedBg = Color.FromArgb(58, 22, 26);
        public static readonly Color SoftNeutralBg = Color.FromArgb(28, 38, 52);

        public static readonly Color BtnNeutral = Color.FromArgb(28, 39, 54);
        public static readonly Color BtnNeutralHover = Color.FromArgb(40, 55, 75);

        public static Color ColorForLatency(double ms)
        {
            if (ms < 16.0) return AccentGreen;
            if (ms < 25.0) return WarnAmber;
            return DangerRed;
        }

        public static Color ColorForHealth(HealthLevel level)
        {
            switch (level)
            {
                case HealthLevel.Excellent: return AccentGreen;
                case HealthLevel.Good: return AccentCyan;
                case HealthLevel.Elevated: return WarnAmber;
                case HealthLevel.Severe: return DangerRed;
                default: return TextSecondary;
            }
        }

        public static Color SoftBgForColor(Color accent)
        {
            if (accent == AccentGreen) return SoftGreenBg;
            if (accent == AccentCyan) return SoftCyanBg;
            if (accent == AccentPurple) return SoftPurpleBg;
            if (accent == WarnAmber) return SoftAmberBg;
            if (accent == DangerRed) return SoftRedBg;
            return SoftNeutralBg;
        }

        public static GraphicsPath CreateRoundRect(Rectangle r, int radius)
        {
            int d = Math.Max(2, radius * 2);
            var path = new GraphicsPath();
            if (r.Width < d || r.Height < d)
            {
                path.AddRectangle(r);
                return path;
            }
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }

    internal static class UxThemeHelper
    {
        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
        private static extern int SetWindowTheme(IntPtr hWnd, string pszSubAppName, string pszSubIdList);

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        [StructLayout(LayoutKind.Sequential)]
        private struct MARGINS
        {
            public int cxLeftWidth;
            public int cxRightWidth;
            public int cyTopHeight;
            public int cyBottomHeight;
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmExtendFrameIntoClientArea(IntPtr hWnd, ref MARGINS pMarInset);

        public static void ApplyDarkFramelessChrome(Form form)
        {
            if (form == null || !form.IsHandleCreated) return;
            try
            {
                int dark = 1;
                if (DwmSetWindowAttribute(form.Handle, 20, ref dark, sizeof(int)) != 0)
                    DwmSetWindowAttribute(form.Handle, 19, ref dark, sizeof(int));
            }
            catch { }
            try
            {
                // Windows 11 rounded corners (DWMWCP_ROUND = 2)
                int cornerPref = 2;
                DwmSetWindowAttribute(form.Handle, 33, ref cornerPref, sizeof(int));
            }
            catch { }
            try
            {
                // Windows 11 DWM border color in COLORREF (0x00BBGGRR) matching #253347
                int bgr = (0x47 << 16) | (0x33 << 8) | 0x25;
                DwmSetWindowAttribute(form.Handle, 34, ref bgr, sizeof(int));
            }
            catch { }
            try
            {
                // Subtle 1px DWM inset triggers native drop shadow around frameless windows
                var m = new MARGINS { cxLeftWidth = 0, cxRightWidth = 0, cyTopHeight = 1, cyBottomHeight = 0 };
                DwmExtendFrameIntoClientArea(form.Handle, ref m);
            }
            catch { }
        }

        public static void ApplyDarkScrollbars(Control ctrl)
        {
            if (ctrl == null || ctrl.IsDisposed) return;
            Action apply = () =>
            {
                try
                {
                    if (!ctrl.IsDisposed && ctrl.IsHandleCreated)
                        SetWindowTheme(ctrl.Handle, "DarkMode_Explorer", null);
                }
                catch { }
            };
            if (ctrl.IsHandleCreated) apply();
            ctrl.HandleCreated += (s, e) => apply();
        }

        public static void ApplyDarkTitleBar(Form form)
        {
            if (form == null || !form.IsHandleCreated) return;
            try
            {
                int val = 1;
                if (DwmSetWindowAttribute(form.Handle, 20, ref val, sizeof(int)) != 0)
                    DwmSetWindowAttribute(form.Handle, 19, ref val, sizeof(int));
            }
            catch { }
        }
    }

    internal sealed class DarkColorTable : ProfessionalColorTable
    {
        public override Color MenuBorder { get { return Theme.BorderStrong; } }
        public override Color MenuItemBorder { get { return Theme.BorderStrong; } }
        public override Color MenuItemSelected { get { return Theme.SurfaceHover; } }
        public override Color MenuItemSelectedGradientBegin { get { return Theme.SurfaceHover; } }
        public override Color MenuItemSelectedGradientEnd { get { return Theme.SurfaceHover; } }
        public override Color MenuStripGradientBegin { get { return Theme.CardBg; } }
        public override Color MenuStripGradientEnd { get { return Theme.CardBg; } }
        public override Color ToolStripDropDownBackground { get { return Theme.CardBgAlt; } }
        public override Color ImageMarginGradientBegin { get { return Theme.CardBgAlt; } }
        public override Color ImageMarginGradientMiddle { get { return Theme.CardBgAlt; } }
        public override Color ImageMarginGradientEnd { get { return Theme.CardBgAlt; } }
        public override Color SeparatorDark { get { return Theme.CardBorder; } }
        public override Color SeparatorLight { get { return Theme.CardBorder; } }
    }

    internal sealed class DarkMenuRenderer : ToolStripProfessionalRenderer
    {
        public DarkMenuRenderer() : base(new DarkColorTable())
        {
            RoundedEdges = false;
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled ? Theme.TextPrimary : Theme.TextMuted;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            int y = e.Item.Height / 2;
            using (var pen = new Pen(Theme.CardBorder, 1f))
                e.Graphics.DrawLine(pen, 8, y, e.Item.Width - 8, y);
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            var r = new Rectangle(0, 0, e.AffectedBounds.Width - 1, e.AffectedBounds.Height - 1);
            using (var pen = new Pen(Theme.BorderStrong, 1f))
                e.Graphics.DrawRectangle(pen, r);
        }
    }

    internal static class DarkContextMenuFactory
    {
        public static ContextMenuStrip Create()
        {
            var m = new ContextMenuStrip
            {
                Renderer = new DarkMenuRenderer(),
                BackColor = Theme.CardBgAlt,
                ForeColor = Theme.TextPrimary,
                ShowImageMargin = false,
                Font = new Font("Microsoft YaHei UI", 8.6f)
            };
            return m;
        }
    }

    internal sealed class RoundedCardPanel : Panel
    {
        public Color FillColor { get; set; }
        public Color BorderColor { get; set; }
        public Color TopAccentColor { get; set; }
        public Color LeftAccentColor { get; set; }
        public int CornerRadius { get; set; }

        public RoundedCardPanel()
        {
            FillColor = Theme.CardBg;
            BorderColor = Theme.CardBorder;
            TopAccentColor = Color.Transparent;
            LeftAccentColor = Color.Transparent;
            CornerRadius = 8;
            BackColor = Theme.CardBg;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Parent != null ? Parent.BackColor : Theme.BgDark);

            var rect = new Rectangle(0, 0, Math.Max(1, Width - 1), Math.Max(1, Height - 1));
            using (var path = Theme.CreateRoundRect(rect, CornerRadius))
            using (var br = new SolidBrush(FillColor))
            {
                g.FillPath(br, path);

                if (TopAccentColor != Color.Transparent)
                {
                    var oldClip = g.Clip;
                    g.SetClip(path, CombineMode.Intersect);
                    using (var abr = new SolidBrush(TopAccentColor))
                        g.FillRectangle(abr, 0, 0, Width, 3);
                    g.Clip = oldClip;
                }
                if (LeftAccentColor != Color.Transparent)
                {
                    var oldClip = g.Clip;
                    g.SetClip(path, CombineMode.Intersect);
                    using (var abr = new SolidBrush(LeftAccentColor))
                        g.FillRectangle(abr, 0, 0, 4, Height);
                    g.Clip = oldClip;
                }

                if (BorderColor != Color.Transparent)
                {
                    using (var pen = new Pen(BorderColor, 1f))
                        g.DrawPath(pen, path);
                }
            }
        }
    }

    internal sealed class StatusPillLabel : Control
    {
        public Color PillBackColor { get; set; }
        public Color PillForeColor { get; set; }
        public Color PillBorderColor { get; set; }
        public int CornerRadius { get; set; }

        public StatusPillLabel()
        {
            PillBackColor = Theme.SoftNeutralBg;
            PillForeColor = Theme.TextSecondary;
            PillBorderColor = Theme.CardBorder;
            CornerRadius = 10;
            Font = new Font("Microsoft YaHei UI", 7.6f, FontStyle.Bold);
            Size = new Size(56, 20);
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        public void SetStatus(string text, Color accent)
        {
            Text = text ?? "";
            PillForeColor = accent;
            PillBackColor = Theme.SoftBgForColor(accent);
            PillBorderColor = Color.FromArgb(105, accent.R, accent.G, accent.B);
            int w = MeasureIdealWidth(38, 160);
            int h = Math.Max(19, Font.Height + 6);
            if (Width != w || Height != h) Size = new Size(w, h);
            Invalidate();
        }

        public int MeasureIdealWidth(int minWidth, int maxWidth)
        {
            Size sz = TextRenderer.MeasureText(Text ?? "", Font);
            return Math.Max(minWidth, Math.Min(maxWidth, sz.Width + 14));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Color parentBg = Theme.CardBg;
            var rcp = Parent as RoundedCardPanel;
            if (rcp != null) parentBg = rcp.FillColor;
            else if (Parent != null) parentBg = Parent.BackColor;
            g.Clear(parentBg);

            var rect = new Rectangle(0, 0, Math.Max(1, Width - 1), Math.Max(1, Height - 1));
            int r = Math.Min(CornerRadius, rect.Height / 2);
            using (var path = Theme.CreateRoundRect(rect, r))
            using (var br = new SolidBrush(PillBackColor))
            {
                g.FillPath(br, path);
                if (PillBorderColor != Color.Transparent)
                {
                    using (var pen = new Pen(PillBorderColor, 1f))
                        g.DrawPath(pen, path);
                }
            }
            TextRenderer.DrawText(g, Text, Font, rect, PillForeColor, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }
    }

    internal sealed class FlatButton : Button
    {
        private bool _hover;
        private bool _pressed;
        public Color NormalColor { get; set; }
        public Color HoverColor { get; set; }
        public Color BorderColor { get; set; }
        public Color HoverBorderColor { get; set; }
        public int CornerRadius { get; set; }
        public bool IsSelected { get; set; }

        public FlatButton()
        {
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            Cursor = Cursors.Hand;
            CornerRadius = 6;
            NormalColor = Theme.BtnNeutral;
            HoverColor = Theme.BtnNeutralHover;
            BorderColor = Theme.CardBorder;
            HoverBorderColor = Theme.BorderStrong;
            ForeColor = Theme.TextPrimary;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; _pressed = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs mevent) { _pressed = true; Invalidate(); base.OnMouseDown(mevent); }
        protected override void OnMouseUp(MouseEventArgs mevent) { _pressed = false; Invalidate(); base.OnMouseUp(mevent); }

        protected override void OnPaint(PaintEventArgs pevent)
        {
            var g = pevent.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Parent != null ? Parent.BackColor : Theme.BgDark);

            var rect = new Rectangle(0, 0, Math.Max(1, Width - 1), Math.Max(1, Height - 1));
            Color fill;
            if (!Enabled) fill = Color.FromArgb(26, 34, 46);
            else if (IsSelected) fill = HoverColor;
            else if (_pressed) fill = Color.FromArgb(Math.Max(0, HoverColor.R - 12), Math.Max(0, HoverColor.G - 12), Math.Max(0, HoverColor.B - 12));
            else if (_hover) fill = HoverColor;
            else fill = NormalColor;

            Color bdr = !Enabled ? Theme.CardBorder : ((_hover || IsSelected) && HoverBorderColor != Color.Transparent ? HoverBorderColor : BorderColor);

            using (var path = Theme.CreateRoundRect(rect, CornerRadius))
            using (var brush = new SolidBrush(fill))
            {
                g.FillPath(brush, path);
                if (bdr != Color.Transparent)
                {
                    using (var pen = new Pen(bdr, 1f))
                        g.DrawPath(pen, path);
                }
            }

            Color textCol = Enabled ? ForeColor : Theme.TextMuted;
            TextRenderer.DrawText(g, Text, Font, rect, textCol, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }
    }

    internal sealed class DarkProgressBar : Control
    {
        private int _value;
        public int Minimum { get; set; }
        public int Maximum { get; set; }
        public int Value
        {
            get { return _value; }
            set
            {
                int v = Math.Max(Minimum, Math.Min(Maximum, value));
                if (v != _value) { _value = v; Invalidate(); }
            }
        }
        public Color FillColor { get; set; }

        public DarkProgressBar()
        {
            Minimum = 0;
            Maximum = 100;
            FillColor = Theme.AccentCyan;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Parent != null ? Parent.BackColor : Theme.BgDark);

            int h = Math.Min(Height, 10);
            int y = (Height - h) / 2;
            var track = new Rectangle(0, y, Math.Max(2, Width - 1), Math.Max(4, h - 1));
            int r = track.Height / 2;
            using (var path = Theme.CreateRoundRect(track, r))
            using (var tbr = new SolidBrush(Theme.CardBgAlt))
            using (var pen = new Pen(Theme.CardBorder, 1f))
            {
                g.FillPath(tbr, path);
                g.DrawPath(pen, path);
            }

            double frac = Maximum > Minimum ? (double)(_value - Minimum) / (Maximum - Minimum) : 0.0;
            int fw = (int)Math.Round(track.Width * frac);
            if (fw >= 4)
            {
                var fillRect = new Rectangle(track.X, track.Y, fw, track.Height);
                using (var fpath = Theme.CreateRoundRect(fillRect, r))
                using (var fbr = new LinearGradientBrush(fillRect, Theme.AccentCyan, Theme.AccentGreen, LinearGradientMode.Horizontal))
                {
                    g.FillPath(fbr, fpath);
                }
            }
        }
    }

    internal sealed class DarkComboBox : ComboBox
    {
        private const int WM_PAINT = 0x000F;
        private const int WM_PRINT = 0x0317;
        private bool _hover;

        public DarkComboBox()
        {
            DrawMode = DrawMode.OwnerDrawFixed;
            FlatStyle = FlatStyle.Flat;
            BackColor = Theme.CardBg;
            ForeColor = Theme.TextPrimary;
            ItemHeight = 20;
            SetStyle(ControlStyles.OptimizedDoubleBuffer, true);
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnDrawItem(DrawItemEventArgs e)
        {
            if (e.Index < 0 || e.Index >= Items.Count)
            {
                using (var br = new SolidBrush(Theme.CardBg))
                    e.Graphics.FillRectangle(br, e.Bounds);
                return;
            }
            bool sel = (e.State & DrawItemState.Selected) == DrawItemState.Selected;
            Color bg = sel ? Theme.SurfaceSelected : Theme.CardBgAlt;
            using (var br = new SolidBrush(bg))
                e.Graphics.FillRectangle(br, e.Bounds);

            string txt = GetItemText(Items[e.Index]);
            var r = new Rectangle(e.Bounds.X + 6, e.Bounds.Y, Math.Max(0, e.Bounds.Width - 10), e.Bounds.Height);
            TextRenderer.DrawText(e.Graphics, txt, Font, r, sel ? Theme.TextPrimary : Theme.TextPrimary,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }

        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            if (m.Msg == WM_PAINT)
            {
                using (var g = Graphics.FromHwnd(Handle))
                    PaintDarkChrome(g);
            }
            else if (m.Msg == WM_PRINT && m.WParam != IntPtr.Zero)
            {
                using (var g = Graphics.FromHdc(m.WParam))
                    PaintDarkChrome(g);
            }
        }

        private void PaintDarkChrome(Graphics g)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int btnW = SystemInformation.VerticalScrollBarWidth + 4;
            var btnRect = new Rectangle(Width - btnW, 1, btnW - 1, Height - 2);
            using (var bg = new SolidBrush(_hover || DroppedDown ? Theme.CardBgAlt : Theme.CardBg))
                g.FillRectangle(bg, btnRect);

            int cx = btnRect.X + btnRect.Width / 2;
            int cy = btnRect.Y + btnRect.Height / 2;
            using (var pen = new Pen(_hover || DroppedDown ? Theme.AccentCyan : Theme.TextSecondary, 1.5f))
            {
                g.DrawLine(pen, cx - 4, cy - 2, cx, cy + 2);
                g.DrawLine(pen, cx, cy + 2, cx + 4, cy - 2);
            }

            using (var bpen = new Pen(Focused || DroppedDown ? Theme.AccentCyan : (_hover ? Theme.BorderStrong : Theme.CardBorder), 1f))
                g.DrawRectangle(bpen, 0, 0, Width - 1, Height - 1);
            using (var mpen = new Pen(Theme.CardBg, 1f))
                g.DrawRectangle(mpen, 1, 1, Width - 3, Height - 3);
        }
    }

    internal sealed class TabPillButton : Button
    {
        private bool _hover;
        public bool IsActive { get; set; }
        public string BadgeText { get; set; }
        public Color BadgeColor { get; set; }

        public TabPillButton()
        {
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            Cursor = Cursors.Hand;
            BadgeColor = Theme.WarnAmber;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnPaint(PaintEventArgs pevent)
        {
            var g = pevent.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Parent != null ? Parent.BackColor : Theme.BgDark);

            var pillRect = new Rectangle(2, 2, Math.Max(4, Width - 5), Math.Max(4, Height - 5));
            Color bg = IsActive ? Theme.CardBgAlt : (_hover ? Theme.CardBg : Color.Transparent);
            if (bg != Color.Transparent)
            {
                using (var path = Theme.CreateRoundRect(pillRect, 7))
                using (var br = new SolidBrush(bg))
                {
                    g.FillPath(br, path);
                    if (IsActive)
                    {
                        using (var pen = new Pen(Theme.BorderStrong, 1f))
                            g.DrawPath(pen, path);
                    }
                }
            }

            if (IsActive)
            {
                using (var accent = new SolidBrush(Theme.AccentCyan))
                    g.FillRectangle(accent, 14, Height - 4, Math.Max(12, Width - 28), 2);
            }

            Color fg = IsActive ? Theme.TextPrimary : (_hover ? Theme.TextPrimary : Theme.TextSecondary);
            bool hasBadge = !string.IsNullOrEmpty(BadgeText);
            using (var f = new Font("Microsoft YaHei UI", 8.8f, IsActive ? FontStyle.Bold : FontStyle.Regular))
            {
                if (!hasBadge)
                {
                    TextRenderer.DrawText(g, Text, f, pillRect, fg, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                }
                else
                {
                    using (var bf = new Font("Microsoft YaHei UI", 7.2f, FontStyle.Bold))
                    {
                        Size tSz = TextRenderer.MeasureText(Text, f);
                        Size bSz = TextRenderer.MeasureText(BadgeText, bf);
                        int bw = Math.Max(18, bSz.Width + 8);
                        int bh = 16;
                        int totalW = Math.Min(pillRect.Width - 8, tSz.Width + 4 + bw);
                        int sx = pillRect.X + Math.Max(4, (pillRect.Width - totalW) / 2);
                        var tr = new Rectangle(sx, pillRect.Y, Math.Max(10, totalW - bw - 2), pillRect.Height);
                        TextRenderer.DrawText(g, Text, f, tr, fg, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

                        var brRect = new Rectangle(tr.Right + 2, pillRect.Y + (pillRect.Height - bh) / 2, bw, bh);
                        using (var bp = Theme.CreateRoundRect(brRect, bh / 2))
                        using (var bbg = new SolidBrush(Theme.SoftBgForColor(BadgeColor)))
                        using (var bpen = new Pen(Color.FromArgb(110, BadgeColor.R, BadgeColor.G, BadgeColor.B), 1f))
                        {
                            g.FillPath(bbg, bp);
                            g.DrawPath(bpen, bp);
                        }
                        TextRenderer.DrawText(g, BadgeText, bf, brRect, BadgeColor, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
                    }
                }
            }
        }
    }

    internal sealed class DarkListView : ListView
    {
        private int _hoverRow = -1;
        private int _sortCol = -1;
        private bool _sortAsc = true;
        private readonly ContextMenuStrip _ctx;
        private int _lastRightClickCol = 0;
        private bool _stretchingLastCol;
        private int _minLastColWidth = 80;

        public bool AllowColumnSort { get; set; }

        public DarkListView()
        {
            DoubleBuffered = true;
            View = View.Details;
            FullRowSelect = true;
            HideSelection = false;
            OwnerDraw = true;
            BackColor = Theme.CardBg;
            ForeColor = Theme.TextPrimary;
            BorderStyle = BorderStyle.None;
            AllowColumnSort = true;

            // Increase row height cleanly via transparent ImageList
            var rowSizer = new ImageList { ImageSize = new Size(1, 25) };
            SmallImageList = rowSizer;

            UxThemeHelper.ApplyDarkScrollbars(this);

            _ctx = DarkContextMenuFactory.Create();
            _ctx.Items.Add("复制当前单元格", null, (s, e) => CopySelectedCell());
            _ctx.Items.Add("复制整行内容", null, (s, e) => CopySelectedRows());
            ContextMenuStrip = _ctx;
        }

        public void SetDpiRowHeight(float dpiScale)
        {
            int h = Math.Max(22, (int)Math.Round(25 * dpiScale));
            if (SmallImageList != null) SmallImageList.Dispose();
            SmallImageList = new ImageList { ImageSize = new Size(1, h) };
        }

        public void StretchLastColumn()
        {
            if (_stretchingLastCol || Columns.Count == 0 || ClientSize.Width <= 40) return;
            _stretchingLastCol = true;
            try
            {
                int prevW = 0;
                for (int i = 0; i < Columns.Count - 1; i++) prevW += Columns[i].Width;
                int lastIdx = Columns.Count - 1;
                if (_minLastColWidth <= 80 && Columns[lastIdx].Width > _minLastColWidth)
                    _minLastColWidth = Columns[lastIdx].Width;
                int target = Math.Max(_minLastColWidth, ClientSize.Width - prevW - 2);
                if (Math.Abs(Columns[lastIdx].Width - target) >= 2)
                    Columns[lastIdx].Width = target;
            }
            catch { }
            finally { _stretchingLastCol = false; }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            StretchLastColumn();
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            StretchLastColumn();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            var hit = HitTest(e.Location);
            int idx = hit.Item != null ? hit.Item.Index : -1;
            if (idx != _hoverRow)
            {
                int old = _hoverRow;
                _hoverRow = idx;
                if (old >= 0 && old < Items.Count) Invalidate(Items[old].Bounds);
                if (_hoverRow >= 0 && _hoverRow < Items.Count) Invalidate(Items[_hoverRow].Bounds);
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_hoverRow >= 0 && _hoverRow < Items.Count)
            {
                int old = _hoverRow;
                _hoverRow = -1;
                Invalidate(Items[old].Bounds);
            }
            else _hoverRow = -1;
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Right)
            {
                var hit = HitTest(e.Location);
                if (hit.Item != null && hit.SubItem != null)
                {
                    _lastRightClickCol = hit.Item.SubItems.IndexOf(hit.SubItem);
                }
            }
        }

        protected override void OnColumnClick(ColumnClickEventArgs e)
        {
            base.OnColumnClick(e);
            if (!AllowColumnSort || Items.Count <= 1) return;
            if (_sortCol == e.Column) _sortAsc = !_sortAsc;
            else { _sortCol = e.Column; _sortAsc = true; }
            ListViewItemSorter = new SmartColumnComparer(_sortCol, _sortAsc);
            Sort();
            Invalidate();
        }

        public void ResetSortState()
        {
            _sortCol = -1;
            _sortAsc = true;
            ListViewItemSorter = null;
        }

        private void CopySelectedCell()
        {
            if (SelectedItems.Count == 0) return;
            var it = SelectedItems[0];
            int col = (_lastRightClickCol >= 0 && _lastRightClickCol < it.SubItems.Count) ? _lastRightClickCol : 0;
            string txt = it.SubItems[col].Text;
            if (!string.IsNullOrEmpty(txt))
            {
                try { Clipboard.SetText(txt); } catch { }
            }
        }

        private void CopySelectedRows()
        {
            if (SelectedItems.Count == 0) return;
            var lines = new List<string>();
            foreach (ListViewItem it in SelectedItems)
            {
                var cols = new List<string>();
                for (int i = 0; i < it.SubItems.Count; i++) cols.Add(it.SubItems[i].Text);
                lines.Add(string.Join("\t", cols));
            }
            try { Clipboard.SetText(string.Join(Environment.NewLine, lines)); } catch { }
        }

        protected override void OnDrawColumnHeader(DrawListViewColumnHeaderEventArgs e)
        {
            using (var bg = new SolidBrush(Theme.CardBgAlt))
            using (var pen = new Pen(Theme.CardBorder, 1f))
            {
                e.Graphics.FillRectangle(bg, e.Bounds);
                e.Graphics.DrawLine(pen, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
                e.Graphics.DrawLine(pen, e.Bounds.Right - 1, e.Bounds.Top + 4, e.Bounds.Right - 1, e.Bounds.Bottom - 4);
            }
            string hdr = e.Header.Text;
            if (AllowColumnSort && e.ColumnIndex == _sortCol)
                hdr += _sortAsc ? " ▲" : " ▼";
            var rect = new Rectangle(e.Bounds.X + 8, e.Bounds.Y, Math.Max(0, e.Bounds.Width - 12), e.Bounds.Height);
            Color fg = (AllowColumnSort && e.ColumnIndex == _sortCol) ? Theme.AccentCyan : Theme.TextSecondary;
            using (var hf = new Font(Font.FontFamily, Math.Max(8.0f, Font.Size - 0.2f), FontStyle.Bold))
            {
                TextRenderer.DrawText(e.Graphics, hdr, hf, rect, fg, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            }
        }

        protected override void OnDrawItem(DrawListViewItemEventArgs e) { }

        protected override void OnDrawSubItem(DrawListViewSubItemEventArgs e)
        {
            Color bgCol;
            if (e.Item.Selected) bgCol = Theme.SurfaceSelected;
            else if (e.ItemIndex == _hoverRow) bgCol = Theme.SurfaceHover;
            else bgCol = (e.ItemIndex % 2 == 0) ? Theme.CardBg : Color.FromArgb(15, 21, 30);

            using (var bg = new SolidBrush(bgCol))
                e.Graphics.FillRectangle(bg, e.Bounds);

            if (e.Item.Selected && e.ColumnIndex == 0)
            {
                using (var acc = new SolidBrush(Theme.AccentCyan))
                    e.Graphics.FillRectangle(acc, e.Bounds.X, e.Bounds.Y + 2, 3, Math.Max(2, e.Bounds.Height - 4));
            }

            // Subtle bottom divider
            using (var div = new Pen(Color.FromArgb(24, 34, 48), 1f))
                e.Graphics.DrawLine(div, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);

            Color fgCol = e.SubItem.ForeColor != Color.Empty ? e.SubItem.ForeColor : Theme.TextPrimary;
            int padLeft = (e.ColumnIndex == 0) ? 9 : 8;
            var rect = new Rectangle(e.Bounds.X + padLeft, e.Bounds.Y, Math.Max(0, e.Bounds.Width - padLeft - 4), e.Bounds.Height);
            TextRenderer.DrawText(e.Graphics, e.SubItem.Text, Font, rect, fgCol, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }

        private sealed class SmartColumnComparer : IComparer
        {
            private readonly int _col;
            private readonly bool _asc;

            public SmartColumnComparer(int col, bool asc) { _col = col; _asc = asc; }

            public int Compare(object x, object y)
            {
                var a = x as ListViewItem;
                var b = y as ListViewItem;
                string sa = (a != null && _col < a.SubItems.Count) ? a.SubItems[_col].Text : "";
                string sb = (b != null && _col < b.SubItems.Count) ? b.SubItems[_col].Text : "";

                double da, db;
                bool na = TryExtractLeadingNumber(sa, out da);
                bool nb = TryExtractLeadingNumber(sb, out db);
                int cmp;
                if (na && nb) cmp = da.CompareTo(db);
                else cmp = string.Compare(sa, sb, StringComparison.OrdinalIgnoreCase);
                return _asc ? cmp : -cmp;
            }

            private static bool TryExtractLeadingNumber(string s, out double val)
            {
                val = 0;
                if (string.IsNullOrWhiteSpace(s)) return false;
                string t = s.Trim();
                int start = 0;
                while (start < t.Length && (t[start] == '~' || t[start] == '+' || t[start] == '⚠')) start++;
                int end = start;
                bool hasDigit = false;
                while (end < t.Length && (char.IsDigit(t[end]) || t[end] == '.' || (t[end] == '-' && end == start) || t[end] == ','))
                {
                    if (char.IsDigit(t[end])) hasDigit = true;
                    end++;
                }
                if (!hasDigit || end <= start) return false;
                string num = t.Substring(start, end - start).Replace(",", "");
                return double.TryParse(num, NumberStyles.Float, CultureInfo.InvariantCulture, out val);
            }
        }
    }

    // ==================== v3.0 Vector Icons & Modern Progressive-Disclosure Controls ====================

    internal enum IconKind
    {
        None = 0,
        Overview,
        Stutter,
        Metrics,
        SystemAi,
        Live,
        Hud,
        More,
        Folder,
        Scan,
        Copy,
        ChevronRight,
        ChevronDown,
        Info,
        Compare,
        Check,
        Warning,
        Close,
        Upload,
        Swap
    }

    internal static class VectorIcons
    {
        public static void Draw(Graphics g, IconKind kind, RectangleF bounds, Color color, float strokeWidth)
        {
            if (kind == IconKind.None) return;
            var oldSmooth = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float x = bounds.X;
            float y = bounds.Y;
            float w = bounds.Width;
            float h = bounds.Height;
            float s = Math.Min(w, h);
            float ox = x + (w - s) / 2f;
            float oy = y + (h - s) / 2f;
            Func<float, float> X = u => ox + u * s;
            Func<float, float> Y = v => oy + v * s;

            using (var pen = new Pen(color, strokeWidth) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            using (var br = new SolidBrush(color))
            {
                switch (kind)
                {
                    case IconKind.Overview:
                        g.DrawRectangle(pen, X(0.12f), Y(0.12f), s * 0.32f, s * 0.32f);
                        g.DrawRectangle(pen, X(0.56f), Y(0.12f), s * 0.32f, s * 0.32f);
                        g.DrawRectangle(pen, X(0.12f), Y(0.56f), s * 0.32f, s * 0.32f);
                        g.DrawRectangle(pen, X(0.56f), Y(0.56f), s * 0.32f, s * 0.32f);
                        break;
                    case IconKind.Stutter:
                        g.DrawLines(pen, new PointF[]
                        {
                            new PointF(X(0.06f), Y(0.52f)),
                            new PointF(X(0.28f), Y(0.52f)),
                            new PointF(X(0.40f), Y(0.16f)),
                            new PointF(X(0.58f), Y(0.84f)),
                            new PointF(X(0.72f), Y(0.42f)),
                            new PointF(X(0.80f), Y(0.52f)),
                            new PointF(X(0.94f), Y(0.52f))
                        });
                        break;
                    case IconKind.Metrics:
                        g.DrawLine(pen, X(0.12f), Y(0.84f), X(0.88f), Y(0.84f));
                        g.DrawLine(pen, X(0.12f), Y(0.18f), X(0.12f), Y(0.84f));
                        g.DrawLines(pen, new PointF[]
                        {
                            new PointF(X(0.20f), Y(0.66f)),
                            new PointF(X(0.40f), Y(0.48f)),
                            new PointF(X(0.60f), Y(0.56f)),
                            new PointF(X(0.84f), Y(0.26f))
                        });
                        break;
                    case IconKind.SystemAi:
                        // 4-point star sparkle + minor dot
                        g.DrawLines(pen, new PointF[]
                        {
                            new PointF(X(0.50f), Y(0.10f)),
                            new PointF(X(0.61f), Y(0.39f)),
                            new PointF(X(0.90f), Y(0.50f)),
                            new PointF(X(0.61f), Y(0.61f)),
                            new PointF(X(0.50f), Y(0.90f)),
                            new PointF(X(0.39f), Y(0.61f)),
                            new PointF(X(0.10f), Y(0.50f)),
                            new PointF(X(0.39f), Y(0.39f)),
                            new PointF(X(0.50f), Y(0.10f))
                        });
                        g.FillEllipse(br, X(0.76f), Y(0.12f), s * 0.14f, s * 0.14f);
                        break;
                    case IconKind.Live:
                        g.DrawEllipse(pen, X(0.14f), Y(0.14f), s * 0.72f, s * 0.72f);
                        g.FillEllipse(br, X(0.36f), Y(0.36f), s * 0.28f, s * 0.28f);
                        break;
                    case IconKind.Hud:
                        g.DrawRectangle(pen, X(0.12f), Y(0.22f), s * 0.76f, s * 0.56f);
                        g.DrawRectangle(pen, X(0.48f), Y(0.44f), s * 0.30f, s * 0.24f);
                        break;
                    case IconKind.More:
                        float dr = s * 0.14f;
                        g.FillEllipse(br, X(0.16f) - dr / 2f, Y(0.50f) - dr / 2f, dr, dr);
                        g.FillEllipse(br, X(0.50f) - dr / 2f, Y(0.50f) - dr / 2f, dr, dr);
                        g.FillEllipse(br, X(0.84f) - dr / 2f, Y(0.50f) - dr / 2f, dr, dr);
                        break;
                    case IconKind.Folder:
                        g.DrawLines(pen, new PointF[]
                        {
                            new PointF(X(0.10f), Y(0.26f)),
                            new PointF(X(0.38f), Y(0.26f)),
                            new PointF(X(0.48f), Y(0.38f)),
                            new PointF(X(0.90f), Y(0.38f)),
                            new PointF(X(0.90f), Y(0.80f)),
                            new PointF(X(0.10f), Y(0.80f)),
                            new PointF(X(0.10f), Y(0.26f))
                        });
                        break;
                    case IconKind.Scan:
                        g.DrawEllipse(pen, X(0.14f), Y(0.14f), s * 0.52f, s * 0.52f);
                        g.DrawLine(pen, X(0.58f), Y(0.58f), X(0.86f), Y(0.86f));
                        break;
                    case IconKind.Copy:
                        g.DrawRectangle(pen, X(0.32f), Y(0.14f), s * 0.50f, s * 0.58f);
                        g.DrawLines(pen, new PointF[]
                        {
                            new PointF(X(0.20f), Y(0.30f)),
                            new PointF(X(0.20f), Y(0.86f)),
                            new PointF(X(0.68f), Y(0.86f))
                        });
                        break;
                    case IconKind.ChevronRight:
                        g.DrawLines(pen, new PointF[]
                        {
                            new PointF(X(0.34f), Y(0.22f)),
                            new PointF(X(0.66f), Y(0.50f)),
                            new PointF(X(0.34f), Y(0.78f))
                        });
                        break;
                    case IconKind.ChevronDown:
                        g.DrawLines(pen, new PointF[]
                        {
                            new PointF(X(0.22f), Y(0.36f)),
                            new PointF(X(0.50f), Y(0.66f)),
                            new PointF(X(0.78f), Y(0.36f))
                        });
                        break;
                    case IconKind.Info:
                        g.DrawEllipse(pen, X(0.12f), Y(0.12f), s * 0.76f, s * 0.76f);
                        g.DrawLine(pen, X(0.50f), Y(0.46f), X(0.50f), Y(0.72f));
                        g.FillEllipse(br, X(0.44f), Y(0.26f), s * 0.12f, s * 0.12f);
                        break;
                    case IconKind.Compare:
                        g.DrawLine(pen, X(0.22f), Y(0.82f), X(0.22f), Y(0.44f));
                        g.DrawLine(pen, X(0.50f), Y(0.82f), X(0.50f), Y(0.18f));
                        g.DrawLine(pen, X(0.78f), Y(0.82f), X(0.78f), Y(0.58f));
                        break;
                    case IconKind.Check:
                        g.DrawLines(pen, new PointF[]
                        {
                            new PointF(X(0.18f), Y(0.52f)),
                            new PointF(X(0.42f), Y(0.76f)),
                            new PointF(X(0.84f), Y(0.26f))
                        });
                        break;
                    case IconKind.Warning:
                        g.DrawLines(pen, new PointF[]
                        {
                            new PointF(X(0.50f), Y(0.14f)),
                            new PointF(X(0.88f), Y(0.84f)),
                            new PointF(X(0.12f), Y(0.84f)),
                            new PointF(X(0.50f), Y(0.14f))
                        });
                        g.DrawLine(pen, X(0.50f), Y(0.40f), X(0.50f), Y(0.60f));
                        g.FillEllipse(br, X(0.45f), Y(0.69f), s * 0.10f, s * 0.10f);
                        break;
                    case IconKind.Upload:
                        g.DrawLine(pen, X(0.50f), Y(0.72f), X(0.50f), Y(0.22f));
                        g.DrawLines(pen, new PointF[]
                        {
                            new PointF(X(0.28f), Y(0.44f)),
                            new PointF(X(0.50f), Y(0.20f)),
                            new PointF(X(0.72f), Y(0.44f))
                        });
                        g.DrawLine(pen, X(0.18f), Y(0.84f), X(0.82f), Y(0.84f));
                        break;
                    case IconKind.Close:
                        g.DrawLine(pen, X(0.24f), Y(0.24f), X(0.76f), Y(0.76f));
                        g.DrawLine(pen, X(0.76f), Y(0.24f), X(0.24f), Y(0.76f));
                        break;
                    case IconKind.Swap:
                        // Top arrow -> right
                        g.DrawLine(pen, X(0.16f), Y(0.32f), X(0.84f), Y(0.32f));
                        g.DrawLines(pen, new PointF[]
                        {
                            new PointF(X(0.64f), Y(0.16f)),
                            new PointF(X(0.84f), Y(0.32f)),
                            new PointF(X(0.64f), Y(0.48f))
                        });
                        // Bottom arrow <- left
                        g.DrawLine(pen, X(0.84f), Y(0.68f), X(0.16f), Y(0.68f));
                        g.DrawLines(pen, new PointF[]
                        {
                            new PointF(X(0.36f), Y(0.52f)),
                            new PointF(X(0.16f), Y(0.68f)),
                            new PointF(X(0.36f), Y(0.84f))
                        });
                        break;
                }
            }
            g.SmoothingMode = oldSmooth;
        }
    }

    internal sealed class NavRailButton : Control
    {
        private bool _hover;
        public bool IsActive { get; set; }
        public IconKind Icon { get; set; }
        public string BadgeText { get; set; }
        public Color BadgeColor { get; set; }
        public Color ActiveDotColor { get; set; }
        public Color AccentColor { get; set; }

        public NavRailButton()
        {
            Cursor = Cursors.Hand;
            BadgeColor = Theme.WarnAmber;
            ActiveDotColor = Color.Transparent;
            AccentColor = Theme.AccentCyan;
            Font = new Font("Microsoft YaHei UI", 9.0f, FontStyle.Regular);
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Parent != null ? Parent.BackColor : Theme.BgNavRail);

            var rect = new Rectangle(2, 2, Math.Max(4, Width - 5), Math.Max(4, Height - 5));
            Color bg = IsActive ? Theme.CardBgAlt : (_hover ? Color.FromArgb(20, 29, 42) : Color.Transparent);
            if (bg != Color.Transparent)
            {
                using (var path = Theme.CreateRoundRect(rect, 8))
                using (var br = new SolidBrush(bg))
                {
                    g.FillPath(br, path);
                    if (IsActive)
                    {
                        using (var p = new Pen(Theme.BorderStrong, 1f))
                            g.DrawPath(p, path);
                    }
                }
            }

            if (IsActive)
            {
                using (var bar = new SolidBrush(AccentColor))
                    g.FillRectangle(bar, 2, Height / 2 - 10, 3, 20);
            }

            Color iconCol = IsActive ? AccentColor : (_hover ? Theme.TextPrimary : Theme.TextSecondary);
            if (ActiveDotColor != Color.Transparent)
            {
                using (var dbr = new SolidBrush(ActiveDotColor))
                    g.FillEllipse(dbr, 15, (Height - 8) / 2, 8, 8);
            }
            else
            {
                VectorIcons.Draw(g, Icon, new RectangleF(13, (Height - 16) / 2f, 16, 16), iconCol, 1.55f);
            }

            int rightReserve = 8;
            if (!string.IsNullOrEmpty(BadgeText))
            {
                using (var bf = new Font("Microsoft YaHei UI", 7.2f, FontStyle.Bold))
                {
                    Size bSz = TextRenderer.MeasureText(BadgeText, bf);
                    int bw = Math.Max(20, bSz.Width + 10);
                    int bh = 17;
                    var brRect = new Rectangle(Width - bw - 8, (Height - bh) / 2, bw, bh);
                    using (var bp = Theme.CreateRoundRect(brRect, bh / 2))
                    using (var bbg = new SolidBrush(Theme.SoftBgForColor(BadgeColor)))
                    using (var bpen = new Pen(Color.FromArgb(120, BadgeColor.R, BadgeColor.G, BadgeColor.B), 1f))
                    {
                        g.FillPath(bbg, bp);
                        g.DrawPath(bpen, bp);
                    }
                    TextRenderer.DrawText(g, BadgeText, bf, brRect, BadgeColor, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
                    rightReserve = bw + 14;
                }
            }

            Color fg = IsActive ? Theme.TextPrimary : (_hover ? Theme.TextPrimary : Theme.TextSecondary);
            using (var tf = new Font("Microsoft YaHei UI", Font.Size, IsActive ? FontStyle.Bold : FontStyle.Regular))
            {
                var tr = new Rectangle(37, 0, Math.Max(10, Width - 37 - rightReserve), Height);
                TextRenderer.DrawText(g, Text, tf, tr, fg, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            }
        }
    }

    internal sealed class SegmentedControl : Control
    {
        private string[] _items = new string[0];
        private int _selectedIndex;
        private int _hoverIndex = -1;

        public event EventHandler SelectedIndexChanged;

        public int SelectedIndex
        {
            get { return _selectedIndex; }
            set
            {
                int clamped = _items.Length == 0 ? 0 : Math.Max(0, Math.Min(_items.Length - 1, value));
                if (clamped != _selectedIndex)
                {
                    _selectedIndex = clamped;
                    Invalidate();
                    var h = SelectedIndexChanged;
                    if (h != null) h(this, EventArgs.Empty);
                }
            }
        }

        public SegmentedControl()
        {
            Cursor = Cursors.Hand;
            Font = new Font("Microsoft YaHei UI", 8.6f);
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        public void SetItems(params string[] items)
        {
            _items = items ?? new string[0];
            if (_selectedIndex >= _items.Length) _selectedIndex = Math.Max(0, _items.Length - 1);
            Invalidate();
        }

        public int MeasureIdealWidth(int padPerItem)
        {
            int total = 8;
            using (var bf = new Font(Font.FontFamily, Font.Size, FontStyle.Bold))
            {
                for (int i = 0; i < _items.Length; i++)
                {
                    total += TextRenderer.MeasureText(_items[i], bf).Width + padPerItem;
                }
            }
            return Math.Max(100, total);
        }

        private int HitIndex(int mx)
        {
            if (_items.Length == 0) return -1;
            int innerW = Math.Max(1, Width - 6);
            int idx = (int)Math.Floor((double)(mx - 3) / innerW * _items.Length);
            if (idx < 0 || idx >= _items.Length) return -1;
            return idx;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int idx = HitIndex(e.X);
            if (idx != _hoverIndex) { _hoverIndex = idx; Invalidate(); }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_hoverIndex != -1) { _hoverIndex = -1; Invalidate(); }
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            int idx = HitIndex(e.X);
            if (idx >= 0 && idx != _selectedIndex)
            {
                SelectedIndex = idx;
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Parent != null ? Parent.BackColor : Theme.BgDark);

            var track = new Rectangle(0, 0, Math.Max(4, Width - 1), Math.Max(4, Height - 1));
            using (var tp = Theme.CreateRoundRect(track, 8))
            using (var tbr = new SolidBrush(Theme.BgNavRail))
            using (var tpen = new Pen(Theme.CardBorder, 1f))
            {
                g.FillPath(tbr, tp);
                g.DrawPath(tpen, tp);
            }

            if (_items.Length == 0) return;
            float segW = (float)(Width - 6) / _items.Length;
            for (int i = 0; i < _items.Length; i++)
            {
                var sr = new Rectangle((int)Math.Round(3 + i * segW), 3, Math.Max(8, (int)Math.Round(segW) - 1), Math.Max(8, Height - 7));
                bool sel = (i == _selectedIndex);
                bool hov = (i == _hoverIndex);
                if (sel)
                {
                    using (var sp = Theme.CreateRoundRect(sr, 6))
                    using (var sbr = new SolidBrush(Theme.CardBgAlt))
                    using (var spen = new Pen(Theme.BorderStrong, 1f))
                    {
                        g.FillPath(sbr, sp);
                        g.DrawPath(spen, sp);
                    }
                }
                else if (hov)
                {
                    using (var sp = Theme.CreateRoundRect(sr, 6))
                    using (var sbr = new SolidBrush(Color.FromArgb(20, 29, 42)))
                        g.FillPath(sbr, sp);
                }
                Color fg = sel ? Theme.AccentCyan : (hov ? Theme.TextPrimary : Theme.TextSecondary);
                using (var tf = new Font(Font.FontFamily, Font.Size, sel ? FontStyle.Bold : FontStyle.Regular))
                {
                    TextRenderer.DrawText(g, _items[i], tf, sr, fg, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                }
            }
        }
    }

    internal sealed class ActionCardControl : Panel
    {
        private readonly StatusPillLabel _pill;
        private readonly Label _lblTitle;
        private readonly Label _lblDetail;
        private readonly FlatButton _btnAction;
        private readonly Color _accent;
        private readonly float _dpi;
        private int S(int px) { return (int)Math.Round(px * _dpi); }

        public ActionCardControl(ActionCardItem item, float dpiScale, Action<ActionCardItem> onAction)
        {
            _dpi = Math.Max(1.0f, dpiScale);
            _accent = Theme.ColorForHealth(item.Severity);
            BackColor = Theme.CardBg;
            Margin = new Padding(0, 0, 0, S(8));
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);

            _pill = new StatusPillLabel();
            _pill.SetStatus(item.CategoryTag, _accent);

            _lblTitle = new Label
            {
                Text = item.ShortTitle,
                ForeColor = item.Severity == HealthLevel.Severe ? Color.FromArgb(254, 226, 226) : Theme.TextPrimary,
                Font = new Font("Microsoft YaHei UI", 9.2f, FontStyle.Bold),
                UseMnemonic = false,
                BackColor = Color.Transparent
            };

            _lblDetail = new Label
            {
                Text = item.PlainDetail,
                ForeColor = Theme.TextSecondary,
                Font = new Font("Microsoft YaHei UI", 8.5f),
                UseMnemonic = false,
                BackColor = Color.Transparent
            };

            Controls.Add(_pill);
            Controls.Add(_lblTitle);
            Controls.Add(_lblDetail);

            if (!string.IsNullOrEmpty(item.ActionLabel) && item.ActionTarget != "none")
            {
                bool isCopy = string.Equals(item.ActionTarget, "copy", StringComparison.Ordinal);
                _btnAction = new FlatButton
                {
                    Text = item.ActionLabel,
                    Font = new Font("Microsoft YaHei UI", 8.2f, FontStyle.Bold),
                    NormalColor = isCopy ? Theme.SoftCyanBg : Theme.BtnNeutral,
                    HoverColor = isCopy ? Color.FromArgb(24, 58, 82) : Theme.BtnNeutralHover,
                    BorderColor = isCopy ? Color.FromArgb(120, Theme.AccentCyan.R, Theme.AccentCyan.G, Theme.AccentCyan.B) : Theme.BorderStrong,
                    ForeColor = isCopy ? Theme.AccentCyan : Theme.TextPrimary
                };
                _btnAction.Click += (s, e) => { if (onAction != null) onAction(item); };
                Controls.Add(_btnAction);
            }
        }

        public void LayoutForWidth(int totalWidth)
        {
            Width = Math.Max(S(320), totalWidth);
            int padL = S(16);
            int padY = S(12);
            int btnW = 0;
            if (_btnAction != null)
            {
                int measured = TextRenderer.MeasureText(_btnAction.Text, _btnAction.Font).Width + S(24);
                btnW = Math.Max(S(88), Math.Min(S(152), measured));
            }
            int textW = Math.Max(S(160), Width - padL - S(16) - (btnW > 0 ? btnW + S(14) : 0));

            _pill.Location = new Point(padL, padY);
            int titleX = _pill.Right + S(8);
            int titleW = Math.Max(S(120), padL + textW - titleX);
            _lblTitle.SetBounds(titleX, padY + S(1), titleW, S(20));

            Size pref = TextRenderer.MeasureText(_lblDetail.Text, _lblDetail.Font, new Size(textW, int.MaxValue), TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
            int detailH = Math.Max(S(18), pref.Height + S(4));
            _lblDetail.SetBounds(padL, padY + S(26), textW, detailH);

            Height = Math.Max(S(64), padY + S(26) + detailH + padY);
            if (_btnAction != null)
            {
                _btnAction.SetBounds(Width - btnW - S(14), (Height - S(30)) / 2, btnW, S(30));
            }
            Invalidate();
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Parent != null ? Parent.BackColor : Theme.BgDark);
            var r = new Rectangle(0, 0, Math.Max(2, Width - 1), Math.Max(2, Height - 1));
            using (var path = Theme.CreateRoundRect(r, 9))
            using (var br = new SolidBrush(Theme.CardBg))
            using (var pen = new Pen(Theme.CardBorder, 1f))
            {
                g.FillPath(br, path);
                var oldClip = g.Clip;
                g.SetClip(path, CombineMode.Intersect);
                using (var abr = new SolidBrush(_accent))
                    g.FillRectangle(abr, 0, 0, 4, Height);
                g.Clip = oldClip;
                g.DrawPath(pen, path);
            }
        }
    }

    internal sealed class CollapsibleSection : Panel
    {
        private readonly Panel _header;
        private readonly Panel _body;
        private string _title;
        private string _badgeText;
        private Color _badgeColor = Theme.AccentCyan;
        private bool _expanded;
        private bool _hover;
        private int _expandedBodyHeight = 200;
        private readonly int _headerHeight;

        public bool IsExpanded { get { return _expanded; } }
        public Panel Body { get { return _body; } }
        public event EventHandler ExpandedChanged;

        public int HeaderHeight { get { return _headerHeight; } }
        public int ExpandedBodyHeight
        {
            get { return _expandedBodyHeight; }
            set { _expandedBodyHeight = Math.Max(40, value); UpdateBodyVisibility(); }
        }

        public CollapsibleSection(string title, bool startExpanded, float dpiScale)
        {
            _title = title ?? "";
            _headerHeight = Math.Max(30, (int)Math.Round(34 * dpiScale));
            _expanded = startExpanded;
            BackColor = Theme.BgDark;

            _header = new DoubleBufferedPanel { Dock = DockStyle.Top, Height = _headerHeight, BackColor = Theme.BgDark, Cursor = Cursors.Hand };
            _header.Paint += OnHeaderPaint;
            _header.MouseEnter += (s, e) => { _hover = true; _header.Invalidate(); };
            _header.MouseLeave += (s, e) => { _hover = false; _header.Invalidate(); };
            _header.Click += (s, e) => SetExpanded(!_expanded);

            _body = new Panel { Dock = DockStyle.Fill, BackColor = Theme.BgDark, Visible = _expanded };
            Controls.Add(_body);
            Controls.Add(_header);
        }

        public void SetHeader(string title, string badgeText, Color badgeColor)
        {
            _title = title ?? "";
            _badgeText = badgeText ?? "";
            _badgeColor = badgeColor;
            _header.Invalidate();
        }

        public void SetExpanded(bool expanded)
        {
            if (_expanded == expanded) return;
            _expanded = expanded;
            UpdateBodyVisibility();
            _header.Invalidate();
            var h = ExpandedChanged;
            if (h != null) h(this, EventArgs.Empty);
        }

        public int DesiredHeight()
        {
            return _expanded ? (_headerHeight + 4 + _expandedBodyHeight) : _headerHeight;
        }

        private void UpdateBodyVisibility()
        {
            _body.Visible = _expanded;
            Height = DesiredHeight();
        }

        private void OnHeaderPaint(object sender, PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Theme.BgDark);
            var r = new Rectangle(0, 0, Math.Max(2, _header.Width - 1), Math.Max(2, _header.Height - 1));
            using (var path = Theme.CreateRoundRect(r, 7))
            using (var br = new SolidBrush(_hover ? Theme.CardBgAlt : Theme.CardBg))
            using (var pen = new Pen(_hover ? Theme.BorderStrong : Theme.CardBorder, 1f))
            {
                g.FillPath(br, path);
                g.DrawPath(pen, path);
            }

            VectorIcons.Draw(g, _expanded ? IconKind.ChevronDown : IconKind.ChevronRight, new RectangleF(10, (_headerHeight - 14) / 2f, 14, 14), _hover ? Theme.AccentCyan : Theme.TextSecondary, 1.65f);

            using (var tf = new Font("Microsoft YaHei UI", 8.6f, FontStyle.Bold))
            {
                Size tSz = TextRenderer.MeasureText(_title, tf);
                int tx = 30;
                int tw = Math.Max(10, Math.Min(_header.Width - 100, tSz.Width + 2));
                var tr = new Rectangle(tx, 0, tw, _headerHeight);
                TextRenderer.DrawText(g, _title, tf, tr, _hover ? Theme.TextPrimary : Theme.TextSecondary, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

                if (!string.IsNullOrEmpty(_badgeText))
                {
                    using (var bf = new Font("Microsoft YaHei UI", 7.4f, FontStyle.Bold))
                    {
                        Size bSz = TextRenderer.MeasureText(_badgeText, bf);
                        int bw = Math.Max(34, bSz.Width + 12);
                        int bh = 18;
                        var brRect = new Rectangle(tx + tw + 10, (_headerHeight - bh) / 2, bw, bh);
                        using (var bp = Theme.CreateRoundRect(brRect, bh / 2))
                        using (var bbg = new SolidBrush(Theme.SoftBgForColor(_badgeColor)))
                        using (var bpen = new Pen(Color.FromArgb(115, _badgeColor.R, _badgeColor.G, _badgeColor.B), 1f))
                        {
                            g.FillPath(bbg, bp);
                            g.DrawPath(bpen, bp);
                        }
                        TextRenderer.DrawText(g, _badgeText, bf, brRect, _badgeColor, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
                    }
                }
            }
        }

        private sealed class DoubleBufferedPanel : Panel
        {
            public DoubleBufferedPanel()
            {
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            }
        }
    }

    internal sealed class HintBadge : Control
    {
        private readonly ToolTip _tip;
        private bool _hover;

        public HintBadge(ToolTip sharedTip, string tipText)
        {
            _tip = sharedTip;
            Cursor = Cursors.Help;
            Size = new Size(18, 18);
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
            if (_tip != null && !string.IsNullOrEmpty(tipText)) _tip.SetToolTip(this, tipText);
        }

        public void SetTip(string text)
        {
            if (_tip != null) _tip.SetToolTip(this, text ?? "");
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Color pbg = Theme.CardBg;
            var rcp = Parent as RoundedCardPanel;
            if (rcp != null) pbg = rcp.FillColor;
            else if (Parent != null) pbg = Parent.BackColor;
            g.Clear(pbg);

            Color col = _hover ? Theme.AccentCyan : Theme.TextMuted;
            VectorIcons.Draw(g, IconKind.Info, new RectangleF(1, 1, Width - 2, Height - 2), col, 1.4f);
        }
    }

    internal sealed class EmptyStatePanel : Panel
    {
        private readonly RoundedCardPanel _card;
        private readonly Label _lblTitle, _lblSub, _lblFormats, _lblTrust;
        private readonly FlatButton _btnScan, _btnOpen;
        private readonly float _dpi;
        private int S(int px) { return (int)Math.Round(px * _dpi); }

        public EmptyStatePanel(float dpiScale, Action onScan, Action onOpen)
        {
            _dpi = Math.Max(1.0f, dpiScale);
            BackColor = Theme.BgDark;

            _card = new RoundedCardPanel { FillColor = Theme.CardBg, BorderColor = Theme.BorderStrong, CornerRadius = 14 };
            _lblTitle = new Label
            {
                Text = "把游戏日志拖到这里，马上帮你看卡顿",
                ForeColor = Theme.TextPrimary,
                Font = new Font("Microsoft YaHei UI", 14.0f, FontStyle.Bold),
                TextAlign = ContentAlignment.MiddleCenter
            };
            _lblSub = new Label
            {
                Text = "自动识别 30 秒 GC 卡顿、局内帧率、大卡顿元凶、着色器预热与 900MB 贴图池雷区",
                ForeColor = Theme.TextSecondary,
                Font = new Font("Microsoft YaHei UI", 9.0f),
                TextAlign = ContentAlignment.MiddleCenter
            };
            _lblFormats = new Label
            {
                Text = "支持格式：  .log   ·   .zip   ·   .7z   ·   .rar   ·   Logs 文件夹",
                ForeColor = Theme.AccentCyan,
                Font = new Font("Consolas", 8.8f, FontStyle.Bold),
                TextAlign = ContentAlignment.MiddleCenter
            };
            _btnScan = new FlatButton
            {
                Text = "自动扫描本机三角洲日志",
                NormalColor = Theme.AccentCyan,
                HoverColor = Theme.AccentCyanHover,
                BorderColor = Color.Transparent,
                HoverBorderColor = Color.Transparent,
                ForeColor = Color.FromArgb(10, 15, 22),
                Font = new Font("Microsoft YaHei UI", 9.2f, FontStyle.Bold),
                CornerRadius = 8
            };
            _btnScan.Click += (s, e) => { if (onScan != null) onScan(); };

            _btnOpen = new FlatButton
            {
                Text = "手动选择文件",
                Font = new Font("Microsoft YaHei UI", 9.2f, FontStyle.Bold),
                CornerRadius = 8
            };
            _btnOpen.Click += (s, e) => { if (onOpen != null) onOpen(); };

            _lblTrust = new Label
            {
                Text = "纯只读不封号   ·   不触碰 ACE 反作弊   ·   不上传任何数据",
                ForeColor = Theme.TextMuted,
                Font = new Font("Microsoft YaHei UI", 8.2f),
                TextAlign = ContentAlignment.MiddleCenter
            };

            _card.Paint += (s, e) =>
            {
                int iconSz = S(44);
                var iconBox = new Rectangle((_card.Width - S(72)) / 2, S(34), S(72), S(72));
                using (var ip = Theme.CreateRoundRect(iconBox, S(16)))
                using (var ibr = new SolidBrush(Theme.SoftCyanBg))
                using (var ipen = new Pen(Color.FromArgb(90, Theme.AccentCyan.R, Theme.AccentCyan.G, Theme.AccentCyan.B), 1.4f))
                {
                    e.Graphics.FillPath(ibr, ip);
                    e.Graphics.DrawPath(ipen, ip);
                }
                VectorIcons.Draw(e.Graphics, IconKind.Upload, new RectangleF((_card.Width - iconSz) / 2f, S(48), iconSz, iconSz), Theme.AccentCyan, 2.2f);
            };

            _card.Controls.AddRange(new Control[] { _lblTitle, _lblSub, _lblFormats, _btnScan, _btnOpen, _lblTrust });
            Controls.Add(_card);
            Resize += (s, e) => LayoutInner();
        }

        private void LayoutInner()
        {
            int cw = Math.Min(S(580), Math.Max(S(420), Width - S(80)));
            int ch = S(340);
            _card.SetBounds((Width - cw) / 2, Math.Max(S(24), (Height - ch) / 2 - S(16)), cw, ch);

            _lblTitle.SetBounds(S(24), S(124), cw - S(48), S(32));
            _lblSub.SetBounds(S(28), S(160), cw - S(56), S(24));
            _lblFormats.SetBounds(S(24), S(194), cw - S(48), S(22));

            int bw1 = S(204);
            int bw2 = S(132);
            int gap = S(12);
            int bx = (cw - (bw1 + bw2 + gap)) / 2;
            _btnScan.SetBounds(bx, S(236), bw1, S(40));
            _btnOpen.SetBounds(bx + bw1 + gap, S(236), bw2, S(40));

            _lblTrust.SetBounds(S(24), S(296), cw - S(48), S(22));
        }
    }

    internal sealed class DragOverlayPanel : Panel
    {
        public DragOverlayPanel()
        {
            BackColor = Color.FromArgb(20, 29, 44);
            Visible = false;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.FromArgb(14, 21, 32));
            var r = new Rectangle(18, 18, Math.Max(10, Width - 37), Math.Max(10, Height - 37));
            using (var path = Theme.CreateRoundRect(r, 14))
            using (var bg = new SolidBrush(Theme.SoftCyanBg))
            using (var pen = new Pen(Theme.AccentCyan, 2.2f) { DashStyle = DashStyle.Dash })
            {
                g.FillPath(bg, path);
                g.DrawPath(pen, path);
            }
            VectorIcons.Draw(g, IconKind.Upload, new RectangleF(Width / 2f - 28, Height / 2f - 62, 56, 56), Theme.AccentCyan, 2.5f);
            using (var tf = new Font("Microsoft YaHei UI", 15.0f, FontStyle.Bold))
            using (var sf = new Font("Microsoft YaHei UI", 9.2f))
            {
                TextRenderer.DrawText(g, "松手即可开始体检", tf, new Rectangle(24, Height / 2 + 4, Width - 48, 34), Theme.TextPrimary, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                TextRenderer.DrawText(g, "支持 .log / .zip / .7z / .rar 压缩包与日志文件夹（100% 纯只读）", sf, new Rectangle(24, Height / 2 + 40, Width - 48, 24), Theme.TextSecondary, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }
        }
    }

    internal sealed class SessionPickerItem
    {
        public string CompactText;
        public string PrimaryTitle;
        public string SummaryLine;
        public string TagText;
        public Color TagColor;
        public bool IsCompleteLog;
    }

    internal sealed class SessionSwitcherControl : Control
    {
        private readonly float _dpi;
        private int S(int px) { return (int)Math.Round(px * _dpi); }

        private readonly List<SessionPickerItem> _items = new List<SessionPickerItem>();
        private int _selectedIndex = -1;
        private bool _hover;
        private bool _dropdownOpen;
        private bool _isLoading;
        private string _loadingText = "正在加载全部日志，完成后显示...";

        private ToolStripDropDown _dropDown;
        private Panel _popupWrap;
        private Label _popupHeader;
        private ListBox _popupList;
        private int _popupHoverIndex = -1;

        public event EventHandler SelectedIndexChanged;

        public int ItemCount { get { return _items.Count; } }

        public int SelectedIndex
        {
            get { return _selectedIndex; }
            set
            {
                int next = (_items.Count == 0) ? -1 : Math.Max(0, Math.Min(_items.Count - 1, value));
                if (next != _selectedIndex)
                {
                    _selectedIndex = next;
                    Invalidate();
                    var h = SelectedIndexChanged;
                    if (h != null) h(this, EventArgs.Empty);
                }
                else
                {
                    Invalidate();
                }
            }
        }

        public SessionSwitcherControl(float dpiScale)
        {
            _dpi = Math.Max(1.0f, dpiScale);
            Cursor = Cursors.Hand;
            Font = new Font("Microsoft YaHei UI", 8.6f);
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
        }

        public void SetItems(List<SessionPickerItem> items, int selectedIndex)
        {
            _items.Clear();
            if (items != null) _items.AddRange(items);
            if (_items.Count == 0)
            {
                _selectedIndex = -1;
            }
            else
            {
                _selectedIndex = Math.Max(0, Math.Min(_items.Count - 1, selectedIndex));
            }
            if (_dropDown != null && _dropDown.Visible) _dropDown.Close();
            Cursor = (!_isLoading && _items.Count > 0) ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }

        public void SetSelectedIndexSilent(int index)
        {
            if (_items.Count == 0) _selectedIndex = -1;
            else _selectedIndex = Math.Max(0, Math.Min(_items.Count - 1, index));
            Invalidate();
        }

        public void SetLoading(bool loading, string loadingText)
        {
            _isLoading = loading;
            if (!string.IsNullOrEmpty(loadingText)) _loadingText = loadingText;
            if (loading && _dropDown != null && _dropDown.Visible) _dropDown.Close();
            Cursor = (!loading && _items.Count > 0) ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }

        public void CloseDropDown()
        {
            if (_dropDown != null && _dropDown.Visible) _dropDown.Close();
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            _hover = true;
            Invalidate();
            base.OnMouseEnter(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            _hover = false;
            Invalidate();
            base.OnMouseLeave(e);
        }

        protected override void OnClick(EventArgs e)
        {
            base.OnClick(e);
            if (_isLoading || _items.Count == 0) return;
            Focus();
            ToggleDropDown();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (_isLoading || _items.Count == 0) return;
            if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter || e.KeyCode == Keys.Down)
            {
                ToggleDropDown();
                e.Handled = true;
            }
        }

        private void EnsureDropDownCreated()
        {
            if (_dropDown != null) return;

            _popupWrap = new Panel
            {
                BackColor = Theme.CardBgAlt,
                Padding = new Padding(1),
                Margin = Padding.Empty
            };
            _popupWrap.Paint += (s, e) =>
            {
                using (var pen = new Pen(Color.FromArgb(140, Theme.AccentCyan.R, Theme.AccentCyan.G, Theme.AccentCyan.B), 1f))
                    e.Graphics.DrawRectangle(pen, 0, 0, _popupWrap.Width - 1, _popupWrap.Height - 1);
            };

            _popupHeader = new Label
            {
                Dock = DockStyle.Top,
                Height = S(30),
                BackColor = Color.FromArgb(17, 25, 36),
                ForeColor = Theme.TextSecondary,
                Font = new Font("Microsoft YaHei UI", 8.0f, FontStyle.Bold),
                TextAlign = ContentAlignment.MiddleLeft,
                Padding = new Padding(S(12), 0, S(10), 0)
            };
            _popupHeader.Paint += (s, e) =>
            {
                using (var pen = new Pen(Theme.CardBorder, 1f))
                    e.Graphics.DrawLine(pen, 0, _popupHeader.Height - 1, _popupHeader.Width, _popupHeader.Height - 1);
            };

            _popupList = new ListBox
            {
                Dock = DockStyle.Fill,
                BorderStyle = BorderStyle.None,
                BackColor = Theme.CardBgAlt,
                ForeColor = Theme.TextPrimary,
                DrawMode = DrawMode.OwnerDrawFixed,
                IntegralHeight = false,
                ItemHeight = S(52),
                Font = Font
            };
            UxThemeHelper.ApplyDarkScrollbars(_popupList);
            _popupList.DrawItem += OnDrawPopupItem;
            _popupList.MouseMove += (s, e) =>
            {
                int idx = _popupList.IndexFromPoint(e.Location);
                if (idx != _popupHoverIndex)
                {
                    int old = _popupHoverIndex;
                    _popupHoverIndex = idx;
                    if (old >= 0 && old < _popupList.Items.Count) _popupList.Invalidate(_popupList.GetItemRectangle(old));
                    if (_popupHoverIndex >= 0 && _popupHoverIndex < _popupList.Items.Count) _popupList.Invalidate(_popupList.GetItemRectangle(_popupHoverIndex));
                }
            };
            _popupList.MouseLeave += (s, e) =>
            {
                int old = _popupHoverIndex;
                _popupHoverIndex = -1;
                if (old >= 0 && old < _popupList.Items.Count) _popupList.Invalidate(_popupList.GetItemRectangle(old));
            };
            _popupList.MouseClick += (s, e) =>
            {
                int idx = _popupList.IndexFromPoint(e.Location);
                if (idx >= 0 && idx < _items.Count)
                {
                    _dropDown.Close();
                    SelectedIndex = idx;
                }
            };
            _popupList.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter && _popupList.SelectedIndex >= 0)
                {
                    int idx = _popupList.SelectedIndex;
                    _dropDown.Close();
                    SelectedIndex = idx;
                    e.Handled = true;
                }
                else if (e.KeyCode == Keys.Escape)
                {
                    _dropDown.Close();
                    e.Handled = true;
                }
            };

            _popupWrap.Controls.Add(_popupList);
            _popupWrap.Controls.Add(_popupHeader);

            var host = new ToolStripControlHost(_popupWrap)
            {
                Margin = Padding.Empty,
                Padding = Padding.Empty,
                AutoSize = false
            };

            _dropDown = new ToolStripDropDown
            {
                Margin = Padding.Empty,
                Padding = Padding.Empty,
                BackColor = Theme.CardBgAlt,
                AutoClose = true,
                DropShadowEnabled = true
            };
            _dropDown.Items.Add(host);
            _dropDown.Closed += (s, e) =>
            {
                _dropdownOpen = false;
                _popupHoverIndex = -1;
                Invalidate();
            };
        }

        private void ToggleDropDown()
        {
            EnsureDropDownCreated();
            if (_dropDown.Visible)
            {
                _dropDown.Close();
                return;
            }

            _popupHoverIndex = -1;
            _popupList.BeginUpdate();
            _popupList.Items.Clear();
            foreach (var it in _items) _popupList.Items.Add(it);
            _popupList.EndUpdate();

            if (_selectedIndex >= 0 && _selectedIndex < _items.Count)
            {
                _popupList.SelectedIndex = _selectedIndex;
                int top = Math.Max(0, _selectedIndex - 2);
                _popupList.TopIndex = top;
            }

            _popupHeader.Text = _items.Count > 1
                ? string.Format("共加载 {0} 份日志 · 点击切换其他对局（支持滚轮）", _items.Count)
                : "当前已加载 1 份日志（可点右上角打开更多日志）";

            int popW = Math.Max(Width, S(480));
            int visibleRows = Math.Min(Math.Max(1, _items.Count), 7);
            int popH = S(30) + visibleRows * _popupList.ItemHeight + 2;
            _popupWrap.Size = new Size(popW, popH);
            var host = _dropDown.Items[0] as ToolStripControlHost;
            if (host != null) host.Size = _popupWrap.Size;

            _dropdownOpen = true;
            Invalidate();
            _dropDown.Show(this, new Point(0, Height + S(4)));
            _popupList.Focus();
        }

        private void OnDrawPopupItem(object sender, DrawItemEventArgs e)
        {
            if (e.Index < 0 || e.Index >= _items.Count) return;
            var it = _items[e.Index];
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            bool isActive = (e.Index == _selectedIndex);
            bool isHover = (e.Index == _popupHoverIndex);
            Color bg = isActive ? Theme.SurfaceSelected : (isHover ? Theme.SurfaceHover : Theme.CardBgAlt);
            using (var br = new SolidBrush(bg))
                g.FillRectangle(br, e.Bounds);

            if (isActive)
            {
                using (var abr = new SolidBrush(Theme.AccentCyan))
                    g.FillRectangle(abr, e.Bounds.X, e.Bounds.Y + 3, 3, Math.Max(4, e.Bounds.Height - 6));
            }

            using (var div = new Pen(Color.FromArgb(26, 36, 52), 1f))
                g.DrawLine(div, e.Bounds.X + S(10), e.Bounds.Bottom - 1, e.Bounds.Right - S(10), e.Bounds.Bottom - 1);

            int rightPad = S(12);
            int checkW = isActive ? S(18) : 0;
            if (isActive)
            {
                VectorIcons.Draw(g, IconKind.Check, new RectangleF(e.Bounds.Right - rightPad - S(14), e.Bounds.Y + (e.Bounds.Height - S(14)) / 2f, S(14), S(14)), Theme.AccentCyan, 2.0f);
            }

            // Right-side tags on row 1
            int rx = e.Bounds.Right - rightPad - checkW - (checkW > 0 ? S(4) : 0);
            int tagH = S(18);
            int row1Y = e.Bounds.Y + S(7);

            using (var bf = new Font("Microsoft YaHei UI", 7.1f, FontStyle.Bold))
            {
                if (it.IsCompleteLog)
                {
                    int bw = Math.Max(S(50), TextRenderer.MeasureText("完整日志", bf).Width + S(10));
                    var brRect = new Rectangle(rx - bw, row1Y + S(1), bw, tagH);
                    DrawMiniPill(g, brRect, "完整日志", Theme.WarnAmber, bf);
                    rx -= bw + S(6);
                }
                if (!string.IsNullOrEmpty(it.TagText))
                {
                    int bw = Math.Max(S(46), TextRenderer.MeasureText(it.TagText, bf).Width + S(10));
                    var brRect = new Rectangle(rx - bw, row1Y + S(1), bw, tagH);
                    DrawMiniPill(g, brRect, it.TagText, it.TagColor, bf);
                    rx -= bw + S(6);
                }
            }

            int leftX = e.Bounds.X + S(12);
            int titleW = Math.Max(S(80), rx - leftX);
            using (var tf = new Font("Microsoft YaHei UI", 8.8f, isActive ? FontStyle.Bold : FontStyle.Bold))
            {
                TextRenderer.DrawText(g, it.PrimaryTitle ?? "", tf, new Rectangle(leftX, row1Y, titleW, S(20)),
                    isActive ? Theme.TextPrimary : Theme.TextPrimary,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            }

            int subW = Math.Max(S(80), e.Bounds.Right - rightPad - checkW - leftX - S(4));
            using (var sf = new Font("Microsoft YaHei UI", 8.0f))
            {
                TextRenderer.DrawText(g, it.SummaryLine ?? "", sf, new Rectangle(leftX, e.Bounds.Y + S(27), subW, S(18)),
                    isActive ? Color.FromArgb(203, 213, 225) : Theme.TextSecondary,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            }
        }

        private static void DrawMiniPill(Graphics g, Rectangle rect, string text, Color accent, Font font)
        {
            using (var p = Theme.CreateRoundRect(rect, rect.Height / 2))
            using (var bg = new SolidBrush(Theme.SoftBgForColor(accent)))
            using (var pen = new Pen(Color.FromArgb(115, accent.R, accent.G, accent.B), 1f))
            {
                g.FillPath(bg, p);
                g.DrawPath(pen, p);
            }
            TextRenderer.DrawText(g, text, font, rect, accent, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Parent != null ? Parent.BackColor : Theme.BgDark);

            bool interactive = !_isLoading && _items.Count > 0;
            bool hot = interactive && (_hover || _dropdownOpen);
            var rect = new Rectangle(0, 0, Math.Max(4, Width - 1), Math.Max(4, Height - 1));

            Color fill = !interactive ? Theme.CardBg : (hot ? Color.FromArgb(31, 45, 65) : Theme.CardBgAlt);
            Color border = !interactive
                ? Theme.CardBorder
                : (hot ? Theme.AccentCyan : Color.FromArgb(125, Theme.AccentCyan.R, Theme.AccentCyan.G, Theme.AccentCyan.B));

            using (var path = Theme.CreateRoundRect(rect, S(8)))
            using (var br = new SolidBrush(fill))
            using (var pen = new Pen(border, hot ? 1.5f : 1.15f))
            {
                g.FillPath(br, path);
                g.DrawPath(pen, path);
            }

            int padL = S(7);
            int curX = padL;

            // Left "切换日志" interactive chip
            bool showChipText = Width >= S(290);
            int chipH = Math.Max(S(20), Height - S(12));
            int chipY = (Height - chipH) / 2;
            int chipW = showChipText ? S(78) : S(28);
            var chipRect = new Rectangle(curX, chipY, chipW, chipH);
            Color chipAccent = interactive ? Theme.AccentCyan : Theme.TextMuted;
            Color chipBg = interactive ? Color.FromArgb(hot ? 46 : 32, Theme.AccentCyan.R, Theme.AccentCyan.G, Theme.AccentCyan.B) : Theme.SoftNeutralBg;
            using (var cp = Theme.CreateRoundRect(chipRect, S(5)))
            using (var cbr = new SolidBrush(chipBg))
            using (var cpen = new Pen(Color.FromArgb(interactive ? 90 : 40, chipAccent.R, chipAccent.G, chipAccent.B), 1f))
            {
                g.FillPath(cbr, cp);
                g.DrawPath(cpen, cp);
            }
            if (showChipText)
            {
                VectorIcons.Draw(g, IconKind.Swap, new RectangleF(chipRect.X + S(6), chipRect.Y + (chipRect.Height - S(12)) / 2f, S(12), S(12)), chipAccent, 1.5f);
                using (var cf = new Font("Microsoft YaHei UI", 7.8f, FontStyle.Bold))
                {
                    var ctr = new Rectangle(chipRect.X + S(20), chipRect.Y, chipRect.Width - S(22), chipRect.Height);
                    TextRenderer.DrawText(g, "切换日志", cf, ctr, chipAccent, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
                }
            }
            else
            {
                VectorIcons.Draw(g, IconKind.Swap, new RectangleF(chipRect.X + (chipRect.Width - S(13)) / 2f, chipRect.Y + (chipRect.Height - S(13)) / 2f, S(13), S(13)), chipAccent, 1.6f);
            }
            curX = chipRect.Right + S(10);

            // Right chevron section
            int chevW = S(30);
            int rightX = Width - chevW - S(2);
            if (interactive)
            {
                using (var sep = new Pen(Color.FromArgb(42, 62, 86), 1f))
                    g.DrawLine(sep, rightX, S(8), rightX, Height - S(8));
                VectorIcons.Draw(g, IconKind.ChevronDown,
                    new RectangleF(rightX + (chevW - S(13)) / 2f, (Height - S(13)) / 2f, S(13), S(13)),
                    hot ? Theme.AccentCyan : Theme.TextPrimary, 1.9f);
            }
            else
            {
                VectorIcons.Draw(g, IconKind.ChevronDown,
                    new RectangleF(rightX + (chevW - S(12)) / 2f, (Height - S(12)) / 2f, S(12), S(12)),
                    Theme.TextMuted, 1.5f);
            }

            // Optional "共 N 份" badge when multiple sessions exist
            int textRight = rightX - S(6);
            if (interactive && _items.Count > 1 && Width >= S(250))
            {
                string cntTxt = string.Format("共{0}份", _items.Count);
                using (var bf = new Font("Microsoft YaHei UI", 7.4f, FontStyle.Bold))
                {
                    int bw = Math.Max(S(44), TextRenderer.MeasureText(cntTxt, bf).Width + S(12));
                    int bh = S(20);
                    var bRect = new Rectangle(textRight - bw, (Height - bh) / 2, bw, bh);
                    DrawMiniPill(g, bRect, cntTxt, Theme.AccentCyan, bf);
                    textRight = bRect.Left - S(8);
                }
            }

            // Center label
            string mainText;
            Color mainColor;
            if (_isLoading)
            {
                mainText = _loadingText;
                mainColor = Theme.TextSecondary;
            }
            else if (_selectedIndex >= 0 && _selectedIndex < _items.Count)
            {
                mainText = _items[_selectedIndex].CompactText;
                mainColor = Theme.TextPrimary;
            }
            else
            {
                mainText = "暂未加载日志";
                mainColor = Theme.TextMuted;
            }

            var tr = new Rectangle(curX, 0, Math.Max(S(40), textRight - curX), Height);
            using (var mf = new Font("Microsoft YaHei UI", 8.6f, interactive ? FontStyle.Bold : FontStyle.Regular))
            {
                TextRenderer.DrawText(g, mainText, mf, tr, mainColor,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && _dropDown != null)
            {
                _dropDown.Dispose();
                _dropDown = null;
            }
            base.Dispose(disposing);
        }
    }

    internal sealed class LoadingOverlayPanel : Panel
    {
        private readonly float _dpi;
        private int S(int px) { return (int)Math.Round(px * _dpi); }

        private readonly RoundedCardPanel _card;
        private readonly Panel _spinnerBox;
        private readonly Label _lblTitle, _lblMsg, _lblPct, _lblHint;
        private readonly DarkProgressBar _bar;
        private readonly FlatButton _btnCancel;
        private readonly System.Windows.Forms.Timer _animTimer;
        private float _angle;

        public LoadingOverlayPanel(float dpiScale, Action onCancel)
        {
            _dpi = Math.Max(1.0f, dpiScale);
            BackColor = Theme.BgDark;
            Visible = false;

            _card = new RoundedCardPanel { FillColor = Theme.CardBg, BorderColor = Theme.BorderStrong, CornerRadius = 14 };

            _spinnerBox = new Panel { BackColor = Theme.CardBg };
            _spinnerBox.Paint += OnSpinnerPaint;

            _lblTitle = new Label
            {
                Text = "正在分析游戏日志，请稍候...",
                ForeColor = Theme.TextPrimary,
                Font = new Font("Microsoft YaHei UI", 12.6f, FontStyle.Bold),
                TextAlign = ContentAlignment.MiddleCenter
            };
            _lblMsg = new Label
            {
                Text = "准备扫描日志文件...",
                ForeColor = Theme.AccentCyan,
                Font = new Font("Microsoft YaHei UI", 8.8f),
                TextAlign = ContentAlignment.MiddleCenter,
                AutoEllipsis = true,
                UseMnemonic = false
            };
            _bar = new DarkProgressBar { Minimum = 0, Maximum = 100, Value = 0 };
            _lblPct = new Label
            {
                Text = "0%",
                ForeColor = Theme.TextPrimary,
                Font = new Font("Consolas", 9.0f, FontStyle.Bold),
                TextAlign = ContentAlignment.MiddleRight
            };
            _lblHint = new Label
            {
                Text = "全部日志解析完成后再统一展示结果，避免出现半截或旧数据",
                ForeColor = Theme.TextMuted,
                Font = new Font("Microsoft YaHei UI", 8.2f),
                TextAlign = ContentAlignment.MiddleCenter
            };
            _btnCancel = new FlatButton
            {
                Text = "取消加载",
                Font = new Font("Microsoft YaHei UI", 8.6f, FontStyle.Bold),
                CornerRadius = 7
            };
            _btnCancel.Click += (s, e) => { if (onCancel != null) onCancel(); };

            _card.Controls.AddRange(new Control[] { _spinnerBox, _lblTitle, _lblMsg, _bar, _lblPct, _lblHint, _btnCancel });
            Controls.Add(_card);

            _animTimer = new System.Windows.Forms.Timer { Interval = 33 };
            _animTimer.Tick += (s, e) =>
            {
                _angle = (_angle + 11f) % 360f;
                _spinnerBox.Invalidate();
            };

            Resize += (s, e) => LayoutInner();
            VisibleChanged += (s, e) =>
            {
                if (Visible) { _animTimer.Start(); LayoutInner(); }
                else { _animTimer.Stop(); }
            };
        }

        public void StartLoading(string initialMsg)
        {
            _lblTitle.Text = "正在分析游戏日志，请稍候...";
            _lblMsg.Text = string.IsNullOrEmpty(initialMsg) ? "准备读取日志..." : initialMsg;
            _bar.Value = 0;
            _lblPct.Text = "0%";
            _angle = 0f;
            if (Visible) _animTimer.Start();
        }

        public void UpdateProgress(string msg, int pct)
        {
            int clamped = Math.Max(0, Math.Min(100, pct));
            if (!string.IsNullOrEmpty(msg)) _lblMsg.Text = msg;
            _bar.Value = clamped;
            _lblPct.Text = clamped + "%";
        }

        public void StopAnimation()
        {
            _animTimer.Stop();
        }

        private void OnSpinnerPaint(object sender, PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Theme.CardBg);

            int sz = Math.Min(_spinnerBox.Width, _spinnerBox.Height);
            var box = new Rectangle((_spinnerBox.Width - sz) / 2, (_spinnerBox.Height - sz) / 2, sz, sz);
            using (var bp = Theme.CreateRoundRect(box, S(14)))
            using (var bbr = new SolidBrush(Theme.SoftCyanBg))
            using (var bpen = new Pen(Color.FromArgb(80, Theme.AccentCyan.R, Theme.AccentCyan.G, Theme.AccentCyan.B), 1.2f))
            {
                g.FillPath(bbr, bp);
                g.DrawPath(bpen, bp);
            }

            float pad = S(15);
            var arcRect = new RectangleF(box.X + pad, box.Y + pad, box.Width - pad * 2, box.Height - pad * 2);
            using (var trackPen = new Pen(Color.FromArgb(46, 68, 92), S(3)))
                g.DrawEllipse(trackPen, arcRect);
            using (var arcPen = new Pen(Theme.AccentCyan, S(3)) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                g.DrawArc(arcPen, arcRect, _angle, 95f);
        }

        private void LayoutInner()
        {
            int cw = Math.Min(S(540), Math.Max(S(400), Width - S(80)));
            int ch = S(286);
            _card.SetBounds((Width - cw) / 2, Math.Max(S(24), (Height - ch) / 2 - S(16)), cw, ch);

            int spinSz = S(62);
            _spinnerBox.SetBounds((cw - spinSz) / 2, S(28), spinSz, spinSz);
            _lblTitle.SetBounds(S(24), S(104), cw - S(48), S(28));
            _lblMsg.SetBounds(S(28), S(136), cw - S(56), S(22));

            int barX = S(42);
            int pctW = S(42);
            int barW = Math.Max(S(160), cw - barX * 2 - pctW - S(8));
            _bar.SetBounds(barX, S(172), barW, S(16));
            _lblPct.SetBounds(barX + barW + S(8), S(169), pctW, S(22));

            _lblHint.SetBounds(S(24), S(200), cw - S(48), S(20));

            int btnW = S(106);
            _btnCancel.SetBounds((cw - btnW) / 2, S(232), btnW, S(32));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _animTimer.Stop();
                _animTimer.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    internal sealed class CustomTitleBar : Panel
    {
        [DllImport("user32.dll")]
        private static extern bool ReleaseCapture();

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        private const int WM_NCLBUTTONDOWN = 0x00A1;
        private const int HTCAPTION = 2;

        private readonly Form _host;
        private readonly float _dpi;
        private int S(int px) { return (int)Math.Round(px * _dpi); }

        private readonly Image _iconImg;
        private readonly string _title;
        private readonly string _subtitle;
        private readonly CaptionButton _btnMin, _btnMax, _btnClose;

        public CustomTitleBar(Form host, Icon icon, string title, string subtitle, float dpiScale)
        {
            _host = host;
            _dpi = Math.Max(1.0f, dpiScale);
            _title = title ?? "";
            _subtitle = subtitle ?? "";
            try
            {
                if (icon != null)
                {
                    using (var raw = icon.ToBitmap())
                        _iconImg = new Bitmap(raw, new Size(S(16), S(16)));
                }
            }
            catch { }

            BackColor = Color.FromArgb(9, 13, 20); // #090D14 Deep obsidian bar matching #0B0F17 / #0E141E
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);

            _btnMin = new CaptionButton(CaptionButtonKind.Minimize, _dpi);
            _btnMax = new CaptionButton(CaptionButtonKind.Maximize, _dpi);
            _btnClose = new CaptionButton(CaptionButtonKind.Close, _dpi);

            _btnMin.Click += (s, e) => { _host.WindowState = FormWindowState.Minimized; };
            _btnMax.Click += (s, e) => ToggleMaximize();
            _btnClose.Click += (s, e) => { _host.Close(); };

            Controls.AddRange(new Control[] { _btnMin, _btnMax, _btnClose });

            MouseDown += OnDragMouseDown;
            DoubleClick += (s, e) => ToggleMaximize();
            Resize += (s, e) => LayoutButtons();
            _host.Resize += (s, e) => UpdateMaximizeGlyph();
        }

        public void UpdateMaximizeGlyph()
        {
            _btnMax.IsMaximized = (_host.WindowState == FormWindowState.Maximized);
            _btnMax.Invalidate();
        }

        private void ToggleMaximize()
        {
            if (_host.WindowState == FormWindowState.Maximized)
                _host.WindowState = FormWindowState.Normal;
            else
                _host.WindowState = FormWindowState.Maximized;
            UpdateMaximizeGlyph();
        }

        private void OnDragMouseDown(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            if (e.Clicks == 2)
            {
                ToggleMaximize();
                return;
            }
            if (e.Clicks == 1)
            {
                ReleaseCapture();
                SendMessage(_host.Handle, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, IntPtr.Zero);
            }
        }

        private void LayoutButtons()
        {
            int bw = S(46);
            int bh = Height;
            _btnClose.SetBounds(Width - bw, 0, bw, bh);
            _btnMax.SetBounds(Width - bw * 2, 0, bw, bh);
            _btnMin.SetBounds(Width - bw * 3, 0, bw, bh);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(BackColor);

            // Subtle bottom hairline separator matching inner shell chrome
            using (var pen = new Pen(Color.FromArgb(26, 36, 52), 1f))
                g.DrawLine(pen, 0, Height - 1, Width, Height - 1);

            int x = S(14);
            if (_iconImg != null)
            {
                g.DrawImage(_iconImg, x, (Height - S(16)) / 2, S(16), S(16));
                x += S(16) + S(9);
            }

            using (var tf = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Bold))
            {
                Size tSz = TextRenderer.MeasureText(_title, tf);
                int maxTitleW = Math.Max(60, Width - S(160) - x);
                int tw = Math.Min(maxTitleW, tSz.Width + 2);
                TextRenderer.DrawText(g, _title, tf, new Rectangle(x, 0, tw, Height),
                    Color.FromArgb(215, 224, 236),
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                x += tw + S(8);
            }

            if (!string.IsNullOrEmpty(_subtitle) && x + S(60) < Width - S(150))
            {
                using (var sf = new Font("Consolas", 7.8f))
                {
                    TextRenderer.DrawText(g, _subtitle, sf, new Rectangle(x, 0, Math.Max(20, Width - S(150) - x), Height),
                        Theme.TextMuted,
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                }
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && _iconImg != null)
            {
                _iconImg.Dispose();
            }
            base.Dispose(disposing);
        }

        private enum CaptionButtonKind
        {
            Minimize,
            Maximize,
            Close
        }

        private sealed class CaptionButton : Control
        {
            private readonly CaptionButtonKind _kind;
            private readonly float _dpi;
            private bool _hover;
            private bool _pressed;

            public bool IsMaximized { get; set; }

            public CaptionButton(CaptionButtonKind kind, float dpiScale)
            {
                _kind = kind;
                _dpi = Math.Max(1.0f, dpiScale);
                Cursor = Cursors.Hand;
                BackColor = Color.FromArgb(9, 13, 20);
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            }

            protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
            protected override void OnMouseLeave(EventArgs e) { _hover = false; _pressed = false; Invalidate(); base.OnMouseLeave(e); }
            protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { _pressed = true; Invalidate(); } base.OnMouseDown(e); }
            protected override void OnMouseUp(MouseEventArgs e) { _pressed = false; Invalidate(); base.OnMouseUp(e); }

            protected override void OnPaint(PaintEventArgs e)
            {
                var g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;

                Color bg = Color.FromArgb(9, 13, 20);
                Color fg = Theme.TextSecondary;

                if (_kind == CaptionButtonKind.Close)
                {
                    if (_pressed) { bg = Color.FromArgb(185, 28, 28); fg = Color.White; }
                    else if (_hover) { bg = Color.FromArgb(220, 38, 56); fg = Color.White; }
                }
                else
                {
                    if (_pressed) { bg = Color.FromArgb(40, 56, 78); fg = Theme.TextPrimary; }
                    else if (_hover) { bg = Color.FromArgb(27, 38, 54); fg = Theme.TextPrimary; }
                }

                using (var br = new SolidBrush(bg))
                    g.FillRectangle(br, 0, 0, Width, Height);

                // Keep subtle bottom divider consistent when not hovered
                if (!_hover && !_pressed)
                {
                    using (var hpen = new Pen(Color.FromArgb(26, 36, 52), 1f))
                        g.DrawLine(hpen, 0, Height - 1, Width, Height - 1);
                }

                float cx = Width / 2f;
                float cy = Height / 2f;
                float hs = Math.Max(4.5f, 5.0f * _dpi);

                using (var pen = new Pen(fg, _kind == CaptionButtonKind.Close ? 1.35f : 1.2f) { StartCap = LineCap.Square, EndCap = LineCap.Square })
                {
                    if (_kind == CaptionButtonKind.Minimize)
                    {
                        g.SmoothingMode = SmoothingMode.None;
                        g.DrawLine(pen, cx - hs, cy + 0.5f, cx + hs, cy + 0.5f);
                    }
                    else if (_kind == CaptionButtonKind.Maximize)
                    {
                        g.SmoothingMode = SmoothingMode.None;
                        if (IsMaximized)
                        {
                            float d = hs * 1.6f;
                            float ox = cx - hs + 1.5f;
                            float oy = cy - hs + 1.5f;
                            // Back square (top & right edges)
                            g.DrawLine(pen, ox + 2f, oy - 2f, ox + d + 2f, oy - 2f);
                            g.DrawLine(pen, ox + d + 2f, oy - 2f, ox + d + 2f, oy + d - 2f);
                            // Front square
                            g.DrawRectangle(pen, ox, oy, d, d);
                        }
                        else
                        {
                            g.DrawRectangle(pen, cx - hs, cy - hs, hs * 2f, hs * 2f);
                        }
                    }
                    else if (_kind == CaptionButtonKind.Close)
                    {
                        g.DrawLine(pen, cx - hs, cy - hs, cx + hs, cy + hs);
                        g.DrawLine(pen, cx + hs, cy - hs, cx - hs, cy + hs);
                    }
                }
            }
        }
    }
}
