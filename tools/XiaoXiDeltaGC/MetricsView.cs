using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace XiaoXiDeltaGC
{
    internal sealed class MetricsView : Panel
    {
        private readonly float _dpi;
        private int S(int px) { return (int)Math.Round(px * _dpi); }

        private readonly SegmentedControl _subTabs;
        private readonly Panel _host;
        private readonly Panel[] _subPanels = new Panel[2];

        // Sub 0: FPS
        private readonly Label _lblFpsSummary;
        private readonly HintBadge _hintFps;
        private readonly FlatButton _btnSaveFpsPng;
        private readonly FpsChartControl _chartFps;
        private readonly CollapsibleSection _secFpsTable;
        private readonly RoundedCardPanel _pnlFpsWrap;
        private readonly DarkListView _lvFpsBuckets;

        // Sub 1: Memory & UObject
        private readonly Label _lblMemSummary;
        private readonly HintBadge _hintMem;
        private readonly FlatButton _btnSaveMemPng;
        private readonly MemoryChartControl _chartMem;
        private readonly CollapsibleSection _secMemTable;
        private readonly RoundedCardPanel _pnlMemWrap;
        private readonly DarkListView _lvMemPoints;

        private SessionResult _session;
        private bool _simpleMode = true;
        private readonly Action<string, Action<string>> _exportPng;

        public int ActiveSubIndex { get { return _subTabs.SelectedIndex; } }
        public FpsChartControl FpsChart { get { return _chartFps; } }
        public MemoryChartControl MemoryChart { get { return _chartMem; } }

        public MetricsView(float dpiScale, ToolTip sharedTip, Action<string, Action<string>> exportPng)
        {
            _dpi = Math.Max(1.0f, dpiScale);
            _exportPng = exportPng;
            BackColor = Theme.BgDark;

            _subTabs = new SegmentedControl();
            _subTabs.SetItems("帧率走势 (FPS)", "内存与对象走势");
            _subTabs.SelectedIndexChanged += (s, e) => ShowSub(_subTabs.SelectedIndex);
            Controls.Add(_subTabs);

            _host = new Panel { BackColor = Theme.BgDark };
            Controls.Add(_host);

            for (int i = 0; i < 2; i++)
            {
                _subPanels[i] = new Panel { Dock = DockStyle.Fill, BackColor = Theme.BgDark, Visible = (i == 0) };
                _host.Controls.Add(_subPanels[i]);
            }

            // Sub 0: FPS
            _lblFpsSummary = new Label
            {
                Text = "等待载入日志以估算局内帧率走势。",
                ForeColor = Theme.TextSecondary,
                Font = new Font("Microsoft YaHei UI", 8.8f),
                TextAlign = ContentAlignment.MiddleLeft,
                AutoEllipsis = true
            };
            _hintFps = new HintBadge(sharedTip, "帧率基于日志行头时间戳与帧号 ΔFrame / ΔTime 每 2 秒分桶反算，适合观察宏观均帧与掉帧区间；精确逐帧 1% Low 仍需 RTSS / PresentMon。");
            _btnSaveFpsPng = new FlatButton { Text = "导出曲线 PNG", Font = new Font("Microsoft YaHei UI", 8.3f) };
            _btnSaveFpsPng.Click += (s, e) => { if (_exportPng != null) _exportPng("FPS曲线", path => _chartFps.ExportToPng(path, 1400, 520)); };

            _chartFps = new FpsChartControl();
            _secFpsTable = new CollapsibleSection("2 秒采样桶明细", false, _dpi);
            _secFpsTable.ExpandedBodyHeight = S(190);
            _pnlFpsWrap = new RoundedCardPanel { Dock = DockStyle.Fill, Padding = new Padding(2), CornerRadius = 8 };
            _lvFpsBuckets = new DarkListView { Font = new Font("Consolas", 8.4f), Dock = DockStyle.Fill };
            _lvFpsBuckets.SetDpiRowHeight(_dpi);
            _lvFpsBuckets.Columns.Add("#", S(52));
            _lvFpsBuckets.Columns.Add("窗口时间", S(140));
            _lvFpsBuckets.Columns.Add("阶段 / 地图", S(260));
            _lvFpsBuckets.Columns.Add("估算 FPS", S(110));
            _lvFpsBuckets.Columns.Add("采样帧数", S(105));
            _lvFpsBuckets.Columns.Add("窗口时长(s)", S(120));
            _pnlFpsWrap.Controls.Add(_lvFpsBuckets);
            _secFpsTable.Body.Controls.Add(_pnlFpsWrap);
            _secFpsTable.ExpandedChanged += (s, e) => LayoutAll();

            _subPanels[0].Controls.AddRange(new Control[] { _lblFpsSummary, _hintFps, _btnSaveFpsPng, _chartFps, _secFpsTable });

            // Sub 1: Memory
            _lblMemSummary = new Label
            {
                Text = "等待载入日志以查看活跃对象数与脚本内存走势。",
                ForeColor = Theme.TextSecondary,
                Font = new Font("Microsoft YaHei UI", 8.8f),
                TextAlign = ContentAlignment.MiddleLeft,
                AutoEllipsis = true
            };
            _hintMem = new HintBadge(sharedTip, "追踪每次 GC 后的活跃 UObject 对象数（左轴）和 Lua 脚本内存（右轴）。若两项持续攀升不回落，说明连续游玩多局后建议重启游戏释放内存。");
            _btnSaveMemPng = new FlatButton { Text = "导出曲线 PNG", Font = new Font("Microsoft YaHei UI", 8.3f) };
            _btnSaveMemPng.Click += (s, e) => { if (_exportPng != null) _exportPng("内存走势", path => _chartMem.ExportToPng(path, 1400, 520)); };

            _chartMem = new MemoryChartControl();
            _secMemTable = new CollapsibleSection("内存采样明细", false, _dpi);
            _secMemTable.ExpandedBodyHeight = S(190);
            _pnlMemWrap = new RoundedCardPanel { Dock = DockStyle.Fill, Padding = new Padding(2), CornerRadius = 8 };
            _lvMemPoints = new DarkListView { Font = new Font("Consolas", 8.4f), Dock = DockStyle.Fill };
            _lvMemPoints.SetDpiRowHeight(_dpi);
            _lvMemPoints.Columns.Add("时间戳", S(160));
            _lvMemPoints.Columns.Add("来源", S(120));
            _lvMemPoints.Columns.Add("阶段", S(120));
            _lvMemPoints.Columns.Add("活跃 UObject 数", S(140));
            _lvMemPoints.Columns.Add("Lua 内存 (MB)", S(130));
            _pnlMemWrap.Controls.Add(_lvMemPoints);
            _secMemTable.Body.Controls.Add(_pnlMemWrap);
            _secMemTable.ExpandedChanged += (s, e) => LayoutAll();

            _subPanels[1].Controls.AddRange(new Control[] { _lblMemSummary, _hintMem, _btnSaveMemPng, _chartMem, _secMemTable });

            Resize += (s, e) => LayoutAll();
        }

        public void ShowSub(int idx)
        {
            if (idx < 0 || idx >= 2) return;
            if (_subTabs.SelectedIndex != idx) _subTabs.SelectedIndex = idx;
            _subPanels[0].Visible = (idx == 0);
            _subPanels[1].Visible = (idx == 1);
            LayoutAll();
        }

        public void UpdateView(SessionResult session, bool simpleMode)
        {
            _session = session;
            bool modeChanged = (_simpleMode != simpleMode);
            _simpleMode = simpleMode;
            if (modeChanged)
            {
                _secFpsTable.SetExpanded(!simpleMode);
                _secMemTable.SetExpanded(!simpleMode);
            }
            if (session == null) return;
            RefreshFps();
            RefreshMemory();
            LayoutAll();
        }

        private void RefreshFps()
        {
            var pts = _session.FpsPoints.Where(p => p.Category == StageCategory.Game).ToList();
            var st = _session.GameFpsStats;
            if (st != null)
            {
                _lblFpsSummary.Text = _simpleMode
                    ? string.Format("局内平均约 {0:F0} FPS  ·  常见 {1:F0} FPS  ·  低帧约 {2:F0} FPS  （覆盖 {3:F0} 秒）", st.Mean, st.P50, st.P10Low, st.TotalTrackedSeconds)
                    : string.Format("均值 {0:F1} FPS | P50 {1:F1} | P10低帧 {2:F1} | 范围 {3:F1}–{4:F1} FPS | 覆盖 {5:F0}s（{6} 桶）", st.Mean, st.P50, st.P10Low, st.Min, st.Max, st.TotalTrackedSeconds, st.BucketCount);
                _lblFpsSummary.ForeColor = Theme.TextPrimary;
            }
            else
            {
                _lblFpsSummary.Text = "未捕获到足够的实战连续帧号（需要进入对局游玩 1 分钟以上）。";
                _lblFpsSummary.ForeColor = Theme.TextSecondary;
            }

            _chartFps.SetData(pts, st, _simpleMode
                ? string.Format("局内帧率走势（{0} 个采样段）", pts.Count)
                : string.Format("{0} — 局内估算 FPS 时间线（2s 桶，N={1}）", _session.DisplayName, pts.Count));
            _secFpsTable.SetHeader("2 秒采样桶明细", pts.Count + " 条", Theme.AccentGreen);

            _lvFpsBuckets.BeginUpdate();
            _lvFpsBuckets.Items.Clear();
            int start = Math.Max(0, pts.Count - 400);
            for (int i = pts.Count - 1; i >= start; i--)
            {
                var p = pts[i];
                var item = new ListViewItem((i + 1).ToString()) { UseItemStyleForSubItems = false };
                item.SubItems.Add(p.Timestamp.ToString("HH:mm:ss"));
                item.SubItems.Add(p.MapLabel);
                var fpsSub = item.SubItems.Add(p.Fps.ToString("F1"));
                fpsSub.ForeColor = p.Fps >= 120 ? Theme.AccentGreen : (p.Fps >= 60 ? Theme.AccentCyan : Theme.DangerRed);
                item.SubItems.Add(p.Frames.ToString());
                item.SubItems.Add(p.WindowSeconds.ToString("F2"));
                _lvFpsBuckets.Items.Add(item);
            }
            _lvFpsBuckets.EndUpdate();
        }

        private void RefreshMemory()
        {
            var s = _session;
            bool luaLeak = s.LuaMemSlopePer10Min.HasValue && s.LuaMemSlopePer10Min.Value >= 25.0;
            bool uoLeak = s.UObjectSlopePer10Min.HasValue && s.UObjectSlopePer10Min.Value >= 60000.0;
            bool hasSlope = s.LuaMemSlopePer10Min.HasValue || s.UObjectSlopePer10Min.HasValue;
            string verdict = (luaLeak || uoLeak)
                ? "检测到持续上涨（连打久了建议重启游戏）"
                : (hasSlope ? "运行较平稳，暂未见明显泄漏" : "对局时长不足 5 分钟，暂无法判定泄漏趋势");

            if (_simpleMode)
            {
                _lblMemSummary.Text = string.Format("内存趋势：{0}  ·  对象峰值 {1}  ·  脚本内存峰值 {2}",
                    verdict,
                    s.PeakUObjectCount.HasValue ? (s.PeakUObjectCount.Value / 10000.0).ToString("F1") + "万" : "-",
                    s.PeakLuaMemoryMb.HasValue ? s.PeakLuaMemoryMb.Value.ToString("F0") + " MB" : "-");
                _lblMemSummary.ForeColor = (luaLeak || uoLeak) ? Theme.WarnAmber : Theme.TextPrimary;
            }
            else
            {
                string uoSlope = s.UObjectSlopePer10Min.HasValue ? string.Format("{0:+#,##0;-#,##0;0}/10分", (int)s.UObjectSlopePer10Min.Value) : "时长<5分";
                string luaSlope = s.LuaMemSlopePer10Min.HasValue ? string.Format("{0:+0.0;-0.0;0.0}MB/10分", s.LuaMemSlopePer10Min.Value) : "时长<5分";
                string streamStr = s.Meta.AllLogEnabled ? string.Format(" | ResStreaming: {0:N0} | RT新建: {1:N0}", s.Meta.ResStreamingCount, s.Meta.RenderTargetCreateNewCount) : "";
                _lblMemSummary.Text = string.Format("UObject 峰: {0} ({1}) | Lua 内存峰: {2} ({3}) | OnTrimMemory: {4} 次{5}",
                    s.PeakUObjectCount.HasValue ? s.PeakUObjectCount.Value.ToString("N0") : "-", uoSlope,
                    s.PeakLuaMemoryMb.HasValue ? s.PeakLuaMemoryMb.Value.ToString("F1") + "MB" : "-", luaSlope,
                    s.Meta.TrimMemoryCount, streamStr);
                _lblMemSummary.ForeColor = (luaLeak || uoLeak) ? Theme.WarnAmber : Theme.TextPrimary;
            }

            _chartMem.SetData(s.MemoryPoints, _simpleMode
                ? string.Format("活跃对象数与脚本内存走势（{0} 个采样点）", s.MemoryPoints.Count)
                : string.Format("{0} — UObject 与 Lua 内存走势 (采样点 N={1})", s.DisplayName, s.MemoryPoints.Count));
            _secMemTable.SetHeader("内存采样明细", s.MemoryPoints.Count + " 条", Theme.AccentCyan);

            _lvMemPoints.BeginUpdate();
            _lvMemPoints.Items.Clear();
            var pts = s.MemoryPoints;
            int start = Math.Max(0, pts.Count - 300);
            for (int i = pts.Count - 1; i >= start; i--)
            {
                var mp = pts[i];
                var item = new ListViewItem(mp.TimestampText) { UseItemStyleForSubItems = false };
                item.SubItems.Add(mp.Source);
                item.SubItems.Add(StageHelper.FormatStage(mp.Category, null, null));
                var uSub = item.SubItems.Add(mp.UObjectCount.HasValue ? mp.UObjectCount.Value.ToString("N0") : "-");
                uSub.ForeColor = Theme.AccentCyan;
                var lSub = item.SubItems.Add(mp.LuaMemoryMb.HasValue ? mp.LuaMemoryMb.Value.ToString("F2") : "-");
                if (mp.LuaMemoryMb.HasValue) lSub.ForeColor = Theme.WarnAmber;
                _lvMemPoints.Items.Add(item);
            }
            _lvMemPoints.EndUpdate();
        }

        public void LayoutAll()
        {
            if (Width <= 40 || Height <= 40) return;
            int padX = S(18);
            int padY = S(12);
            int gap = S(10);
            int innerW = Math.Max(S(460), Width - padX * 2);

            int segW = Math.Min(innerW, Math.Max(S(260), _subTabs.MeasureIdealWidth(S(28))));
            _subTabs.SetBounds(padX, padY, segW, S(34));

            int hostY = padY + S(34) + gap;
            int hostH = Math.Max(S(200), Height - hostY - padY);
            _host.SetBounds(padX, hostY, innerW, hostH);

            LayoutChartSub(_lblFpsSummary, _hintFps, _btnSaveFpsPng, _chartFps, _secFpsTable, innerW, hostH, gap);
            LayoutChartSub(_lblMemSummary, _hintMem, _btnSaveMemPng, _chartMem, _secMemTable, innerW, hostH, gap);
        }

        private void LayoutChartSub(Label sum, HintBadge hint, FlatButton saveBtn, Control chart, CollapsibleSection sec, int innerW, int hostH, int gap)
        {
            int btnW = S(110);
            int maxSumW = Math.Max(S(180), innerW - btnW - S(34));
            Size sPref = TextRenderer.MeasureText(sum.Text, sum.Font);
            int actualSumW = Math.Min(maxSumW, sPref.Width + S(6));
            sum.SetBounds(0, S(2), actualSumW, S(26));
            hint.Location = new Point(sum.Right + S(2), S(6));
            saveBtn.SetBounds(innerW - btnW, 0, btnW, S(30));

            int topY = S(30) + gap;
            int availH = Math.Max(S(180), hostH - topY);
            sec.ExpandedBodyHeight = Math.Max(S(110), (int)(availH * 0.40));
            int secH = sec.DesiredHeight();
            int chH = Math.Max(S(140), availH - secH - S(8));
            chart.SetBounds(0, topY, innerW, chH);
            sec.SetBounds(0, topY + chH + S(8), innerW, secH);
        }
    }
}
