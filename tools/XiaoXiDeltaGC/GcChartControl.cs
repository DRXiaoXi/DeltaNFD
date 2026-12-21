using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Linq;
using System.Windows.Forms;

namespace XiaoXiDeltaGC
{
    internal sealed class GcChartControl : Control
    {
        private List<GcEvent> _events = new List<GcEvent>();
        private GcStats _stats;
        private string _title = "GC 停顿延迟时间线 (ms)";
        private int _hoverIndex = -1;
        private Point _mousePos = Point.Empty;
        private readonly List<PointF> _screenPoints = new List<PointF>();
        public bool SimpleMode { get; set; }

        public GcChartControl()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.CardBg;
            ForeColor = Theme.TextPrimary;
            Font = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Regular);
        }

        public void SetData(List<GcEvent> events, GcStats stats, string title)
        {
            _events = events ?? new List<GcEvent>();
            _stats = stats;
            _title = string.IsNullOrEmpty(title) ? "GC 停顿延迟时间线 (ms)" : title;
            _hoverIndex = -1;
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
            _mousePos = e.Location;
            if (_screenPoints.Count == 0) return;

            int best = -1;
            float bestDist = 22f;
            for (int i = 0; i < _screenPoints.Count; i++)
            {
                float dx = _screenPoints[i].X - e.X;
                float dy = _screenPoints[i].Y - e.Y;
                float d = (float)Math.Sqrt(dx * dx + dy * dy);
                if (d < bestDist)
                {
                    bestDist = d;
                    best = i;
                }
            }
            // Fallback to nearest X when horizontally close to plot
            if (best < 0 && _screenPoints.Count > 0)
            {
                float minDx = 14f;
                for (int i = 0; i < _screenPoints.Count; i++)
                {
                    float dx = Math.Abs(_screenPoints[i].X - e.X);
                    if (dx < minDx)
                    {
                        minDx = dx;
                        best = i;
                    }
                }
            }
            if (best != _hoverIndex)
            {
                _hoverIndex = best;
                Invalidate();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_hoverIndex != -1)
            {
                _hoverIndex = -1;
                Invalidate();
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            RenderChart(e.Graphics, ClientRectangle, _hoverIndex, true);
        }

        private void RenderChart(Graphics g, Rectangle bounds, int hoverIdx, bool updateHitPoints)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            g.Clear(Theme.BgDark);

            var cardRect = new Rectangle(bounds.X, bounds.Y, Math.Max(2, bounds.Width - 1), Math.Max(2, bounds.Height - 1));
            using (var path = Theme.CreateRoundRect(cardRect, 10))
            using (var bgBr = new SolidBrush(Theme.CardBg))
            using (var borderPen = new Pen(Theme.CardBorder, 1f))
            {
                g.FillPath(bgBr, path);
                g.DrawPath(borderPen, path);
            }

            if (updateHitPoints) _screenPoints.Clear();

            int padL = 54;
            int padR = 72;
            int padT = 32;
            int padB = 34;
            Rectangle plot = new Rectangle(bounds.X + padL, bounds.Y + padT, Math.Max(60, bounds.Width - padL - padR), Math.Max(40, bounds.Height - padT - padB));

            // Title + Legend
            using (var titleFont = new Font("Microsoft YaHei UI", 9.0f, FontStyle.Bold))
            using (var titleBrush = new SolidBrush(Theme.TextPrimary))
            {
                g.DrawString(_title, titleFont, titleBrush, bounds.X + 12, bounds.Y + 8);
            }

            DrawLegend(g, bounds.Right - 275, bounds.Y + 10);

            if (_events == null || _events.Count == 0)
            {
                using (var emptyBrush = new SolidBrush(Theme.TextSecondary))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                {
                    g.DrawString("当前筛选条件下暂无 GC 事件（可切换上方「全部对局 GC」或「全部含大厅」，或载入含更长实战对局的日志）", Font, emptyBrush, plot, sf);
                }
                return;
            }

            double rawMax = _events.Max(ev => ev.TotalMs);
            double yMax = Math.Max(30.0, Math.Ceiling(rawMax * 1.15 / 5.0) * 5.0);
            if (yMax > 120.0 && rawMax > 120.0) yMax = Math.Ceiling(rawMax * 1.1 / 10.0) * 10.0;

            // Grid lines
            int gridSteps = 5;
            using (var gridPen = new Pen(Color.FromArgb(30, 42, 58), 1f) { DashStyle = DashStyle.Dot })
            using (var axisBrush = new SolidBrush(Theme.TextSecondary))
            using (var axisFont = new Font("Consolas", 8.0f))
            {
                for (int i = 0; i <= gridSteps; i++)
                {
                    double val = yMax * i / gridSteps;
                    float y = plot.Bottom - (float)(val / yMax * plot.Height);
                    g.DrawLine(gridPen, plot.Left, y, plot.Right, y);
                    string lbl = val.ToString("F0") + "ms";
                    var sz = g.MeasureString(lbl, axisFont);
                    g.DrawString(lbl, axisFont, axisBrush, plot.Left - sz.Width - 6, y - sz.Height / 2f);
                }
            }

            // Threshold lines: 16.7ms (60fps frame) and 25ms, plus P50 / P90 with automatic label collision avoidance
            var usedLabelYs = new List<float>();
            if (_stats != null)
            {
                DrawRefLine(g, plot, yMax, _stats.P50, Theme.AccentGreen, string.Format(SimpleMode ? "常见 {0:F1}" : "P50 {0:F1}", _stats.P50), true, usedLabelYs);
                DrawRefLine(g, plot, yMax, _stats.P90, Theme.WarnAmber, string.Format("P90 {0:F1}", _stats.P90), true, usedLabelYs);
            }
            DrawRefLine(g, plot, yMax, 16.7, Color.FromArgb(130, 56, 189, 248), SimpleMode ? "60帧线" : "16.7ms", false, usedLabelYs);
            if (yMax >= 26.0)
                DrawRefLine(g, plot, yMax, 25.0, Color.FromArgb(130, 239, 68, 68), SimpleMode ? "明显卡顿" : "25ms", false, usedLabelYs);

            // Compute screen points
            var pts = new PointF[_events.Count];
            for (int i = 0; i < _events.Count; i++)
            {
                float x = _events.Count == 1
                    ? plot.Left + plot.Width / 2f
                    : plot.Left + (float)i / (_events.Count - 1) * plot.Width;
                double clamped = Math.Min(yMax, Math.Max(0.0, _events[i].TotalMs));
                float y = plot.Bottom - (float)(clamped / yMax * plot.Height);
                pts[i] = new PointF(x, y);
                if (updateHitPoints) _screenPoints.Add(pts[i]);
            }

            // Fill gradient under curve
            if (pts.Length >= 2)
            {
                using (var areaPath = new GraphicsPath())
                {
                    areaPath.AddLine(pts[0].X, plot.Bottom, pts[0].X, pts[0].Y);
                    areaPath.AddLines(pts);
                    areaPath.AddLine(pts[pts.Length - 1].X, pts[pts.Length - 1].Y, pts[pts.Length - 1].X, plot.Bottom);
                    areaPath.CloseFigure();
                    using (var grad = new LinearGradientBrush(plot, Color.FromArgb(55, 56, 189, 248), Color.FromArgb(4, 56, 189, 248), LinearGradientMode.Vertical))
                    {
                        g.FillPath(grad, areaPath);
                    }
                }

                using (var linePen = new Pen(Color.FromArgb(190, 56, 189, 248), 1.8f))
                {
                    g.DrawLines(linePen, pts);
                }
            }

            // Draw points
            float r = _events.Count > 120 ? 2.4f : (_events.Count > 50 ? 3.2f : 4.2f);
            for (int i = 0; i < _events.Count; i++)
            {
                var ev = _events[i];
                Color c = Theme.ColorForLatency(ev.TotalMs);
                if (ev.IsForcedTrimMemory)
                {
                    // Diamond marker for forced OnTrimMemory GC
                    float d = r + 2.2f;
                    var poly = new PointF[]
                    {
                        new PointF(pts[i].X, pts[i].Y - d),
                        new PointF(pts[i].X + d, pts[i].Y),
                        new PointF(pts[i].X, pts[i].Y + d),
                        new PointF(pts[i].X - d, pts[i].Y)
                    };
                    using (var br = new SolidBrush(Color.FromArgb(220, 168, 85, 247)))
                    using (var pen = new Pen(Color.White, 1.0f))
                    {
                        g.FillPolygon(br, poly);
                        g.DrawPolygon(pen, poly);
                    }
                }
                else
                {
                    using (var br = new SolidBrush(c))
                    {
                        g.FillEllipse(br, pts[i].X - r, pts[i].Y - r, r * 2, r * 2);
                    }
                }
            }

            // X-axis time labels (first, middle, last)
            using (var axisBrush = new SolidBrush(Theme.TextSecondary))
            using (var axisFont = new Font("Consolas", 8.0f))
            {
                int tickCount = Math.Min(6, _events.Count);
                for (int t = 0; t < tickCount; t++)
                {
                    int idx = tickCount == 1 ? 0 : (int)Math.Round((double)t * (_events.Count - 1) / (tickCount - 1));
                    var ev = _events[idx];
                    string txt = ev.Timestamp.HasValue ? ev.Timestamp.Value.ToString("HH:mm:ss") : ("#" + ev.Index);
                    var sz = g.MeasureString(txt, axisFont);
                    float x = Math.Max(plot.Left, Math.Min(plot.Right - sz.Width, pts[idx].X - sz.Width / 2f));
                    g.DrawString(txt, axisFont, axisBrush, x, plot.Bottom + 6);
                }
            }

            // Hover crosshair & tooltip
            if (hoverIdx >= 0 && hoverIdx < _events.Count)
            {
                var ev = _events[hoverIdx];
                var pt = pts[hoverIdx];
                using (var crossPen = new Pen(Color.FromArgb(140, 241, 245, 249), 1f) { DashStyle = DashStyle.Dot })
                {
                    g.DrawLine(crossPen, pt.X, plot.Top, pt.X, plot.Bottom);
                    g.DrawLine(crossPen, plot.Left, pt.Y, plot.Right, pt.Y);
                }
                using (var ringPen = new Pen(Color.White, 2f))
                {
                    g.DrawEllipse(ringPen, pt.X - 6f, pt.Y - 6f, 12f, 12f);
                }
                DrawTooltip(g, plot, pt, ev);
            }
        }

        private static void DrawLegend(Graphics g, int x, int y)
        {
            using (var f = new Font("Microsoft YaHei UI", 7.8f))
            using (var tb = new SolidBrush(Theme.TextSecondary))
            {
                DrawLegendItem(g, f, tb, ref x, y, Theme.AccentGreen, "<16ms");
                DrawLegendItem(g, f, tb, ref x, y, Theme.WarnAmber, "16-25ms");
                DrawLegendItem(g, f, tb, ref x, y, Theme.DangerRed, ">=25ms");
                DrawLegendItem(g, f, tb, ref x, y, Color.FromArgb(168, 85, 247), "强制GC");
            }
        }

        private static void DrawLegendItem(Graphics g, Font f, Brush tb, ref int x, int y, Color dot, string text)
        {
            using (var b = new SolidBrush(dot))
            {
                g.FillEllipse(b, x, y + 3, 7, 7);
            }
            g.DrawString(text, f, tb, x + 10, y);
            x += (int)g.MeasureString(text, f).Width + 18;
        }

        private static void DrawRefLine(Graphics g, Rectangle plot, double yMax, double val, Color color, string label, bool solidLabel, List<float> usedLabelYs)
        {
            if (val <= 0 || val > yMax) return;
            float y = plot.Bottom - (float)(val / yMax * plot.Height);
            using (var pen = new Pen(color, solidLabel ? 1.3f : 1.0f) { DashStyle = DashStyle.Dash })
            {
                g.DrawLine(pen, plot.Left, y, plot.Right, y);
            }
            using (var f = new Font("Consolas", 7.6f, solidLabel ? FontStyle.Bold : FontStyle.Regular))
            using (var br = new SolidBrush(color))
            {
                var sz = g.MeasureString(label, f);
                float ly = y - sz.Height / 2f;
                for (int attempt = 0; attempt < 6; attempt++)
                {
                    bool clash = false;
                    for (int i = 0; i < usedLabelYs.Count; i++)
                    {
                        if (Math.Abs(ly - usedLabelYs[i]) < 12.5f)
                        {
                            clash = true;
                            ly = (ly >= usedLabelYs[i]) ? (usedLabelYs[i] + 13.0f) : (usedLabelYs[i] - 13.0f);
                            break;
                        }
                    }
                    if (!clash) break;
                }
                ly = Math.Max(plot.Top - 4f, Math.Min(plot.Bottom - sz.Height + 4f, ly));
                usedLabelYs.Add(ly);
                g.DrawString(label, f, br, plot.Right + 4, ly);
            }
        }

        private static void DrawTooltip(Graphics g, Rectangle plot, PointF pt, GcEvent ev)
        {
            var lines = new List<string>();
            lines.Add(string.Format("#{0}  {1}  [{2}]", ev.Index, ev.Timestamp.HasValue ? ev.Timestamp.Value.ToString("HH:mm:ss.fff") : ev.TimestampText, ev.DisplayStage));
            lines.Add(string.Format("总耗时: {0:F2} ms   间隔 dt: {1}", ev.TotalMs, ev.DeltaSeconds.HasValue ? (ev.DeltaSeconds.Value.ToString("F2") + "s") : "首条"));
            if (ev.MarkMs.HasValue || ev.ReachOnlyMs.HasValue || ev.GatherMs.HasValue)
            {
                lines.Add(string.Format("Mark: {0}  Reach: {1}  Gather: {2}",
                    ev.MarkMs.HasValue ? ev.MarkMs.Value.ToString("F2") + "ms" : "-",
                    ev.ReachOnlyMs.HasValue ? ev.ReachOnlyMs.Value.ToString("F2") + "ms" : "-",
                    ev.GatherMs.HasValue ? ev.GatherMs.Value.ToString("F2") + "ms" : "-"));
            }
            if (ev.AliveObjects.HasValue)
            {
                lines.Add(string.Format("活跃对象: {0:N0}   GC线程: {1}", ev.AliveObjects.Value, ev.NumThreads.HasValue ? ev.NumThreads.Value.ToString() : "-"));
            }
            if (!string.IsNullOrEmpty(ev.Note))
            {
                lines.Add("备注: " + ev.Note);
            }

            using (var f = new Font("Microsoft YaHei UI", 8.2f))
            {
                float maxW = 0;
                float lineH = 18f;
                for (int i = 0; i < lines.Count; i++)
                {
                    float w = g.MeasureString(lines[i], f).Width;
                    if (w > maxW) maxW = w;
                }
                int boxW = (int)Math.Ceiling(maxW) + 18;
                int boxH = (int)(lines.Count * lineH) + 12;

                int bx = (int)pt.X + 14;
                if (bx + boxW > plot.Right) bx = (int)pt.X - boxW - 14;
                if (bx < plot.Left) bx = plot.Left + 4;
                int by = (int)pt.Y - boxH / 2;
                if (by < plot.Top) by = plot.Top + 4;
                if (by + boxH > plot.Bottom) by = plot.Bottom - boxH - 4;

                var rect = new Rectangle(bx, by, boxW, boxH);
                using (var path = Theme.CreateRoundRect(rect, 6))
                using (var bg = new SolidBrush(Color.FromArgb(238, 15, 21, 29)))
                using (var pen = new Pen(Theme.ColorForLatency(ev.TotalMs), 1.3f))
                {
                    g.FillPath(bg, path);
                    g.DrawPath(pen, path);
                }

                for (int i = 0; i < lines.Count; i++)
                {
                    Color col = i == 1 ? Theme.ColorForLatency(ev.TotalMs) : (i == 0 ? Theme.TextPrimary : Theme.TextSecondary);
                    using (var br = new SolidBrush(col))
                    {
                        g.DrawString(lines[i], f, br, bx + 9, by + 6 + i * lineH);
                    }
                }
            }
        }
    }
}
