using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace XiaoXiDeltaGC
{
    internal sealed class MainForm : Form, IAgentHost
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Auto)]
        private static extern IntPtr GetModuleHandle(string lpModuleName);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern IntPtr LoadImage(IntPtr hinst, IntPtr lpszName, uint uType, int cxDesired, int cyDesired, uint fuLoad);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X; public int Y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        private struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MINMAXINFO
        {
            public POINT ptReserved;
            public POINT ptMaxSize;
            public POINT ptMaxPosition;
            public POINT ptMinTrackSize;
            public POINT ptMaxTrackSize;
        }

        private const int WM_GETMINMAXINFO = 0x0024;
        private const int WM_NCHITTEST = 0x0084;
        private const int WS_MINIMIZEBOX = 0x00020000;
        private const int WS_MAXIMIZEBOX = 0x00010000;
        private const int WS_SYSMENU = 0x00080000;
        private const int HTLEFT = 10, HTRIGHT = 11, HTTOP = 12, HTTOPLEFT = 13, HTTOPRIGHT = 14, HTBOTTOM = 15, HTBOTTOMLEFT = 16, HTBOTTOMRIGHT = 17;
        private const uint MONITOR_DEFAULTTONEAREST = 2;

        private float _dpiScale = 1.0f;
        private int S(int px) { return (int)Math.Round(px * _dpiScale); }

        private readonly ToolTip _toolTip;
        private CustomTitleBar _titleBar;

        // Left navigation rail
        private Panel _pnlRail;
        private PictureBox _picBrand;
        private Label _lblBrandTitle, _lblBrandSub;
        private NavRailButton[] _navBtns = new NavRailButton[4];
        private Panel _railDivider;
        private NavRailButton _btnRailLive, _btnRailHud, _btnRailMore, _btnRailUpdate;
        private ContextMenuStrip _moreMenu;
        private ToolStripMenuItem _miApiToggle, _miCopyApiUrl, _miCopyApiHelp, _miCopyDiscovery, _miOpenApiDoc;

        // Right shell: Top bar + Content host + Footer
        private Panel _pnlTopBar;
        private SessionSwitcherControl _sessionSwitcher;
        private StatusPillLabel _pillLogMode;
        private SegmentedControl _modeSeg;
        private FlatButton _btnOpen, _btnScan, _btnUnclickHud;

        private Panel _pnlContentHost;
        private EmptyStatePanel _emptyPanel;
        private LoadingOverlayPanel _loadingPanel;
        private OverviewView _overviewView;
        private StutterView _stutterView;
        private MetricsView _metricsView;
        private SystemAiView _systemAiView;
        private DragOverlayPanel _dragOverlay;

        private Panel _pnlFooter;
        private DarkProgressBar _progress;
        private FlatButton _btnCancel;
        private Label _lblStatus;

        // State
        private int _activeNav = 0; // 0=Overview, 1=Stutter, 2=Metrics, 3=SystemAi
        private bool _simpleMode = true;
        private bool _suppressSessionSelect;
        private readonly List<SessionResult> _sessions = new List<SessionResult>();
        private SessionResult _currentSession;
        private CancellationTokenSource _loadCts;
        private TaskCompletionSource<bool> _loadTcs;
        private bool _isBusy;
        private LiveLogTailer _liveTailer;
        private FloatingHudForm _hudForm;
        private AgentApiServer _apiServer;
        private CancellationTokenSource _updateCts;
        private UpdateCheckResult _latestUpdateResult;
        private string _lastSourcePath = "";

        private readonly string _initialPath;
        private readonly bool _startHud;
        private readonly int _preferredApiPort;
        private readonly bool _enableApiOnStart;
        private readonly bool _strictApiPort;

        public MainForm(string initialPath, bool startHud, int apiPort, bool enableApi, bool strictApiPort)
        {
            _initialPath = initialPath;
            _startHud = startHud;
            _preferredApiPort = apiPort > 0 ? apiPort : AgentApiServer.DefaultPort;
            _enableApiOnStart = enableApi;
            _strictApiPort = strictApiPort;

            using (var g = CreateGraphics())
            {
                _dpiScale = Math.Max(1.0f, g.DpiX / 96.0f);
            }
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            Text = "晓夕洲GC检测工具 (XiaoXiDeltaGC) v3.2.0";
            ClientSize = new Size(S(1180), S(814));
            MinimumSize = new Size(S(960), S(674));
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Theme.BgDark;
            ForeColor = Theme.TextPrimary;
            Font = new Font("Microsoft YaHei UI", 9.0f);
            AllowDrop = true;
            DoubleBuffered = true;
            Icon = CreateAppIcon();

            _toolTip = new ToolTip
            {
                BackColor = Theme.CardBgAlt,
                ForeColor = Theme.TextPrimary,
                AutoPopDelay = 12000,
                InitialDelay = 250,
                ReshowDelay = 100
            };

            DragEnter += OnDragEnterHandler;
            DragLeave += (s, e) => { if (_dragOverlay != null) _dragOverlay.Visible = false; };
            DragDrop += OnDragDropHandler;
            Resize += (s, e) => LayoutShell();
            FormClosing += (s, e) => CleanupBeforeExit();

            BuildUi();
            ShowNav(0);
            ShowEmptyState(true);
            LayoutShell();

            Shown += (s, e) =>
            {
                _apiServer = new AgentApiServer(this);
                if (_enableApiOnStart) StartAgentApi(false);
                else UpdateApiMenuUi();

                if (!string.IsNullOrEmpty(_initialPath))
                {
                    StartLoadPathAsync(_initialPath);
                }
                else
                {
                    RunAutoScan();
                }
                if (_startHud)
                {
                    ToggleHud();
                    try { ToggleLiveMonitor(); }
                    catch (Exception ex) { _lblStatus.Text = "无法启动实时监测：" + ex.Message; }
                }
                _btnRailUpdate.Visible = false;
            };
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.Style |= WS_MINIMIZEBOX | WS_MAXIMIZEBOX | WS_SYSMENU;
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            UxThemeHelper.ApplyDarkFramelessChrome(this);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_GETMINMAXINFO)
            {
                var mmi = (MINMAXINFO)Marshal.PtrToStructure(m.LParam, typeof(MINMAXINFO));
                IntPtr mon = MonitorFromWindow(Handle, MONITOR_DEFAULTTONEAREST);
                if (mon != IntPtr.Zero)
                {
                    var mi = new MONITORINFO { cbSize = Marshal.SizeOf(typeof(MONITORINFO)) };
                    if (GetMonitorInfo(mon, ref mi))
                    {
                        mmi.ptMaxPosition.X = Math.Abs(mi.rcWork.Left - mi.rcMonitor.Left);
                        mmi.ptMaxPosition.Y = Math.Abs(mi.rcWork.Top - mi.rcMonitor.Top);
                        mmi.ptMaxSize.X = Math.Abs(mi.rcWork.Right - mi.rcWork.Left);
                        mmi.ptMaxSize.Y = Math.Abs(mi.rcWork.Bottom - mi.rcWork.Top);
                    }
                }
                if (MinimumSize.Width > 0) mmi.ptMinTrackSize.X = MinimumSize.Width;
                if (MinimumSize.Height > 0) mmi.ptMinTrackSize.Y = MinimumSize.Height;
                Marshal.StructureToPtr(mmi, m.LParam, true);
                m.Result = IntPtr.Zero;
                return;
            }

            if (m.Msg == WM_NCHITTEST && WindowState == FormWindowState.Normal)
            {
                base.WndProc(ref m);
                long lp = m.LParam.ToInt64();
                Point pt = PointToClient(new Point((short)(lp & 0xFFFF), (short)((lp >> 16) & 0xFFFF)));
                int grip = S(6);
                bool left = pt.X < grip;
                bool right = pt.X >= ClientSize.Width - grip;
                bool top = pt.Y < grip;
                bool bottom = pt.Y >= ClientSize.Height - grip;
                if (top && left) { m.Result = (IntPtr)HTTOPLEFT; return; }
                if (top && right) { m.Result = (IntPtr)HTTOPRIGHT; return; }
                if (bottom && left) { m.Result = (IntPtr)HTBOTTOMLEFT; return; }
                if (bottom && right) { m.Result = (IntPtr)HTBOTTOMRIGHT; return; }
                if (left) { m.Result = (IntPtr)HTLEFT; return; }
                if (right) { m.Result = (IntPtr)HTRIGHT; return; }
                if (top) { m.Result = (IntPtr)HTTOP; return; }
                if (bottom) { m.Result = (IntPtr)HTBOTTOM; return; }
                return;
            }

            base.WndProc(ref m);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (WindowState == FormWindowState.Maximized) return;
            var g = e.Graphics;
            int b = S(3);
            int titleH = S(34);
            using (var topBr = new SolidBrush(Color.FromArgb(9, 13, 20)))
                g.FillRectangle(topBr, 0, 0, ClientSize.Width, b + titleH);
            using (var railBr = new SolidBrush(Theme.BgNavRail))
                g.FillRectangle(railBr, 0, b + titleH, b, ClientSize.Height - b - titleH);
            using (var pen = new Pen(Color.FromArgb(37, 51, 71), 1f))
                g.DrawRectangle(pen, 0, 0, ClientSize.Width - 1, ClientSize.Height - 1);
        }

        private void BuildUi()
        {
            // ===== Custom Dark Title Bar =====
            _titleBar = new CustomTitleBar(this, Icon, "晓夕洲GC检测工具", "XiaoXiDeltaGC v3.2.0", _dpiScale);
            Controls.Add(_titleBar);

            // ===== Left Navigation Rail =====
            _pnlRail = new Panel { BackColor = Theme.BgNavRail };
            _pnlRail.Paint += (s, e) =>
            {
                using (var pen = new Pen(Color.FromArgb(30, 42, 59), 1f))
                    e.Graphics.DrawLine(pen, _pnlRail.Width - 1, 0, _pnlRail.Width - 1, _pnlRail.Height);
            };

            _picBrand = new PictureBox { SizeMode = PictureBoxSizeMode.Zoom, BackColor = Color.Transparent };
            try { _picBrand.Image = Icon.ToBitmap(); } catch { }
            _lblBrandTitle = new Label
            {
                Text = "晓夕洲 GC",
                ForeColor = Theme.TextPrimary,
                Font = new Font("Microsoft YaHei UI", 10.6f, FontStyle.Bold),
                BackColor = Color.Transparent
            };
            _lblBrandSub = new Label
            {
                Text = "v3.2.0 · 流畅度体检",
                ForeColor = Theme.TextMuted,
                Font = new Font("Microsoft YaHei UI", 7.8f),
                BackColor = Color.Transparent
            };

            string[] navNames = { "体检总览", "卡顿排查", "帧率与内存", "配置与 AI 助手" };
            IconKind[] navIcons = { IconKind.Overview, IconKind.Stutter, IconKind.Metrics, IconKind.SystemAi };
            Color[] navAccents = { Theme.AccentCyan, Theme.AccentCyan, Theme.AccentGreen, Theme.AccentPurple };
            for (int i = 0; i < _navBtns.Length; i++)
            {
                int idx = i;
                _navBtns[i] = new NavRailButton
                {
                    Text = navNames[i],
                    Icon = navIcons[i],
                    AccentColor = navAccents[i],
                    Font = new Font("Microsoft YaHei UI", 9.0f)
                };
                _navBtns[i].Click += (s, e) => ShowNav(idx);
                _pnlRail.Controls.Add(_navBtns[i]);
            }

            _railDivider = new Panel { BackColor = Theme.CardBorder };
            _btnRailLive = new NavRailButton { Text = "实时监测", Icon = IconKind.Live, ActiveDotColor = Theme.TextMuted, Font = new Font("Microsoft YaHei UI", 8.8f) };
            _btnRailLive.Click += (s, e) => ToggleLiveMonitor();
            _toolTip.SetToolTip(_btnRailLive, "纯只读实时追踪 DeltaForce.log，游戏重启自动重置");

            _btnRailHud = new NavRailButton { Text = "桌面浮窗", Icon = IconKind.Hud, Font = new Font("Microsoft YaHei UI", 8.8f) };
            _btnRailHud.Click += (s, e) => ToggleHud();
            _toolTip.SetToolTip(_btnRailHud, "在无边框游戏画面上置顶显示迷你 GC 曲线浮窗");

            _btnRailUpdate = new NavRailButton
            {
                Text = "有新版本",
                Icon = IconKind.Upload,
                BadgeColor = Theme.WarnAmber,
                Visible = false,
                Font = new Font("Microsoft YaHei UI", 8.6f, FontStyle.Bold)
            };
            _btnRailUpdate.Click += (s, e) => OnCheckUpdateClick();

            BuildMoreMenu();
            _btnRailMore = new NavRailButton { Text = "更多与工具", Icon = IconKind.More, Font = new Font("Microsoft YaHei UI", 8.8f) };
            _btnRailMore.Click += (s, e) => _moreMenu.Show(_btnRailMore, new Point(_btnRailMore.Width - S(8), -_moreMenu.PreferredSize.Height + S(12)));

            _pnlRail.Controls.AddRange(new Control[] { _picBrand, _lblBrandTitle, _lblBrandSub, _railDivider, _btnRailLive, _btnRailHud, _btnRailUpdate, _btnRailMore });
            Controls.Add(_pnlRail);

            // ===== Top Context Bar (Single slim row) =====
            _pnlTopBar = new Panel { BackColor = Theme.BgDark };
            _pnlTopBar.Paint += (s, e) =>
            {
                using (var pen = new Pen(Color.FromArgb(26, 36, 52), 1f))
                    e.Graphics.DrawLine(pen, 0, _pnlTopBar.Height - 1, _pnlTopBar.Width, _pnlTopBar.Height - 1);
            };

            _sessionSwitcher = new SessionSwitcherControl(_dpiScale);
            _sessionSwitcher.SelectedIndexChanged += (s, e) =>
            {
                if (_suppressSessionSelect) return;
                if (_sessionSwitcher.SelectedIndex >= 0 && _sessionSwitcher.SelectedIndex < _sessions.Count)
                    DisplaySession(_sessions[_sessionSwitcher.SelectedIndex]);
            };
            _toolTip.SetToolTip(_sessionSwitcher, "点击展开日志列表，切换查看其他对局");

            _pillLogMode = new StatusPillLabel { Cursor = Cursors.Hand };
            _pillLogMode.SetStatus("等待载入", Theme.TextSecondary);
            _pillLogMode.Click += (s, e) => ShowLogModeHelpDialog();
            _toolTip.SetToolTip(_pillLogMode, "点击查看「标准日志」与「完整日志 (-alllog)」的区别及开关方法");

            _modeSeg = new SegmentedControl();
            _modeSeg.SetItems("简洁", "专业");
            _modeSeg.SelectedIndexChanged += (s, e) => SetSimpleMode(_modeSeg.SelectedIndex == 0);
            _toolTip.SetToolTip(_modeSeg, "切换大白话「简洁模式」或完整术语「专业模式」");

            _btnOpen = new FlatButton
            {
                Text = "打开日志",
                NormalColor = Theme.AccentCyan,
                HoverColor = Theme.AccentCyanHover,
                BorderColor = Color.Transparent,
                HoverBorderColor = Color.Transparent,
                ForeColor = Color.FromArgb(10, 15, 22),
                Font = new Font("Microsoft YaHei UI", 8.6f, FontStyle.Bold),
                CornerRadius = 7
            };
            _btnOpen.Click += OnOpenFileClick;

            _btnScan = new FlatButton { Text = "自动扫描", Font = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Bold), CornerRadius = 7 };
            _btnScan.Click += (s, e) => RunAutoScan();

            _btnUnclickHud = new FlatButton
            {
                Text = "解除穿透",
                NormalColor = Theme.WarnAmber,
                HoverColor = Color.FromArgb(217, 119, 6),
                BorderColor = Color.Transparent,
                HoverBorderColor = Color.Transparent,
                ForeColor = Color.FromArgb(18, 12, 5),
                Font = new Font("Microsoft YaHei UI", 8.2f, FontStyle.Bold),
                CornerRadius = 7,
                Visible = false
            };
            _btnUnclickHud.Click += (s, e) =>
            {
                if (_hudForm != null && !_hudForm.IsDisposed) _hudForm.SetClickThrough(false);
                _btnUnclickHud.Visible = false;
                LayoutShell();
            };

            _pnlTopBar.Controls.AddRange(new Control[] { _sessionSwitcher, _pillLogMode, _modeSeg, _btnUnclickHud, _btnScan, _btnOpen });
            Controls.Add(_pnlTopBar);

            // ===== Content Host & Views =====
            _pnlContentHost = new Panel { BackColor = Theme.BgDark };
            _emptyPanel = new EmptyStatePanel(_dpiScale, RunAutoScan, () => OnOpenFileClick(this, EventArgs.Empty));
            _loadingPanel = new LoadingOverlayPanel(_dpiScale, () => { if (_loadCts != null) _loadCts.Cancel(); });
            _overviewView = new OverviewView(_dpiScale, _toolTip, HandleActionCard, NavigateTo, () => OnCopyMarkdownClick(this, EventArgs.Empty), () => { ShowNav(3); _systemAiView.OpenAiRecommended(); });
            _stutterView = new StutterView(_dpiScale, ExportChartPng);
            _metricsView = new MetricsView(_dpiScale, _toolTip, ExportChartPng);
            _systemAiView = new SystemAiView(_dpiScale, () => _apiServer != null && _apiServer.IsRunning, () => _apiServer != null ? _apiServer.BaseUrl : "", msg => _lblStatus.Text = msg);
            _emptyPanel.Dock = DockStyle.Fill;
            _loadingPanel.Dock = DockStyle.Fill;
            _overviewView.Dock = DockStyle.Fill;
            _stutterView.Dock = DockStyle.Fill;
            _metricsView.Dock = DockStyle.Fill;
            _systemAiView.Dock = DockStyle.Fill;

            _pnlContentHost.Controls.AddRange(new Control[] { _emptyPanel, _loadingPanel, _overviewView, _stutterView, _metricsView, _systemAiView });
            Controls.Add(_pnlContentHost);

            // ===== Footer Status Strip =====
            _pnlFooter = new Panel { BackColor = Theme.BgDark };
            _pnlFooter.Paint += (s, e) =>
            {
                using (var pen = new Pen(Color.FromArgb(24, 34, 48), 1f))
                    e.Graphics.DrawLine(pen, 0, 0, _pnlFooter.Width, 0);
            };
            _progress = new DarkProgressBar { Visible = false };
            _btnCancel = new FlatButton
            {
                Text = "取消",
                NormalColor = Theme.DangerRed,
                HoverColor = Color.FromArgb(220, 38, 38),
                BorderColor = Color.Transparent,
                HoverBorderColor = Color.Transparent,
                Font = new Font("Microsoft YaHei UI", 8.0f, FontStyle.Bold),
                Visible = false
            };
            _btnCancel.Click += (s, e) => { if (_loadCts != null) _loadCts.Cancel(); };
            _lblStatus = new Label
            {
                Text = "就绪（纯只读分析，不触碰 ACE 反作弊，不上传任何游戏日志）",
                ForeColor = Theme.TextMuted,
                Font = new Font("Microsoft YaHei UI", 8.1f),
                TextAlign = ContentAlignment.MiddleLeft,
                AutoEllipsis = true
            };
            _pnlFooter.Controls.AddRange(new Control[] { _lblStatus, _progress, _btnCancel });
            Controls.Add(_pnlFooter);

            // Global drag overlay (on top of everything)
            _dragOverlay = new DragOverlayPanel { Dock = DockStyle.Fill };
            Controls.Add(_dragOverlay);
            _dragOverlay.BringToFront();
        }

        private void BuildMoreMenu()
        {
            _moreMenu = DarkContextMenuFactory.Create();
            _moreMenu.Items.Add("打开日志所在目录", null, (s, e) => OnOpenDirClick(s, e));
            _moreMenu.Items.Add("复制完整体检报告 (Markdown)", null, (s, e) => OnCopyMarkdownClick(s, e));
            _moreMenu.Items.Add("导出逐次 GC 明细 (CSV)", null, (s, e) => OnExportCsvClick(s, e));
            _moreMenu.Items.Add(new ToolStripSeparator());
            _moreMenu.Items.Add("日志模式说明 (-alllog 开启/关闭)", null, (s, e) => ShowLogModeHelpDialog());
            _moreMenu.Items.Add(new ToolStripSeparator());
            _miApiToggle = new ToolStripMenuItem("本机 Agent API: 启动中...", null, (s, e) => ToggleAgentApi());
            _miCopyApiUrl = new ToolStripMenuItem("复制 API 地址 (127.0.0.1)", null, (s, e) =>
            {
                if (_apiServer != null && _apiServer.IsRunning)
                {
                    Clipboard.SetText(_apiServer.BaseUrl);
                    _lblStatus.Text = "已复制 API 地址: " + _apiServer.BaseUrl;
                }
            });
            _miCopyApiHelp = new ToolStripMenuItem("复制接口说明地址 (/api/v1/help)", null, (s, e) =>
            {
                if (_apiServer != null && _apiServer.IsRunning)
                {
                    Clipboard.SetText(_apiServer.BaseUrl + "/api/v1/help");
                    _lblStatus.Text = "已复制 /api/v1/help 地址";
                }
            });
            _miCopyDiscovery = new ToolStripMenuItem("复制发现文件路径 (agent_api.json)", null, (s, e) =>
            {
                if (_apiServer != null)
                {
                    Clipboard.SetText(_apiServer.DiscoveryFilePath);
                    _lblStatus.Text = "已复制 agent_api.json 路径";
                }
            });
            _miOpenApiDoc = new ToolStripMenuItem("打开 AGENT_API.md 文档", null, (s, e) => OpenAgentApiDoc());
            _moreMenu.Items.Add(_miApiToggle);
            _moreMenu.Items.Add(_miCopyApiUrl);
            _moreMenu.Items.Add(_miCopyApiHelp);
            _moreMenu.Items.Add(_miCopyDiscovery);
            _moreMenu.Items.Add(_miOpenApiDoc);
            _moreMenu.Items.Add(new ToolStripSeparator());

            _moreMenu.Items.Add("安全声明与关于", null, (s, e) => OnAboutClick(s, e));
        }

        private void ShowNav(int navIdx)
        {
            if (navIdx < 0 || navIdx >= _navBtns.Length) return;
            _activeNav = navIdx;
            for (int i = 0; i < _navBtns.Length; i++)
            {
                _navBtns[i].IsActive = (i == navIdx);
                _navBtns[i].Invalidate();
            }
            UpdateViewVisibility();
            if (navIdx == 3) _systemAiView.RefreshApiStatusBadge();
            LayoutShell();
        }

        private void NavigateTo(int navIdx, int subIdx)
        {
            ShowNav(navIdx);
            if (navIdx == 1) _stutterView.ShowSub(subIdx);
            else if (navIdx == 2) _metricsView.ShowSub(subIdx);
            else if (navIdx == 3) _systemAiView.ShowSub(subIdx);
        }

        private void ShowEmptyState(bool isEmpty)
        {
            UpdateViewVisibility();
        }

        private void UpdateViewVisibility()
        {
            bool loading = _isBusy;
            bool hasSession = !loading && _currentSession != null;
            _loadingPanel.Visible = loading;
            _emptyPanel.Visible = !loading && _currentSession == null && _activeNav != 3;
            _overviewView.Visible = hasSession && _activeNav == 0;
            _stutterView.Visible = hasSession && _activeNav == 1;
            _metricsView.Visible = hasSession && _activeNav == 2;
            _systemAiView.Visible = !loading && _activeNav == 3;
            if (loading) _loadingPanel.BringToFront();
        }

        private void SetSimpleMode(bool simple)
        {
            if (_simpleMode == simple) return;
            _simpleMode = simple;
            RebuildSessionDropdownItems();
            if (_currentSession != null)
            {
                _overviewView.UpdateView(_currentSession, _simpleMode);
                _stutterView.UpdateView(_currentSession, _simpleMode, _liveTailer != null && _liveTailer.IsRunning);
                _metricsView.UpdateView(_currentSession, _simpleMode);
                _systemAiView.UpdateView(_currentSession, _sessions, _simpleMode, false);
            }
            UpdateLogModePill();
            _lblStatus.Text = _simpleMode ? "已切换至「简洁模式」（大白话结论优先）" : "已切换至「专业模式」（展开全部技术参数与明细表）";
        }

        private void HandleActionCard(ActionCardItem item)
        {
            if (item == null) return;
            switch (item.ActionTarget)
            {
                case "copy":
                    if (!string.IsNullOrEmpty(item.CopyText))
                    {
                        try
                        {
                            Clipboard.SetText(item.CopyText);
                            _lblStatus.Text = "已复制参数：" + item.CopyText;
                        }
                        catch { }
                    }
                    break;
                case "stutter_overview":
                    NavigateTo(1, 0);
                    break;
                case "stutter_gc":
                    NavigateTo(1, 1);
                    break;
                case "stutter_events":
                    NavigateTo(1, 2);
                    break;
                case "metrics_mem":
                    NavigateTo(2, 1);
                    break;
                case "hardware_issues":
                    ShowNav(3);
                    _systemAiView.FocusHardwareIssues();
                    break;
                case "ai":
                    ShowNav(3);
                    _systemAiView.OpenAiRecommended();
                    break;
                case "log_mode_help":
                    ShowLogModeHelpDialog();
                    break;
            }
        }

        private void LayoutShell()
        {
            int w = ClientSize.Width;
            int h = ClientSize.Height;
            if (w <= 40 || h <= 40) return;

            int b = (WindowState == FormWindowState.Maximized) ? 0 : S(3);
            int innerX = b;
            int innerY = b;
            int innerW = Math.Max(S(500), w - b * 2);
            int innerH = Math.Max(S(400), h - b * 2);
            int titleH = S(34);
            int bodyY = innerY + titleH;
            int bodyH = Math.Max(S(200), innerH - titleH);

            int railW = S(196);
            int topH = S(58);
            int footH = S(28);
            int mainW = Math.Max(S(500), innerW - railW);

            // Custom title bar
            _titleBar.SetBounds(innerX, innerY, innerW, titleH);
            _titleBar.UpdateMaximizeGlyph();

            // Left rail
            _pnlRail.SetBounds(innerX, bodyY, railW, bodyH);
            _picBrand.SetBounds(S(16), S(16), S(32), S(32));
            _lblBrandTitle.SetBounds(S(56), S(14), railW - S(64), S(20));
            _lblBrandSub.SetBounds(S(56), S(34), railW - S(64), S(16));

            int ny = S(70);
            int nH = S(40);
            for (int i = 0; i < _navBtns.Length; i++)
            {
                _navBtns[i].SetBounds(S(10), ny, railW - S(20), nH);
                ny += nH + S(4);
            }

            int botY = bodyH - S(12);
            int utilH = S(34);
            _btnRailMore.SetBounds(S(10), botY - utilH, railW - S(20), utilH); botY -= utilH + S(3);
            if (_btnRailUpdate.Visible)
            {
                _btnRailUpdate.SetBounds(S(10), botY - utilH, railW - S(20), utilH);
                botY -= utilH + S(3);
            }
            _btnRailHud.SetBounds(S(10), botY - utilH, railW - S(20), utilH); botY -= utilH + S(3);
            _btnRailLive.SetBounds(S(10), botY - utilH, railW - S(20), utilH); botY -= utilH + S(8);
            _railDivider.SetBounds(S(16), botY, railW - S(32), 1);

            // Top bar
            _pnlTopBar.SetBounds(innerX + railW, bodyY, mainW, topH);
            int padX = S(18);
            int gap = S(8);
            int rx = mainW - padX;

            int openW = S(88);
            _btnOpen.SetBounds(rx - openW, (topH - S(34)) / 2, openW, S(34)); rx -= openW + gap;
            int scanW = S(82);
            _btnScan.SetBounds(rx - scanW, (topH - S(34)) / 2, scanW, S(34)); rx -= scanW + gap;
            if (_btnUnclickHud.Visible)
            {
                int ucW = S(74);
                _btnUnclickHud.SetBounds(rx - ucW, (topH - S(34)) / 2, ucW, S(34));
                rx -= ucW + gap;
            }
            int modeW = S(104);
            _modeSeg.SetBounds(rx - modeW, (topH - S(32)) / 2, modeW, S(32)); rx -= modeW + gap;

            int pillW = Math.Max(S(74), _pillLogMode.Width);
            _pillLogMode.Location = new Point(rx - pillW, (topH - _pillLogMode.Height) / 2);
            rx -= pillW + gap;

            int cboW = Math.Max(S(180), rx - padX);
            _sessionSwitcher.SetBounds(padX, (topH - S(36)) / 2, cboW, S(36));

            // Footer
            _pnlFooter.SetBounds(innerX + railW, bodyY + bodyH - footH, mainW, footH);
            int fx = mainW - padX;
            if (_btnCancel.Visible)
            {
                int cW = S(52);
                _btnCancel.SetBounds(fx - cW, S(4), cW, footH - S(8));
                fx -= cW + gap;
            }
            if (_progress.Visible)
            {
                int pW = S(140);
                _progress.SetBounds(fx - pW, S(7), pW, footH - S(14));
                fx -= pW + gap;
            }
            _lblStatus.SetBounds(padX, 0, Math.Max(S(120), fx - padX), footH);

            // Content host
            _pnlContentHost.SetBounds(innerX + railW, bodyY + topH, mainW, Math.Max(S(200), bodyH - topH - footH));
            if (_overviewView.Visible) _overviewView.LayoutAll();
            if (_stutterView.Visible) _stutterView.LayoutAll();
            if (_metricsView.Visible) _metricsView.LayoutAll();
            if (_systemAiView.Visible) _systemAiView.LayoutAll();
            Invalidate();
        }

        private void RunAutoScan()
        {
            RunAutoScanInternal(false);
        }

        private Task<bool> RunAutoScanInternal(bool suppressDialog)
        {
            StopLiveMonitor();
            var dirs = LogDiscovery.AutoDetectLogDirs();
            if (dirs.Count > 0)
            {
                return StartLoadPathInternal(dirs[0], suppressDialog);
            }
            ShowEmptyState(true);
            _lblStatus.Text = "未自动检测到《三角洲行动》日志目录，请点击「打开日志」或直接把日志拖进窗口";
            return Task.FromResult(true);
        }

        private void StartLoadPathAsync(string path)
        {
            StartLoadPathInternal(path, false);
        }

        private Task<bool> StartLoadPathInternal(string path, bool suppressDialog)
        {
            StopLiveMonitor();
            _lastSourcePath = path ?? "";
            if (_loadCts != null) _loadCts.Cancel();
            if (_loadTcs != null) _loadTcs.TrySetResult(false);
            _loadCts = new CancellationTokenSource();
            var ct = _loadCts.Token;
            var tcs = new TaskCompletionSource<bool>();
            _loadTcs = tcs;

            string initMsg = "正在读取 " + Path.GetFileName(path) + " ...";
            _isBusy = true;
            _btnScan.Enabled = false;
            _btnOpen.Enabled = false;
            _progress.Visible = false;
            _btnCancel.Visible = false;
            _sessionSwitcher.SetLoading(true, "正在加载全部日志，完成后再显示...");
            _pillLogMode.SetStatus("解析中...", Theme.AccentCyan);
            _loadingPanel.StartLoading(initMsg);
            _lblStatus.Text = initMsg;
            UpdateViewVisibility();
            LayoutShell();

            Task.Run(() =>
            {
                try
                {
                    var loaded = GcLogLoader.LoadPath(path, (msg, pct) =>
                    {
                        if (!IsDisposed)
                        {
                            BeginInvoke((Action)(() =>
                            {
                                if (IsDisposed || _loadTcs != tcs) return;
                                _lblStatus.Text = msg;
                                _loadingPanel.UpdateProgress(msg, pct);
                            }));
                        }
                    }, ct);

                    if (!IsDisposed)
                    {
                        BeginInvoke((Action)(() =>
                        {
                            if (IsDisposed || _loadTcs != tcs) return;
                            OnLoadFinished(loaded, ct.IsCancellationRequested);
                            tcs.TrySetResult(!ct.IsCancellationRequested);
                        }));
                    }
                    else
                    {
                        tcs.TrySetResult(false);
                    }
                }
                catch (Exception ex)
                {
                    if (!IsDisposed)
                    {
                        BeginInvoke((Action)(() =>
                        {
                            if (IsDisposed || _loadTcs != tcs) return;
                            _isBusy = false;
                            _loadingPanel.StopAnimation();
                            _sessionSwitcher.SetLoading(false, null);
                            _btnScan.Enabled = true;
                            _btnOpen.Enabled = true;
                            UpdateLogModePill();
                            _lblStatus.Text = "加载失败: " + ex.Message;
                            UpdateViewVisibility();
                            LayoutShell();
                            tcs.TrySetResult(false);
                            if (!suppressDialog)
                            {
                                MessageBox.Show(this, "解析日志时出错：\n" + ex.Message, "解析失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
                            }
                        }));
                    }
                    else
                    {
                        tcs.TrySetResult(false);
                    }
                }
            });
            return tcs.Task;
        }

        private void OnLoadFinished(List<SessionResult> loaded, bool cancelled)
        {
            if (cancelled)
            {
                _isBusy = false;
                _loadingPanel.StopAnimation();
                _sessionSwitcher.SetLoading(false, null);
                _btnScan.Enabled = true;
                _btnOpen.Enabled = true;
                UpdateLogModePill();
                _lblStatus.Text = _sessions.Count > 0 ? "已取消加载，已保留上次结果" : "已取消加载";
                UpdateViewVisibility();
                LayoutShell();
                return;
            }

            _sessions.Clear();
            _sessions.AddRange(loaded);

            if (_sessions.Count > 0)
            {
                int bestIdx = 0;
                for (int i = 0; i < _sessions.Count; i++)
                {
                    if (_sessions[i].Game30sStats != null && _sessions[i].Game30sStats.Count >= 3)
                    {
                        bestIdx = i;
                        break;
                    }
                    if (_sessions[i].GameAllStats != null && _sessions[i].GameAllStats.Count > 0 && bestIdx == 0)
                        bestIdx = i;
                }
                _suppressSessionSelect = true;
                PopulateSessionSwitcher(bestIdx);
                _suppressSessionSelect = false;
                // Populate all views while loading overlay is still covering to prevent mid-render flicker
                DisplaySession(_sessions[bestIdx]);
            }
            else
            {
                _currentSession = null;
                _systemAiView.UpdateView(null,_sessions,_simpleMode,false);
                PopulateSessionSwitcher(-1);
                if (_hudForm != null && !_hudForm.IsDisposed) _hudForm.UpdateData(null, false, false);
            }

            _isBusy = false;
            _loadingPanel.StopAnimation();
            _sessionSwitcher.SetLoading(false, null);
            _btnScan.Enabled = true;
            _btnOpen.Enabled = true;
            _lblStatus.Text = string.Format("已完成体检：共 {0} 份日志（耗时 {1:F2}s）",
                loaded.Count, loaded.Sum(x => x.Meta.ParseElapsedSeconds));
            UpdateLogModePill();
            UpdateViewVisibility();
            LayoutShell();
        }

        private void PopulateSessionSwitcher(int selectedIndex)
        {
            var pickerItems = new List<SessionPickerItem>(_sessions.Count);
            foreach (var s in _sessions)
                pickerItems.Add(UiSummaryBuilder.BuildSessionPickerItem(s, _simpleMode));
            _sessionSwitcher.SetItems(pickerItems, selectedIndex);
            _toolTip.SetToolTip(_sessionSwitcher, _sessions.Count > 1
                ? string.Format("当前已加载 {0} 份日志，点击展开列表切换其他对局", _sessions.Count)
                : "点击查看已加载日志（可通过右上角打开更多日志）");
        }

        private void RebuildSessionDropdownItems()
        {
            int curIdx = _sessionSwitcher.SelectedIndex;
            _suppressSessionSelect = true;
            if (_sessions.Count > 0)
            {
                int targetIdx = (curIdx >= 0 && curIdx < _sessions.Count) ? curIdx : 0;
                PopulateSessionSwitcher(targetIdx);
            }
            else
            {
                PopulateSessionSwitcher(-1);
            }
            _suppressSessionSelect = false;
        }

        private void DisplaySession(SessionResult s)
        {
            _currentSession = s;
            if (s == null) { ShowEmptyState(true); return; }
            ShowEmptyState(false);

            UpdateLogModePill();
            bool isLive = _liveTailer != null && _liveTailer.IsRunning;
            _overviewView.UpdateView(s, _simpleMode);
            _stutterView.UpdateView(s, _simpleMode, isLive);
            _metricsView.UpdateView(s, _simpleMode);
            _systemAiView.UpdateView(s, _sessions, _simpleMode, true);

            // Nav rail badge for Stutter issues
            var model = UiSummaryBuilder.BuildOverview(s, _simpleMode);
            int urgent = model.PriorityActions.Count(a => a.Severity == HealthLevel.Severe);
            int warn = model.PriorityActions.Count(a => a.Severity == HealthLevel.Elevated);
            int totalStutterAlerts = s.CombatRealJankCount + ((s.PeriodicStutter != null && s.PeriodicStutter.HasNonGcPeriodicStutter) ? 1 : 0);
            _navBtns[0].BadgeText = (urgent + warn) > 0 ? (urgent + warn).ToString() : "";
            _navBtns[0].BadgeColor = urgent > 0 ? Theme.DangerRed : Theme.WarnAmber;
            _navBtns[1].BadgeText = totalStutterAlerts > 0 ? totalStutterAlerts.ToString() : "";
            _navBtns[1].BadgeColor = (s.PeriodicStutter != null && s.PeriodicStutter.HasNonGcPeriodicStutter) ? Theme.DangerRed : Theme.WarnAmber;
            _navBtns[0].Invalidate();
            _navBtns[1].Invalidate();

            LayoutShell();

            if (_hudForm != null && !_hudForm.IsDisposed)
                _hudForm.UpdateData(_currentSession, isLive, LogDiscovery.IsGameRunning());
        }

        private void UpdateLogModePill()
        {
            if (_currentSession == null)
            {
                _pillLogMode.SetStatus("等待载入", Theme.TextSecondary);
                return;
            }
            if (_currentSession.Meta.AllLogEnabled)
                _pillLogMode.SetStatus(_simpleMode ? "完整日志 · 测完删" : "-alllog 开", Theme.WarnAmber);
            else
                _pillLogMode.SetStatus("标准日志", Theme.AccentGreen);
        }

        private void SetBusy(bool busy, string msg)
        {
            _isBusy = busy;
            _progress.Visible = busy;
            _btnCancel.Visible = busy;
            _btnScan.Enabled = !busy;
            _btnOpen.Enabled = !busy;
            if (!busy) _progress.Value = 0;
            _lblStatus.Text = msg;
            LayoutShell();
        }

        private void ExportChartPng(string suffix, Action<string> exporter)
        {
            if (_currentSession == null) return;
            using (var dlg = new SaveFileDialog
            {
                Filter = "PNG 图片 (*.png)|*.png",
                FileName = Path.GetFileNameWithoutExtension(_currentSession.DisplayName) + "_" + suffix + ".png"
            })
            {
                if (dlg.ShowDialog(this) == DialogResult.OK)
                {
                    exporter(dlg.FileName);
                    _lblStatus.Text = "图表已保存至: " + dlg.FileName;
                }
            }
        }

        private void ToggleLiveMonitor()
        {
            if (_liveTailer != null && _liveTailer.IsRunning)
            {
                StopLiveMonitor();
                return;
            }
            string target = LogDiscovery.FindLiveLogFile(_lastSourcePath);
            if (string.IsNullOrEmpty(target))
            {
                var dirs = LogDiscovery.AutoDetectLogDirs();
                if (dirs.Count > 0) target = LogDiscovery.FindLiveLogFile(dirs[0]);
            }
            if (string.IsNullOrEmpty(target))
            {
                using (var dlg = new OpenFileDialog { Filter = "三角洲日志 (DeltaForce.log)|*.log", Title = "选择要实时监听的 DeltaForce.log" })
                {
                    if (dlg.ShowDialog(this) != DialogResult.OK) return;
                    target = dlg.FileName;
                }
            }
            StartLiveOnFile(target);
        }

        private void StartLiveOnFile(string target)
        {
            StopLiveMonitor();
            if (_loadCts != null) _loadCts.Cancel();
            if (_loadTcs != null) _loadTcs.TrySetResult(false);
            _loadTcs = null;
            _isBusy = false;
            _loadingPanel.StopAnimation();
            _sessionSwitcher.SetLoading(false, null);
            _btnScan.Enabled = true;
            _btnOpen.Enabled = true;
            UpdateViewVisibility();
            LayoutShell();

            _liveTailer = new LiveLogTailer(target, SynchronizationContext.Current, OnLiveUpdate);
            _liveTailer.Start();

            _btnRailLive.Text = "停止监测";
            _btnRailLive.ActiveDotColor = Theme.AccentGreen;
            _btnRailLive.Invalidate();
            _lblStatus.Text = "正在只读追踪: " + target;
        }

        private void StopLiveMonitor()
        {
            if (_liveTailer != null)
            {
                _liveTailer.Dispose();
                _liveTailer = null;
            }
            if (_btnRailLive != null)
            {
                _btnRailLive.Text = "实时监测";
                _btnRailLive.ActiveDotColor = Theme.TextMuted;
                _btnRailLive.Invalidate();
            }
            if (_hudForm != null && !_hudForm.IsDisposed)
                _hudForm.UpdateData(_currentSession, false, LogDiscovery.IsGameRunning());
        }

        private void OnLiveUpdate(LiveTailSnapshot snap)
        {
            if (IsDisposed || snap == null) return;
            _lblStatus.Text = snap.StatusText;
            if (snap.Session != null && (snap.NewEventsDelta > 0 || _currentSession != snap.Session))
            {
                _sessions.Clear();
                _sessions.Add(snap.Session);
                RebuildSessionDropdownItems();
                DisplaySession(snap.Session);
            }
            if (_hudForm != null && !_hudForm.IsDisposed)
                _hudForm.UpdateData(snap.Session, true, snap.GameRunning);
        }

        private void EnsureHudCreated()
        {
            if (_hudForm == null || _hudForm.IsDisposed)
            {
                _hudForm = new FloatingHudForm(() =>
                {
                    if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
                    Activate();
                });
                _hudForm.VisibleChanged += (s, e) =>
                {
                    _btnUnclickHud.Visible = _hudForm.Visible && _hudForm.ClickThroughEnabled;
                    _btnRailHud.IsActive = _hudForm.Visible;
                    _btnRailHud.Invalidate();
                    LayoutShell();
                };
                _hudForm.ClickThroughChanged += ct =>
                {
                    _btnUnclickHud.Visible = _hudForm.Visible && ct;
                    LayoutShell();
                };
            }
        }

        private void ToggleHud()
        {
            EnsureHudCreated();
            if (_hudForm.Visible)
            {
                _hudForm.Hide();
            }
            else
            {
                _hudForm.UpdateData(_currentSession, _liveTailer != null && _liveTailer.IsRunning, LogDiscovery.IsGameRunning());
                _hudForm.Show();
            }
            _btnUnclickHud.Visible = _hudForm.Visible && _hudForm.ClickThroughEnabled;
            _btnRailHud.IsActive = _hudForm.Visible;
            _btnRailHud.Invalidate();
            LayoutShell();
        }

        private void OnOpenFileClick(object sender, EventArgs e)
        {
            using (var dlg = new OpenFileDialog
            {
                Title = "选择游戏日志、压缩包或 WPR 系统跟踪",
                Multiselect = true,
                Filter = "日志或压缩包|*.log;*.zip;*.7z;*.rar;*.tar;*.gz;*.zst|日志文件 (*.log)|*.log|压缩包 (*.zip;*.7z;*.rar;*.tar;*.gz;*.zst)|*.zip;*.7z;*.rar;*.tar;*.gz;*.zst|所有文件 (*.*)|*.*"
            })
            {
                if (dlg.ShowDialog(this) == DialogResult.OK)
                {
                    ImportFiles(dlg.FileNames);
                }
            }
        }

        private void OnCopyMarkdownClick(object sender, EventArgs e)
        {
            if (_currentSession == null) return;
            Clipboard.SetText(ReportExporter.BuildSessionMarkdown(_currentSession));
            _lblStatus.Text = "已复制当前会话完整 Markdown 体检报告 ✓";
        }

        private void OnExportCsvClick(object sender, EventArgs e)
        {
            if (_currentSession == null) return;
            using (var dlg = new SaveFileDialog
            {
                Filter = "CSV 表格 (*.csv)|*.csv",
                FileName = Path.GetFileNameWithoutExtension(_currentSession.DisplayName) + "_GC明细.csv"
            })
            {
                if (dlg.ShowDialog(this) == DialogResult.OK)
                {
                    ReportExporter.ExportCsv(_currentSession, dlg.FileName);
                    _lblStatus.Text = "CSV 明细已导出: " + dlg.FileName;
                }
            }
        }

        private void OnOpenDirClick(object sender, EventArgs e)
        {
            string p = _currentSession != null ? _currentSession.Meta.SourcePath : _lastSourcePath;
            if (string.IsNullOrEmpty(p)) return;
            try
            {
                if (File.Exists(p)) Process.Start("explorer.exe", "/select,\"" + p + "\"");
                else if (Directory.Exists(p)) Process.Start("explorer.exe", "\"" + p + "\"");
            }
            catch { }
        }

        private void ShowLogModeHelpDialog()
        {
            string msg =
                "「标准日志」与「完整日志 (-alllog -LOCALLOGTIMES)」有什么区别？\n\n" +
                "• 标准日志（推荐日常游玩）\n" +
                "  零额外开销，不会拖慢帧率，日志文件也很小。已足够检查 30 秒 GC 停顿、估算帧率、明显大卡顿、周期性卡顿、贴图池雷区和着色器预热进度。\n\n" +
                "• 完整日志（仅排障时临时开 1 局）\n" +
                "  在启动参数临时加上：-alllog -LOCALLOGTIMES\n" +
                "  可额外解锁：GC 子阶段拆解（Mark / Reach / Gather / 活跃对象数）、逐帧 >=25ms 微卡顿、局内表外新着色器 (PSO) 现场编译占比、实时监听秒级落盘。\n\n" +
                "⚠ 重要提醒：排查结束后请务必删除 -alllog（日常开着会增加额外 GC 写盘开销，且单局日志会膨胀到数百 MB–数 GB，具体影响视硬盘与日志量而定）。";
            MessageBox.Show(this, msg, "日志模式说明", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void OnAboutClick(object sender, EventArgs e)
        {
            string msg =
                "晓夕洲GC检测工具 (XiaoXiDeltaGC) v3.2.0\n\n" +
                "【100% 安全与反作弊声明】\n" +
                "• 纯只读磁盘日志解析：仅以共享只读方式读取 DeltaForce\\Saved\\Logs 下的 .log / .zip / .7z / .rar。\n" +
                "• 零进程注入、零 Hook、零内存读写、零驱动加载、零修改游戏文件，完全不触碰 ACE 反作弊。\n\n" +
                "【v3.1.1 更新亮点】\n" +
                "• 移除「游戏加加 481s」「ACE-PBC 3–5 分钟」等写死时间锚点，改用动态滑动窗口检测「后台突发卡顿簇」；\n" +
                "• 清理提示词与诊断文案中的单案例固定耗时描述，统一以实测日志数据为准。\n\n" +
                "【v3.1 更新亮点】\n" +
                "• 深色无边框自定义标题栏、全部加载完成后再统一展示、高辨识度日志切换栏；\n" +
                "• GC 曲线无 30s 周期样本时自动回退至全部对局/全部事件，避免空白误导；\n" +
                "• 硬件与画质体检新增「四套零冲突画质方案」表格（推荐：流送高 / 纹理高 / 过滤极致 / 视距低）。\n\n" +
                "【四大心智入口】\n" +
                "• 体检总览：大白话结论 + 3 维体验速览 + 「先改这几项」行动卡清单；\n" +
                "• 卡顿排查：合并周期卡顿/后台突发卡顿簇、着色器预热占比、非 GC 元凶排行、GC 30s 曲线与逐次明细；\n" +
                "• 帧率与内存：大图主导的局内 FPS 与 UObject/Lua 内存走势（表格默认可折叠）；\n" +
                "• 配置与 AI 助手：3 步向导式 AI 排障、异常优先的硬件/画质体检、内嵌多局对比结论。\n\n" +
                "• 制作参考：《三角洲行动》（天美工作室群旗下琳琅天上工作室 Team Jade，UE4.24 Shipping / DX12）\n" +
                "• 本机 Agent API（仅 127.0.0.1，免令牌）：http://127.0.0.1:19731/api/v1/help";
            MessageBox.Show(this, msg, "关于与安全声明", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void OnDragEnterHandler(object sender, DragEventArgs e)
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                e.Effect = DragDropEffects.Copy;
                _dragOverlay.Visible = true;
                _dragOverlay.BringToFront();
            }
        }

        private void OnDragDropHandler(object sender, DragEventArgs e)
        {
            _dragOverlay.Visible = false;
            var files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files != null && files.Length > 0 && !string.IsNullOrEmpty(files[0]))
            {
                ImportFiles(files);
            }
        }

        private void ImportFiles(string[] files)
        {
            if (files.Length > 0) StartLoadPathAsync(files[0]);
        }

        private void CleanupBeforeExit()
        {
            if (_updateCts != null) { try { _updateCts.Cancel(); } catch { } }
            if (_loadCts != null) { try { _loadCts.Cancel(); } catch { } }
            if (_loadTcs != null) { try { _loadTcs.TrySetResult(false); } catch { } }
            if (_apiServer != null) { try { _apiServer.Dispose(); } catch { } }
            StopLiveMonitor();
            if (_hudForm != null && !_hudForm.IsDisposed) { try { _hudForm.Close(); } catch { } }
        }

        private void StartSilentUpdateCheck()
        {
            var cfg = AppUpdater.LoadConfig();
            if (!cfg.AutoCheckOnStartup || !AppUpdater.IsConfigured(cfg)) return;
            if (_updateCts != null) { try { _updateCts.Cancel(); } catch { } }
            _updateCts = new CancellationTokenSource();
            var ct = _updateCts.Token;

            Task.Run(() =>
            {
                try
                {
                    Task.Delay(2500, ct).Wait(ct);
                    return AppUpdater.CheckForUpdate(cfg, ct);
                }
                catch { return null; }
            }).ContinueWith(t =>
            {
                if (IsDisposed || t.IsFaulted || t.IsCanceled || t.Result == null) return;
                var res = t.Result;
                if (!res.Success || !res.HasUpdate || res.Release == null) return;
                try
                {
                    BeginInvoke((Action)(() =>
                    {
                        if (IsDisposed) return;
                        _latestUpdateResult = res;
                        ShowUpdateBadge(res.Release.Version);
                        _lblStatus.Text = string.Format("发现新版本 v{0}，点击左下角可一键更新", res.Release.Version);
                        if (!string.Equals(cfg.SkippedVersion, res.Release.Version, StringComparison.OrdinalIgnoreCase))
                        {
                            using (var dlg = new UpdateDialog(res, _dpiScale, Icon, CleanupBeforeExit))
                                dlg.ShowDialog(this);
                        }
                    }));
                }
                catch { }
            });
        }

        private void ShowUpdateBadge(string newVersion)
        {
            _btnRailUpdate.Text = "发现新版本";
            _btnRailUpdate.BadgeText = "v" + newVersion;
            _btnRailUpdate.BadgeColor = Theme.WarnAmber;
            _btnRailUpdate.Visible = true;
            LayoutShell();
        }

        private void OnCheckUpdateClick()
        {
            if (_latestUpdateResult != null && _latestUpdateResult.Success && _latestUpdateResult.HasUpdate)
            {
                using (var dlg = new UpdateDialog(_latestUpdateResult, _dpiScale, Icon, CleanupBeforeExit))
                    dlg.ShowDialog(this);
                return;
            }
            var cfg = AppUpdater.LoadConfig();
            if (!AppUpdater.IsConfigured(cfg))
            {
                var notCfg = new UpdateCheckResult { Success = false, NotConfigured = true, CurrentVersion = AppUpdater.CurrentVersion };
                using (var dlg = new UpdateDialog(notCfg, _dpiScale, Icon, CleanupBeforeExit))
                    dlg.ShowDialog(this);
                return;
            }
            _lblStatus.Text = "正在检查新版本...";
            if (_updateCts != null) { try { _updateCts.Cancel(); } catch { } }
            _updateCts = new CancellationTokenSource();
            var ct = _updateCts.Token;

            Task.Run(() => AppUpdater.CheckForUpdate(cfg, ct)).ContinueWith(t =>
            {
                if (IsDisposed) return;
                try
                {
                    BeginInvoke((Action)(() =>
                    {
                        if (IsDisposed) return;
                        var res = t.IsFaulted
                            ? new UpdateCheckResult { Success = false, CurrentVersion = AppUpdater.CurrentVersion, ErrorMessage = t.Exception != null ? t.Exception.GetBaseException().Message : "检查失败" }
                            : t.Result;
                        if (res != null && res.Success && res.HasUpdate && res.Release != null)
                        {
                            _latestUpdateResult = res;
                            ShowUpdateBadge(res.Release.Version);
                        }
                        using (var dlg = new UpdateDialog(res, _dpiScale, Icon, CleanupBeforeExit))
                            dlg.ShowDialog(this);
                    }));
                }
                catch { }
            });
        }

        // ==================== Local Loopback Agent API Control & IAgentHost ====================

        private void StartAgentApi(bool announceStatus)
        {
            if (_apiServer == null) _apiServer = new AgentApiServer(this);
            string err;
            bool ok = _apiServer.Start(_preferredApiPort, _strictApiPort, out err);
            UpdateApiMenuUi();
            if (announceStatus)
            {
                _lblStatus.Text = ok
                    ? ("本机 Agent API 已开启: " + _apiServer.BaseUrl)
                    : ("本机 Agent API 启动失败: " + err);
            }
        }

        private void ToggleAgentApi()
        {
            if (_apiServer != null && _apiServer.IsRunning)
            {
                _apiServer.Stop();
                UpdateApiMenuUi();
                _lblStatus.Text = "本机 Agent API 已关闭";
            }
            else
            {
                StartAgentApi(true);
            }
        }

        private void UpdateApiMenuUi()
        {
            bool up = _apiServer != null && _apiServer.IsRunning;
            if (_miApiToggle != null)
                _miApiToggle.Text = up ? ("本机 Agent API: " + _apiServer.Port + " ●（点击关闭）") : "本机 Agent API: 已关闭（点击开启）";
            if (_miCopyApiUrl != null) _miCopyApiUrl.Enabled = up;
            if (_miCopyApiHelp != null) _miCopyApiHelp.Enabled = up;
            if (_systemAiView != null) _systemAiView.RefreshApiStatusBadge();
        }

        private void OpenAgentApiDoc()
        {
            try
            {
                string docPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "AGENT_API.md");
                if (File.Exists(docPath)) Process.Start(new ProcessStartInfo(docPath) { UseShellExecute = true });
                else if (_apiServer != null && _apiServer.IsRunning) Process.Start(new ProcessStartInfo(_apiServer.BaseUrl + "/api/v1/help") { UseShellExecute = true });
            }
            catch { }
        }

        public T InvokeOnUi<T>(Func<T> func)
        {
            if (IsDisposed || Disposing || !IsHandleCreated) return default(T);
            if (!InvokeRequired) return func();
            return (T)Invoke(func);
        }

        public void InvokeOnUi(Action action)
        {
            if (IsDisposed || Disposing || !IsHandleCreated) return;
            if (!InvokeRequired) { action(); return; }
            Invoke(action);
        }

        public Dictionary<string, object> GetUiStatusSnapshot()
        {
            string tabKey = "overview";
            int legacyIdx = 0;
            if (_activeNav == 1)
            {
                if (_stutterView.ActiveSubIndex == 1) { tabKey = "gc"; legacyIdx = 0; }
                else { tabKey = "jank"; legacyIdx = 2; }
            }
            else if (_activeNav == 2)
            {
                if (_metricsView.ActiveSubIndex == 1) { tabKey = "memory"; legacyIdx = 3; }
                else { tabKey = "fps"; legacyIdx = 1; }
            }
            else if (_activeNav == 3)
            {
                if (_systemAiView.ActiveSubIndex == 1) { tabKey = "hardware"; legacyIdx = 4; }
                else if (_systemAiView.ActiveSubIndex == 2) { tabKey = "compare"; legacyIdx = 6; }
                else { tabKey = "agent"; legacyIdx = 5; }
            }

            GcViewFilter gf = _stutterView.CurrentGcFilter;
            string gcFilterKey = gf == GcViewFilter.GameAll ? "gameAll" : (gf == GcViewFilter.AllEvents ? "all" : "game30s");
            bool hudVisible = _hudForm != null && !_hudForm.IsDisposed && _hudForm.Visible;
            bool hudCt = _hudForm != null && !_hudForm.IsDisposed && _hudForm.ClickThroughEnabled;
            double hudOpacity = (_hudForm != null && !_hudForm.IsDisposed) ? Math.Round(_hudForm.Opacity, 2) : 0.90;
            bool isLive = _liveTailer != null && _liveTailer.IsRunning;

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "app", "XiaoXiDeltaGC" },
                { "nameCn", "晓夕洲GC检测工具" },
                { "version", "3.2.0" },
                { "pid", Process.GetCurrentProcess().Id },
                { "busy", _isBusy },
                { "simpleMode", _simpleMode },
                { "statusText", _lblStatus.Text },
                { "isLiveMonitoring", isLive },
                { "liveLogPath", isLive ? _liveTailer.LogPath : "" },
                { "gameRunning", LogDiscovery.IsGameRunning() },
                { "activeTab", tabKey },
                { "activeTabIndex", legacyIdx },
                { "activeNav", _activeNav },
                { "gcFilter", gcFilterKey },
                { "combatJankOnly", _stutterView.CombatJankOnly },
                { "hudVisible", hudVisible },
                { "hudClickThrough", hudCt },
                { "hudOpacity", hudOpacity },
                { "sourcePath", _lastSourcePath },
                { "sessionCount", _sessions.Count },
                { "selectedSessionIndex", _sessionSwitcher.SelectedIndex },
                { "selectedSessionName", _currentSession != null ? _currentSession.DisplayName : null }
            };
        }

        public List<SessionResult> GetSessionsSnapshot()
        {
            return new List<SessionResult>(_sessions);
        }

        public SessionResult GetSessionSnapshot(int? index)
        {
            if (index.HasValue)
            {
                if (index.Value >= 0 && index.Value < _sessions.Count) return _sessions[index.Value];
                return null;
            }
            return _currentSession;
        }

        public async Task<bool> TriggerAutoScanAsync(int timeoutMs)
        {
            Task<bool> scanTask = InvokeOnUi(() => RunAutoScanInternal(true));
            if (scanTask == null) return false;
            Task done = await Task.WhenAny(scanTask, Task.Delay(Math.Max(1000, timeoutMs))).ConfigureAwait(false);
            return done == scanTask && scanTask.Result;
        }

        public async Task<bool> TriggerLoadPathAsync(string path, int timeoutMs)
        {
            Task<bool> loadTask = InvokeOnUi(() => StartLoadPathInternal(path, true));
            if (loadTask == null) return false;
            Task done = await Task.WhenAny(loadTask, Task.Delay(Math.Max(1000, timeoutMs))).ConfigureAwait(false);
            return done == loadTask && loadTask.Result;
        }

        public bool SelectSessionByIndexOrName(int? index, string name)
        {
            if (_sessions.Count == 0) return false;
            if (index.HasValue)
            {
                if (index.Value < 0 || index.Value >= _sessions.Count) return false;
                _sessionSwitcher.SelectedIndex = index.Value;
                return true;
            }
            if (!string.IsNullOrWhiteSpace(name))
            {
                for (int i = 0; i < _sessions.Count; i++)
                {
                    if (string.Equals(_sessions[i].DisplayName, name, StringComparison.OrdinalIgnoreCase))
                    {
                        _sessionSwitcher.SelectedIndex = i;
                        return true;
                    }
                }
                for (int i = 0; i < _sessions.Count; i++)
                {
                    if (_sessions[i].DisplayName != null && _sessions[i].DisplayName.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        _sessionSwitcher.SelectedIndex = i;
                        return true;
                    }
                }
            }
            return false;
        }

        public bool SwitchTabByNameOrIndex(string tabName, int? index)
        {
            string t = (tabName ?? "").Trim().ToLowerInvariant();
            if (index.HasValue && string.IsNullOrEmpty(t)) t = index.Value.ToString();

            if (t == "overview" || t == "home") { ShowNav(0); return true; }
            if (t == "gc" || t == "0") { NavigateTo(1, 1); return true; }
            if (t == "fps" || t == "1") { NavigateTo(2, 0); return true; }
            if (t == "jank" || t == "culprits" || t == "spikes" || t == "stutter" || t == "2") { NavigateTo(1, 0); return true; }
            if (t == "events") { NavigateTo(1, 2); return true; }
            if (t == "memory" || t == "mem" || t == "uobject" || t == "3") { NavigateTo(2, 1); return true; }
            if (t == "hardware" || t == "hw" || t == "render" || t == "4") { NavigateTo(3, 1); return true; }
            if (t == "agent" || t == "ai" || t == "prompt" || t == "copilot" || t == "5") { NavigateTo(3, 0); return true; }
            if (t == "compare" || t == "6") { NavigateTo(3, 2); return true; }
            return false;
        }

        public void SetFilters(string gcFilter, bool? combatJankOnly)
        {
            GcViewFilter? gf = null;
            if (!string.IsNullOrWhiteSpace(gcFilter))
            {
                string f = gcFilter.Trim().ToLowerInvariant();
                if (f == "game30s" || f == "periodic30s") gf = GcViewFilter.GamePeriodic30s;
                else if (f == "gameall" || f == "game") gf = GcViewFilter.GameAll;
                else if (f == "all") gf = GcViewFilter.AllEvents;
            }
            _stutterView.SetFilters(gf, combatJankOnly);
        }

        public Dictionary<string, object> ControlLiveMonitor(string action, string path)
        {
            string act = (action ?? "start").Trim().ToLowerInvariant();
            if (act == "stop")
            {
                StopLiveMonitor();
                return new Dictionary<string, object> { { "ok", true }, { "isLiveMonitoring", false }, { "liveLogPath", "" } };
            }

            string target = null;
            if (!string.IsNullOrWhiteSpace(path))
            {
                if (File.Exists(path)) target = path;
                else if (Directory.Exists(path)) target = LogDiscovery.FindLiveLogFile(path);
            }
            if (string.IsNullOrEmpty(target)) target = LogDiscovery.FindLiveLogFile(_lastSourcePath);
            if (string.IsNullOrEmpty(target))
            {
                var dirs = LogDiscovery.AutoDetectLogDirs();
                if (dirs.Count > 0) target = LogDiscovery.FindLiveLogFile(dirs[0]);
            }
            if (string.IsNullOrEmpty(target))
            {
                return new Dictionary<string, object>
                {
                    { "ok", false },
                    { "error", "未自动找到可实时监听的 DeltaForce.log，请传入 path 参数指定日志路径" },
                    { "isLiveMonitoring", false },
                    { "liveLogPath", "" }
                };
            }
            StartLiveOnFile(target);
            return new Dictionary<string, object> { { "ok", true }, { "isLiveMonitoring", true }, { "liveLogPath", target } };
        }

        public Dictionary<string, object> ControlHud(bool? visible, bool? clickThrough, double? opacity)
        {
            if ((visible.HasValue && visible.Value) || clickThrough.HasValue || opacity.HasValue)
                EnsureHudCreated();

            if (_hudForm != null && !_hudForm.IsDisposed)
            {
                if (opacity.HasValue) _hudForm.Opacity = Math.Max(0.35, Math.Min(1.0, opacity.Value));
                if (clickThrough.HasValue) _hudForm.SetClickThrough(clickThrough.Value);
                if (visible.HasValue)
                {
                    if (visible.Value)
                    {
                        _hudForm.UpdateData(_currentSession, _liveTailer != null && _liveTailer.IsRunning, LogDiscovery.IsGameRunning());
                        if (!_hudForm.Visible) _hudForm.Show();
                    }
                    else
                    {
                        _hudForm.Hide();
                    }
                }
                _btnUnclickHud.Visible = _hudForm.Visible && _hudForm.ClickThroughEnabled;
                _btnRailHud.IsActive = _hudForm.Visible;
                _btnRailHud.Invalidate();
                LayoutShell();
            }

            bool isVis = _hudForm != null && !_hudForm.IsDisposed && _hudForm.Visible;
            bool isCt = _hudForm != null && !_hudForm.IsDisposed && _hudForm.ClickThroughEnabled;
            double curOp = (_hudForm != null && !_hudForm.IsDisposed) ? Math.Round(_hudForm.Opacity, 2) : 0.90;
            return new Dictionary<string, object> { { "ok", true }, { "visible", isVis }, { "clickThrough", isCt }, { "opacity", curOp } };
        }

        public string ExportArtifact(string kind, string outputPath)
        {
            string fullPath = Path.GetFullPath(outputPath);
            string dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);

            string k = (kind ?? "md").Trim().ToLowerInvariant();
            if (k == "md")
            {
                if (_currentSession == null) throw new InvalidOperationException("当前没有已加载的日志会话");
                File.WriteAllText(fullPath, ReportExporter.BuildSessionMarkdown(_currentSession), new UTF8Encoding(false));
            }
            else if (k == "compare_md")
            {
                if (_sessions.Count == 0) throw new InvalidOperationException("当前没有已加载的日志会话");
                File.WriteAllText(fullPath, ReportExporter.BuildComparisonMarkdown(_sessions), new UTF8Encoding(false));
            }
            else if (k == "csv")
            {
                if (_currentSession == null) throw new InvalidOperationException("当前没有已加载的日志会话");
                ReportExporter.ExportCsv(_currentSession, fullPath);
            }
            else if (k == "png_gc")
            {
                if (_currentSession == null) throw new InvalidOperationException("当前没有已加载的日志会话");
                _stutterView.GcChart.ExportToPng(fullPath, 1400, 520);
            }
            else if (k == "png_fps")
            {
                if (_currentSession == null) throw new InvalidOperationException("当前没有已加载的日志会话");
                _metricsView.FpsChart.ExportToPng(fullPath, 1400, 520);
            }
            else if (k == "png_mem")
            {
                if (_currentSession == null) throw new InvalidOperationException("当前没有已加载的日志会话");
                _metricsView.MemoryChart.ExportToPng(fullPath, 1400, 520);
            }
            else if (k == "png_hud" || k == "png_main")
            {
                byte[] png = CaptureScreenshotPng(k == "png_hud" ? "hud" : "main");
                if (png == null || png.Length == 0) throw new InvalidOperationException("目标窗口未显示，无法导出截图: " + k);
                File.WriteAllBytes(fullPath, png);
            }
            else
            {
                throw new ArgumentException("不支持的导出类型 kind: " + kind);
            }
            _lblStatus.Text = "API 已导出: " + fullPath;
            return fullPath;
        }

        public byte[] CaptureScreenshotPng(string target)
        {
            string t = (target ?? "main").Trim().ToLowerInvariant();
            Form frm = (t == "hud") ? (Form)_hudForm : (Form)this;
            if (frm == null || frm.IsDisposed || !frm.Visible || frm.Width <= 0 || frm.Height <= 0)
                return null;
            using (var bmp = new Bitmap(frm.Width, frm.Height))
            {
                frm.DrawToBitmap(bmp, new Rectangle(0, 0, frm.Width, frm.Height));
                using (var ms = new MemoryStream())
                {
                    bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                    return ms.ToArray();
                }
            }
        }

        public void ControlWindow(string action)
        {
            string act = (action ?? "focus").Trim().ToLowerInvariant();
            if (act == "minimize") WindowState = FormWindowState.Minimized;
            else if (act == "close")
            {
                Task.Delay(120).ContinueWith(_ =>
                {
                    if (!IsDisposed) { try { BeginInvoke((Action)(() => Close())); } catch { } }
                });
            }
            else
            {
                if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
                Show();
                Activate();
                BringToFront();
            }
        }

        private static Icon CreateAppIcon()
        {
            try
            {
                IntPtr hMod = GetModuleHandle(null);
                IntPtr hIcon = LoadImage(hMod, (IntPtr)32512, 1, 0, 0, 0x00000040);
                if (hIcon != IntPtr.Zero) return Icon.FromHandle(hIcon);
            }
            catch { }
            try
            {
                var assoc = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
                if (assoc != null) return assoc;
            }
            catch { }
            using (var bmp = new Bitmap(32, 32))
                return Icon.FromHandle(bmp.GetHicon());
        }
    }
}


