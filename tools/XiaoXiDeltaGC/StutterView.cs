using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace XiaoXiDeltaGC
{
    internal sealed class StutterView : Panel
    {
        private readonly float _dpi;
        private int S(int px) { return (int)Math.Round(px * _dpi); }

        private readonly SegmentedControl _subTabs;
        private readonly Panel _host;
        private readonly Panel[] _subPanels = new Panel[3];

        // Sub 0: Culprits Summary (Dual Health Cards + Simplified TOP List + Detail Strip)
        private readonly RoundedCardPanel _pnlPeriodic, _pnlShader;
        private readonly StatusPillLabel _pillPeriodic, _pillShader;
        private readonly Label _lblPeriodicTitle, _lblPeriodicDetail;
        private readonly Label _lblShaderTitle, _lblShaderDetail;
        private readonly Label _lblHeavyTitle;
        private readonly RoundedCardPanel _pnlHeavyWrap, _pnlHeavyDetail;
        private readonly DarkListView _lvHeavyTop;
        private readonly Label _lblHeavyDetailTitle, _lblHeavyDetailText;
        private readonly List<HeavyTaskSummary> _heavyRows = new List<HeavyTaskSummary>();

        // Sub 1: GC 30s Curve + Collapsible Events Table
        private readonly SegmentedControl _gcFilterSeg;
        private readonly FlatButton _btnSaveGcPng;
        private readonly GcChartControl _chartGc;
        private readonly CollapsibleSection _secGcTable;
        private readonly RoundedCardPanel _pnlGcTableWrap;
        private readonly DarkListView _lvGcEvents;

        // Sub 2: Detailed Events (Found Jank + >=25ms Micro-Stutters)
        private readonly CheckBox _chkCombatOnly;
        private readonly Label _lblEventsBanner;
        private readonly RoundedCardPanel _pnlEventsWrap;
        private readonly DarkListView _lvJanks;

        private SessionResult _session;
        private bool _simpleMode = true;
        private bool _isLive;
        private bool _suppressFilterEvent;
        private GcViewFilter _gcFilter = GcViewFilter.GamePeriodic30s;
        private readonly Action<string, Action<string>> _exportPng;

        public int ActiveSubIndex { get { return _subTabs.SelectedIndex; } }
        public GcViewFilter CurrentGcFilter { get { return _gcFilter; } }
        public bool CombatJankOnly { get { return _chkCombatOnly.Checked; } }
        public GcChartControl GcChart { get { return _chartGc; } }

        public event EventHandler FilterChanged;

        public StutterView(float dpiScale, Action<string, Action<string>> exportPng)
        {
            _dpi = Math.Max(1.0f, dpiScale);
            _exportPng = exportPng;
            BackColor = Theme.BgDark;

            _subTabs = new SegmentedControl();
            _subTabs.SetItems("卡顿总榜", "GC 30s 曲线", "逐次卡顿明细");
            _subTabs.SelectedIndexChanged += (s, e) => ShowSub(_subTabs.SelectedIndex);
            Controls.Add(_subTabs);

            _host = new Panel { BackColor = Theme.BgDark };
            Controls.Add(_host);

            for (int i = 0; i < 3; i++)
            {
                _subPanels[i] = new Panel { Dock = DockStyle.Fill, BackColor = Theme.BgDark, Visible = (i == 0) };
                _host.Controls.Add(_subPanels[i]);
            }

            // ===== Sub 0: Culprits Overview =====
            _pnlPeriodic = new RoundedCardPanel { LeftAccentColor = Theme.AccentGreen, CornerRadius = 10 };
            _pillPeriodic = new StatusPillLabel();
            _lblPeriodicTitle = new Label { ForeColor = Theme.TextPrimary, Font = new Font("Microsoft YaHei UI", 9.0f, FontStyle.Bold), AutoEllipsis = true };
            _lblPeriodicDetail = new Label { ForeColor = Theme.TextSecondary, Font = new Font("Microsoft YaHei UI", 8.2f), UseMnemonic = false };
            _pnlPeriodic.Controls.AddRange(new Control[] { _lblPeriodicTitle, _pillPeriodic, _lblPeriodicDetail });

            _pnlShader = new RoundedCardPanel { LeftAccentColor = Theme.AccentCyan, CornerRadius = 10 };
            _pillShader = new StatusPillLabel();
            _lblShaderTitle = new Label { ForeColor = Theme.TextPrimary, Font = new Font("Microsoft YaHei UI", 9.0f, FontStyle.Bold), AutoEllipsis = true };
            _lblShaderDetail = new Label { ForeColor = Theme.TextSecondary, Font = new Font("Microsoft YaHei UI", 8.2f), UseMnemonic = false };
            _pnlShader.Controls.AddRange(new Control[] { _lblShaderTitle, _pillShader, _lblShaderDetail });

            _lblHeavyTitle = new Label
            {
                Text = "主要非 GC 卡顿元凶排行（点击任意一行可查看底层详情）",
                ForeColor = Theme.TextPrimary,
                Font = new Font("Microsoft YaHei UI", 9.2f, FontStyle.Bold)
            };
            _pnlHeavyWrap = new RoundedCardPanel { Padding = new Padding(2), CornerRadius = 9 };
            _lvHeavyTop = new DarkListView { Font = new Font("Microsoft YaHei UI", 8.6f), Dock = DockStyle.Fill };
            _lvHeavyTop.SetDpiRowHeight(_dpi);
            _lvHeavyTop.Columns.Add("卡顿元凶", S(230));
            _lvHeavyTop.Columns.Add("实战次数", S(74));
            _lvHeavyTop.Columns.Add("最重一次(ms)", S(100));
            _lvHeavyTop.Columns.Add("累计耗时(ms)", S(100));
            _lvHeavyTop.Columns.Add("常见(P50)", S(86));
            _lvHeavyTop.Columns.Add("底层模块 / 来源", S(240));
            _lvHeavyTop.SelectedIndexChanged += (s, e) => UpdateHeavyDetail();
            _pnlHeavyWrap.Controls.Add(_lvHeavyTop);

            _pnlHeavyDetail = new RoundedCardPanel { LeftAccentColor = Theme.AccentCyan, CornerRadius = 9 };
            _lblHeavyDetailTitle = new Label { Text = "选中上方任意一行查看完整说明与来源路径", ForeColor = Theme.AccentCyan, Font = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Bold), AutoEllipsis = true };
            _lblHeavyDetailText = new Label { Text = "提示：点击列头可按次数或耗时排序；右键可复制内容。", ForeColor = Theme.TextSecondary, Font = new Font("Microsoft YaHei UI", 8.2f), UseMnemonic = false };
            _pnlHeavyDetail.Controls.AddRange(new Control[] { _lblHeavyDetailTitle, _lblHeavyDetailText });

            _subPanels[0].Controls.AddRange(new Control[] { _pnlPeriodic, _pnlShader, _lblHeavyTitle, _pnlHeavyWrap, _pnlHeavyDetail });

            // ===== Sub 1: GC 30s Curve =====
            _gcFilterSeg = new SegmentedControl();
            _gcFilterSeg.SetItems("仅对局 30s 周期", "全部对局 GC", "全部含大厅");
            _gcFilterSeg.SelectedIndexChanged += (s, e) =>
            {
                if (_suppressFilterEvent) return;
                _gcFilter = _gcFilterSeg.SelectedIndex == 1 ? GcViewFilter.GameAll : (_gcFilterSeg.SelectedIndex == 2 ? GcViewFilter.AllEvents : GcViewFilter.GamePeriodic30s);
                RefreshGcSub();
                var h = FilterChanged;
                if (h != null) h(this, EventArgs.Empty);
            };
            _btnSaveGcPng = new FlatButton { Text = "导出曲线 PNG", Font = new Font("Microsoft YaHei UI", 8.3f) };
            _btnSaveGcPng.Click += (s, e) => { if (_exportPng != null) _exportPng("GC曲线", path => _chartGc.ExportToPng(path, 1400, 520)); };

            _chartGc = new GcChartControl();
            _secGcTable = new CollapsibleSection("逐次 GC 延迟明细表", false, _dpi);
            _secGcTable.ExpandedBodyHeight = S(200);
            _pnlGcTableWrap = new RoundedCardPanel { Dock = DockStyle.Fill, Padding = new Padding(2), CornerRadius = 8 };
            _lvGcEvents = new DarkListView { Font = new Font("Consolas", 8.4f), Dock = DockStyle.Fill };
            _lvGcEvents.SetDpiRowHeight(_dpi);
            _lvGcEvents.Columns.Add("#", S(44));
            _lvGcEvents.Columns.Add("时间戳", S(156));
            _lvGcEvents.Columns.Add("阶段 / 地图", S(150));
            _lvGcEvents.Columns.Add("间隔(s)", S(78));
            _lvGcEvents.Columns.Add("总耗时(ms)", S(98));
            _lvGcEvents.Columns.Add("Mark", S(66));
            _lvGcEvents.Columns.Add("Reach", S(72));
            _lvGcEvents.Columns.Add("Gather", S(68));
            _lvGcEvents.Columns.Add("活跃对象", S(94));
            _lvGcEvents.Columns.Add("备注", S(220));
            _pnlGcTableWrap.Controls.Add(_lvGcEvents);
            _secGcTable.Body.Controls.Add(_pnlGcTableWrap);
            _secGcTable.ExpandedChanged += (s, e) => LayoutAll();

            _subPanels[1].Controls.AddRange(new Control[] { _gcFilterSeg, _btnSaveGcPng, _chartGc, _secGcTable });

            // ===== Sub 2: Detailed Jank + Micro-Stutter List =====
            _chkCombatOnly = new CheckBox
            {
                Text = "只看实战真实卡顿（自动过滤开局加载、切屏 5 FPS 与打开设置）",
                Checked = true,
                AutoSize = true,
                ForeColor = Theme.TextPrimary,
                BackColor = Theme.BgDark,
                Font = new Font("Microsoft YaHei UI", 8.6f)
            };
            _chkCombatOnly.CheckedChanged += (s, e) =>
            {
                RefreshEventsSub();
                var h = FilterChanged;
                if (h != null) h(this, EventArgs.Empty);
            };
            _lblEventsBanner = new Label
            {
                Text = "",
                ForeColor = Theme.TextSecondary,
                TextAlign = ContentAlignment.MiddleRight,
                AutoEllipsis = true,
                Font = new Font("Microsoft YaHei UI", 8.3f, FontStyle.Bold)
            };
            _pnlEventsWrap = new RoundedCardPanel { Padding = new Padding(2), CornerRadius = 9 };
            _lvJanks = new DarkListView { Font = new Font("Consolas", 8.4f), Dock = DockStyle.Fill };
            _lvJanks.SetDpiRowHeight(_dpi);
            _lvJanks.Columns.Add("#", S(42));
            _lvJanks.Columns.Add("时间戳", S(156));
            _lvJanks.Columns.Add("阶段 / 地图", S(130));
            _lvJanks.Columns.Add("帧号", S(72));
            _lvJanks.Columns.Add("卡顿时长(ms)", S(104));
            _lvJanks.Columns.Add("线程拆解(ms)", S(116));
            _lvJanks.Columns.Add("疑似元凶与说明", S(360));
            _lvJanks.Columns.Add("类型 / 标签", S(130));
            _pnlEventsWrap.Controls.Add(_lvJanks);

            _subPanels[2].Controls.AddRange(new Control[] { _chkCombatOnly, _lblEventsBanner, _pnlEventsWrap });

            Resize += (s, e) => LayoutAll();
        }

        public void ShowSub(int subIdx)
        {
            if (subIdx < 0 || subIdx >= 3) return;
            if (_subTabs.SelectedIndex != subIdx) _subTabs.SelectedIndex = subIdx;
            for (int i = 0; i < 3; i++) _subPanels[i].Visible = (i == subIdx);
            LayoutAll();
        }

        public void SetFilters(GcViewFilter? gcFilter, bool? combatJankOnly)
        {
            if (gcFilter.HasValue)
            {
                _gcFilter = gcFilter.Value;
                _gcFilterSeg.SelectedIndex = gcFilter.Value == GcViewFilter.GameAll ? 1 : (gcFilter.Value == GcViewFilter.AllEvents ? 2 : 0);
                RefreshGcSub();
            }
            if (combatJankOnly.HasValue)
            {
                _chkCombatOnly.Checked = combatJankOnly.Value;
            }
        }

        public void UpdateView(SessionResult session, bool simpleMode, bool isLive)
        {
            bool sessionChanged = !ReferenceEquals(_session, session);
            _session = session;
            bool modeChanged = (_simpleMode != simpleMode);
            _simpleMode = simpleMode;
            _isLive = isLive;

            _chartGc.SimpleMode = simpleMode;
            if (modeChanged) _secGcTable.SetExpanded(!simpleMode);

            if (session == null) return;
            if (sessionChanged)
            {
                AutoSelectNonEmptyGcFilter(session);
            }
            RefreshOverviewSub();
            RefreshGcSub();
            RefreshEventsSub();
            LayoutAll();
        }

        private void AutoSelectNonEmptyGcFilter(SessionResult s)
        {
            GcViewFilter target = GcViewFilter.GamePeriodic30s;
            if (s.GetFilteredEvents(GcViewFilter.GamePeriodic30s).Count > 0)
                target = GcViewFilter.GamePeriodic30s;
            else if (s.GetFilteredEvents(GcViewFilter.GameAll).Count > 0)
                target = GcViewFilter.GameAll;
            else if (s.GcEvents.Count > 0)
                target = GcViewFilter.AllEvents;

            _gcFilter = target;
            _suppressFilterEvent = true;
            _gcFilterSeg.SelectedIndex = target == GcViewFilter.GameAll ? 1 : (target == GcViewFilter.AllEvents ? 2 : 0);
            _suppressFilterEvent = false;
        }

        private void RefreshOverviewSub()
        {
            if (_session == null) return;
            var s = _session;
            var ps = s.PeriodicStutter;
            var storm = s.AcePbcStorm;
            var sh = s.ShaderStutter;

            // Left Card: Periodic / Storm
            if (ps != null && ps.HasNonGcPeriodicStutter && ps.Patterns.Count > 0)
            {
                var top = ps.Patterns[0];
                Color col = ps.Severity == HealthLevel.Severe ? Theme.DangerRed : Theme.WarnAmber;
                _pnlPeriodic.LeftAccentColor = col;
                _pillPeriodic.SetStatus(ps.Severity == HealthLevel.Severe ? "高危周期" : "疑似周期", col);
                _lblPeriodicTitle.ForeColor = col;
                _lblPeriodicTitle.Text = top.NameCn;
                _lblPeriodicDetail.ForeColor = Theme.TextPrimary;
                _lblPeriodicDetail.Text = top.Summary + "  " + top.Suggestion;
            }
            else if (storm != null && storm.Detected)
            {
                Color col = storm.Severity == HealthLevel.Severe ? Theme.DangerRed : Theme.WarnAmber;
                _pnlPeriodic.LeftAccentColor = col;
                _pillPeriodic.SetStatus("突发簇", col);
                _lblPeriodicTitle.ForeColor = col;
                _lblPeriodicTitle.Text = storm.BadgeText;
                _lblPeriodicDetail.ForeColor = Theme.TextPrimary;
                _lblPeriodicDetail.Text = storm.Summary + " 可先观察是否随时间回落或热身一局再排位，切勿修改反作弊进程。";
            }
            else if (ps != null && ps.Severity == HealthLevel.Excellent)
            {
                _pnlPeriodic.LeftAccentColor = Theme.AccentGreen;
                _pillPeriodic.SetStatus("正常", Theme.AccentGreen);
                _lblPeriodicTitle.ForeColor = Theme.AccentGreen;
                _lblPeriodicTitle.Text = _simpleMode ? "未检出规律性外部卡顿" : string.Format("周期体检正常 (PureWait {0}次 / {1:F1}/分)", ps.PureWaitCount, ps.PureWaitPerMin);
                _lblPeriodicDetail.ForeColor = Theme.TextSecondary;
                _lblPeriodicDetail.Text = string.Format("已检查 {0:N0} 组连续帧（约 {1:F1} 分钟），未见周期性非 GC 掉帧、周期谐波或后台突发卡顿簇。", ps.GameDf1TotalCount, ps.TrackedGameMinutes);
            }
            else
            {
                _pnlPeriodic.LeftAccentColor = Theme.TextMuted;
                _pillPeriodic.SetStatus("样本不足", Theme.TextSecondary);
                _lblPeriodicTitle.ForeColor = Theme.TextSecondary;
                _lblPeriodicTitle.Text = "周期性卡顿 / 后台突发卡顿簇体检";
                _lblPeriodicDetail.ForeColor = Theme.TextSecondary;
                _lblPeriodicDetail.Text = "请载入包含至少 1–2 分钟实战对局的日志（标准日志与完整日志均支持）。";
            }

            // Right Card: Shader PSO
            if (sh != null && sh.IsCacheIncomplete)
            {
                Color col = sh.Severity == HealthLevel.Severe ? Theme.DangerRed : Theme.WarnAmber;
                _pnlShader.LeftAccentColor = col;
                _pillShader.SetStatus("建议重预热", col);
                _lblShaderTitle.ForeColor = col;
                _lblShaderTitle.Text = (sh.OverallProgressPct.HasValue && sh.OverallProgressPct.Value < 100)
                    ? string.Format("着色器预热没跑完（仅 {0}%）", sh.OverallProgressPct.Value)
                    : "引擎检测到旧着色器缓存失效";
                _lblShaderDetail.ForeColor = Theme.TextPrimary;
                _lblShaderDetail.Text = sh.VerdictReason + " " + sh.ActionSuggestion;
            }
            else if (sh != null && sh.IsAllLogAvailable)
            {
                Color col = sh.Verdict == ShaderPrewarmVerdict.RecommendRePrewarm
                    ? (sh.Severity == HealthLevel.Severe ? Theme.DangerRed : Theme.WarnAmber)
                    : (sh.Verdict == ShaderPrewarmVerdict.ObserveNextMatch ? Theme.AccentCyan : Theme.AccentGreen);
                string pTxt = sh.Verdict == ShaderPrewarmVerdict.RecommendRePrewarm ? "建议重预热" : (sh.Verdict == ShaderPrewarmVerdict.ObserveNextMatch ? "观察下局" : "免重预热");
                _pnlShader.LeftAccentColor = col;
                _pillShader.SetStatus(pTxt, col);
                _lblShaderTitle.ForeColor = col;
                _lblShaderTitle.Text = string.Format("着色器编译占卡顿时间 {0:F1}%（{1} 次）", sh.SpikeMsShareOfAllPct, sh.PsoSpikeCount);
                _lblShaderDetail.ForeColor = Theme.TextSecondary;
                _lblShaderDetail.Text = sh.VerdictReason + " " + sh.ActionSuggestion;
            }
            else if (sh != null && sh.OverallProgressPct.HasValue && sh.OverallProgressPct.Value >= 100)
            {
                _pnlShader.LeftAccentColor = Theme.AccentGreen;
                _pillShader.SetStatus("预热 100%", Theme.AccentGreen);
                _lblShaderTitle.ForeColor = Theme.AccentGreen;
                _lblShaderTitle.Text = "官方着色器预热已完成 100%";
                _lblShaderDetail.ForeColor = Theme.TextSecondary;
                _lblShaderDetail.Text = "表内着色器已就绪；如需量化局内新皮肤/新材质现场编译占比，可临时加 -alllog -LOCALLOGTIMES 打 1 局。";
            }
            else
            {
                _pnlShader.LeftAccentColor = Theme.TextMuted;
                _pillShader.SetStatus("需完整日志", Theme.TextSecondary);
                _lblShaderTitle.ForeColor = Theme.TextSecondary;
                _lblShaderTitle.Text = "着色器现场编译：标准日志未记录明细";
                _lblShaderDetail.ForeColor = Theme.TextSecondary;
                _lblShaderDetail.Text = "如需精准核算着色器卡顿占比与是否需要重预热，可临时加 -alllog -LOCALLOGTIMES 打 1 局后分析。";
            }

            // Heavy Tasks TOP List
            _heavyRows.Clear();
            _heavyRows.AddRange(s.HeavyTaskSummaries);
            _lvHeavyTop.BeginUpdate();
            _lvHeavyTop.Items.Clear();
            foreach (var ht in _heavyRows)
            {
                string nameCol = _simpleMode ? TaskLocalizer.TranslateTask(ht.TaskKey) : TaskLocalizer.TranslateTaskWithRaw(ht.TaskKey);
                var item = new ListViewItem(nameCol) { UseItemStyleForSubItems = false };
                item.SubItems.Add(ht.GameCount.ToString());
                double peak = ht.GameCount > 0 ? ht.GameMaxMs : ht.MaxMs;
                var pkSub = item.SubItems.Add(peak.ToString("F1"));
                if (peak >= 100) pkSub.ForeColor = Theme.DangerRed;
                else if (peak >= 30) pkSub.ForeColor = Theme.WarnAmber;
                item.SubItems.Add(ht.GameTotalMs.ToString("F1"));
                item.SubItems.Add(ht.P50Ms.ToString("F1"));
                item.SubItems.Add(_simpleMode ? (string.IsNullOrEmpty(ht.SamplePath) ? ht.TaskKey : ht.SamplePath) : (ht.TaskKey + (string.IsNullOrEmpty(ht.SamplePath) ? "" : (" | " + ht.SamplePath))));
                _lvHeavyTop.Items.Add(item);
            }
            _lvHeavyTop.EndUpdate();
            UpdateHeavyDetail();
        }

        private void UpdateHeavyDetail()
        {
            if (_lvHeavyTop.SelectedItems.Count == 0)
            {
                _lblHeavyDetailTitle.Text = string.Format("共捕获 {0} 类非 GC 耗时模块 — 点击任意行查看完整信息", _heavyRows.Count);
                _lblHeavyDetailTitle.ForeColor = Theme.AccentCyan;
                _lblHeavyDetailText.Text = "提示：点击列头可按次数或峰值耗时排序；右键可复制整行。";
                return;
            }
            var it = _lvHeavyTop.SelectedItems[0];
            _lblHeavyDetailTitle.Text = string.Format("{0}  —  实战 {1} 次 | 最重 {2} ms | 累计 {3} ms", it.SubItems[0].Text, it.SubItems[1].Text, it.SubItems[2].Text, it.SubItems[3].Text);
            _lblHeavyDetailTitle.ForeColor = it.SubItems[2].ForeColor == Theme.DangerRed ? Theme.DangerRed : (it.SubItems[2].ForeColor == Theme.WarnAmber ? Theme.WarnAmber : Theme.AccentCyan);
            _lblHeavyDetailText.Text = "来源 / 原名：" + (string.IsNullOrEmpty(it.SubItems[5].Text) ? "（无附加路径）" : it.SubItems[5].Text);
        }

        private void RefreshGcSub()
        {
            if (_session == null) return;
            var filtered = _session.GetFilteredEvents(_gcFilter);
            GcStats chartStats;
            string chartTitle;
            if (_gcFilter == GcViewFilter.GamePeriodic30s)
            {
                chartStats = _session.Game30sStats;
                chartTitle = _simpleMode
                    ? string.Format("对局每 30 秒回收停顿走势（共 {0} 次）", filtered.Count)
                    : string.Format("{0} — 实战 30 秒周期 GC 延迟时间线 (N={1})", _session.DisplayName, filtered.Count);
            }
            else if (_gcFilter == GcViewFilter.GameAll)
            {
                chartStats = _session.GameAllStats;
                chartTitle = _simpleMode
                    ? string.Format("全部对局 GC 回收走势（共 {0} 次{1}）", filtered.Count, filtered.Count == 1 ? "，尚无 30s 周期" : "")
                    : string.Format("{0} — 全部实战 GC 延迟时间线 (N={1})", _session.DisplayName, filtered.Count);
            }
            else
            {
                chartStats = GcStats.Compute(filtered.Select(x => x.TotalMs));
                chartTitle = _simpleMode
                    ? string.Format("整份日志 GC 回收走势（含大厅与加载，共 {0} 次）", filtered.Count)
                    : string.Format("{0} — 全会话 GC 事件时间线 (N={1})", _session.DisplayName, filtered.Count);
            }

            _chartGc.SetData(filtered, chartStats, chartTitle);
            _secGcTable.SetHeader("逐次 GC 延迟明细表", filtered.Count + " 条", Theme.AccentCyan);

            _lvGcEvents.BeginUpdate();
            _lvGcEvents.Items.Clear();
            var listToRender = _isLive ? filtered.AsEnumerable().Reverse().ToList() : filtered;
            foreach (var ev in listToRender)
            {
                var item = new ListViewItem(ev.Index.ToString()) { UseItemStyleForSubItems = false };
                item.SubItems.Add(ev.TimestampText ?? "");
                item.SubItems.Add(ev.DisplayStage);
                item.SubItems.Add(ev.DeltaSeconds.HasValue ? ev.DeltaSeconds.Value.ToString("F2") : "-");
                var totSub = item.SubItems.Add(ev.TotalMs.ToString("F2"));
                totSub.ForeColor = Theme.ColorForLatency(ev.TotalMs);
                item.SubItems.Add(ev.MarkMs.HasValue ? ev.MarkMs.Value.ToString("F2") : "-");
                item.SubItems.Add(ev.ReachOnlyMs.HasValue ? ev.ReachOnlyMs.Value.ToString("F2") : "-");
                item.SubItems.Add(ev.GatherMs.HasValue ? ev.GatherMs.Value.ToString("F2") : "-");
                item.SubItems.Add(ev.AliveObjects.HasValue ? ev.AliveObjects.Value.ToString("N0") : "-");
                var noteSub = item.SubItems.Add(ev.Note);
                if (ev.IsForcedTrimMemory) noteSub.ForeColor = Theme.AccentPurple;
                _lvGcEvents.Items.Add(item);
            }
            _lvGcEvents.EndUpdate();
        }

        private void RefreshEventsSub()
        {
            if (_session == null) return;
            var s = _session;
            var m = s.Meta;
            var sh = s.ShaderStutter;

            bool combatOnly = _chkCombatOnly.Checked;
            var janks = combatOnly ? s.JankEvents.Where(j => j.IsCombatRealJank).ToList() : s.JankEvents;
            var spikes = combatOnly ? s.FrameSpikes.Where(f => !f.IsStartupWarmup).ToList() : s.FrameSpikes;
            int gcSpikeRows = spikes.Count(f => string.Equals(f.CulpritKey, "GcFrameSpike", StringComparison.Ordinal));
            int nonGcSpikeRows = spikes.Count - gcSpikeRows;

            if (m.AudioDisconnectCount > 0)
            {
                _lblEventsBanner.Text = string.Format("外设断连 {0} 次 / 重连 {1} 次（共 {2} 条明细）", m.AudioDisconnectCount, m.AudioReconnectCount, janks.Count + spikes.Count);
                _lblEventsBanner.ForeColor = Theme.DangerRed;
            }
            else
            {
                string extra = (!m.AllLogEnabled && s.SteadyFrameSpikeCount == 0)
                    ? " · 标准日志（加 -alllog -LOCALLOGTIMES 可解锁逐帧微卡顿）"
                    : "";
                string bgNote = m.BackgroundAltTabJankCount > 0 ? string.Format(" · 已过滤切屏5FPS {0}次", m.BackgroundAltTabJankCount) : "";
                _lblEventsBanner.Text = (gcSpikeRows > 0)
                    ? string.Format("大卡顿 {0} 次 · 非GC微卡 {1} 帧 · GC卡帧 {2} 帧（共 {3} 条）{4}{5}",
                        janks.Count, nonGcSpikeRows, gcSpikeRows, janks.Count + spikes.Count, bgNote, extra)
                    : string.Format("大卡顿 {0} 次 · 逐帧微卡顿 {1} 帧（共 {2} 条）{3}{4}",
                        janks.Count, spikes.Count, janks.Count + spikes.Count, bgNote, extra);
                bool hasAlert = s.CombatRealJankCount > 0 || s.SteadyNonGcFrameSpikeCount >= 5 || (sh != null && sh.Verdict == ShaderPrewarmVerdict.RecommendRePrewarm);
                _lblEventsBanner.ForeColor = hasAlert ? Theme.WarnAmber : Theme.AccentGreen;
            }

            _lvJanks.BeginUpdate();
            _lvJanks.Items.Clear();
            int rowIdx = 1;
            foreach (var j in janks)
            {
                var item = new ListViewItem((rowIdx++).ToString()) { UseItemStyleForSubItems = false };
                item.SubItems.Add(j.TimestampText);
                item.SubItems.Add(j.DisplayStage);
                item.SubItems.Add(j.GFrameNumber.ToString());
                var dSub = item.SubItems.Add(j.JankDurationMs.ToString("F1"));
                dSub.ForeColor = j.JankDurationMs >= 200 ? Theme.DangerRed : Theme.WarnAmber;
                item.SubItems.Add(j.MaxThreadMs.ToString("F1"));
                var cSub = item.SubItems.Add(j.CorrelatedCulprit ?? "");
                cSub.ForeColor = (j.CorrelatedCulprit != null && j.CorrelatedCulprit.IndexOf("外设断连") >= 0) ? Theme.DangerRed : Theme.AccentCyan;
                string tagStr = j.IsBackgroundLowFps
                    ? "[已过滤切屏5FPS]"
                    : (!string.IsNullOrEmpty(j.ExcludeTag)
                        ? ("忽略:" + TaskLocalizer.TranslateExcludeTag(j.ExcludeTag))
                        : (j.IsExternalWaitJank ? "[外部阻塞]" : "[大卡顿]"));
                var tSub = item.SubItems.Add(tagStr);
                if (j.IsExternalWaitJank) tSub.ForeColor = Theme.DangerRed;
                else if (j.IsBackgroundLowFps) tSub.ForeColor = Theme.TextSecondary;
                _lvJanks.Items.Add(item);
            }
            foreach (var fs in spikes)
            {
                var item = new ListViewItem((rowIdx++).ToString()) { UseItemStyleForSubItems = false };
                item.SubItems.Add(fs.TimestampText);
                item.SubItems.Add(fs.DisplayStage);
                item.SubItems.Add(fs.Frame.ToString());
                var dSub = item.SubItems.Add(fs.WallMs.ToString("F1"));
                dSub.ForeColor = fs.WallMs >= 50 ? Theme.DangerRed : (fs.WallMs >= 30 ? Theme.WarnAmber : Theme.AccentCyan);
                item.SubItems.Add(string.Format("GT:{0:F0} / W:{1:F0}", fs.GameThreadMs, fs.WaitMs));
                var cSub = item.SubItems.Add(fs.CulpritSummary ?? "");
                if (string.Equals(fs.CulpritKey, "PsoCompileSpike", StringComparison.Ordinal)) cSub.ForeColor = Theme.WarnAmber;
                else if (string.Equals(fs.CulpritKey, "GcFrameSpike", StringComparison.Ordinal)) cSub.ForeColor = Theme.TextSecondary;
                else cSub.ForeColor = Theme.AccentCyan;
                item.SubItems.Add(fs.IsStartupWarmup ? "[开局热身]" : (fs.IsGapLowerBound ? "[跨帧跳号下界]" : "[微卡顿]"));
                _lvJanks.Items.Add(item);
            }
            _lvJanks.EndUpdate();
        }

        public void LayoutAll()
        {
            if (Width <= 40 || Height <= 40) return;
            int padX = S(18);
            int padY = S(12);
            int gap = S(10);
            int innerW = Math.Max(S(460), Width - padX * 2);

            int segW = Math.Min(innerW, Math.Max(S(330), _subTabs.MeasureIdealWidth(S(28))));
            _subTabs.SetBounds(padX, padY, segW, S(34));

            int hostY = padY + S(34) + gap;
            int hostH = Math.Max(S(200), Height - hostY - padY);
            _host.SetBounds(padX, hostY, innerW, hostH);

            // Layout Sub 0
            int cardH = S(104);
            int halfW = (innerW - gap) / 2;
            _pnlPeriodic.SetBounds(0, 0, halfW, cardH);
            LayoutHealthCard(_pnlPeriodic, _lblPeriodicTitle, _pillPeriodic, _lblPeriodicDetail);
            _pnlShader.SetBounds(halfW + gap, 0, innerW - halfW - gap, cardH);
            LayoutHealthCard(_pnlShader, _lblShaderTitle, _pillShader, _lblShaderDetail);

            int tY = cardH + S(12);
            _lblHeavyTitle.SetBounds(0, tY, innerW, S(22));
            tY += S(24);
            int detailH = S(62);
            int listH = Math.Max(S(110), hostH - tY - detailH - gap);
            _pnlHeavyWrap.SetBounds(0, tY, innerW, listH);
            _pnlHeavyDetail.SetBounds(0, tY + listH + gap, innerW, detailH);
            _lblHeavyDetailTitle.SetBounds(S(14), S(9), innerW - S(28), S(20));
            _lblHeavyDetailText.SetBounds(S(14), S(31), innerW - S(28), S(24));

            // Layout Sub 1 (GC)
            int filterW = Math.Min(innerW - S(120), Math.Max(S(300), _gcFilterSeg.MeasureIdealWidth(S(22))));
            _gcFilterSeg.SetBounds(0, 0, filterW, S(30));
            _btnSaveGcPng.SetBounds(innerW - S(110), 0, S(110), S(30));

            int gcTopY = S(30) + gap;
            int availGcH = Math.Max(S(180), hostH - gcTopY);
            int maxTableBody = Math.Max(S(110), (int)(availGcH * 0.40));
            _secGcTable.ExpandedBodyHeight = maxTableBody;
            int secH = _secGcTable.DesiredHeight();
            int chartH = Math.Max(S(140), availGcH - secH - S(8));
            _chartGc.SetBounds(0, gcTopY, innerW, chartH);
            _secGcTable.SetBounds(0, gcTopY + chartH + S(8), innerW, secH);

            // Layout Sub 2 (Events)
            _chkCombatOnly.Location = new Point(2, S(3));
            _lblEventsBanner.SetBounds(_chkCombatOnly.Right + S(10), 0, Math.Max(S(80), innerW - _chkCombatOnly.Right - S(12)), S(26));
            int evY = S(30);
            _pnlEventsWrap.SetBounds(0, evY, innerW, Math.Max(S(120), hostH - evY));
        }

        private void LayoutHealthCard(RoundedCardPanel c, Label title, StatusPillLabel pill, Label detail)
        {
            pill.Location = new Point(Math.Max(S(80), c.Width - pill.Width - S(12)), S(10));
            title.SetBounds(S(14), S(12), Math.Max(S(80), pill.Left - S(20)), S(20));
            detail.SetBounds(S(14), S(36), Math.Max(S(100), c.Width - S(26)), Math.Max(S(28), c.Height - S(46)));
        }
    }
}
