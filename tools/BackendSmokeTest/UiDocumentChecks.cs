using System.Xml.Linq;

internal static class UiDocumentChecks
{
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly XNamespace Ui = "using:DeltaNFD.Controls";
    internal static void Run(string? baseline)
    {
        var configured = Environment.GetEnvironmentVariable("DELTANFD_UI_SOURCE_ROOT");
        var root = string.IsNullOrWhiteSpace(configured) ? new DirectoryInfo(AppContext.BaseDirectory) : new DirectoryInfo(Path.GetFullPath(configured));
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "DeltaNFD.sln")))
            root = string.IsNullOrWhiteSpace(configured) ? root.Parent : null;
        if (root is null) throw new Exception("Repository unavailable");
        var app = Path.Combine(root.FullName, "src/DeltaNFD"); var count = 0;
        void Check(bool ok, string label) { if (!ok) throw new Exception(label); count++; }
        XElement Page(string name) => XElement.Load(Path.Combine(app, "Views", name + ".xaml"));
        static XElement Text(XElement page, string text) => page.Descendants().Single(e => e.Name.LocalName == "TextBlock" && (string?)e.Attribute("Text") == text);
        static string Tip(XElement element) => (string?)element.Attribute(Ui + "HelpTip.Text") ?? "";
        static bool VisibleText(XElement page, string text) => page.Descendants().Any(e => (string?)e.Attribute("Text") == text);
        var frame = Page("FramePage");
        Check(!VisibleText(frame, "当前状态") && !frame.ToString().Contains("FrameSrv.StatusText"), "frame generic status card removed");
        Check(!VisibleText(frame, "开启后执行所选功能；关闭后停止守护并恢复可还原的临时设置。"), "frame mode secondary description removed");
        Check(Tip(Text(frame, "自动内存回收")) == "内存持续高压时回收后台应用的工作集，退出帧格后停止。", "memory visible description replaces old help body");
        Check(!VisibleText(frame, "内存持续高压时回收后台应用的工作集，退出帧格后停止。"), "memory duplicate description removed");
        Check(Tip(Text(frame, "CPU 优先级")).Contains("影响输入响应") && Tip(Text(frame, "IO 优先级")).Contains("系统限制"), "priority warnings are available on the two relevant controls");
        Check(!VisibleText(frame, "实时 CPU 优先级可能影响输入响应；IO 高优先级可能受系统限制而未生效。"), "duplicate priority warning row removed");
        var dwm = frame.Descendants().Single(e => ((string?)e.Attribute("Text"))?.Contains("x:Bind DwmStatusText") == true);
        Check(((string?)dwm.Attribute("Visibility"))?.Contains("FrameSrv.DwmRestartOnGameStart") == true, "DWM disabled label is hidden without removing enabled status");
        var dwmTip = Tip(Text(frame, "目标游戏启动时重启 DWM"));
        Check(dwmTip.Contains("默认启动满 5 秒") && dwmTip.Contains("自动尝试重启一次")
            && dwmTip.Contains("屏幕可能短暂闪烁"), "DWM startup timing and display warning are shown in help");
        Check(Tip(Text(frame, "电源计划锁定")).Contains("PowerLockHelpText"), "power lock description moved to live help");
        Check(!VisibleText(frame, "关闭游戏进程的 EcoQoS 节能，退出帧格时恢复原值。"), "game power duplicate note removed");
        Check(!frame.ToString().Contains("x:Bind ForegroundStatusText"), "foreground configuration status removed");
        Check(!VisibleText(frame, "帧格期间切换为前台优先调度，退出时还原原值。"), "foreground duplicate note removed");
        Check(!VisibleText(frame, "帧格期间关闭网卡、USB 与 PCIe 省电，减少唤醒延迟；笔记本耗电会略增。"), "power-save header note removed");

        var displayLinks = frame.Descendants(Ui + "FrameDisplayLinksPanel").Single();
        var console = frame.Descendants().Single(e => (string?)e.Attribute(X + "Name") == "FrameSessionConsole");
        var picker = frame.Descendants(Ui + "DeskSectionPicker").Single();
        var workspace = displayLinks.Parent!;
        Check(((string?)picker.Attribute("Labels"))?.Split('|') is ["常用功能", "性能与调度", "桌面与电源", "颜色与显示联动"]
            && (string?)picker.Attribute("SelectedIndex") is null or "0"
            && (string?)workspace.Attribute(Ui + "DeskSectionPicker.Index") == "3"
            && (string?)workspace.Attribute(Ui + "DeskSectionPicker.Owner") == "{Binding ElementName=FrameSectionPicker}"
            && (string?)workspace.Parent?.Attribute(X + "Name") == "FrameSectionHost",
            "display choices use the fourth workspace, collapsed on the default tab");
        Check(console.Descendants(Ui + "HomeFrameSwitch").Count() == 1 && !console.Descendants().Contains(displayLinks)
            && console.Descendants().Any(e => (string?)e.Attribute("Click") == "ReviewPowerBackup_Click"),
            "frame switch and power recovery stay outside the display workspace");
        var system = Page("SystemOptimizePage");
        var actions = system.Descendants().Single(e => (string?)e.Attribute(X + "Name") == "SystemActions");
        var sections = actions.Descendants().Where(e => (string?)e.Attribute(X + "Name") is "SystemOverview" or "SystemChecklist").ToArray();
        Check((string?)actions.Attribute("Visibility") == "Collapsed" && (string?)actions.Attribute("IsEnabled") == "False"
            && sections.Length == 2 && sections[0].Parent == sections[1].Parent
            && sections.All(e => e.Attribute(Ui + "DeskSectionPicker.Index") is null && e.Attribute("Visibility") is null)
            && !actions.Descendants(Ui + "DeskSectionPicker").Any(),
            "one load gate reveals recovery and settings together");
        var linkPanel = XElement.Load(Path.Combine(app, "Controls", "FrameDisplayLinksPanel.xaml"));
        var savedRows = linkPanel.Descendants().Single(e => (string?)e.Attribute(X + "Name") == "FrameLinksSelection");
        var sourceLinks = linkPanel.Descendants().Where(e => e.Name.LocalName == "MenuFlyoutItem").ToArray();
        var itemToggles = linkPanel.Descendants().Where(e => e.Name.LocalName is "ToggleSwitch" or "CheckBox").ToArray();
        Check((string?)savedRows.Attribute("TextWrapping") == "Wrap" && (string?)savedRows.Attribute("AutomationProperties.LiveSetting") == "Polite"
            && sourceLinks.Where(e => e.Attribute("Tag") != null).Select(e => (string?)e.Attribute("Tag")).SequenceEqual(["resolution", "crosshair", "calibration"])
            && sourceLinks.Where(e => e.Attribute("Tag") != null).All(e => (string?)e.Attribute("Click") == "OpenSetting_Click")
            && sourceLinks.Count(e => e.Attribute("Tag") == null && (string?)e.Attribute("Click") == "OpenSources_Click") == 1,
            "one readable live summary, three exact editor deep links and a general source-editor entry even when nothing is registered");
        Check(itemToggles.Length == 3 && itemToggles.Select(e => (string?)e.Attribute(X + "Name")).ToHashSet().SetEquals(["FrameResolutionToggle", "FrameReticleToggle", "FrameCalibrationToggle"])
            && itemToggles.All(e => e.Name.LocalName == "ToggleSwitch" && e.Attribute("AutomationProperties.Name") is not null && (string?)e.Attribute("Toggled") == "Participation_Toggled"
                && e.AncestorsAndSelf().Any(a => (string?)a.Attribute("Visibility") == "Collapsed")),
            "only registered sources can expose three independently named native participation switches; no speculative control before the first read");

        var nav = XElement.Load(Path.Combine(app, "MainWindow.xaml"));
        var rootMenu = nav.Descendants().Single(e => e.Name.LocalName == "NavigationView.MenuItems");
        var roots = rootMenu.Elements().Where(e => e.Name.LocalName == "NavigationViewItem").ToArray();
        var headers = rootMenu.Elements().Where(e => e.Name.LocalName == "NavigationViewItemHeader").Select(e => (string?)e.Attribute("Content")).ToArray();
        (string?, string?) RouteLabel(XElement e) => ((string?)e.Attribute("Tag"), (string?)e.Attribute("Content"));
        Check(headers.SequenceEqual(["常用开始", "帧率与调度", "画面与显卡", "游戏与组件", "工具", "系统与恢复", "拓展插件"]),
            "fully expanded rail presents all seven named sections with no collapsed accordion");
        var footers = nav.Descendants().Single(e => e.Name.LocalName == "NavigationView.FooterMenuItems");
        Check(footers.Elements().Select(RouteLabel).SequenceEqual([("settings", "软件设置"), ("helpdesk", "帮助与反馈")])
            && (string?)footers.Elements().First().Attribute(X + "Name") == "SettingsNavItem"
            && nav.Descendants().Count(e => (string?)e.Attribute("Tag") == "settings") == 1
            && (bool?)rootMenu.Parent!.Attribute("IsSettingsVisible") == false
            && !nav.Descendants().Any(e => (string?)e.Attribute(X+"Name") == "ClassicToolsNavigationItem" || (string?)e.Attribute("Content") == "经典目录"),
            "the bottom rail owns one custom Settings route above Help, with no built-in duplicate");
        static XElement? Icon(XElement e) => e.Elements().SingleOrDefault(p => p.Name.LocalName == "NavigationViewItem.Icon")?.Elements().SingleOrDefault();
        var searchLeaf = roots[0];
        Check(RouteLabel(searchLeaf) == ("toolsdesk", "搜索工具") && (string?)searchLeaf.Attribute("AutomationProperties.AcceleratorKey") == "Ctrl+K"
            && roots.All(e => !e.Elements().Any(p => p.Name.LocalName == "NavigationViewItem.MenuItems")),
            "search leaf sits at the top of the expanded rail and every built-in destination is directly visible with zero collapsed groups");
        string[] expectedRootTags = ["toolsdesk", "dashboard", "frame", "playdesk", "rtss", "lab", "clock", "color-display", "nvsettings", "shader", "spoof", "gamemods", "runtime", "ace", "fsr4", "deltagc", "system", "process", "historydesk", "plugins"];
        Check(roots.Select(e => (string?)e.Attribute("Tag")).SequenceEqual(expectedRootTags),
            "every built-in hub and all sixteen tools appear once in exact expanded order");
        var leaves = roots.Where(e => PlayerDeskChecks.BuiltInTags.Contains((string?)e.Attribute("Tag") ?? "")).ToArray();
        var frameLink = roots.Single(e => (string?)e.Attribute("Tag") == "frame");
        Check(leaves.Length == 16 && leaves.Select(e => (string?)e.Attribute("Tag")).ToHashSet().SetEquals(PlayerDeskChecks.BuiltInTags)
            && DeltaNFD.Services.PlayerDeskCatalog.Resolve("toolsdesk")!.Groups.SelectMany(g => g.Entries).Select(e => e.Tag).ToHashSet().SetEquals(PlayerDeskChecks.BuiltInTags),
            "the expanded rail and search both reach all sixteen tools exactly once");
        Check(frameLink.Attribute("ToolTipService.ToolTip") != null && frameLink.Attribute("AutomationProperties.HelpText") != null
            && nav.Descendants().Count(e => (string?)e.Attribute("Tag") == "frame") == 1,
            "the expanded rail keeps one labeled Frame destination without duplicating it");
        var contours = PlayerDeskSources.Member(PlayerDeskSources.Code(Path.Combine(app, "Controls/DeskToolIcons.cs")), "Contour");
        foreach (var item in nav.Descendants().Where(e => e.Name.LocalName == "NavigationViewItem"))
        {
            var icon = Icon(item); var key = (string?)icon?.Attribute(Ui + "DeskToolIcons.Key");
            Check(icon?.Name.LocalName == "PathIcon" && key is not null && System.Text.RegularExpressions.Regex.IsMatch(contours, "(?m)^\\s*(?:\"[^\"]+\" or )*\"" + System.Text.RegularExpressions.Regex.Escape(key) + "\"(?: or \"[^\"]+\")* =>")
                && (item == searchLeaf ? key == "search" : item.Attribute("Tag") is not { } tag || key == tag.Value),
                "static navigation item has its own labeled vector from the same real contour catalog: " + (string?)item.Attribute("Content"));
        }
        var hub = Page("PlayerDeskHubPage"); var studio = Page("ToolStudioPage");
        var hubRowsCode = PlayerDeskSources.Code(Path.Combine(app, "Views/PlayerDeskHubPage.xaml.cs"));
        var resultRowsCode = PlayerDeskSources.Code(Path.Combine(app, "Views/ToolStudioPage.xaml.cs"));
        bool IsResultIcon(XElement e, bool searchResult)
        {
            var binding = (string?)e.Attribute(Ui+"DeskToolIcons.Key"); if (e.Name.LocalName != "PathIcon") return false;
            if (searchResult) return binding == "{x:Bind IconKey}" && resultRowsCode.Contains("Entry.Package is null ? Tag : DeskToolIcons.PluginKey(Entry.PluginIcon)");
            return binding == "{x:Bind IconKey}" && hubRowsCode.Contains("IconKey => Tag == \"toolsdesk\" ? \"search\" : Tag")
                || binding == "{x:Bind Tag}" && contours.Contains("\"toolsdesk\" or \"search\" =>");
        }
        foreach (var rowTemplate in new[] { (Page: hub, Name: "FinderEntryTemplate"), (Page: studio, Name: "StudioDirectoryRowTemplate") })
        {
            var template = rowTemplate.Page.Descendants().Single(e => (string?)e.Attribute(X+"Key") == rowTemplate.Name);
            var targets = template.Descendants().Where(e => (string?)e.Attribute("Click") is "Destination_Click" or "DirectoryOpen_Click" || ((string?)e.Attribute("Visibility")) is "{x:Bind NoticeVisibility, Mode=OneWay}" or "{x:Bind ReasonVisibility, Mode=OneWay}").ToArray();
            Check(targets.Length == 2 && targets.All(t => t.Descendants().Count(e => IsResultIcon(e, rowTemplate.Page == studio)) == 1),
                "both available and restricted results use the same destination vector as navigation: " + rowTemplate.Name);
        }
        var rtssNav = leaves.Single(e => (string?)e.Attribute("Tag") == "rtss");
        Check((string?)rtssNav.Attribute("Content") == "RTSS 锁帧", "dedicated RTSS link retains its old name");
        var shellCode = PlayerDeskSources.Code(Path.Combine(app, "MainWindow.xaml.cs"));
        Check(shellCode.Contains("\"rtss\" => typeof(RtssPage)"), "RTSS sidebar opens its own page");
        Check(!frame.ToString().Contains("RTSS") && !File.ReadAllText(Path.Combine(app, "Views", "FramePage.xaml.cs")).Contains("Rtss"),
            "Frame page no longer owns RTSS controls or requests");
        var rtss = Page("RtssPage");
        Check(rtss.Descendants().Any(e => e.Name.LocalName == "PageHeader" && (string?)e.Attribute("Title") == "RTSS 锁帧"), "RTSS page title");
        var fps = rtss.Descendants().Single(e => (string?)e.Attribute(X + "Name") == "FpsBox");
        Check(fps.Name.LocalName == "NumberBox" && (string?)fps.Attribute("Minimum") == "1"
            && (string?)fps.Attribute("Maximum") == "1000" && (string?)fps.Attribute("Value") == "120",
            "RTSS FPS range and initial value stay consistent with the profile editor");
        var modes = rtss.Descendants().Single(e => (string?)e.Attribute(X + "Name") == "ModeCombo")
            .Elements().Where(e => e.Name.LocalName == "ComboBoxItem")
            .Select(e => (string?)e.Attribute("Content") ?? (string?)e.Descendants().FirstOrDefault(t => t.Name.LocalName == "TextBlock")?.Attribute("Text") ?? "")
            .ToArray();
        // SelectedIndex is passed to the backend as the wire enum, so changing only the visual order changes the action.
        string[] wireOrder = ["Async", "Front edge sync", "Back edge sync", "NVIDIA Reflex"];
        Check(modes.Length == wireOrder.Length && modes.Zip(wireOrder).All(pair => pair.First.StartsWith(pair.Second, StringComparison.Ordinal)),
            "RTSS displayed modes map to their stored SyncLimiter values in order");
        foreach (var action in new[] { "Refresh_Click", "Apply_Click", "Off_Click" })
            Check(rtss.Descendants().Count(e => e.Name.LocalName == "Button" && (string?)e.Attribute("Click") == action) == 1,
                "RTSS action is retained on its dedicated page: " + action);
        var downloadButton = rtss.Descendants().Single(e => e.Name.LocalName == "Button" && (string?)e.Attribute(X + "Name") == "DownloadInstallerButton");
        var installButton = rtss.Descendants().Single(e => e.Name.LocalName == "Button" && (string?)e.Attribute(X + "Name") == "InstallInstallerButton");
        var cancelButton = rtss.Descendants().Single(e => e.Name.LocalName == "Button" && (string?)e.Attribute(X + "Name") == "CancelInstallerButton");
        Check((string?)downloadButton.Attribute("Click") == "DownloadInstaller_Click"
            && (string?)downloadButton.Attribute("Content") == "下载 RTSS 安装包"
            && (string?)installButton.Attribute("Click") == "InstallInstaller_Click"
            && (string?)installButton.Attribute("Content") == "静默安装 RTSS"
            && (string?)cancelButton.Attribute("Click") == "CancelInstaller_Click",
            "RTSS download-only and silent install are wired on its dedicated page");
        Check(VisibleText(rtss, "点击「静默安装 RTSS」后，软件会下载、校验并在后台完成安装。")
            && VisibleText(rtss, "下载源为 NLUUG 托管的 Guru3D 镜像，并非 RTSS 厂商直连。")
            && rtss.Descendants().Any(e => e.Name.LocalName == "ProgressBar" && (string?)e.Attribute(X + "Name") == "InstallerProgress"),
            "RTSS page discloses the pinned mirror, automatic install flow, and progress state");
        var rtssCode = File.ReadAllText(Path.Combine(app, "Views/RtssPage.xaml.cs"));
        Check(rtssCode.Contains("RunInstallerAsync") && rtssCode.Contains("InstallRtssAsync")
            && rtssCode.Contains("DownloadRtssInstallerAsync"), "RTSS page calls the protected installer backend");

        var rtssSwitch = rtss.Descendants().Single(e => (string?)e.Attribute(X + "Name") == "ManagementToggle");
        Check(rtssSwitch.Name.LocalName == "ToggleSwitch" && (string?)rtssSwitch.Attribute("Toggled") == "Management_Toggled"
            && rtssSwitch.Attribute("AutomationProperties.Name") is not null, "RTSS has an accessible management switch");
        Check(rtssCode.Contains("snapshot.RtssBackground") && rtssCode.Contains("RtssBackendSession.StartIfEnabled()")
            && !rtssCode.Contains("DispatcherQueue.CreateTimer()"),
            "RTSS page observes backend maintenance without running a UI timer");

        var scheduling = Page("LabPage");
        foreach (var card in new[] { "DualCcdCard", "SingleCcdCard" })
        {
            var ccd = scheduling.Descendants().Single(e => (string?)e.Attribute(X + "Name") == card);
            var attributes = ccd.Descendants().SelectMany(e => e.Attributes()).ToArray();
            Check(attributes.Any(a => a.Name.LocalName == "Text" && a.Value.Contains("帧格")), "CCD card shows Frame activation: " + card);
            Check(!attributes.Any(a => (a.Name.LocalName is "Text" or "Content") && a.Value.Contains("立即生效")), "CCD card has no immediate apply choice: " + card);
            var toggle = ccd.Descendants().Single(e => e.Name.LocalName == "ToggleSwitch");
            Check((string?)toggle.Attribute("Toggled") == "CcdToggle_Toggled" && toggle.Attribute("AutomationProperties.Name") is not null
                && !ccd.Descendants().Any(e => e.Name.LocalName == "Button"), "CCD card uses one named toggle and no registration buttons: " + card);
        }

        var runtime = Page("RuntimePage");
        Check(!runtime.ToString().Contains("ViewModel.DetectionStatusText"), "runtime detection trailing note removed");
        var reinstall = Text(runtime, "完整重装 C++ 运行库").Ancestors().First(e => e.Name.LocalName == "Border");
        Check(!VisibleText(reinstall, "受控卸载后重装 2005–2013 与 14.44 双架构 C++ 运行库。"), "full reinstall secondary description removed");
        var alert = reinstall.Descendants().Single(e => e.Name.LocalName == "InfoBar");
        Check((string?)alert.Attribute("IsOpen") == "True" && (string?)alert.Attribute("Severity") == "Warning"
            && ((string?)alert.Attribute("Message"))?.Contains("停止后续步骤") == true, "shared progress guidance promoted to a persistent warning");
        var order = reinstall.Descendants().ToList();
        Check(order.IndexOf(alert) < order.FindIndex(e => (string?)e.Attribute("Click") == "RepairHighFps_Click"), "reinstall guidance precedes the action");
        Check(!VisibleText(runtime, "注意：需要手动安装运行库时请先临时关闭本开关，装完再开。") && Tip(Text(runtime, "运行库防护模式")).Contains("全系统生效"), "guard note removed while scope remains in help");

        var process = Page("ProcessPage");
        Check(!VisibleText(process, "自动回收在帧格页开启；本页只调整参数、排除名单和手动回收。"), "background header note removed");
        foreach (var range in new[] { "可设置范围：30–95%。", "可设置范围：1–256 个进程。", "可设置范围：1–1440 分钟。" })
            Check(VisibleText(process, range), "memory input range shown: " + range);
        Check(!process.Descendants().Any(e => (string?)e.Attribute(X + "Name") == "MemoryModeDescriptionText")
            && process.Descendants().Any(e => (string?)e.Attribute(X + "Name") == "MemoryModeHelpTitle"), "mode detail lives in header help");
        var manual = process.Descendants().Single(e => (string?)e.Attribute(X + "Name") == "MemoryTrimStatusText");
        Check(manual.Attribute("Text") is null && (string?)manual.Attribute("Visibility") == "Collapsed", "manual memory default gray note is hidden");
        Check(File.ReadAllText(Path.Combine(app, "Views/ProcessPage.xaml.cs")).Contains("MemoryTrimStatusText.Visibility = Visibility.Visible"), "actual memory operation feedback can still become visible");
        Check(!VisibleText(process, "按完整程序路径匹配；可在「进程与属性」中选中应用加入。"), "exclusion duplicate note removed");
        Check(!VisibleText(Page("GpuSpoofPage"), "与常见伪装工具一致的三个型号，直接选用即可"), "preset model note removed");

        var nv = Page("NvSettingsPage"); var shader = Page("ShaderPage");
        Check(!nv.ToString().Contains("ViewModel.ShaderCache"), "NVIDIA page no longer hosts cache scope status");
        var nvGrid=nv.Elements().Single(e=>e.Name.LocalName=="Grid");var readout=nvGrid.Descendants().Single(e=>(string?)e.Attribute(X+"Name")=="NvReadoutScroll");
        Check((string?)nvGrid.Attribute("HorizontalAlignment")=="Stretch" && nvGrid.Attribute("MaxWidth")!=null && readout.Name.LocalName=="ScrollViewer" && nvGrid.Descendants().Any(e=>e.Name.LocalName=="AdaptiveTrigger") && nvGrid.Descendants().Count(e=>e.Name.LocalName=="ScrollViewer" && e!=readout && (string?)e.Attribute("HorizontalContentAlignment")=="Stretch")==3,"NVIDIA uses a capped responsive viewport with a persistent status scroller and three independent stretched editors");
        foreach (var name in new[] { "GraphicsSettingsPage" })
        {
            var scroll = Page(name).Elements().Single(e => e.Name.LocalName == "ScrollViewer");
            var viewport = scroll.Elements().Single();
            Check(viewport.Name.LocalName == "Grid" && (string?)viewport.Attribute("HorizontalAlignment") == "Stretch"
                && viewport.Attribute("MaxWidth") is null && viewport.Elements().Single().Attribute("MaxWidth") is not null,
                name + ": the full-width viewport hosts the capped settings panel");
        }
        // WinUI's ScrollContentPresenter can offset a directly capped child a second time at
        // maximized widths. Check every vertical, stretched page scroller, not a list of known pages.
        // Constrain a descendant, not the child that receives the full viewport. Static complement
        // to the complete-window native resize/return tests; this does not measure the rendered UI.
        static bool CapsViewport(XElement scroller)
        {
            var content = scroller.Elements().Where(e => !e.Name.LocalName.Contains('.'))
                .Concat(scroller.Elements().Where(e => e.Name.LocalName == "ScrollViewer.Content").SelectMany(e => e.Elements()));
            return content.Any(e => e.Attribute("MaxWidth") is not null);
        }
        foreach (var path in Directory.EnumerateFiles(Path.Combine(app, "Views"), "*.xaml").Order(StringComparer.Ordinal))
        {
            var page = XElement.Load(path);
            if (page.Name.LocalName != "Page") continue;
            foreach (var sv in page.Descendants().Where(e => e.Name.LocalName == "ScrollViewer" && (string?)e.Attribute("HorizontalContentAlignment") == "Stretch"
                && (string?)e.Attribute("HorizontalScrollBarVisibility") == "Disabled"))
                Check(!CapsViewport(sv), Path.GetFileName(path) + ": scrolling content must first receive the entire work area; never put the page's MaxWidth directly on the scroller's child");
        }
        Check(CapsViewport(XElement.Parse("<ScrollViewer><Grid MaxWidth='1230'/></ScrollViewer>"))
            && CapsViewport(XElement.Parse("<ScrollViewer><ScrollViewer.Content><StackPanel MaxWidth='1380'/></ScrollViewer.Content></ScrollViewer>"))
            && !CapsViewport(XElement.Parse("<ScrollViewer><Grid><Grid MaxWidth='1230'/></Grid></ScrollViewer>")),
            "detect both forms of direct capped scroll content without flagging a readable-width panel within a viewport");
        var repair = shader.Descendants().Single(e => (string?)e.Attribute(X + "Name") == "ShaderRepairModule");
        Check(VisibleText(repair, "着色器缓存大小") && VisibleText(repair, "全局设置") && VisibleText(repair, "三角洲程序设置"), "shader repair groups the two cache scopes");
        Check(repair.ToString().Contains("ShaderCacheGlobalText") && repair.ToString().Contains("ShaderCacheGameText"), "both read-only scopes bind to actual status properties");
        Check(!repair.Descendants().Any(e => e.Name.LocalName is "ComboBox" or "ToggleSwitch")
            && repair.Descendants().Any(e => (string?)e.Attribute("Click") == "OpenShaderRecovery_Click"), "cache module only shows status and opens confirmed repair flow");
        Check(nv.Descendants().Any(e => Tip(e).Contains("TitleHelpText")) && nv.Descendants().Any(e => ((string?)e.Attribute("Visibility"))?.Contains("ShowDescription") == true), "DLSS row uses title help and conditional description");
        var rail = rootMenu.Parent!;
        Check(rail.Name.LocalName == "NavigationView" && (string?)rail.Attribute("PaneDisplayMode") == "Auto" && rail.Attribute("SelectionChanged") is not null && rail.Attribute("AutomationProperties.Name") is not null,
            "new window keeps a named adaptive native navigation rail");
        var accelerators = rail.Elements().Single(e => e.Name.LocalName == "NavigationView.KeyboardAccelerators");
        Check(accelerators.Elements().Any(e => (string?)e.Attribute("Key") == "K" && (string?)e.Attribute("Modifiers") == "Control" && (string?)e.Attribute("Invoked") == "PlayerDeskSearch_Invoked"), "Ctrl+K invokes the search shortcut");
        Check(accelerators.Elements().Any(e => (string?)e.Attribute("Key") == "Left" && (string?)e.Attribute("Modifiers") == "Menu" && (string?)e.Attribute("Invoked") == "PlayerDeskBack_Invoked")
            && (string?)rail.Attribute("BackRequested") == "NavView_BackRequested" && !accelerators.Elements().Any(e => (string?)e.Attribute("Key") == "GoBack"),
            "Alt+Left and native BackRequested remain available without the invalid WinAppSDK 1.8 GoBack key");
        Check(nav.Descendants().Any(e => e.Name.LocalName == "TextBlock" && (string?)e.Attribute(X + "Name") == "AppVersionText")
            && nav.Descendants().Single(e => (string?)e.Attribute(X + "Name") == "DeskEditionMark").Descendants().Any(e => e.Name.LocalName == "TextBlock" && (string?)e.Attribute(X + "Name") == "DeskPrivilegeStatusText"),
            "titlebar privilege badge remains separate from the actual product version label");
        foreach (var notice in new[] { "FrameRecoveryNotice", "PageOperationResult", "GamePageRestriction", "PageBackendStatus", "GameVersionNotice", "GpuSpoofWarning" })
            Check(nav.Descendants().Any(e => e.Name.LocalName == "InfoBar" && (string?)e.Attribute(X + "Name") == notice), "unchanged shell notification remains reachable: " + notice);
        var search = studio.Descendants().Single(e => e.Name.LocalName == "TextBox" && (string?)e.Attribute(X + "Name") == "ToolSearch");
        Check(search.Attribute("AutomationProperties.Name") is not null && search.Attribute("TextChanged") is not null && search.Attribute("KeyDown") is not null,
            "search input has a screen-reader name and actual filtering/keyboard handlers");
        var link = hub.Descendants().Single(e => e.Name.LocalName == "Button" && (string?)e.Attribute("Click") == "Destination_Click");
        Check((string?)link.Attribute("Tag") == "{x:Bind Tag}" && link.Attribute("AutomationProperties.Name") is not null && (string?)link.Attribute("UseSystemFocusVisuals") == "True",
            "tool results expose a real named, focusable navigation action, not text-based dispatch");
        var restricted = hub.Descendants().Single(e => ((string?)e.Attribute("Visibility"))?.Contains("x:Bind NoticeVisibility") == true);
        Check(!restricted.Descendants().Any(e => e.Name.LocalName == "Button" || e.Attribute("Click") is not null) && restricted.Descendants().Any(e => ((string?)e.Attribute("Text"))?.Contains("x:Bind Detail") == true),
            "disabled tool is explanatory non-interactive text instead of a bypass button");
        Check(studio.Descendants().Any(e => (string?)e.Attribute(X + "Name") == "ResultCount" && (string?)e.Attribute("AutomationProperties.LiveSetting") == "Polite"), "filtered result count is announced without moving focus");
        var hubCode = PlayerDeskSources.Code(Path.Combine(app, "Views/PlayerDeskHubPage.xaml.cs"));
        var open = PlayerDeskSources.Member(hubCode, "Destination_Click");
        Check(open.Contains("Availability(tag)") && open.Contains("if (!enabled)") && open.IndexOf("Availability(tag)", StringComparison.Ordinal) < open.IndexOf("NavigateByTag(tag)", StringComparison.Ordinal)
            && !open.Contains("Frame.Navigate"), "actual hub callback rechecks the live guard before forwarding to the one shell router");
        var enter = PlayerDeskSources.Member(PlayerDeskSources.Code(Path.Combine(app,"Views/ToolStudioPage.xaml.cs")), "ToolSearch_KeyDown");
        Check(enter.Contains("_composing") && enter.Contains("VirtualKey.Enter") && enter.Contains("Focus(FocusState.Keyboard)") && !enter.Contains("Navigate"), "IME composition stays in the field; search Enter focuses a result, never executes it");
        var makeHub = PlayerDeskSources.Member(hubCode, "OnNavigatedTo");
        Check(makeHub.Contains("PlayerDeskCatalog.Resolve(e.Parameter as string)") && makeHub.Contains("InRelease(entry.Tag)"), "actual hub takes its route from the parameter and excludes release-disabled entries");
        var slot = PlayerDeskSources.Member(hubCode, "AddSlot"); var filter = PlayerDeskSources.Member(hubCode, "RefreshEntries");
        Check(makeHub.Contains("AddSlot(SectionsGrid,") && slot.Contains("FinderEntryTemplate") && link.Ancestors().Any(e => (string?)e.Attribute(X+"Key")=="FinderEntryTemplate"), "the three still-routable old hubs build their original guarded rows from their own registered sections");
        Check((string?)link.Attribute("AutomationProperties.AutomationId")=="{x:Bind AutomationId}" && filter.Contains("State(entry.Row.Tag)") && makeHub.Contains("historydesk") && makeHub.Contains("BeginLogPreview()"),"guide/history/help keep accessible route identities and history retains its real read-only preview; actual task and search views are verified on the separate studio below");
        Check(open.Contains("row.Tag != tag") && open.Contains("row.RowVisibility != Visibility.Visible") && open.Contains("ReferenceEquals(s.Row, row)") && open.Contains("!_active"),
            "stale/hidden/replaced UI peers and retagged task buttons cannot dispatch even a formerly allowed route");
        ToolStudioWiringChecks.Run(app,Check);
        var heading=XElement.Load(Path.Combine(app,"Controls/PageHeader.xaml"));
        var headingCode=PlayerDeskSources.Code(Path.Combine(app,"Controls/PageHeader.xaml.cs"));
        var titleText=heading.Descendants().Single(e => (string?)e.Attribute("AutomationProperties.HeadingLevel")=="Level1");
        Check((string?)titleText.Attribute("Text")=="{x:Bind Title, Mode=OneWay}" && !titleText.Ancestors().Any(e => e.Name.LocalName=="Button"),"shared page heading remains a reading target, not an unexpected navigation action");
        foreach(var (handler,call) in new[]{("OnBackToHome","NavigateByTag(\"dashboard\")"),("OnOpenTools","OpenToolShelf()")})
            Check(heading.Descendants().Any(e => e.Name.LocalName=="Button" && (string?)e.Attribute("Click")==handler && e.Attribute("AutomationProperties.Name") is not null)
                && PlayerDeskSources.Member(headingCode,handler).Contains(call),"explicit named header action opens its intended destination or the tool shelf: "+handler);
        string Shell(string name) => PlayerDeskSources.Member(shellCode, name);
        var shelfCode = PlayerDeskSources.Code(Path.Combine(app, "MainWindow.ToolNavigation.cs"));
        string Shelf(string name) => PlayerDeskSources.Member(shelfCode, name);
        var reveal = Shelf("OpenToolShelf"); var openShelf = Shelf("OpenShelfEntry"); var searchCode = Shelf("OpenToolSearch");
        Check(reveal.Contains("PlayerDeskNavigationLocked || ShelfFlyoutsForShortcut() is not { Length: 0 }") && reveal.Contains("NavView.IsPaneOpen = true") && reveal.Contains("OpenToolSearch()")
            && !reveal.Contains("ContentFrame"), "opening tools expands a collapsed pane or opens live search without interfering with a popup");
        var pluginRefresh = Shell("RefreshPluginNavigation");
        Check(pluginRefresh.Contains("menuItems.IndexOf(PluginsNavItem)") && pluginRefresh.Contains("menuItems.Insert(insertIndex++, item)") && pluginRefresh.Contains("PluginNavigationCatalog.TagFor(entry.PluginId)")
            && pluginRefresh.Contains("DeskToolIcons.Create(DeskToolIcons.PluginKey(entry.Icon))"), "reviewed packages are siblings directly following their permanent management link with stable IDs and manifest-driven vector icons");
        var admitted = Shell("GetPlayerDeskAvailability"); var route = Shell("TryNavigatePlayerDesk");
        Check(admitted.Contains("PlayerDeskNavigationLocked") && admitted.Contains("ReadPlayerDeskPolicy(tag)") && admitted.Contains("FindPlayerDeskItem(tag)")
            && Shell("ReadPlayerDeskPolicy").Contains("PlayerDeskRoutePolicy.Evaluate(tag,"), "real window evaluates the tested guard and checks that the route is still registered before navigation");
        Check(Shell("NavigateByTag").Contains("TryNavigatePlayerDesk(tag)") && Shell("NavView_SelectionChanged").Contains("OpenShelfEntry(item)") && Shell("NavView_ItemInvoked").Contains("OpenShelfEntry(item)")
            && openShelf.Contains("!item.SelectsOnInvoked || item.Tag is not string tag") && openShelf.Contains("if (tag == \"toolsdesk\") OpenToolSearch()") && openShelf.Contains("else NavigateByTag(tag)")
            && openShelf.Contains("_pluginNavItems.TryGetValue(id, out var live)") && openShelf.Contains("!ReferenceEquals(live, item)")
            && route.IndexOf("GetPlayerDeskAvailability(tag)", StringComparison.Ordinal) >= 0 && route.IndexOf("GetPlayerDeskAvailability(tag)", StringComparison.Ordinal) < route.IndexOf("ContentFrame.Navigate(", StringComparison.Ordinal),
            "selecting or invoking a real current leaf and old deep links still reach the one guarded routing path; stale plugin peers are not addresses");
        foreach (var (tag, destination) in new[] { ("dashboard", "typeof(DashboardPage)"), ("color-display", "typeof(ColorDisplayPage)"), ("system", "typeof(SystemOptimizePage)"), ("spoof", "typeof(GpuSpoofPage)"), ("nvsettings", "ResolveGraphicsSettingsPage()"), ("gamemods", "typeof(GameModificationsPage)"), ("frame", "typeof(FramePage)"), ("rtss", "typeof(RtssPage)"), ("clock", "typeof(OptimalClockPage)"), ("shader", "typeof(ShaderPage)"), ("ace", "typeof(AcePage)"), ("runtime", "typeof(RuntimePage)"), ("lab", "typeof(LabPage)"), ("process", "typeof(ProcessPage)"), ("plugins", "typeof(PluginPage)"), ("settings", "typeof(SettingsPage)") })
            Check(route.Contains($"\"{tag}\" => {destination}"), "forward to the original page implementation: " + tag);
        Check(route.Contains("typeof(PlayerDeskHubPage)") && route.Contains("typeof(PluginEntryPage)") && route.Contains("PlayerDeskRoutePolicy.GetParameter(tag, pluginId)")
            && route.Contains("PlayerDeskRoutePolicy.ChooseMove(pageType, parameter,") && route.Contains("ContentFrame.Navigate(pageType, parameter)"), "hub and dynamic plugin identity go through the same parameter and history logic exercised by the routing sequence checks");
        Check(Shell("GoBackInPlayerDesk").Contains("CanReturnTo(") && Shell("CanReturnTo").Contains("GetPlayerDeskAvailability(tag).Enabled") && Shell("GoBackInPlayerDesk").Contains("ContentFrame.GoBack()"), "back cannot resurrect a blocked/de-registered page");
        var focusSearch = Shell("PlayerDeskSearch_Invoked");
        var shelfPopups = Shelf("ShelfFlyoutsForShortcut"); var back = Shell("GoBackInPlayerDesk");
        Check(focusSearch.Contains("PlayerDeskNavigationLocked") && !focusSearch.Contains("HasWindowPopup()") && focusSearch.Contains("args.Handled = OpenToolSearch()")
            && InOrder(searchCode, "ShelfFlyoutsForShortcut()", "flyouts is null", "!TryNavigatePlayerDesk(\"toolsdesk\")", "ContentFrame.Content is not ToolStudioPage search", "search.FocusToolSearch()")
            && InOrder(shelfPopups,"!HasWindowPopup()", "return [];", "ContentFrame.XamlRoot", "return null;", "GetOpenPopupsForXamlRoot(root)", "return popups.Length == 0 ? [] : null;"),
            "Ctrl+K and the Search leaf respect interactive popups; a dialog, editor, unrelated flyout or locked route keeps its focus");
        var popupFilter = System.Text.RegularExpressions.Regex.Replace(shelfPopups, @"\s+", " ");
        Check(popupFilter.Contains("GetOpenPopupsForXamlRoot(root).Where(popup => popup.Child is not ToolTip { IsHitTestVisible: false, IsTabStop: false, Content: string or TextBlock { IsHitTestVisible: false } }).ToArray();")
            && Shell("NavView_BackRequested").Contains("GoBackInPlayerDesk()"),
            "native Back and search ignore only passive text tooltips; an interactive tip, editor, dialog or foreign popup must still block the shortcut");
        Check(InOrder(back,"PlayerDeskNavigationLocked", "ShelfFlyoutsForShortcut()", "if (flyouts is null) return false;", "NavView.IsPaneOpen = false; return true;", "ContentFrame.BackStack", "CanReturnTo(", "ContentFrame.GoBack()")
            && Shell("PlayerDeskBack_Invoked").Contains("GoBackInPlayerDesk()") && !Shell("PlayerDeskBack_Invoked").Contains("HasWindowPopup()"),
            "Back dismisses a compact pane first without consuming history; modals and the guarded return stack remain intact");
        var address=Shell("PlayerDeskTagForPage");var selectRail=Shell("SyncPlayerDeskSelection");
        Check(route.Contains("tag == \"toolsdesk\" ? typeof(ToolStudioPage)") && route.Contains("PlayerDeskRoutePolicy.IsHub(tag) ? typeof(PlayerDeskHubPage)") && address.Contains("typeof(ToolStudioPage)") && address.Contains("Equals(parameter, \"toolsdesk\")") && address.Contains("parameter is \"playdesk\" or \"historydesk\" or \"helpdesk\""),"only the studio receives the tools address; other three hubs and detail pages preserve historic routing");
        var visibleShelf = Shelf("VisibleShelfItem"); var markShelf = Shelf("SelectShelfHighlight");
        static bool InOrder(string code, params string[] terms)
        {
            int pos=0; foreach (var term in terms) { var next=code.IndexOf(term, pos, StringComparison.Ordinal); if (next < 0) return false; pos=next+term.Length; } return true;
        }
        static bool ProjectionOnly(string code) => !new[] { "Navigate(", "NavigateByTag(", "TryNavigatePlayerDesk(", "GoBack(", "OpenShelfEntry(", "IsExpanded =" }.Any(code.Contains);
        Check(InOrder(selectRail, "_syncingDeskSelection = true", "try", "FindPlayerDeskItem(_displayedDeskTag)", "item.Content", "DetailTitle(ContentFrame.CurrentSourcePageType)",
                "DeskCrumbTitle.Text =", "SelectShelfHighlight(VisibleShelfItem(item))", "finally", "_syncingDeskSelection = false") && ProjectionOnly(selectRail)
            && ProjectionOnly(visibleShelf) && ProjectionOnly(markShelf)
            && Shell("NavView_SelectionChanged").Contains("if (_syncingDeskSelection ||") && Shell("NavView_ItemInvoked").Contains("!_syncingDeskSelection"),
            "expanded rail selection stays purely projective within the guarded interval and keeps the actual breadcrumb");
        var sessions = PlayerDeskSources.Code(Path.Combine(app, "MainWindow.PageSessions.cs"));
        var onForward = PlayerDeskSources.Member(sessions, "PageFrameNavigating");
        Check(onForward.Contains("GetPlayerDeskAvailability(tag)") && onForward.Contains("e.Cancel = true") && onForward.Contains("!CanEnterGamePage(route)")
            && onForward.IndexOf("!CanEnterGamePage(route)", StringComparison.Ordinal) < onForward.IndexOf("PageBackendSessions.Manager.Navigate(route)", StringComparison.Ordinal),
            "direct Frame.Navigate and back recheck permission before an old module can gain a backend lease");
        var lease = PlayerDeskSources.Member(sessions, "PageRoute");
        Check(address.Contains("typeof(ColorDisplayPage) ? \"color-display\"") && !lease.Contains("ColorDisplayPage") && visibleShelf.Contains("Find(NavView.MenuItems)") && visibleShelf.Contains("Find(NavView.FooterMenuItems)")
            && roots.Count(e => (string?)e.Attribute("Tag") == "color-display") == 1 && markShelf.Contains("NavView.SelectedItem = highlight;"),
            "Color and Display sits directly in the expanded rail, selects cleanly and takes no maintenance backend lease");
        Check(lease.Contains("typeof(ShaderRecoveryPage)") && lease.Contains("typeof(TimerRecoveryPage)") && !lease.Contains("PlayerDeskHubPage"), "hidden maintenance pages retain their owner; pure index pages do not acquire a module lease");
        var sidebar = leaves.Single(e => (string?)e.Attribute("Tag") == "shader");
        var title = shader.Descendants().Single(e => e.Name.LocalName == "PageHeader");
        Check((string?)sidebar.Attribute("Content") == (string?)title.Attribute("Title"), "shader sidebar and page title match");

        if (baseline is not null)
        {
            foreach (var name in new[] { "FramePage", "RuntimePage", "ProcessPage", "GpuSpoofPage", "NvSettingsPage", "ShaderPage" })
            {
                var before = XElement.Load(Path.Combine(baseline, "src/DeltaNFD/Views", name + ".xaml"));
                Check(Signatures(before).SequenceEqual(Signatures(Page(name))), name + ": input bindings, action handlers and numeric limits retained");
            }
        }
        Console.WriteLine($"Document UI requirements: {count} passed; source structure only, no desktop or backend started.");
    }

    private static IEnumerable<string> Signatures(XElement root)
    {
        var controls = new[] { "Button", "ToggleSwitch", "ComboBox", "NumberBox", "Slider", "CheckBox", "RadioButtons", "RadioButton", "ToggleButton" };
        var attrs = new[] { "Click", "Toggled", "SelectionChanged", "ValueChanged", "SelectedIndex", "IsOn", "IsChecked", "Value", "Minimum", "Maximum", "StepFrequency", "IsEnabled", "ItemsSource", "Command", "CommandParameter", "Tag" };
        return root.Descendants().Where(e => controls.Contains(e.Name.LocalName) && (string?)e.Attribute("Click") != "OpenShaderRecovery_Click")
            .Select(e => e.Name.LocalName + "|" + string.Join("|", attrs.Select(a => a + "=" + (string?)e.Attribute(a))))
            .OrderBy(s => s, StringComparer.Ordinal).ToArray();
    }
}
