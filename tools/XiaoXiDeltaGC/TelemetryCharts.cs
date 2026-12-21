using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Linq;
using System.Windows.Forms;

namespace XiaoXiDeltaGC
{
    internal sealed class FpsChartControl : Control
    {
        private List<FpsPoint> _points = new List<FpsPoint>();
        private FpsStats _stats;
        private string _title = "局内估算 FPS 时间线（基于日志帧号 ΔFrame / ΔTime 反算）";
        private int _hoverIdx = -1;
        private readonly List<PointF> _screenPts = new List<PointF>();

        public FpsChartControl()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.CardBg;
            ForeColor = Theme.TextPrimary;
            Font = new Font("Microsoft YaHei UI", 8.5f);
        }

        public void SetData(List<FpsPoint> points, FpsStats stats, string title)
        {
            _points = points ?? new List<FpsPoint>();
            _stats = stats;
            if (!string.IsNullOrEmpty(title)) _title = title;
            _hoverIdx = -1;
            Invalidate();
        }

        public void ExportToPng(string filePath, int width, int height)
        {
            using (var bmp = new Bitmap(width, height))
            using (var g = Graphics.FromImage(bmp))
            {
                RenderChart(g, new Rectangle(0, 0, width, height), -1, false);
                bmp.Save(filePath, ImageFormat.Png);
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (_screenPts.Count == 0) return;
            int best = -1;
            float minDx = 16f;
            for (int i = 0; i < _screenPts.Count; i++)
            {
                float dx = Math.Abs(_screenPts[i].X - e.X);
                if (dx < minDx)
                {
                    minDx = dx;
                    best = i;
                }
            }
            if (best != _hoverIdx)
            {
                _hoverIdx = best;
                Invalidate();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_hoverIdx != -1) { _hoverIdx = -1; Invalidate(); }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            RenderChart(e.Graphics, ClientRectangle, _hoverIdx, true);
        }

        private void RenderChart(Graphics g, Rectangle bounds, int hoverIdx, bool updateHit)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            g.Clear(Theme.BgDark);

            var cardRect = new Rectangle(bounds.X, bounds.Y, Math.Max(2, bounds.Width - 1), Math.Max(2, bounds.Height - 1));
            using (var path = Theme.CreateRoundRect(cardRect, 10))
            using (var bgBr = new SolidBrush(Theme.CardBg))
            using (var pen = new Pen(Theme.CardBorder, 1f))
            {
                g.FillPath(bgBr, path);
                g.DrawPath(pen, path);
            }

            if (updateHit) _screenPts.Clear();

            int padL = 56, padR = 76, padT = 32, padB = 34;
            Rectangle plot = new Rectangle(bounds.X + padL, bounds.Y + padT, Math.Max(60, bounds.Width - padL - padR), Math.Max(40, bounds.Height - padT - padB));

            using (var tf = new Font("Microsoft YaHei UI", 9.0f, FontStyle.Bold))
            using (var tb = new SolidBrush(Theme.TextPrimary))
                g.DrawString(_title, tf, tb, bounds.X + 12, bounds.Y + 8);

            if (_points == null || _points.Count == 0)
            {
                using (var eb = new SolidBrush(Theme.TextSecondary))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    g.DrawString("当前日志未提取到足够的实战连续帧号样本（需在实战对局中游玩 1 分钟以上）", Font, eb, plot, sf);
                return;
            }

            double maxFps = _points.Max(p => p.Fps);
            double yMax = Math.Max(120.0, Math.Ceiling(maxFps * 1.12 / 20.0) * 20.0);

            // Grid
            using (var gp = new Pen(Color.FromArgb(30, 42, 58), 1f) { DashStyle = DashStyle.Dot })
            using (var ab = new SolidBrush(Theme.TextSecondary))
            using (var af = new Font("Consolas", 8.0f))
            {
                for (int i = 0; i <= 5; i++)
                {
                    double v = yMax * i / 5.0;
                    float y = plot.Bottom - (float)(v / yMax * plot.Height);
                    g.DrawLine(gp, plot.Left, y, plot.Right, y);
                    string lbl = v.ToString("F0");
                    var sz = g.MeasureString(lbl, af);
                    g.DrawString(lbl, af, ab, plot.Left - sz.Width - 6, y - sz.Height / 2f);
                }
            }

            // Reference lines with label collision avoidance
            var usedYs = new List<float>();
            if (_stats != null)
            {
                DrawRef(g, plot, yMax, _stats.Mean, Theme.AccentGreen, string.Format("均 {0:F0}", _stats.Mean), true, usedYs);
                DrawRef(g, plot, yMax, _stats.P10Low, Theme.WarnAmber, string.Format("P10 {0:F0}", _stats.P10Low), true, usedYs);
            }
            if (yMax >= 150) DrawRef(g, plot, yMax, 144, Color.FromArgb(110, 56, 189, 248), "144fps", false, usedYs);
            DrawRef(g, plot, yMax, 60, Color.FromArgb(110, 239, 68, 68), "60fps", false, usedYs);

            var pts = new PointF[_points.Count];
            for (int i = 0; i < _points.Count; i++)
            {
                float x = _points.Count == 1 ? plot.Left + plot.Width / 2f : plot.Left + (float)i / (_points.Count - 1) * plot.Width;
                float y = plot.Bottom - (float)(Math.Min(yMax, Math.Max(0, _points[i].Fps)) / yMax * plot.Height);
                pts[i] = new PointF(x, y);
                if (updateHit) _screenPts.Add(pts[i]);
            }

            if (pts.Length >= 2)
            {
                using (var area = new GraphicsPath())
                {
                    area.AddLine(pts[0].X, plot.Bottom, pts[0].X, pts[0].Y);
                    area.AddLines(pts);
                    area.AddLine(pts[pts.Length - 1].X, pts[pts.Length - 1].Y, pts[pts.Length - 1].X, plot.Bottom);
                    area.CloseFigure();
                    using (var grad = new LinearGradientBrush(plot, Color.FromArgb(55, 34, 197, 94), Color.FromArgb(4, 34, 197, 94), LinearGradientMode.Vertical))
                        g.FillPath(grad, area);
                }
                using (var lp = new Pen(Theme.AccentGreen, 1.8f))
                    g.DrawLines(lp, pts);
            }

            float r = _points.Count > 150 ? 1.8f : (_points.Count > 60 ? 2.5f : 3.4f);
            for (int i = 0; i < _points.Count; i++)
            {
                Color c = _points[i].Fps >= 120 ? Theme.AccentGreen : (_points[i].Fps >= 60 ? Theme.AccentCyan : Theme.DangerRed);
                using (var br = new SolidBrush(c))
                    g.FillEllipse(br, pts[i].X - r, pts[i].Y - r, r * 2, r * 2);
            }

            // X ticks
            using (var ab = new SolidBrush(Theme.TextSecondary))
            using (var af = new Font("Consolas", 8.0f))
            {
                int ticks = Math.Min(6, _points.Count);
                for (int t = 0; t < ticks; t++)
                {
                    int idx = ticks == 1 ? 0 : (int)Math.Round((double)t * (_points.Count - 1) / (ticks - 1));
                    string s = _points[idx].Timestamp.ToString("HH:mm:ss");
                    var sz = g.MeasureString(s, af);
                    float x = Math.Max(plot.Left, Math.Min(plot.Right - sz.Width, pts[idx].X - sz.Width / 2f));
                    g.DrawString(s, af, ab, x, plot.Bottom + 6);
                }
            }

            if (hoverIdx >= 0 && hoverIdx < _points.Count)
            {
                var p = _points[hoverIdx];
                var sp = pts[hoverIdx];
                using (var cp = new Pen(Color.FromArgb(140, 241, 245, 249), 1f) { DashStyle = DashStyle.Dot })
                {
                    g.DrawLine(cp, sp.X, plot.Top, sp.X, plot.Bottom);
                    g.DrawLine(cp, plot.Left, sp.Y, plot.Right, sp.Y);
                }
                using (var rp = new Pen(Color.White, 2f))
                    g.DrawEllipse(rp, sp.X - 5f, sp.Y - 5f, 10f, 10f);

                string[] lines = new string[]
                {
                    string.Format("时间: {0}  [{1}]", p.Timestamp.ToString("HH:mm:ss"), p.MapLabel),
                    string.Format("估算帧率: {0:F1} FPS", p.Fps),
                    string.Format("采样窗口: {0} 帧 / {1:F2}s", p.Frames, p.WindowSeconds)
                };
                DrawSimpleTooltip(g, plot, sp, lines, Theme.AccentGreen);
            }
        }

        private static void DrawRef(Graphics g, Rectangle plot, double yMax, double val, Color color, string label, bool bold, List<float> usedYs)
        {
            if (val <= 0 || val > yMax) return;
            float y = plot.Bottom - (float)(val / yMax * plot.Height);
            using (var pen = new Pen(color, bold ? 1.3f : 1.0f) { DashStyle = DashStyle.Dash })
                g.DrawLine(pen, plot.Left, y, plot.Right, y);
            using (var f = new Font("Consolas", 7.6f, bold ? FontStyle.Bold : FontStyle.Regular))
            using (var br = new SolidBrush(color))
            {
                var sz = g.MeasureString(label, f);
                float ly = y - sz.Height / 2f;
                for (int a = 0; a < 6; a++)
                {
                    bool clash = false;
                    for (int i = 0; i < usedYs.Count; i++)
                    {
                        if (Math.Abs(ly - usedYs[i]) < 12.5f)
                        {
                            clash = true;
                            ly = (ly >= usedYs[i]) ? (usedYs[i] + 13.0f) : (usedYs[i] - 13.0f);
                            break;
                        }
                    }
                    if (!clash) break;
                }
                ly = Math.Max(plot.Top - 4f, Math.Min(plot.Bottom - sz.Height + 4f, ly));
                usedYs.Add(ly);
                g.DrawString(label, f, br, plot.Right + 4, ly);
            }
        }

        internal static void DrawSimpleTooltip(Graphics g, Rectangle plot, PointF sp, string[] lines, Color borderCol)
        {
            using (var f = new Font("Microsoft YaHei UI", 8.2f))
            {
                float maxW = 0;
                for (int i = 0; i < lines.Length; i++)
                {
                    float w = g.MeasureString(lines[i], f).Width;
                    if (w > maxW) maxW = w;
                }
                int bw = (int)Math.Ceiling(maxW) + 18;
                int bh = lines.Length * 18 + 12;
                int bx = (int)sp.X + 14;
                if (bx + bw > plot.Right) bx = (int)sp.X - bw - 14;
                if (bx < plot.Left) bx = plot.Left + 4;
                int by = (int)sp.Y - bh / 2;
                if (by < plot.Top) by = plot.Top + 4;
                if (by + bh > plot.Bottom) by = plot.Bottom - bh - 4;

                var rect = new Rectangle(bx, by, bw, bh);
                using (var path = Theme.CreateRoundRect(rect, 6))
                using (var bg = new SolidBrush(Color.FromArgb(238, 15, 21, 29)))
                using (var pen = new Pen(borderCol, 1.3f))
                {
                    g.FillPath(bg, path);
                    g.DrawPath(pen, path);
                }
                for (int i = 0; i < lines.Length; i++)
                {
                    Color col = i == 1 ? borderCol : (i == 0 ? Theme.TextPrimary : Theme.TextSecondary);
                    using (var br = new SolidBrush(col))
                        g.DrawString(lines[i], f, br, bx + 9, by + 6 + i * 18);
                }
            }
        }
    }

    internal sealed class MemoryChartControl : Control
    {
        private List<MemoryPoint> _points = new List<MemoryPoint>();
        private string _title = "UObject 活跃对象数（左轴·万）与 Lua 内存（右轴·MB）走势";
        private int _hoverIdx = -1;
        private readonly List<PointF> _hitPts = new List<PointF>();

        public MemoryChartControl()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.CardBg;
            ForeColor = Theme.TextPrimary;
            Font = new Font("Microsoft YaHei UI", 8.5f);
        }

        public void SetData(List<MemoryPoint> points, string title)
        {
            _points = (points ?? new List<MemoryPoint>()).Where(p => p.Timestamp.HasValue && (p.UObjectCount.HasValue || p.LuaMemoryMb.HasValue)).ToList();
            if (!string.IsNullOrEmpty(title)) _title = title;
            _hoverIdx = -1;
            Invalidate();
        }

        public void ExportToPng(string filePath, int width, int height)
        {
            using (var bmp = new Bitmap(width, height))
            using (var g = Graphics.FromImage(bmp))
            {
                RenderChart(g, new Rectangle(0, 0, width, height), -1, false);
                bmp.Save(filePath, ImageFormat.Png);
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (_hitPts.Count == 0) return;
            int best = -1;
            float minDx = 16f;
            for (int i = 0; i < _hitPts.Count; i++)
            {
                float dx = Math.Abs(_hitPts[i].X - e.X);
                if (dx < minDx) { minDx = dx; best = i; }
            }
            if (best != _hoverIdx) { _hoverIdx = best; Invalidate(); }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_hoverIdx != -1) { _hoverIdx = -1; Invalidate(); }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            RenderChart(e.Graphics, ClientRectangle, _hoverIdx, true);
        }

        private void RenderChart(Graphics g, Rectangle bounds, int hoverIdx, bool updateHit)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            g.Clear(Theme.BgDark);

            var cardRect = new Rectangle(bounds.X, bounds.Y, Math.Max(2, bounds.Width - 1), Math.Max(2, bounds.Height - 1));
            using (var path = Theme.CreateRoundRect(cardRect, 10))
            using (var bgBr = new SolidBrush(Theme.CardBg))
            using (var pen = new Pen(Theme.CardBorder, 1f))
            {
                g.FillPath(bgBr, path);
                g.DrawPath(pen, path);
            }

            if (updateHit) _hitPts.Clear();

            int padL = 62, padR = 64, padT = 32, padB = 34;
            Rectangle plot = new Rectangle(bounds.X + padL, bounds.Y + padT, Math.Max(60, bounds.Width - padL - padR), Math.Max(40, bounds.Height - padT - padB));

            using (var tf = new Font("Microsoft YaHei UI", 9.0f, FontStyle.Bold))
            using (var tb = new SolidBrush(Theme.TextPrimary))
                g.DrawString(_title, tf, tb, bounds.X + 12, bounds.Y + 8);

            // Legend
            using (var lf = new Font("Microsoft YaHei UI", 7.8f))
            {
                int lx = bounds.Right - 220;
                using (var b1 = new SolidBrush(Theme.AccentCyan)) g.FillEllipse(b1, lx, bounds.Y + 13, 7, 7);
                using (var t1 = new SolidBrush(Theme.TextSecondary)) g.DrawString("UObject (左轴)", lf, t1, lx + 10, bounds.Y + 10);
                lx += 104;
                using (var b2 = new SolidBrush(Theme.WarnAmber)) g.FillEllipse(b2, lx, bounds.Y + 13, 7, 7);
                using (var t2 = new SolidBrush(Theme.TextSecondary)) g.DrawString("Lua MB (右轴)", lf, t2, lx + 10, bounds.Y + 10);
            }

            if (_points == null || _points.Count == 0)
            {
                using (var eb = new SolidBrush(Theme.TextSecondary))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    g.DrawString("当前日志无内存/UObject 采样点", Font, eb, plot, sf);
                return;
            }

            DateTime tMin = _points[0].Timestamp.Value;
            DateTime tMax = _points[_points.Count - 1].Timestamp.Value;
            double spanSec = Math.Max(1.0, (tMax - tMin).TotalSeconds);

            var uoVals = _points.Where(p => p.UObjectCount.HasValue).Select(p => (double)p.UObjectCount.Value).ToList();
            var luaVals = _points.Where(p => p.LuaMemoryMb.HasValue).Select(p => p.LuaMemoryMb.Value).ToList();

            double uoMax = uoVals.Count > 0 ? Math.Max(100000.0, Math.Ceiling(uoVals.Max() * 1.15 / 50000.0) * 50000.0) : 500000.0;
            double luaMax = luaVals.Count > 0 ? Math.Max(100.0, Math.Ceiling(luaVals.Max() * 1.15 / 50.0) * 50.0) : 300.0;

            // Grid + Dual Axes
            using (var gp = new Pen(Color.FromArgb(35, 47, 62), 1f))
            using (var lb = new SolidBrush(Theme.AccentCyan))
            using (var rb = new SolidBrush(Theme.WarnAmber))
            using (var af = new Font("Consolas", 8.0f))
            {
                for (int i = 0; i <= 5; i++)
                {
                    float y = plot.Bottom - (float)i / 5f * plot.Height;
                    g.DrawLine(gp, plot.Left, y, plot.Right, y);

                    string lTxt = ((uoMax * i / 5.0) / 10000.0).ToString("F0") + "万";
                    var lSz = g.MeasureString(lTxt, af);
                    g.DrawString(lTxt, af, lb, plot.Left - lSz.Width - 6, y - lSz.Height / 2f);

                    string rTxt = (luaMax * i / 5.0).ToString("F0") + "MB";
                    var rSz = g.MeasureString(rTxt, af);
                    g.DrawString(rTxt, af, rb, plot.Right + 5, y - rSz.Height / 2f);
                }
            }

            var uoPts = new List<PointF>();
            var luaPts = new List<PointF>();
            for (int i = 0; i < _points.Count; i++)
            {
                var p = _points[i];
                float x = _points.Count == 1
                    ? plot.Left + plot.Width / 2f
                    : plot.Left + (float)((p.Timestamp.Value - tMin).TotalSeconds / spanSec * plot.Width);
                float primaryY = plot.Bottom;
                if (p.UObjectCount.HasValue)
                {
                    float uy = plot.Bottom - (float)(Math.Min(uoMax, p.UObjectCount.Value) / uoMax * plot.Height);
                    uoPts.Add(new PointF(x, uy));
                    primaryY = uy;
                }
                if (p.LuaMemoryMb.HasValue)
                {
                    float ly = plot.Bottom - (float)(Math.Min(luaMax, p.LuaMemoryMb.Value) / luaMax * plot.Height);
                    luaPts.Add(new PointF(x, ly));
                    if (!p.UObjectCount.HasValue) primaryY = ly;
                }
                if (updateHit) _hitPts.Add(new PointF(x, primaryY));
            }

            if (uoPts.Count >= 2)
            {
                using (var pen = new Pen(Theme.AccentCyan, 1.8f))
                    g.DrawLines(pen, uoPts.ToArray());
            }
            foreach (var pt in uoPts)
            {
                using (var br = new SolidBrush(Theme.AccentCyan))
                    g.FillEllipse(br, pt.X - 2.3f, pt.Y - 2.3f, 4.6f, 4.6f);
            }

            if (luaPts.Count >= 2)
            {
                using (var pen = new Pen(Theme.WarnAmber, 2.0f))
                    g.DrawLines(pen, luaPts.ToArray());
            }
            foreach (var pt in luaPts)
            {
                using (var br = new SolidBrush(Theme.WarnAmber))
                    g.FillEllipse(br, pt.X - 3.5f, pt.Y - 3.5f, 7f, 7f);
            }

            // X ticks
            using (var ab = new SolidBrush(Theme.TextSecondary))
            using (var af = new Font("Consolas", 8.0f))
            {
                for (int t = 0; t <= 4; t++)
                {
                    DateTime tt = tMin.AddSeconds(spanSec * t / 4.0);
                    string s = tt.ToString("HH:mm:ss");
                    var sz = g.MeasureString(s, af);
                    float x = plot.Left + (float)(t / 4.0 * plot.Width) - sz.Width / 2f;
                    x = Math.Max(plot.Left, Math.Min(plot.Right - sz.Width, x));
                    g.DrawString(s, af, ab, x, plot.Bottom + 6);
                }
            }

            if (hoverIdx >= 0 && hoverIdx < _points.Count && hoverIdx < _hitPts.Count)
            {
                var p = _points[hoverIdx];
                var sp = _hitPts[hoverIdx];
                using (var cp = new Pen(Color.FromArgb(140, 241, 245, 249), 1f) { DashStyle = DashStyle.Dot })
                    g.DrawLine(cp, sp.X, plot.Top, sp.X, plot.Bottom);
                string[] lines = new string[]
                {
                    string.Format("时间: {0}  ({1})", p.Timestamp.Value.ToString("HH:mm:ss"), p.Source),
                    string.Format("UObject: {0}", p.UObjectCount.HasValue ? p.UObjectCount.Value.ToString("N0") : "-"),
                    string.Format("Lua 内存: {0}", p.LuaMemoryMb.HasValue ? p.LuaMemoryMb.Value.ToString("F2") + " MB" : "-")
                };
                FpsChartControl.DrawSimpleTooltip(g, plot, sp, lines, Theme.AccentCyan);
            }
        }
    }
}
