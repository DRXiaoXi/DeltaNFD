using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace XiaoXiDeltaGC
{
    internal sealed class OverviewView : Panel
    {
        private readonly float _dpi;
        private int S(int px) { return (int)Math.Round(px * _dpi); }

        private readonly ToolTip _toolTip;
        private readonly RoundedCardPanel _heroCard;
        private readonly StatusPillLabel _pillVerdict;
        private readonly Label _lblVerdictTitle, _lblVerdictSub, _lblContext;
        private readonly FlatButton _btnAskAi, _btnCopyReport;

        private readonly RoundedCardPanel[] _kpiCards = new RoundedCardPanel[3];
        private readonly Label[] _kpiTitles = new Label[3];
        private readonly StatusPillLabel[] _kpiPills = new StatusPillLabel[3];
        private readonly Label[] _kpiVals = new Label[3];
        private readonly Label[] _kpiSubs = new Label[3];
        private readonly HintBadge[] _kpiHints = new HintBadge[3];
        private readonly QuickCardModel[] _kpiModels = new QuickCardModel[3];

        private readonly Label _lblActionHeader;
        private readonly Panel _pnlPriorityHost;
        private readonly CollapsibleSection _secHealthy;
        private readonly Panel _pnlHealthyHost;

        private readonly RoundedCardPanel _hwStrip;
        private readonly Label _lblHwStrip;
        private readonly FlatButton _btnHwJump;

        private SessionResult _session;
        private bool _simpleMode = true;
        private readonly Action<ActionCardItem> _onAction;
        private readonly Action<int, int> _onNavigate;
        private readonly Action _onCopyReport;
        private readonly Action _onAskAi;

        public OverviewView(
            float dpiScale,
            ToolTip sharedTip,
            Action<ActionCardItem> onAction,
            Action<int, int> onNavigate,
            Action onCopyReport,
            Action onAskAi)
        {
            _dpi = Math.Max(1.0f, dpiScale);
            _toolTip = sharedTip;
            _onAction = onAction;
            _onNavigate = onNavigate;
            _onCopyReport = onCopyReport;
            _onAskAi = onAskAi;

            BackColor = Theme.BgDark;
            AutoScroll = true;
            UxThemeHelper.ApplyDarkScrollbars(this);

            // 1. Hero verdict card
            _heroCard = new RoundedCardPanel { FillColor = Theme.CardBg, CornerRadius = 12, LeftAccentColor = Theme.AccentCyan };
            _pillVerdict = new StatusPillLabel();
            _pillVerdict.SetStatus("等待载入", Theme.AccentCyan);
            _lblVerdictTitle = new Label
            {
                Text = "正在等待日志分析...",
                ForeColor = Theme.TextPrimary,
                Font = new Font("Microsoft YaHei UI", 12.0f, FontStyle.Bold),
                UseMnemonic = false
            };
            _lblVerdictSub = new Label
            {
                Text = "",
                ForeColor = Theme.TextSecondary,
                Font = new Font("Microsoft YaHei UI", 8.8f),
                UseMnemonic = false
            };
            _lblContext = new Label
            {
                Text = "",
                ForeColor = Theme.TextMuted,
                Font = new Font("Microsoft YaHei UI", 8.0f),
                AutoEllipsis = true,
                UseMnemonic = false
            };

            _btnAskAi = new FlatButton
            {
                Text = "发给 AI 深查",
                NormalColor = Theme.SoftPurpleBg,
                HoverColor = Color.FromArgb(55, 40, 88),
                BorderColor = Color.FromArgb(130, Theme.AccentPurple.R, Theme.AccentPurple.G, Theme.AccentPurple.B),
                HoverBorderColor = Theme.AccentPurple,
                ForeColor = Theme.AccentPurple,
                Font = new Font("Microsoft YaHei UI", 8.8f, FontStyle.Bold),
                CornerRadius = 8
            };
            _btnAskAi.Click += (s, e) => { if (_onAskAi != null) _onAskAi(); };

            _btnCopyReport = new FlatButton
            {
                Text = "复制报告",
                NormalColor = Theme.BtnNeutral,
                HoverColor = Theme.BtnNeutralHover,
                BorderColor = Theme.BorderStrong,
                ForeColor = Theme.TextPrimary,
                Font = new Font("Microsoft YaHei UI", 8.6f, FontStyle.Bold),
                CornerRadius = 8
            };
            _btnCopyReport.Click += (s, e) => { if (_onCopyReport != null) _onCopyReport(); };

            _heroCard.Controls.AddRange(new Control[] { _pillVerdict, _lblVerdictTitle, _lblVerdictSub, _lblContext, _btnAskAi, _btnCopyReport });
            Controls.Add(_heroCard);

            // 2. Three big experience summary cards
            for (int i = 0; i < 3; i++)
            {
                int idx = i;
                var card = new RoundedCardPanel { FillColor = Theme.CardBg, CornerRadius = 11, TopAccentColor = Theme.CardBorder, Cursor = Cursors.Hand };
                var title = new Label { ForeColor = Theme.TextSecondary, Font = new Font("Microsoft YaHei UI", 8.8f, FontStyle.Bold), AutoEllipsis = true, Cursor = Cursors.Hand };
                var pill = new StatusPillLabel { Cursor = Cursors.Hand };
                var hint = new HintBadge(_toolTip, "");
                var val = new Label { ForeColor = Theme.TextPrimary, Font = new Font("Consolas", 20.5f, FontStyle.Bold), AutoEllipsis = true, Cursor = Cursors.Hand };
                var sub = new Label { ForeColor = Theme.TextSecondary, Font = new Font("Microsoft YaHei UI", 8.2f), AutoEllipsis = true, UseMnemonic = false, Cursor = Cursors.Hand };

                EventHandler go = (s, e) =>
                {
                    var km = _kpiModels[idx];
                    if (km != null && _onNavigate != null) _onNavigate(km.TargetNav, km.TargetSub);
                };
                card.Click += go;
                title.Click += go;
                pill.Click += go;
                val.Click += go;
                sub.Click += go;

                card.Controls.AddRange(new Control[] { title, hint, pill, val, sub });
                _kpiCards[i] = card;
                _kpiTitles[i] = title;
                _kpiPills[i] = pill;
                _kpiHints[i] = hint;
                _kpiVals[i] = val;
                _kpiSubs[i] = sub;
                Controls.Add(card);
            }

            // 3. Priority action cards
            _lblActionHeader = new Label
            {
                Text = "先改这几项（按影响程度排序）",
                ForeColor = Theme.TextPrimary,
                Font = new Font("Microsoft YaHei UI", 10.0f, FontStyle.Bold)
            };
            Controls.Add(_lblActionHeader);

            _pnlPriorityHost = new Panel { BackColor = Theme.BgDark };
            Controls.Add(_pnlPriorityHost);

            // 4. Collapsible healthy/info items
            _secHealthy = new CollapsibleSection("已达标 / 常规提示", false, _dpi);
            _pnlHealthyHost = new Panel { Dock = DockStyle.Fill, BackColor = Theme.BgDark };
            _secHealthy.Body.Controls.Add(_pnlHealthyHost);
            _secHealthy.ExpandedChanged += (s, e) => LayoutAll();
            Controls.Add(_secHealthy);

            // 5. Bottom 1-line hardware quick strip
            _hwStrip = new RoundedCardPanel { FillColor = Theme.CardBg, CornerRadius = 9, BorderColor = Theme.CardBorder };
            _lblHwStrip = new Label
            {
                Text = "硬件信息待读取",
                ForeColor = Theme.TextSecondary,
                Font = new Font("Microsoft YaHei UI", 8.4f),
                TextAlign = ContentAlignment.MiddleLeft,
                AutoEllipsis = true,
                UseMnemonic = false
            };
            _btnHwJump = new FlatButton
            {
                Text = "查看完整硬件与画质  >",
                NormalColor = Color.Transparent,
                HoverColor = Theme.CardBgAlt,
                BorderColor = Color.Transparent,
                HoverBorderColor = Theme.CardBorder,
                ForeColor = Theme.AccentCyan,
                Font = new Font("Microsoft YaHei UI", 8.3f, FontStyle.Bold)
            };
            _btnHwJump.Click += (s, e) => { if (_onNavigate != null) _onNavigate(3, 1); };
            _hwStrip.Controls.AddRange(new Control[] { _lblHwStrip, _btnHwJump });
            Controls.Add(_hwStrip);

            Resize += (s, e) => LayoutAll();
        }

        public void UpdateView(SessionResult session, bool simpleMode)
        {
            _session = session;
            _simpleMode = simpleMode;
            if (session == null) return;

            var model = UiSummaryBuilder.BuildOverview(session, simpleMode);

            // Hero card
            Color vc = Theme.ColorForHealth(model.OverallHealth);
            _heroCard.LeftAccentColor = vc;
            _pillVerdict.SetStatus(model.VerdictBadge, vc);
            _lblVerdictTitle.Text = model.VerdictHeadline;
            _lblVerdictSub.Text = model.VerdictSubtitle;
            _lblContext.Text = model.ContextLine;
            _heroCard.Invalidate();

            // 3 Quick cards
            for (int i = 0; i < 3; i++)
            {
                if (i >= model.Cards.Count) continue;
                var cm = model.Cards[i];
                _kpiModels[i] = cm;
                _kpiCards[i].TopAccentColor = cm.Accent;
                _kpiTitles[i].Text = simpleMode ? cm.TitleSimple : cm.TitlePro;
                _kpiPills[i].SetStatus(cm.BadgeText, cm.Accent);
                _kpiHints[i].SetTip(cm.HintText);
                _kpiVals[i].Text = cm.ValueText;
                _kpiVals[i].ForeColor = cm.Accent;
                _kpiSubs[i].Text = simpleMode ? cm.SubSimple : cm.SubPro;
                _kpiCards[i].Invalidate();
            }

            // Priority actions
            _pnlPriorityHost.SuspendLayout();
            _pnlPriorityHost.Controls.Clear();
            if (model.PriorityActions.Count == 0)
            {
                _lblActionHeader.Text = "体检建议";
                var okCard = new ActionCardControl(new ActionCardItem
                {
                    Severity = HealthLevel.Excellent,
                    CategoryTag = "状态极佳",
                    ShortTitle = "没有发现需要立刻修改的设置",
                    PlainDetail = "你的核心线程、贴图流送池、着色器和外设状态都很健康。可以放心游玩，或展开下方查看已检查项目。",
                    ActionLabel = "展开卡顿排查",
                    ActionTarget = "stutter_overview",
                    IsActionable = true
                }, _dpi, _onAction);
                _pnlPriorityHost.Controls.Add(okCard);
            }
            else
            {
                _lblActionHeader.Text = string.Format("先改这几项（共 {0} 项建议，按影响排序）", model.PriorityActions.Count);
                foreach (var act in model.PriorityActions)
                {
                    var card = new ActionCardControl(act, _dpi, _onAction);
                    _pnlPriorityHost.Controls.Add(card);
                }
            }
            _pnlPriorityHost.ResumeLayout(true);

            // Healthy / routine items inside collapsible section
            _pnlHealthyHost.SuspendLayout();
            _pnlHealthyHost.Controls.Clear();
            foreach (var hi in model.HealthyItems)
            {
                var card = new ActionCardControl(hi, _dpi, _onAction);
                _pnlHealthyHost.Controls.Add(card);
            }
            _pnlHealthyHost.ResumeLayout(true);
            _secHealthy.Visible = model.HealthyItems.Count > 0;
            _secHealthy.SetHeader("已达标 / 常规提示", model.HealthyItems.Count + " 项", Theme.AccentGreen);

            _lblHwStrip.Text = "本机速览：  " + model.HardwareQuickLine;

            LayoutAll();
        }

        public void LayoutAll()
        {
            if (Width <= 40) return;
            SuspendLayout();
            int padX = S(18);
            int padY = S(14);
            int gap = S(12);
            int availW = Math.Max(S(460), ClientSize.Width - padX * 2);

            int y = padY + AutoScrollPosition.Y;

            // 1. Hero card
            int btnAiW = S(116);
            int btnCpW = S(88);
            int rightBtnsW = btnAiW + btnCpW + S(8) + S(24);
            int heroTextW = Math.Max(S(240), availW - rightBtnsW - S(18));

            _pillVerdict.Location = new Point(S(18), S(14));
            _lblContext.SetBounds(_pillVerdict.Right + S(10), S(16), Math.Max(S(120), heroTextW - _pillVerdict.Width - S(10)), S(18));

            Size titlePref = TextRenderer.MeasureText(_lblVerdictTitle.Text, _lblVerdictTitle.Font, new Size(heroTextW, int.MaxValue), TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
            int titleH = Math.Max(S(26), titlePref.Height + S(4));
            _lblVerdictTitle.SetBounds(S(18), S(40), heroTextW, titleH);

            Size subPref = TextRenderer.MeasureText(_lblVerdictSub.Text, _lblVerdictSub.Font, new Size(heroTextW, int.MaxValue), TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
            int subH = Math.Max(S(18), subPref.Height + S(4));
            _lblVerdictSub.SetBounds(S(18), S(42) + titleH, heroTextW, subH);

            int heroH = Math.Max(S(102), S(42) + titleH + subH + S(16));
            _heroCard.SetBounds(padX, y, availW, heroH);
            int btnY = (heroH - S(34)) / 2;
            _btnCopyReport.SetBounds(availW - btnCpW - S(16), btnY, btnCpW, S(34));
            _btnAskAi.SetBounds(availW - btnCpW - btnAiW - S(24), btnY, btnAiW, S(34));
            y += heroH + gap;

            // 2. Three equal experience summary cards
            int kpiH = S(122);
            int cardW = (availW - gap * 2) / 3;
            for (int i = 0; i < 3; i++)
            {
                int cx = padX + i * (cardW + gap);
                int cw = (i == 2) ? (padX + availW - cx) : cardW;
                var c = _kpiCards[i];
                c.SetBounds(cx, y, cw, kpiH);

                var pill = _kpiPills[i];
                pill.Location = new Point(Math.Max(S(16), cw - pill.Width - S(12)), S(12));
                var hint = _kpiHints[i];
                int titleMaxW = Math.Max(S(60), pill.Left - S(38));
                Size tSz = TextRenderer.MeasureText(_kpiTitles[i].Text, _kpiTitles[i].Font);
                int actualTW = Math.Min(titleMaxW, tSz.Width + S(4));
                _kpiTitles[i].SetBounds(S(14), S(14), actualTW, S(19));
                hint.Location = new Point(_kpiTitles[i].Right + S(2), S(13));
                _kpiVals[i].SetBounds(S(13), S(38), cw - S(26), S(34));
                _kpiSubs[i].SetBounds(S(14), S(75), cw - S(28), S(36));
            }
            y += kpiH + S(18);

            // 3. Priority action cards
            _lblActionHeader.SetBounds(padX, y, availW, S(24));
            y += S(28);

            int py = 0;
            foreach (Control ctrl in _pnlPriorityHost.Controls)
            {
                var ac = ctrl as ActionCardControl;
                if (ac != null)
                {
                    ac.Location = new Point(0, py);
                    ac.LayoutForWidth(availW);
                    py += ac.Height + S(8);
                }
            }
            _pnlPriorityHost.SetBounds(padX, y, availW, Math.Max(S(10), py));
            y += _pnlPriorityHost.Height + S(8);

            // 4. Collapsible healthy items
            if (_secHealthy.Visible)
            {
                int hy = S(6);
                foreach (Control ctrl in _pnlHealthyHost.Controls)
                {
                    var ac = ctrl as ActionCardControl;
                    if (ac != null)
                    {
                        ac.Location = new Point(0, hy);
                        ac.LayoutForWidth(availW);
                        hy += ac.Height + S(8);
                    }
                }
                _secHealthy.ExpandedBodyHeight = Math.Max(S(40), hy);
                int secH = _secHealthy.DesiredHeight();
                _secHealthy.SetBounds(padX, y, availW, secH);
                y += secH + S(12);
            }

            // 5. Compact hardware quick strip
            int stripH = S(42);
            int jumpW = S(156);
            _hwStrip.SetBounds(padX, y, availW, stripH);
            _btnHwJump.SetBounds(availW - jumpW - S(8), S(6), jumpW, S(30));
            _lblHwStrip.SetBounds(S(14), S(6), Math.Max(S(140), availW - jumpW - S(28)), S(30));
            y += stripH + S(18);

            AutoScrollMinSize = new Size(0, y - AutoScrollPosition.Y);
            ResumeLayout(true);
        }
    }
}
