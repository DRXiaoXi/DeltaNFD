using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace XiaoXiDeltaGC
{
    internal sealed class SystemAiView : Panel
    {
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, string lParam);

        private readonly float _dpi;
        private int S(int px) { return (int)Math.Round(px * _dpi); }

        private readonly SegmentedControl _subTabs;
        private readonly Panel _host;
        private readonly Panel[] _subPanels = new Panel[3];

        // Sub 0: 3-Step AI Collaborative Wizard
        private readonly Panel _aiScroll;
        private readonly Label _lblStep1, _lblStep2, _lblStep3;
        private readonly RoundedCardPanel[] _scCards = new RoundedCardPanel[6];
        private readonly Label[] _scTitles = new Label[6];
        private readonly Label[] _scSubs = new Label[6];
        private readonly StatusPillLabel[] _scBadges = new StatusPillLabel[6];
        private readonly RoundedCardPanel _step2Card;
        private readonly FlatButton _btnModeLocal, _btnModeWeb;
        private readonly StatusPillLabel _pillApi;
        private readonly RoundedCardPanel _step3Card;
        private readonly TextBox _txtExtra;
        private readonly FlatButton _btnCopyPrompt, _btnExportPrompt, _btnResetPrompt;
        private readonly CollapsibleSection _secPromptPreview;
        private readonly TextBox _txtPrompt;
        private bool _agentUseLocalApi = true;
        private AgentPromptScenario _scenario = AgentPromptScenario.General;

        // Sub 1: Hardware & Graphics (Abnormal-first filter)
        private readonly FlatButton[] _hwCatBtns = new FlatButton[6];
        private string _hwActiveCat = "全部";
        private readonly TextBox _txtHwSearch;
        private readonly CollapsibleSection _secPresets;
        private readonly RoundedCardPanel _pnlHwListWrap, _pnlHwDetail;
        private readonly DarkListView _lvHardware;
        private readonly Label _lblHwDetailTitle, _lblHwDetailText;
        private readonly FlatButton _btnHwCopyItem;
        private readonly List<Tuple<string, string, string, string, Color, bool>> _allHwRows = new List<Tuple<string, string, string, string, Color, bool>>();

        // Sub 2: Multi-session Compare (Embedded)
        private readonly RoundedCardPanel _pnlCmpBanner;
        private readonly Label _lblCmpVerdict;
        private readonly FlatButton _btnCmpCopy;
        private readonly RoundedCardPanel _pnlCmpWrap;
        private readonly DarkListView _lvCompare;

        private SessionResult _session;
        private List<SessionResult> _sessions = new List<SessionResult>();
        private bool _simpleMode = true;
        private readonly Func<bool> _isApiRunning;
        private readonly Func<string> _getApiBaseUrl;
        private readonly Action<string> _setStatus;

        public int ActiveSubIndex { get { return _subTabs.SelectedIndex; } }

        public SystemAiView(
            float dpiScale,
            Func<bool> isApiRunning,
            Func<string> getApiBaseUrl,
            Action<string> setStatus)
        {
            _dpi = Math.Max(1.0f, dpiScale);
            _isApiRunning = isApiRunning;
            _getApiBaseUrl = getApiBaseUrl;
            _setStatus = setStatus;
            BackColor = Theme.BgDark;

            _subTabs = new SegmentedControl();
            _subTabs.SetItems("AI 联合排障", "硬件与画质体检", "多局对比");
            _subTabs.SelectedIndexChanged += (s, e) => ShowSub(_subTabs.SelectedIndex);
            Controls.Add(_subTabs);

            _host = new Panel { BackColor = Theme.BgDark };
            Controls.Add(_host);

            for (int i = 0; i < 3; i++)
            {
                _subPanels[i] = new Panel { Dock = DockStyle.Fill, BackColor = Theme.BgDark, Visible = (i == 0) };
                _host.Controls.Add(_subPanels[i]);
            }

            // ===== Sub 0: 3-Step AI Wizard =====
            _aiScroll = new Panel { Dock = DockStyle.Fill, BackColor = Theme.BgDark, AutoScroll = true };
            UxThemeHelper.ApplyDarkScrollbars(_aiScroll);

            _lblStep1 = new Label { Text = "第一步：选出最符合你的情况（已自动标出「最匹配」）", ForeColor = Theme.TextPrimary, Font = new Font("Microsoft YaHei UI", 9.3f, FontStyle.Bold) };
            _aiScroll.Controls.Add(_lblStep1);

            var allSc = AgentPromptBuilder.AllScenarios;
            for (int i = 0; i < 6; i++)
            {
                var info = allSc[i];
                var card = new RoundedCardPanel { Cursor = Cursors.Hand, CornerRadius = 9 };
                var title = new Label { Text = info.Title, ForeColor = Theme.TextPrimary, Font = new Font("Microsoft YaHei UI", 8.8f, FontStyle.Bold), AutoEllipsis = true, Cursor = Cursors.Hand };
                var sub = new Label { Text = info.Subtitle, ForeColor = Theme.TextSecondary, Font = new Font("Microsoft YaHei UI", 7.9f), UseMnemonic = false, Cursor = Cursors.Hand };
                var badge = new StatusPillLabel { Cursor = Cursors.Hand };
                badge.SetStatus(info.Tag, Theme.TextSecondary);

                EventHandler pick = (s, e) =>
                {
                    _scenario = info.Scenario;
                    if (_scenario == AgentPromptScenario.WebChat) _agentUseLocalApi = false;
                    RefreshAiWizard(false);
                };
                card.Click += pick;
                title.Click += pick;
                sub.Click += pick;
                badge.Click += pick;

                card.Controls.AddRange(new Control[] { title, badge, sub });
                _scCards[i] = card;
                _scTitles[i] = title;
                _scSubs[i] = sub;
                _scBadges[i] = badge;
                _aiScroll.Controls.Add(card);
            }

            _lblStep2 = new Label { Text = "第二步：选择你要发给哪种 AI", ForeColor = Theme.TextPrimary, Font = new Font("Microsoft YaHei UI", 9.3f, FontStyle.Bold) };
            _aiScroll.Controls.Add(_lblStep2);

            _step2Card = new RoundedCardPanel { CornerRadius = 10 };
            _btnModeLocal = new FlatButton { Text = "发给本机 AI Agent（直连软件）", Font = new Font("Microsoft YaHei UI", 8.6f, FontStyle.Bold), CornerRadius = 7 };
            _btnModeLocal.Click += (s, e) => { _agentUseLocalApi = true; RefreshAiWizard(false); };
            _btnModeWeb = new FlatButton { Text = "发给网页版 AI（免 API 完整包）", Font = new Font("Microsoft YaHei UI", 8.6f, FontStyle.Bold), CornerRadius = 7 };
            _btnModeWeb.Click += (s, e) => { _agentUseLocalApi = false; RefreshAiWizard(false); };
            _pillApi = new StatusPillLabel();
            _step2Card.Controls.AddRange(new Control[] { _btnModeLocal, _btnModeWeb, _pillApi });
            _aiScroll.Controls.Add(_step2Card);

            _lblStep3 = new Label { Text = "第三步：补充你的体感（可选），一键复制发给 AI", ForeColor = Theme.TextPrimary, Font = new Font("Microsoft YaHei UI", 9.3f, FontStyle.Bold) };
            _aiScroll.Controls.Add(_lblStep3);

            _step3Card = new RoundedCardPanel { CornerRadius = 10, LeftAccentColor = Theme.AccentPurple };
            _txtExtra = new TextBox
            {
                BackColor = Theme.CardBgAlt,
                ForeColor = Theme.TextPrimary,
                BorderStyle = BorderStyle.FixedSingle,
                Font = new Font("Microsoft YaHei UI", 8.8f)
            };
            _txtExtra.TextChanged += (s, e) => RegeneratePrompt();
            SetCueBanner(_txtExtra, "例如：刚进游戏前几分钟、或舔包翻背包时卡一下，平时还好...");

            _btnCopyPrompt = new FlatButton
            {
                Text = "一键复制，直接粘贴给 AI",
                NormalColor = Theme.AccentGreen,
                HoverColor = Theme.AccentGreenHover,
                BorderColor = Color.Transparent,
                HoverBorderColor = Color.Transparent,
                ForeColor = Color.FromArgb(10, 18, 14),
                Font = new Font("Microsoft YaHei UI", 8.9f, FontStyle.Bold),
                CornerRadius = 7
            };
            _btnCopyPrompt.Click += (s, e) =>
            {
                if (!string.IsNullOrEmpty(_txtPrompt.Text))
                {
                    Clipboard.SetText(_txtPrompt.Text);
                    if (_setStatus != null) _setStatus("已复制 AI 协同排障内容到剪贴板，直接粘贴发送即可！");
                    _btnCopyPrompt.Text = "已复制 ✓";
                    Task.Delay(1500).ContinueWith(_ => { if (!IsDisposed) BeginInvoke((Action)(() => _btnCopyPrompt.Text = "一键复制，直接粘贴给 AI")); });
                }
            };
            _btnExportPrompt = new FlatButton { Text = "导出 .md", Font = new Font("Microsoft YaHei UI", 8.4f) };
            _btnExportPrompt.Click += (s, e) =>
            {
                using (var dlg = new SaveFileDialog
                {
                    Filter = "Markdown 文件 (*.md)|*.md|文本文件 (*.txt)|*.txt",
                    FileName = string.Format("DeltaForce_AI排障_{0}.md", AgentPromptBuilder.GetInfo(_scenario).Key)
                })
                {
                    if (dlg.ShowDialog(this) == DialogResult.OK)
                    {
                        File.WriteAllText(dlg.FileName, _txtPrompt.Text ?? "", new UTF8Encoding(false));
                        if (_setStatus != null) _setStatus("已导出 AI 排障包: " + dlg.FileName);
                    }
                }
            };
            _btnResetPrompt = new FlatButton { Text = "重新生成", Font = new Font("Microsoft YaHei UI", 8.4f) };
            _btnResetPrompt.Click += (s, e) => RefreshAiWizard(false);
            _step3Card.Controls.AddRange(new Control[] { _txtExtra, _btnCopyPrompt, _btnExportPrompt, _btnResetPrompt });
            _aiScroll.Controls.Add(_step3Card);

            _secPromptPreview = new CollapsibleSection("预览 / 编辑将发送给 AI 的完整内容", false, _dpi);
            _secPromptPreview.ExpandedBodyHeight = S(260);
            _txtPrompt = new TextBox
            {
                Dock = DockStyle.Fill,
                Multiline = true,
                BorderStyle = BorderStyle.FixedSingle,
                BackColor = Theme.BgNavRail,
                ForeColor = Theme.TextPrimary,
                ScrollBars = ScrollBars.Vertical,
                WordWrap = true,
                Font = new Font("Consolas", 8.7f)
            };
            UxThemeHelper.ApplyDarkScrollbars(_txtPrompt);
            _secPromptPreview.Body.Controls.Add(_txtPrompt);
            _secPromptPreview.ExpandedChanged += (s, e) => LayoutAll();
            _aiScroll.Controls.Add(_secPromptPreview);

            _subPanels[0].Controls.Add(_aiScroll);

            // ===== Sub 1: Hardware & Graphics =====
            string[] cats = { "异常项", "全部", "核心硬件", "线程与GC", "显存与着色器", "视频设置" };
            for (int i = 0; i < cats.Length; i++)
            {
                string cName = cats[i];
                var btn = new FlatButton { Text = cName, CornerRadius = 12, Font = new Font("Microsoft YaHei UI", 8.3f) };
                btn.Click += (s, e) => SelectHwCat(cName);
                _hwCatBtns[i] = btn;
                _subPanels[1].Controls.Add(btn);
            }
            _txtHwSearch = new TextBox
            {
                BackColor = Theme.CardBg,
                ForeColor = Theme.TextPrimary,
                BorderStyle = BorderStyle.FixedSingle,
                Font = new Font("Microsoft YaHei UI", 8.6f)
            };
            _txtHwSearch.TextChanged += (s, e) => ApplyHwFilter();
            SetCueBanner(_txtHwSearch, "搜索配置项、画质或状态...");
            _subPanels[1].Controls.Add(_txtHwSearch);

            _secPresets = new CollapsibleSection("四套零冲突画质方案（抄作业参考）", true, _dpi);
            _secPresets.SetHeader("四套零冲突画质方案（抄作业参考）", "推荐: 流送高 · 纹理高 · 过滤极致 · 视距低", Theme.AccentGreen);
            _secPresets.ExpandedBodyHeight = S(194);
            var presetMatrix = new GraphicsPresetMatrixControl(_dpi) { Dock = DockStyle.Fill };
            _secPresets.Body.Controls.Add(presetMatrix);
            _secPresets.ExpandedChanged += (s, e) => LayoutAll();
            _subPanels[1].Controls.Add(_secPresets);

            _pnlHwListWrap = new RoundedCardPanel { Padding = new Padding(2), CornerRadius = 9 };
            _lvHardware = new DarkListView { Font = new Font("Microsoft YaHei UI", 8.6f), Dock = DockStyle.Fill };
            _lvHardware.SetDpiRowHeight(_dpi);
            _lvHardware.Columns.Add("类别", S(116));
            _lvHardware.Columns.Add("体检项目", S(220));
            _lvHardware.Columns.Add("实测值", S(340));
            _lvHardware.Columns.Add("说明 / 状态", S(400));
            _lvHardware.SelectedIndexChanged += (s, e) => UpdateHwDetail();
            _pnlHwListWrap.Controls.Add(_lvHardware);
            _subPanels[1].Controls.Add(_pnlHwListWrap);

            _pnlHwDetail = new RoundedCardPanel { LeftAccentColor = Theme.AccentCyan, CornerRadius = 9 };
            _lblHwDetailTitle = new Label { Text = "选中任意体检项查看完整说明", ForeColor = Theme.AccentCyan, Font = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Bold), AutoEllipsis = true };
            _lblHwDetailText = new Label { Text = "提示：点击「异常项」可一眼筛选所有需要注意的参数；右键单元格/整行可复制。", ForeColor = Theme.TextSecondary, Font = new Font("Microsoft YaHei UI", 8.2f), UseMnemonic = false };
            _btnHwCopyItem = new FlatButton { Text = "复制选中项", Font = new Font("Microsoft YaHei UI", 8.2f) };
            _btnHwCopyItem.Click += (s, e) =>
            {
                if (_lvHardware.SelectedItems.Count > 0)
                {
                    var it = _lvHardware.SelectedItems[0];
                    string txt = string.Format("[{0}] {1}: {2} ({3})", it.SubItems[0].Text, it.SubItems[1].Text, it.SubItems[2].Text, it.SubItems[3].Text);
                    try { Clipboard.SetText(txt); if (_setStatus != null) _setStatus("已复制体检项详情"); } catch { }
                }
            };
            _pnlHwDetail.Controls.AddRange(new Control[] { _lblHwDetailTitle, _lblHwDetailText, _btnHwCopyItem });
            _subPanels[1].Controls.Add(_pnlHwDetail);

            // ===== Sub 2: Multi-session Compare =====
            _pnlCmpBanner = new RoundedCardPanel { LeftAccentColor = Theme.AccentCyan, CornerRadius = 10 };
            _lblCmpVerdict = new Label
            {
                Text = "拖入包含多份日志的压缩包或文件夹，即可自动横向对比哪一把设置更顺畅。",
                ForeColor = Theme.TextPrimary,
                Font = new Font("Microsoft YaHei UI", 9.0f, FontStyle.Bold),
                TextAlign = ContentAlignment.MiddleLeft,
                AutoEllipsis = true,
                UseMnemonic = false
            };
            _btnCmpCopy = new FlatButton
            {
                Text = "复制对比表 (MD)",
                NormalColor = Theme.SoftCyanBg,
                HoverColor = Color.FromArgb(24, 58, 82),
                BorderColor = Color.FromArgb(120, Theme.AccentCyan.R, Theme.AccentCyan.G, Theme.AccentCyan.B),
                ForeColor = Theme.AccentCyan,
                Font = new Font("Microsoft YaHei UI", 8.3f, FontStyle.Bold)
            };
            _btnCmpCopy.Click += (s, e) =>
            {
                if (_sessions.Count > 0)
                {
                    Clipboard.SetText(ReportExporter.BuildComparisonMarkdown(_sessions));
                    if (_setStatus != null) _setStatus("已复制多会话对比 Markdown 表");
                }
            };
            _pnlCmpBanner.Controls.AddRange(new Control[] { _lblCmpVerdict, _btnCmpCopy });
            _subPanels[2].Controls.Add(_pnlCmpBanner);

            _pnlCmpWrap = new RoundedCardPanel { Padding = new Padding(2), CornerRadius = 9 };
            _lvCompare = new DarkListView { Dock = DockStyle.Fill, Font = new Font("Microsoft YaHei UI", 8.5f) };
            _lvCompare.SetDpiRowHeight(_dpi);
            _lvCompare.Columns.Add("日志会话", S(130));
            _lvCompare.Columns.Add("CPU", S(104));
            _lvCompare.Columns.Add("CL", S(40));
            _lvCompare.Columns.Add("NT", S(40));
            _lvCompare.Columns.Add("日志", S(46));
            _lvCompare.Columns.Add("口径(N)", S(72));
            _lvCompare.Columns.Add("P50", S(52));
            _lvCompare.Columns.Add("P90", S(52));
            _lvCompare.Columns.Add("Max", S(52));
            _lvCompare.Columns.Add("FPS(均/低)", S(74));
            _lvCompare.Columns.Add("Jank", S(48));
            _lvCompare.Columns.Add("周期", S(62));
            _lvCompare.Columns.Add("着色器", S(74));
            _lvCompare.Columns.Add("贴图池", S(58));
            _pnlCmpWrap.Controls.Add(_lvCompare);
            _subPanels[2].Controls.Add(_pnlCmpWrap);

            SelectHwCat("全部");
            Resize += (s, e) => LayoutAll();
        }

        public void ShowSub(int idx)
        {
            if (idx < 0 || idx >= 3) return;
            if (_subTabs.SelectedIndex != idx) _subTabs.SelectedIndex = idx;
            for (int i = 0; i < 3; i++) _subPanels[i].Visible = (i == idx);
            if (idx == 0) RefreshAiWizard(false);
            LayoutAll();
        }

        public void FocusHardwareIssues()
        {
            ShowSub(1);
            if (_session != null && (_session.Meta.HasTextureStreamingPoolMismatch || _session.Meta.HasLowTexture80MbTrap || _session.Meta.HasLowStreamingReverseOpt))
                _secPresets.SetExpanded(true);
            int issueCount = _allHwRows.Count(r => r.Item6);
            SelectHwCat(issueCount > 0 ? "异常项" : "全部");
            LayoutAll();
        }

        public void OpenAiRecommended()
        {
            _scenario = AgentPromptBuilder.RecommendScenario(_session);
            if (_scenario != AgentPromptScenario.WebChat)
                _agentUseLocalApi = _isApiRunning != null && _isApiRunning();
            ShowSub(0);
            RefreshAiWizard(false);
        }

        public void RefreshApiStatusBadge()
        {
            bool apiUp = _isApiRunning != null && _isApiRunning();
            _pillApi.SetStatus(apiUp ? "本机 API 在线" : "本机 API 已关闭", apiUp ? Theme.AccentGreen : Theme.WarnAmber);
            RegeneratePrompt();
            LayoutAll();
        }

        public void UpdateView(SessionResult session, List<SessionResult> allSessions, bool simpleMode, bool autoRecommendAi)
        {
            _session = session;
            _sessions = allSessions ?? new List<SessionResult>();
            bool modeChanged = (_simpleMode != simpleMode);
            _simpleMode = simpleMode;
            if (modeChanged) _secPromptPreview.SetExpanded(!simpleMode);

            RefreshAiWizard(autoRecommendAi);
            PopulateHardwareRows();
            RefreshCompareTable();
            LayoutAll();
        }

        private void RefreshAiWizard(bool autoRecommend)
        {
            var rec = AgentPromptBuilder.RecommendScenario(_session);
            if (autoRecommend)
            {
                _scenario = rec;
                if (_scenario != AgentPromptScenario.WebChat)
                    _agentUseLocalApi = _isApiRunning != null && _isApiRunning();
            }

            bool apiUp = _isApiRunning != null && _isApiRunning();
            _pillApi.SetStatus(apiUp ? "本机 API 在线" : "本机 API 未开", apiUp ? Theme.AccentGreen : Theme.WarnAmber);

            StyleToggleBtn(_btnModeLocal, _agentUseLocalApi, Theme.AccentCyan, Theme.SoftCyanBg);
            StyleToggleBtn(_btnModeWeb, !_agentUseLocalApi, Theme.AccentPurple, Theme.SoftPurpleBg);

            var allSc = AgentPromptBuilder.AllScenarios;
            for (int i = 0; i < 6; i++)
            {
                bool sel = (allSc[i].Scenario == _scenario);
                bool isRec = (_session != null && allSc[i].Scenario == rec);
                var card = _scCards[i];
                card.FillColor = sel ? Color.FromArgb(26, 36, 56) : Theme.CardBg;
                card.BorderColor = sel ? Theme.AccentPurple : Theme.CardBorder;
                card.LeftAccentColor = sel ? Theme.AccentPurple : (isRec ? Theme.AccentGreen : Color.Transparent);
                _scTitles[i].ForeColor = sel ? Color.White : Theme.TextPrimary;
                _scBadges[i].SetStatus(isRec ? "最匹配" : allSc[i].Tag, isRec ? Theme.AccentGreen : (sel ? Theme.AccentPurple : Theme.TextSecondary));
                card.Invalidate();
            }

            RegeneratePrompt();
            LayoutAll();
        }

        private static void StyleToggleBtn(FlatButton btn, bool active, Color accent, Color softBg)
        {
            btn.IsSelected = active;
            btn.NormalColor = active ? softBg : Theme.BtnNeutral;
            btn.BorderColor = active ? accent : Theme.CardBorder;
            btn.HoverBorderColor = accent;
            btn.ForeColor = active ? accent : Theme.TextSecondary;
            btn.Invalidate();
        }

        private void RegeneratePrompt()
        {
            bool apiUp = _isApiRunning != null && _isApiRunning();
            string baseUrl = apiUp && _getApiBaseUrl != null ? _getApiBaseUrl() : ("http://127.0.0.1:" + AgentApiServer.DefaultPort);
            string extra = _txtExtra != null ? _txtExtra.Text : "";
            _txtPrompt.Text = AgentPromptBuilder.BuildPrompt(_session, _scenario, _agentUseLocalApi && apiUp, baseUrl, extra);
        }

        private void PopulateHardwareRows()
        {
            _allHwRows.Clear();
            if (_session == null) { ApplyHwFilter(); return; }
            var s = _session;
            var m = s.Meta;
            Action<string, string, string, string, Color, bool> add = (cat, key, val, note, col, isIssue) =>
            {
                _allHwRows.Add(Tuple.Create(cat, key, string.IsNullOrEmpty(val) ? "-" : val, note ?? "", col, isIssue));
            };

            add("硬件基础", "CPU 型号", m.CpuBrand,
                "主机名: " + (m.Computer ?? "-")
                + (DiagnosticsEngine.IsLikelyIntelHybridCpu(m.CpuBrand) ? "（Intel 大小核）" : (DiagnosticsEngine.IsLikelyAmdDualCcd(m.CpuBrand) ? "（AMD 双 CCD）" : "")),
                Theme.TextPrimary, false);
            if (!string.IsNullOrEmpty(m.OsVersion))
                add("硬件基础", "Windows 版本", "Windows " + m.OsVersion, "Streamline 识别 OS Build", Theme.TextPrimary, false);
            add("硬件基础", "物理内存", m.PhysicalMemory, "OnTrimMemory 触发 " + m.TrimMemoryCount + " 次", Theme.TextPrimary, false);
            add("硬件基础", "真实显卡 (OS)", m.RealGpu, m.DedicatedVramMb.HasValue ? ("专用显存: " + m.DedicatedVramMb.Value + " MB") : "", Theme.TextPrimary, false);
            add("硬件基础", "D3D12 识别显卡", m.D3D12Adapter, m.IsGpuSpoofed ? "与真实显卡不一致（D3D12 RHI 识别名）" : "与真实显卡一致", Theme.TextPrimary, false);
            if (!string.IsNullOrEmpty(m.GpuDriverVersion))
            {
                bool isNv621 = m.GpuDriverVersion.IndexOf("621.", StringComparison.OrdinalIgnoreCase) >= 0;
                add("硬件基础", "显卡驱动版本", m.GpuDriverVersion,
                    isNv621 ? "621.x 分支：若遇闪屏优先排查驱动层 DLSS 覆盖或三处着色器缓存，并非必现故障" : "D3D12 RHI 报告版本",
                    isNv621 ? Theme.AccentCyan : Theme.TextPrimary, false);
            }

            bool badFlag = m.InvalidFullWidthFlags.Count > 0;
            string clVal = m.CoreLimit.HasValue ? ("-corelimit=" + m.CoreLimit.Value) : (badFlag ? ("无效全角参数: " + string.Join(", ", m.InvalidFullWidthFlags)) : "未设置");
            string clNote = badFlag ? "误用中文全角“＝”（U+FF1D），UE4 已忽略！请改用英文半角“=”" : (m.PhysicalCoreLimit.HasValue ? ("-physicalcorelimit=" + m.PhysicalCoreLimit.Value) : "");
            add("线程与GC", "启动项 -corelimit", clVal, clNote, badFlag ? Theme.DangerRed : Theme.AccentCyan, badFlag);
            add("线程与GC", "Cores / TaskGraph", string.Format("Cores={0} | TaskGraph={1}", m.ReportedCores, m.TaskGraphTotalThreads), "5 个命名主线程 + 3 组工作线程", Theme.TextPrimary, false);

            bool ntHealthy = m.EffectiveGcThreads.HasValue && (
                (m.EffectiveGcThreads.Value >= 10 && m.EffectiveGcThreads.Value <= 18)
                || (m.ReportedCores.HasValue && m.ReportedCores.Value <= 6 && m.EffectiveGcThreads.Value >= 6 && m.EffectiveGcThreads.Value <= 9));
            bool ntIssue = m.EffectiveGcThreads.HasValue && !ntHealthy;
            add("线程与GC", "GC 并发线程 (NT)", m.EffectiveGcThreads.HasValue ? m.EffectiveGcThreads.Value.ToString() : "未知",
                !m.EffectiveGcThreads.HasValue ? "未捕获" : (ntHealthy ? "处于合理区间" : "偏离最佳区间（多核建议 12–16）"),
                ntHealthy ? Theme.AccentGreen : Theme.WarnAmber, ntIssue);
            add("线程与GC", "引擎 GC 特性开关", string.Format("ParallelGC={0} | WorkSteal={1} | DedicatedPool={2}", m.AllowParallelGc, m.UseWorkSteal, m.UseDedicatedThreadPool),
                "天美工作室群旗下琳琅天上工作室（Team Jade）定制并行任务窃取 GC", Theme.TextPrimary, false);
            add("线程与GC", "硬锁核冲突 (0057)", m.AffinityError0057Count + " 次",
                m.AffinityError0057Count > 0 ? "危险：请勿用硬亲和性锁核，请改用软 CPU 集合！" : "正常无冲突",
                m.AffinityError0057Count > 0 ? Theme.DangerRed : Theme.AccentGreen, m.AffinityError0057Count > 0);

            if (m.CheckVideoMemoryResult.HasValue)
            {
                bool vw = m.CheckVideoMemoryResult.Value == 3;
                add("显存与流送", "启动显存自检", vw ? ("Result: 3 (" + (m.CheckVideoMemoryError ?? "Memory Warning") + ")") : "Result: 1 (正常)",
                    vw ? "启动时可用显存紧张，建议关闭浏览器硬解/录屏等吃显存后台" : "检查通过", vw ? Theme.WarnAmber : Theme.AccentGreen, vw);
            }
            if (m.PeakGameVramCommittedMb.HasValue || m.PeakSystemVramCommittedMb.HasValue)
            {
                bool nearFull = m.DedicatedVramMb.HasValue && m.PeakSystemVramCommittedMb.HasValue && m.PeakSystemVramCommittedMb.Value >= m.DedicatedVramMb.Value * 0.90;
                add("显存与流送", "实测专用显存峰值", string.Format("游戏 {0:F0} MB | 整机 {1:F0} MB / {2} MB", m.PeakGameVramCommittedMb ?? 0, m.PeakSystemVramCommittedMb ?? 0, m.DedicatedVramMb ?? 0),
                    nearFull ? "物理显存超 90%，存在溢出掉帧风险" : "物理显存余量充足", nearFull ? Theme.DangerRed : Theme.AccentGreen, nearFull);
            }
            if (m.EffectiveStreamingPoolMb.HasValue)
            {
                bool poolIssue = m.HasTextureStreamingPoolMismatch || m.HasLowTexture80MbTrap;
                string meshStr = m.EffectiveMeshStreamingPoolMb.HasValue
                    ? (m.EffectiveMeshStreamingPoolMb.Value < 0 ? " | 网格池:不限" : string.Format(" | 网格池:{0}MB", m.EffectiveMeshStreamingPoolMb.Value))
                    : "";
                string pNote = m.HasTextureStreamingPoolMismatch
                    ? "错配：极致/极限单张贴图体积达 4 倍且撞 900MB 封顶！建议改为「高」(680MB，与流送「高」1:1 配平)"
                    : (m.HasLowTexture80MbTrap
                        ? "反向陷阱/倒挂：「纹理=低」砍至 80–180MB 并锁网格池！建议改为「高」(680MB 1:1 配平)"
                        : "与流送池容量匹配（主力推荐纹理=高 680MB 1:1 配平）");
                add("显存与流送", "纹理流送池 (PoolSize)",
                    m.EffectiveStreamingPoolMb.Value + " MB" + (!string.IsNullOrEmpty(m.EffectiveTextureQualityLabel) ? (" | 纹理: " + m.EffectiveTextureQualityLabel) : "") + meshStr,
                    pNote, m.HasTextureStreamingPoolMismatch ? Theme.DangerRed : (m.HasLowTexture80MbTrap ? Theme.WarnAmber : Theme.AccentGreen), poolIssue);
            }
            if (m.EffectiveMaxAnisotropy.HasValue)
            {
                int af = m.EffectiveMaxAnisotropy.Value;
                add("显存与流送", "纹理过滤 (Anisotropy)", af + "x",
                    af < 16 ? "推荐开「极致 (16x)」：几乎零帧数损耗、零流送负担、零 GC 开销，清晰度提升明显" : "已达推荐「极致 (16x)」，零负担高清晰度",
                    af < 16 ? Theme.AccentCyan : Theme.AccentGreen, false);
            }
            if (m.StreamingLevelIndex.HasValue || m.PerfGearStreamingLevel.HasValue || m.DecalParallelBuildVisible.HasValue)
            {
                string decal = m.DecalParallelBuildVisible.HasValue ? (m.DecalParallelBuildVisible.Value == 0 ? "贴花多线程:关!" : "贴花多线程:开") : "";
                string bud = m.StreamingMinTotalBudgetMb.HasValue ? ("保底:" + m.StreamingMinTotalBudgetMb.Value + "MB") : "";
                add("显存与流送", "纹理流送调度", string.Join(" | ", new string[] { decal, bud }.Where(x => !string.IsNullOrEmpty(x))),
                    m.HasLowStreamingReverseOpt ? "反向优化：设「低」会关闭贴花多线程！推荐「高」(多线程+0.5ms+680MB 1:1配平+30张卸载)" : "配置健康（推荐主力档：高 / 680MB）",
                    m.HasLowStreamingReverseOpt ? Theme.WarnAmber : Theme.AccentGreen, m.HasLowStreamingReverseOpt);
            }
            if (s.ShaderStutter != null)
            {
                var sh = s.ShaderStutter;
                bool shBad = sh.IsCacheIncomplete || sh.Verdict == ShaderPrewarmVerdict.RecommendRePrewarm;
                if (sh.OverallProgressPct.HasValue || sh.MapLoadPsoPrecompileSec.HasValue || !string.IsNullOrEmpty(sh.NvDriverCacheState))
                {
                    add("着色器 (PSO)", "着色器预热总进度",
                        (sh.OverallProgressPct.HasValue ? (sh.OverallProgressPct.Value + "%") : "未知")
                        + (!string.IsNullOrEmpty(sh.NvDriverCacheState) ? (" | NV缓存:" + sh.NvDriverCacheState) : ""),
                        sh.IsCacheIncomplete ? "缓存残缺或已失效，建议重新编译至 100%" : "预热状态正常（N卡缓存保持默认）",
                        sh.IsCacheIncomplete ? (sh.Severity == HealthLevel.Severe ? Theme.DangerRed : Theme.WarnAmber) : Theme.AccentGreen, sh.IsCacheIncomplete);
                }
                add("着色器 (PSO)", "重预热判定", sh.BadgeText, sh.VerdictReason + " " + sh.ActionSuggestion,
                    shBad ? (sh.Severity == HealthLevel.Severe ? Theme.DangerRed : Theme.WarnAmber) : (sh.IsAllLogAvailable ? Theme.AccentGreen : Theme.TextSecondary), shBad);
            }

            add("日志与超分", "日志模式与编码", string.Format("{0} | {1}", m.AllLogEnabled ? "-alllog 完整日志" : "标准日志", m.IsXorEncoded ? "XOR-0x5C" : "明文"),
                m.AllLogEnabled
                    ? "日常游玩建议移除 -alllog（可免除额外 GC 写盘开销与大体积日志写入）"
                    : "日常推荐关闭；深度排障可临时加 -alllog -LOCALLOGTIMES 打 1 局再删",
                m.AllLogEnabled ? Theme.WarnAmber : Theme.AccentGreen, m.AllLogEnabled);
            if (!string.IsNullOrEmpty(m.DlssVersion) || !string.IsNullOrEmpty(m.DlssPreset))
                add("日志与超分", "DLSS 版本与预设", string.Format("v{0} | Preset {1}", m.DlssVersion ?? "?", m.DlssPreset ?? "默认"), "不含 Reflex 状态", Theme.AccentCyan, false);

            bool audioBad = m.AudioDisconnectCount >= 4 || m.AkAudioRemovalCount >= 4;
            add("外设与稳定", "音频/USB 外设断连", string.Format("断开:{0} | 重连:{1} | Wwise移除:{2}", m.AudioDisconnectCount, m.AudioReconnectCount, m.AkAudioRemovalCount),
                audioBad ? "高危：频繁断连会造成规律性大卡顿" : "正常", audioBad ? Theme.DangerRed : Theme.AccentGreen, audioBad);

            if (s.AcePbcStorm != null && s.AcePbcStorm.Detected)
                add("周期性卡顿", "后台突发卡顿簇", s.AcePbcStorm.BadgeText, s.AcePbcStorm.Summary, Theme.WarnAmber, true);
            if (s.PeriodicStutter != null)
                add("周期性卡顿", "非 GC 周期体检", s.PeriodicStutter.BadgeText,
                    string.Format("PureWait {0} 次 ({1:F1}/分) | 外部阻塞Jank {2} 次", s.PeriodicStutter.PureWaitCount, s.PeriodicStutter.PureWaitPerMin, s.PeriodicStutter.ExternalWaitJankCount),
                    s.PeriodicStutter.HasNonGcPeriodicStutter ? (s.PeriodicStutter.Severity == HealthLevel.Severe ? Theme.DangerRed : Theme.WarnAmber) : Theme.AccentGreen,
                    s.PeriodicStutter.HasNonGcPeriodicStutter);

            foreach (var kv in m.VideoSettings.OrderBy(k => k.Key))
            {
                int? vLvl = m.GetPerfGearGroupLevel("ViewDistanceLevel");
                bool hit = (kv.Key.Equals("TextureQuality", StringComparison.OrdinalIgnoreCase) && (m.HasTextureStreamingPoolMismatch || m.HasLowTexture80MbTrap))
                    || (kv.Key.Equals("StreamingQuality", StringComparison.OrdinalIgnoreCase) && m.HasLowStreamingReverseOpt)
                    || (kv.Key.Equals("ViewDistanceLevel", StringComparison.OrdinalIgnoreCase) && vLvl.HasValue && vLvl.Value >= 3);
                string note = "玩家设置档位";
                if (kv.Key.Equals("TextureQuality", StringComparison.OrdinalIgnoreCase) && hit) note = "推荐改为「高」（680MB 1:1 配平）";
                else if (kv.Key.Equals("StreamingQuality", StringComparison.OrdinalIgnoreCase) && hit) note = "推荐改为「高」（开贴花多线程+680MB）";
                else if (kv.Key.Equals("ViewDistanceLevel", StringComparison.OrdinalIgnoreCase) && hit) note = "刚枪推荐「低」，大战场/远狙推荐「高」（勿开极致）";
                add("视频设置", kv.Key, kv.Value, note, hit ? Theme.WarnAmber : Theme.TextPrimary, hit);
            }
            foreach (var kv in m.PerfGearSettings.OrderBy(k => k.Key))
                add("PerfGear", kv.Key, kv.Value, "引擎生效 CVar", Theme.TextPrimary, false);

            int issueCnt = _allHwRows.Count(r => r.Item6);
            _hwCatBtns[0].Text = issueCnt > 0 ? string.Format("异常项 ({0})", issueCnt) : "异常项";
            ApplyHwFilter();
        }

        private void SelectHwCat(string cat)
        {
            _hwActiveCat = cat.StartsWith("异常项") ? "异常项" : cat;
            for (int i = 0; i < _hwCatBtns.Length; i++)
            {
                bool isIssueBtn = (i == 0);
                bool active = isIssueBtn ? (_hwActiveCat == "异常项") : string.Equals(_hwCatBtns[i].Text, _hwActiveCat, StringComparison.Ordinal);
                Color ac = isIssueBtn ? Theme.WarnAmber : Theme.AccentCyan;
                Color bg = isIssueBtn ? Theme.SoftAmberBg : Theme.SoftCyanBg;
                StyleToggleBtn(_hwCatBtns[i], active, ac, bg);
                _hwCatBtns[i].Font = new Font("Microsoft YaHei UI", 8.2f, active ? FontStyle.Bold : FontStyle.Regular);
            }
            ApplyHwFilter();
        }

        private bool MatchesHwCat(string rowCat, bool isIssue)
        {
            if (_hwActiveCat == "全部") return true;
            if (_hwActiveCat == "异常项") return isIssue;
            if (_hwActiveCat == "核心硬件") return rowCat == "硬件基础" || rowCat == "外设与稳定" || rowCat == "周期性卡顿";
            if (_hwActiveCat == "线程与GC") return rowCat == "线程与GC";
            if (_hwActiveCat == "显存与着色器") return rowCat == "显存与流送" || rowCat == "着色器 (PSO)" || rowCat == "日志与超分";
            if (_hwActiveCat == "视频设置") return rowCat == "视频设置" || rowCat == "PerfGear";
            return true;
        }

        private void ApplyHwFilter()
        {
            string kw = (_txtHwSearch.Text ?? "").Trim();
            _lvHardware.BeginUpdate();
            _lvHardware.Items.Clear();
            foreach (var r in _allHwRows)
            {
                if (!MatchesHwCat(r.Item1, r.Item6)) continue;
                if (!string.IsNullOrEmpty(kw))
                {
                    bool hit = r.Item1.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0
                        || r.Item2.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0
                        || r.Item3.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0
                        || r.Item4.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0;
                    if (!hit) continue;
                }
                var it = new ListViewItem(r.Item1) { UseItemStyleForSubItems = false };
                it.SubItems[0].ForeColor = r.Item6 ? Theme.WarnAmber : Theme.TextSecondary;
                it.SubItems.Add(r.Item2);
                var vs = it.SubItems.Add(r.Item3);
                vs.ForeColor = r.Item5;
                it.SubItems.Add(r.Item4);
                _lvHardware.Items.Add(it);
            }
            _lvHardware.EndUpdate();
            UpdateHwDetail();
        }

        private void UpdateHwDetail()
        {
            if (_lvHardware.SelectedItems.Count > 0)
            {
                var it = _lvHardware.SelectedItems[0];
                _lblHwDetailTitle.Text = string.Format("[{0}] {1}  —  {2}", it.SubItems[0].Text, it.SubItems[1].Text, it.SubItems[2].Text);
                _lblHwDetailTitle.ForeColor = it.SubItems[2].ForeColor;
                _lblHwDetailText.Text = string.IsNullOrEmpty(it.SubItems[3].Text) ? "（无附加说明）" : it.SubItems[3].Text;
                _pnlHwDetail.LeftAccentColor = it.SubItems[2].ForeColor == Theme.TextPrimary ? Theme.AccentCyan : it.SubItems[2].ForeColor;
            }
            else
            {
                _lblHwDetailTitle.Text = string.Format("硬件与画质体检（显示 {0} / {1} 项）— 点击任意行查看完整说明", _lvHardware.Items.Count, _allHwRows.Count);
                _lblHwDetailTitle.ForeColor = Theme.AccentCyan;
                _lblHwDetailText.Text = "提示：点击「异常项」快速过滤需改动项目；支持关键字搜索与点击列头排序。";
                _pnlHwDetail.LeftAccentColor = Theme.AccentCyan;
            }
        }

        private void RefreshCompareTable()
        {
            _lblCmpVerdict.Text = UiSummaryBuilder.BuildCompareConclusion(_sessions);
            _btnCmpCopy.Enabled = _sessions.Count > 0;
            _lvCompare.BeginUpdate();
            _lvCompare.Items.Clear();
            foreach (var s in _sessions)
            {
                var st = s.PrimaryInMatchStats;
                var item = new ListViewItem(_simpleMode ? UiSummaryBuilder.ExtractFriendlySessionName(s.DisplayName) : s.DisplayName) { UseItemStyleForSubItems = false };
                item.SubItems.Add(ReportExporter.ShortCpu(s.Meta.CpuBrand));
                var clSub = item.SubItems.Add(s.Meta.CoreLimit.HasValue ? s.Meta.CoreLimit.Value.ToString() : (s.Meta.InvalidFullWidthFlags.Count > 0 ? "全角无效!" : "无"));
                if (s.Meta.InvalidFullWidthFlags.Count > 0) clSub.ForeColor = Theme.DangerRed;
                item.SubItems.Add(s.Meta.EffectiveGcThreads.HasValue ? s.Meta.EffectiveGcThreads.Value.ToString() : "?");
                item.SubItems.Add(s.Meta.AllLogEnabled ? "完整" : "标准");
                var scopeSub = item.SubItems.Add(st != null ? string.Format("{0}({1})", s.PrimaryStatsScopeTag, st.Count) : "-");
                if (s.PrimaryStatsScopeTag == "仅大厅") scopeSub.ForeColor = Theme.TextSecondary;
                var p50Sub = item.SubItems.Add(st != null ? st.P50.ToString("F2") : "-");
                if (st != null) p50Sub.ForeColor = Theme.ColorForLatency(st.P50);
                item.SubItems.Add(st != null ? st.P90.ToString("F2") : "-");
                var maxSub = item.SubItems.Add(st != null ? st.Max.ToString("F2") : "-");
                if (st != null) maxSub.ForeColor = Theme.ColorForLatency(st.Max);
                var fpsSub = item.SubItems.Add(s.GameFpsStats != null ? string.Format("{0:F0}/{1:F0}", s.GameFpsStats.Mean, s.GameFpsStats.P10Low) : "-");
                if (s.GameFpsStats != null) fpsSub.ForeColor = Theme.AccentGreen;
                string jText = s.SteadyFrameSpikeCount > 0 ? string.Format("{0}/{1}帧", s.CombatRealJankCount, s.SteadyNonGcFrameSpikeCount) : s.CombatRealJankCount.ToString();
                var jSub = item.SubItems.Add(jText);
                if (s.CombatRealJankCount > 0 || s.SteadyNonGcFrameSpikeCount >= 5) jSub.ForeColor = Theme.WarnAmber;
                var perSub = item.SubItems.Add(ReportExporter.FormatPeriodicCompact(s.PeriodicStutter));
                if (s.PeriodicStutter != null && s.PeriodicStutter.HasNonGcPeriodicStutter) perSub.ForeColor = s.PeriodicStutter.Severity == HealthLevel.Severe ? Theme.DangerRed : Theme.WarnAmber;
                var shSub = item.SubItems.Add(s.ShaderStutter != null ? s.ShaderStutter.BadgeText : "-");
                if (s.ShaderStutter != null && s.ShaderStutter.Verdict == ShaderPrewarmVerdict.RecommendRePrewarm) shSub.ForeColor = Theme.WarnAmber;
                var pSub = item.SubItems.Add(s.Meta.EffectiveStreamingPoolMb.HasValue ? (s.Meta.EffectiveStreamingPoolMb.Value + "M") : "-");
                if (s.Meta.HasTextureStreamingPoolMismatch || s.Meta.HasLowTexture80MbTrap) pSub.ForeColor = Theme.WarnAmber;
                _lvCompare.Items.Add(item);
            }
            _lvCompare.EndUpdate();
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

            // Layout Sub 0 (3-Step AI Wizard)
            int aw = Math.Max(S(440), innerW - S(18));
            int ay = S(4) + _aiScroll.AutoScrollPosition.Y;
            _lblStep1.SetBounds(0, ay, aw, S(22));
            ay += S(26);

            int cGap = S(10);
            int cols = aw >= S(620) ? 3 : 2;
            int cw = (aw - cGap * (cols - 1)) / cols;
            int ch = S(78);
            for (int i = 0; i < 6; i++)
            {
                int row = i / cols;
                int col = i % cols;
                var card = _scCards[i];
                card.SetBounds(col * (cw + cGap), ay + row * (ch + cGap), cw, ch);
                var b = _scBadges[i];
                b.Location = new Point(Math.Max(S(10), cw - b.Width - S(10)), S(9));
                _scTitles[i].SetBounds(S(12), S(10), Math.Max(S(60), b.Left - S(16)), S(20));
                _scSubs[i].SetBounds(S(12), S(34), cw - S(24), ch - S(42));
            }
            int rows = (int)Math.Ceiling(6.0 / cols);
            ay += rows * (ch + cGap) + S(8);

            _lblStep2.SetBounds(0, ay, aw, S(22));
            ay += S(26);
            int s2H = S(54);
            _step2Card.SetBounds(0, ay, aw, s2H);
            int apiPillW = Math.Max(S(94), _pillApi.Width);
            _pillApi.Location = new Point(aw - apiPillW - S(14), (s2H - _pillApi.Height) / 2);
            int modeAvail = Math.Max(S(240), _pillApi.Left - S(30));
            int modeW = Math.Min(S(270), (modeAvail - S(10)) / 2);
            _btnModeLocal.SetBounds(S(12), S(10), modeW, S(34));
            _btnModeWeb.SetBounds(S(22) + modeW, S(10), modeW, S(34));
            ay += s2H + S(14);

            _lblStep3.SetBounds(0, ay, aw, S(22));
            ay += S(26);
            int s3H = S(96);
            _step3Card.SetBounds(0, ay, aw, s3H);
            _txtExtra.SetBounds(S(16), S(12), aw - S(32), S(26));
            int copyW = S(196);
            _btnCopyPrompt.SetBounds(S(16), S(48), copyW, S(36));
            _btnExportPrompt.SetBounds(S(26) + copyW, S(48), S(88), S(36));
            _btnResetPrompt.SetBounds(S(122) + copyW, S(48), S(88), S(36));
            ay += s3H + S(12);

            _secPromptPreview.SetBounds(0, ay, aw, _secPromptPreview.DesiredHeight());
            ay += _secPromptPreview.Height + S(18);
            _aiScroll.AutoScrollMinSize = new Size(0, ay - _aiScroll.AutoScrollPosition.Y);

            // Layout Sub 1 (Hardware)
            int hx = 0;
            int[] hwWs = { S(84), S(60), S(80), S(82), S(96), S(80) };
            for (int i = 0; i < _hwCatBtns.Length; i++)
            {
                _hwCatBtns[i].SetBounds(hx, 0, hwWs[i], S(28));
                hx += hwWs[i] + S(6);
            }
            int searchW = Math.Min(S(220), Math.Max(S(110), innerW - hx - S(6)));
            _txtHwSearch.SetBounds(innerW - searchW, S(2), searchW, S(24));

            int presetY = S(36);
            int presetH = _secPresets.DesiredHeight();
            _secPresets.SetBounds(0, presetY, innerW, presetH);

            int hListY = presetY + presetH + S(8);
            int hDetH = S(64);
            int hListH = Math.Max(S(110), hostH - hListY - hDetH - gap);
            _pnlHwListWrap.SetBounds(0, hListY, innerW, hListH);
            _pnlHwDetail.SetBounds(0, hListY + hListH + gap, innerW, hDetH);
            int cpHwW = S(92);
            _btnHwCopyItem.SetBounds(_pnlHwDetail.Width - cpHwW - S(12), S(18), cpHwW, S(28));
            int tHwW = Math.Max(S(120), _pnlHwDetail.Width - cpHwW - S(34));
            _lblHwDetailTitle.SetBounds(S(14), S(9), tHwW, S(20));
            _lblHwDetailText.SetBounds(S(14), S(31), tHwW, S(26));

            // Layout Sub 2 (Compare)
            int bH = S(50);
            _pnlCmpBanner.SetBounds(0, 0, innerW, bH);
            int cbW = S(132);
            _btnCmpCopy.SetBounds(innerW - cbW - S(12), S(10), cbW, S(30));
            _lblCmpVerdict.SetBounds(S(16), S(6), Math.Max(S(120), innerW - cbW - S(40)), S(38));
            _pnlCmpWrap.SetBounds(0, bH + gap, innerW, Math.Max(S(120), hostH - bH - gap));
        }

        private static void SetCueBanner(TextBox tb, string placeholder)
        {
            if (tb == null) return;
            Action apply = () =>
            {
                try { if (tb.IsHandleCreated) SendMessage(tb.Handle, 0x1501, (IntPtr)1, placeholder ?? ""); } catch { }
            };
            if (tb.IsHandleCreated) apply();
            else tb.HandleCreated += (s, e) => apply();
        }

        private sealed class GraphicsPresetMatrixControl : Control
        {
            private readonly float _dpi;
            private int S(int px) { return (int)Math.Round(px * _dpi); }

            private struct PresetRow
            {
                public string Name;
                public string Badge;
                public string Streaming;
                public string Texture;
                public string Filtering;
                public string ViewDist;
                public string Desc;
                public Color Accent;
                public bool Highlight;
            }

            private static readonly PresetRow[] Rows = new PresetRow[]
            {
                new PresetRow { Name = "全低", Badge = "保帧兜底", Streaming = "低", Texture = "低", Filtering = "低", ViewDist = "低", Desc = "核显 / 老显卡极限保帧兜底（切忌单拉场景视野距离）", Accent = Color.FromArgb(148, 163, 184), Highlight = false },
                new PresetRow { Name = "均衡", Badge = "不改流送", Streaming = "低", Texture = "高", Filtering = "极致", ViewDist = "低", Desc = "不改流送前提下，兼顾枪皮地面清晰度与低排队压力", Accent = Color.FromArgb(56, 189, 248), Highlight = false },
                new PresetRow { Name = "★ 推荐", Badge = "主力首选", Streaming = "高", Texture = "高", Filtering = "极致", ViewDist = "低", Desc = "开多线程贴花 + 680MB 1:1 配平 + 最高帧最稳 Low 帧", Accent = Color.FromArgb(245, 158, 11), Highlight = true },
                new PresetRow { Name = "远点", Badge = "大战场/远狙", Streaming = "高", Texture = "高", Filtering = "极致", ViewDist = "高", Desc = "看清远点窗户掩体，且不刷极致视距的双倍远草", Accent = Color.FromArgb(34, 197, 94), Highlight = false }
            };

            public GraphicsPresetMatrixControl(float dpiScale)
            {
                _dpi = Math.Max(1.0f, dpiScale);
                BackColor = Theme.BgDark;
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                var g = e.Graphics;
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.Clear(Theme.BgDark);

                var outer = new Rectangle(0, 0, Math.Max(10, Width - 1), Math.Max(10, Height - 1));
                using (var op = Theme.CreateRoundRect(outer, 9))
                using (var obr = new SolidBrush(Theme.CardBg))
                using (var open = new Pen(Theme.CardBorder, 1f))
                {
                    g.FillPath(obr, op);
                    g.DrawPath(open, op);
                }

                int hdrH = S(26);
                int footH = S(26);
                int rowAreaH = Math.Max(S(80), Height - hdrH - footH);
                int rowH = rowAreaH / Rows.Length;

                int cName = S(136);
                int cStr = S(76);
                int cTex = S(76);
                int cFlt = S(76);
                int cView = S(76);
                int xName = S(10);
                int xStr = xName + cName;
                int xTex = xStr + cStr;
                int xFlt = xTex + cTex;
                int xView = xFlt + cFlt;
                int xDesc = xView + cView + S(8);
                int cDesc = Math.Max(S(100), Width - xDesc - S(10));

                // Header
                using (var hbr = new SolidBrush(Theme.CardBgAlt))
                using (var hp = new Pen(Theme.CardBorder, 1f))
                {
                    g.FillRectangle(hbr, 1, 1, Width - 2, hdrH - 1);
                    g.DrawLine(hp, 1, hdrH, Width - 1, hdrH);
                }
                using (var hf = new Font("Microsoft YaHei UI", 7.9f, FontStyle.Bold))
                {
                    var flagsC = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix;
                    var flagsL = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix;
                    TextRenderer.DrawText(g, "方案档位", hf, new Rectangle(xName, 0, cName, hdrH), Theme.TextSecondary, flagsL);
                    TextRenderer.DrawText(g, "流送质量", hf, new Rectangle(xStr, 0, cStr, hdrH), Theme.TextSecondary, flagsC);
                    TextRenderer.DrawText(g, "纹理质量", hf, new Rectangle(xTex, 0, cTex, hdrH), Theme.TextSecondary, flagsC);
                    TextRenderer.DrawText(g, "纹理过滤", hf, new Rectangle(xFlt, 0, cFlt, hdrH), Theme.TextSecondary, flagsC);
                    TextRenderer.DrawText(g, "场景视野", hf, new Rectangle(xView, 0, cView, hdrH), Theme.TextSecondary, flagsC);
                    TextRenderer.DrawText(g, "适用定位与说明", hf, new Rectangle(xDesc, 0, cDesc, hdrH), Theme.TextSecondary, flagsL);
                }

                // Rows
                using (var nf = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Bold))
                using (var vf = new Font("Microsoft YaHei UI", 8.6f, FontStyle.Bold))
                using (var df = new Font("Microsoft YaHei UI", 8.0f))
                using (var bf = new Font("Microsoft YaHei UI", 7.2f, FontStyle.Bold))
                {
                    for (int i = 0; i < Rows.Length; i++)
                    {
                        var r = Rows[i];
                        int ry = hdrH + i * rowH;
                        var rr = new Rectangle(S(4), ry + 2, Width - S(8), Math.Max(S(24), rowH - 4));
                        Color rowBg = r.Highlight ? Color.FromArgb(44, 34, 18) : (i % 2 == 1 ? Color.FromArgb(16, 23, 34) : Theme.CardBg);
                        using (var rp = Theme.CreateRoundRect(rr, 6))
                        using (var rbr = new SolidBrush(rowBg))
                        {
                            g.FillPath(rbr, rp);
                            if (r.Highlight)
                            {
                                using (var rpen = new Pen(Color.FromArgb(145, Theme.WarnAmber.R, Theme.WarnAmber.G, Theme.WarnAmber.B), 1.2f))
                                    g.DrawPath(rpen, rp);
                            }
                            else if (i == 3)
                            {
                                using (var rpen = new Pen(Color.FromArgb(75, Theme.AccentGreen.R, Theme.AccentGreen.G, Theme.AccentGreen.B), 1f))
                                    g.DrawPath(rpen, rp);
                            }
                        }

                        var flagsC = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix;
                        var flagsL = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix;

                        int nW = Math.Min(S(56), TextRenderer.MeasureText(r.Name, nf).Width + S(4));
                        TextRenderer.DrawText(g, r.Name, nf, new Rectangle(xName + S(2), ry, nW, rowH), r.Highlight ? Theme.WarnAmber : Theme.TextPrimary, flagsL);
                        int bw = Math.Min(cName - nW - S(8), TextRenderer.MeasureText(r.Badge, bf).Width + S(10));
                        if (bw >= S(36))
                        {
                            var bRect = new Rectangle(xName + nW + S(4), ry + (rowH - S(18)) / 2, bw, S(18));
                            using (var bp = Theme.CreateRoundRect(bRect, S(9)))
                            using (var bbg = new SolidBrush(Theme.SoftBgForColor(r.Accent)))
                            using (var bpen = new Pen(Color.FromArgb(110, r.Accent.R, r.Accent.G, r.Accent.B), 1f))
                            {
                                g.FillPath(bbg, bp);
                                g.DrawPath(bpen, bp);
                            }
                            TextRenderer.DrawText(g, r.Badge, bf, bRect, r.Accent, flagsC);
                        }

                        TextRenderer.DrawText(g, r.Streaming, vf, new Rectangle(xStr, ry, cStr, rowH), ValueColor(r.Streaming), flagsC);
                        TextRenderer.DrawText(g, r.Texture, vf, new Rectangle(xTex, ry, cTex, rowH), ValueColor(r.Texture), flagsC);
                        TextRenderer.DrawText(g, r.Filtering, vf, new Rectangle(xFlt, ry, cFlt, rowH), ValueColor(r.Filtering), flagsC);
                        TextRenderer.DrawText(g, r.ViewDist, vf, new Rectangle(xView, ry, cView, rowH), ValueColor(r.ViewDist), flagsC);
                        TextRenderer.DrawText(g, r.Desc, df, new Rectangle(xDesc, ry, cDesc, rowH), r.Highlight ? Theme.TextPrimary : Theme.TextSecondary, flagsL);
                    }
                }

                // Footer strip
                int fy = Height - footH;
                using (var fbr = new SolidBrush(Color.FromArgb(16, 23, 33)))
                using (var fp = new Pen(Theme.CardBorder, 1f))
                {
                    g.FillRectangle(fbr, 1, fy, Width - 2, footH - 1);
                    g.DrawLine(fp, 1, fy, Width - 1, fy);
                }
                using (var ff = new Font("Microsoft YaHei UI", 7.9f, FontStyle.Bold))
                {
                    TextRenderer.DrawText(g, "其余画质项统一：场景细节 = 低   ｜   阴影 / 环境遮蔽 / 粒子 / 体积雾 / 反射 = 低或关闭", ff,
                        new Rectangle(S(12), fy, Width - S(24), footH), Theme.TextSecondary,
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                }
            }

            private static Color ValueColor(string val)
            {
                if (val == "极致") return Color.FromArgb(129, 140, 248);
                if (val == "高") return Theme.AccentGreen;
                return Theme.TextPrimary;
            }
        }
    }
}
