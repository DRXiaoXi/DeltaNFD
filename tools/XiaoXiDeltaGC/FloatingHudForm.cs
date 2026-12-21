using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace XiaoXiDeltaGC
{
    internal sealed class FloatingHudForm : Form
    {
        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_TRANSPARENT = 0x20;
        private const int WS_EX_LAYERED = 0x80000;
        private const int WS_EX_TOOLWINDOW = 0x80;
        private const int WM_NCLBUTTONDOWN = 0xA1;
        private const int HT_CAPTION = 0x2;

        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll")]
        private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

        [DllImport("user32.dll")]
        private static extern bool ReleaseCapture();

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        private SessionResult _session;
        private bool _isLive;
        private bool _gameRunning;
        private bool _clickThrough;
        private float _dpiScale = 1.0f;
        private readonly ContextMenuStrip _menu;
        private readonly Action _onRequestRestoreMain;

        public bool ClickThroughEnabled { get { return _clickThrough; } }
        public event Action<bool> ClickThroughChanged;

        private int S(int px) { return (int)Math.Round(px * _dpiScale); }

        public FloatingHudForm(Action onRequestRestoreMain)
        {
            _onRequestRestoreMain = onRequestRestoreMain;
            using (var g = CreateGraphics())
            {
                _dpiScale = Math.Max(1.0f, g.DpiX / 96.0f);
            }
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            TopMost = true;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Size = new Size(S(344), S(114));
            Location = new Point(Screen.PrimaryScreen.WorkingArea.Right - Width - S(24), S(24));
            BackColor = Theme.CardBg;
            Opacity = 0.90;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);

            using (var rgnPath = Theme.CreateRoundRect(new Rectangle(0, 0, Width, Height), S(10)))
            {
                Region = new Region(rgnPath);
            }

            _menu = DarkContextMenuFactory.Create();
            _menu.Items.Add("恢复主窗口", null, (s, e) => { if (_onRequestRestoreMain != null) _onRequestRestoreMain(); });
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add("透明度 95%", null, (s, e) => Opacity = 0.95);
            _menu.Items.Add("透明度 85% (默认)", null, (s, e) => Opacity = 0.85);
            _menu.Items.Add("透明度 65%", null, (s, e) => Opacity = 0.65);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add("开启鼠标穿透（可在主窗口解除）", null, (s, e) => SetClickThrough(true));
            _menu.Items.Add("关闭浮窗", null, (s, e) => Hide());
            ContextMenuStrip = _menu;

            MouseDown += OnHudMouseDown;
            DoubleClick += (s, e) => { if (_onRequestRestoreMain != null) _onRequestRestoreMain(); };
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= WS_EX_TOOLWINDOW | WS_EX_LAYERED;
                return cp;
            }
        }

        public void SetClickThrough(bool enable)
        {
            _clickThrough = enable;
            if (IsHandleCreated)
            {
                int style = GetWindowLong(Handle, GWL_EXSTYLE);
                if (enable) style |= WS_EX_TRANSPARENT;
                else style &= ~WS_EX_TRANSPARENT;
                SetWindowLong(Handle, GWL_EXSTYLE, style);
            }
            var cb = ClickThroughChanged;
            if (cb != null) cb(enable);
            Invalidate();
        }

        public void UpdateData(SessionResult session, bool isLive, bool gameRunning)
        {
            _session = session;
            _isLive = isLive;
            _gameRunning = gameRunning;
            Invalidate();
        }

        private void OnHudMouseDown(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left && !_clickThrough)
            {
                // Close button area top-right
                if (e.X >= Width - S(26) && e.Y <= S(24))
                {
                    Hide();
                    return;
                }
                ReleaseCapture();
                SendMessage(Handle, WM_NCLBUTTONDOWN, (IntPtr)HT_CAPTION, IntPtr.Zero);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            g.Clear(BackColor);

            var rect = new Rectangle(0, 0, Width - 1, Height - 1);
            using (var path = Theme.CreateRoundRect(rect, S(10)))
            {
                using (var bgBr = new SolidBrush(Theme.CardBg))
                    g.FillPath(bgBr, path);

                // Top 2px live status accent bar
                var oldClip = g.Clip;
                g.SetClip(path, CombineMode.Intersect);
                Color topBarCol = _isLive ? (_gameRunning ? Theme.AccentGreen : Theme.WarnAmber) : Theme.AccentCyan;
                using (var tbr = new SolidBrush(topBarCol))
                    g.FillRectangle(tbr, 0, 0, Width, S(3));
                g.Clip = oldClip;

                using (var borderPen = new Pen(_isLive ? Theme.AccentCyan : Theme.BorderStrong, 1.3f))
                    g.DrawPath(borderPen, path);
            }

            // Header bar
            Color dotCol = _isLive ? (_gameRunning ? Theme.AccentGreen : Theme.WarnAmber) : Theme.TextMuted;
            using (var dotBr = new SolidBrush(dotCol))
            {
                g.FillEllipse(dotBr, S(10), S(9), S(8), S(8));
            }

            string header = _isLive
                ? (_gameRunning ? "晓夕洲GC · 实时监测中" : "晓夕洲GC · 等待游戏启动")
                : "晓夕洲GC · 离线快照 (双击回主窗)";
            if (_clickThrough) header += " [穿透]";

            using (var hf = new Font("Microsoft YaHei UI", 8.0f, FontStyle.Bold))
            using (var hbr = new SolidBrush(Theme.TextSecondary))
            {
                g.DrawString(header, hf, hbr, S(22), S(6));
            }

            // Close 'x'
            if (!_clickThrough)
            {
                using (var xf = new Font("Segoe UI", 8.5f, FontStyle.Bold))
                using (var xbr = new SolidBrush(Theme.TextMuted))
                {
                    g.DrawString("×", xf, xbr, Width - S(20), S(4));
                }
            }

            // Divider
            using (var div = new Pen(Color.FromArgb(38, 49, 64), 1f))
            {
                g.DrawLine(div, S(8), S(25), Width - S(8), S(25));
            }

            GcEvent latest = null;
            List<GcEvent> recent = new List<GcEvent>();
            GcStats st = null;
            int? nt = null;
            if (_session != null)
            {
                var gameEvs = _session.GcEvents.Where(x => x.Category == StageCategory.Game && !x.IsForcedTrimMemory).ToList();
                var pool = gameEvs.Count > 0 ? gameEvs : _session.GcEvents;
                if (pool.Count > 0)
                {
                    latest = pool[pool.Count - 1];
                    recent = pool.Skip(Math.Max(0, pool.Count - 16)).ToList();
                }
                st = _session.PrimaryInMatchStats;
                nt = _session.Meta.EffectiveGcThreads;
            }

            // Left: Latest GC big value
            string bigVal = latest != null ? string.Format("{0:F1}", latest.TotalMs) : "--";
            Color bigCol = latest != null ? Theme.ColorForLatency(latest.TotalMs) : Theme.TextSecondary;
            using (var bf = new Font("Consolas", 20f, FontStyle.Bold))
            using (var bbr = new SolidBrush(bigCol))
            {
                g.DrawString(bigVal, bf, bbr, S(10), S(30));
            }
            using (var uf = new Font("Microsoft YaHei UI", 7.8f))
            using (var ubr = new SolidBrush(Theme.TextSecondary))
            {
                g.DrawString("ms 最新GC", uf, ubr, S(12), S(66));
                string tsSub = latest != null && latest.Timestamp.HasValue ? latest.Timestamp.Value.ToString("HH:mm:ss") : "等待写入";
                g.DrawString(tsSub, uf, ubr, S(12), S(82));
            }

            // Right top: P50 / P90 / Max / NT / Est FPS
            using (var sf = new Font("Consolas", 8.1f))
            using (var sbr = new SolidBrush(Theme.TextPrimary))
            using (var mbr = new SolidBrush(Theme.TextSecondary))
            {
                string fpsTxt = (_session != null && _session.GameFpsStats != null)
                    ? string.Format("~{0:F0}FPS", _session.GameFpsStats.Mean)
                    : "--FPS";
                int jankCnt = _session != null ? _session.CombatRealJankCount : 0;
                string line1 = st != null
                    ? string.Format("P50:{0:F1}ms  P90:{1:F1}ms  {2}", st.P50, st.P90, fpsTxt)
                    : string.Format("P50:--    P90:--    {0}", fpsTxt);
                string line2 = st != null
                    ? string.Format("MAX:{0:F1}ms  NT:{1}  Jank:{2}  N:{3}", st.Max, nt.HasValue ? nt.Value.ToString() : "?", jankCnt, st.Count)
                    : string.Format("MAX:--    NT:{0}  Jank:{1}", nt.HasValue ? nt.Value.ToString() : "?", jankCnt);
                g.DrawString(line1, sf, sbr, S(104), S(31));
                g.DrawString(line2, sf, mbr, S(104), S(47));
            }

            // Right bottom: Mini 16-bar sparkline (rounded)
            Rectangle sparkRect = new Rectangle(S(104), S(66), Width - S(114), S(34));
            using (var spath = Theme.CreateRoundRect(sparkRect, S(6)))
            using (var bgBr = new SolidBrush(Theme.BgDark))
            using (var spen = new Pen(Theme.CardBorder, 1f))
            {
                g.FillPath(bgBr, spath);
                g.DrawPath(spen, spath);
            }
            if (recent.Count > 0)
            {
                double maxV = Math.Max(30.0, recent.Max(x => x.TotalMs));
                float barW = Math.Max(4f, (float)sparkRect.Width / 16f - 2f);
                int startSlot = 16 - recent.Count;
                for (int i = 0; i < recent.Count; i++)
                {
                    float h = Math.Max(2f, (float)(recent[i].TotalMs / maxV * (sparkRect.Height - 4)));
                    float bx = sparkRect.Left + (startSlot + i) * ((float)sparkRect.Width / 16f) + 1f;
                    float by = sparkRect.Bottom - h - 1f;
                    using (var barBr = new SolidBrush(Theme.ColorForLatency(recent[i].TotalMs)))
                    {
                        g.FillRectangle(barBr, bx, by, barW, h);
                    }
                }
            }
        }
    }
}
