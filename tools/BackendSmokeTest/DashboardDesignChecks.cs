using DeltaNFD.ViewModels;
using System.Xml.Linq;

internal static class DashboardDesignChecks
{
    public static void Run()
    {
        var states = Enum.GetValues<DashboardHealthState>();
        foreach (var a in states)
        foreach (var b in states)
        foreach (var c in states)
        {
            var summary = DashboardHealthPresentation.Summary(false, a, b, c);
            Require(!summary.Contains("检测正常") || new[] { a, b, c }.All(s => s == DashboardHealthState.Normal), "only confirmed normal components produce normal summary");
            if (new[] { a, b, c }.Any(s => s is DashboardHealthState.Failed or DashboardHealthState.Abnormal))
                Require(summary.Contains("异常"), "failure cannot disappear behind other statuses");
            Require(DashboardHealthPresentation.Summary(true, a, b, c).Contains("正在检测"), "scanning summary");
        }
        Require(DashboardHealthPresentation.Summary(false, DashboardHealthState.NotApplicable).Contains("不适用"), "custom target not applicable");
        Require(DashboardHealthPresentation.Summary(false, DashboardHealthState.Warning).Contains("提醒"), "warning summary");
        var appDir = PlayerDeskSources.AppDirectory;
        var view = Path.Combine(appDir, "Views", "DashboardPage.xaml");
        var xml = XDocument.Load(view);
        var text = string.Join('\n', xml.Descendants().Attributes().Select(a => a.Value));
        Require(!text.Contains("HeroGradientBrush") && !text.Contains("一键完成进程") && !text.Contains("给三角洲"), "marketing graphics removed");
        Require(!xml.Descendants().Any(e => e.Name.LocalName == "Expander") && !text.Contains("HomeBandBrush"), "vertical list restored without large dark cards");
        var nameAttribute = XName.Get("Name", "http://schemas.microsoft.com/winfx/2006/xaml");
        var tileGrid = xml.Descendants().Single(e => (string?)e.Attribute(nameAttribute) == "DashboardTileGrid");
        var tiles = tileGrid.Elements().Where(e => e.Name.LocalName == "Border")
            .Select(e => (string?)e.Attribute(nameAttribute)).ToArray();
        Require(tiles.SequenceEqual(new[] { "BrandPanel", "FramePanel", "HealthTile", "ComponentPanel" }),
            "current homepage keeps target, frame, health and optimization-preload tiles");
        Require(xml.Descendants().Any(e => (string?)e.Attribute(nameAttribute) == "Compact")
            && xml.Descendants().Any(e => (string?)e.Attribute(nameAttribute) == "Wide"), "wide and compact adaptive layout retained");
        XElement Named(string name) => xml.Descendants().Single(e => (string?)e.Attribute(nameAttribute) == name);
        bool Binds(XElement node, string attr, string prop) => ((string?)node.Attribute(attr)) is { } value && value.StartsWith("{x:Bind ") && value.Contains("ViewModel." + prop, StringComparison.Ordinal) && value.Contains("Mode=OneWay");
        var brand = Named("BrandPanel"); var frame = Named("FramePanel"); var health = Named("HealthTile");
        Require(brand.Descendants().Any(e => Binds(e, "Text", "DeskHeadline") && (string?)e.Attribute("FontSize") == "28" && (string?)e.Attribute("AutomationProperties.LiveSetting") == "Polite")
            && brand.Descendants().Any(e => Binds(e, "Text", "DeskDescription")), "hero announces the live projection rather than a hard-coded status");
        Require((string?)health.Attribute("MinHeight") == "220" && Binds(Named("TargetButton"), "ToolTipService.ToolTip", "TargetPathText")
            && Named("TargetButton").Descendants().Any(e => Binds(e, "Text", "TargetName")), "diagnostic panel sizing and current target/name/path are retained");
        Require(frame.Descendants().Any(e => Binds(e, "Text", "DeskGameState") && Binds(e, "Text", "DeskCheckStamp") && Binds(e, "Text", "Frame.FrameModeEnabled")),
            "status line shows actual target monitoring, frame state and completion time");
        foreach (var name in new[] { "ShaderStatusText", "AceStatusText", "RuntimeStatusText", "MemoryStatusText", "DeskShaderBadge", "DeskAceBadge" })
            Require(health.Descendants().Any(e => e.Name.LocalName == "TextBlock" && Binds(e, "Text", name)), "diagnostic text/badge is rendered from " + name);
        var shaderAdvice = Named("ShaderAdviceButton");
        Require(Named("ShaderHealthRow").Descendants().Contains(shaderAdvice) &&
            Binds(shaderAdvice, "Visibility", "ShaderActionVisible") && Binds(shaderAdvice, "Visibility", "CanUseCurrentHealthActions"),
            "shader advice stays with its reading and is hidden for stale results");
        Require(Named("MemoryHealthRow").Descendants().Contains(Named("MemoryAdviceButton")) &&
            Named("MemoryAdviceButton").AncestorsAndSelf().Any(e => Binds(e, "Visibility", "MemoryRecoverySuggested")),
            "memory advice stays with the live memory reading and its independent visibility condition");
        var runtimeRow = health.Descendants().Single(e => Binds(e, "Visibility", "RuntimeAlertVisible"));
        Require(runtimeRow.Descendants().Any(e => Binds(e, "Text", "RuntimeStatusText")) && runtimeRow.Descendants().Any(e => (string?)e.Attribute("Tag") == "runtime"),
            "no permanent green runtime row; only real below-minimum reminder exposes the text and link");
        Require(xml.Descendants().Any(e => e.Name.LocalName == "TextBlock" && (string?)e.Attribute("AutomationProperties.HeadingLevel") == "Level1" && (string?)e.Attribute("Text") == "开局准备"),
            "homepage title is an accessible heading");
        Require(!brand.Descendants().Concat(frame.Descendants()).Any(e => e.Name.LocalName is "Button" or "ToggleSwitch" or "ToggleButton"), "automatic check hero is not an action that the user must press");
        var retry = Named("RefreshHealthButton");
        Require((string?)retry.Attribute("Click") == "RefreshHealthButton_Click" && Binds(retry, "IsEnabled", "CanRefreshHealth") && !retry.Ancestors().Contains(health), "explicit retry is accessible but separate from automatic checks");
        var quick = Named("QuickToolsPanel").Descendants().Where(e => e.Name.LocalName == "Button").ToArray();
        Require(quick.Select(e => (string?)e.Attribute("Tag")).ToHashSet().SetEquals(["frame", "rtss", "shader", "toolsdesk"])
            && quick.All(e => (string?)e.Attribute("Click") == "JumpButton_Click" && !string.IsNullOrWhiteSpace((string?)e.Attribute("AutomationProperties.Name"))),
            "all quick links are named native buttons and forward to old routes, not maintenance commands");
        var switchPanel = Named("HomeFramePanel");
        var sharedSwitch = Named("DashboardFrameSwitch");
        Require(sharedSwitch.Name.LocalName == "HomeFrameSwitch" && sharedSwitch.Ancestors().Contains(switchPanel)
            && !sharedSwitch.AncestorsAndSelf().Any(e => (string?)e.Attribute("Visibility") == "Collapsed")
            && (string?)switchPanel.Parent?.Attribute("Grid.Row") == "2" && switchPanel.Parent!.Elements().First() == switchPanel
            && !brand.Descendants().Concat(frame.Descendants()).Contains(sharedSwitch),
            "the first row after the read-only check exposes the frame switch without opening advanced options");
        var switchXml = XDocument.Load(Path.Combine(appDir, "Controls/HomeFrameSwitch.xaml"));
        var actualSwitch = switchXml.Descendants().Single(e => e.Name.LocalName == "ToggleSwitch");
        Require((string?)actualSwitch.Attribute("Toggled") == "ModeSwitch_Toggled" && actualSwitch.Attribute("IsOn") is null
            && (string?)actualSwitch.Attribute("IsEnabled") == "False" && (string?)actualSwitch.Attribute("AutomationProperties.Name") == "一键帧格模式"
            && XDocument.Load(Path.Combine(appDir, "Views/FramePage.xaml")).Descendants().Count(e => e.Name.LocalName == "HomeFrameSwitch") == 1,
            "both pages use the same accessible native switch; default/loading/reading are not commands");
        foreach (var handler in new[] { "TimerRecovery_Click", "LowMemoryRecovery_Click", "MemoryRecoveryButton_Click", "ShaderAction_Click" })
            Require(xml.Descendants().Any(e => e.Name.LocalName == "Button" && (string?)e.Attribute("Click") == handler), "retained actionable warning: " + handler);
        Require(Named("ComponentPanel").Descendants().Any(e => Binds(e, "Text", "ScanProgressText")) && Named("ComponentPanel").Descendants().Any(e => Binds(e, "Text", "ScanCompletedText")),
            "optimization preload status remains visible");
        Require(!text.Contains("QuickOptimizeCommand"), "homepage never invokes system optimization");
        var code = PlayerDeskSources.Code(view + ".cs");
        string Member(string name) => PlayerDeskSources.Member(code, name);
        var loaded = Member("Page_Loaded"); var unloaded = Member("Page_Unloaded");
        Require(loaded.Contains("GameTarget.Changed += OnTargetChanged") && unloaded.Contains("GameTarget.Changed -= OnTargetChanged"), "paired target subscriptions");
        Require(loaded.Contains("ViewModel.AttachHealth();") && unloaded.Contains("ViewModel.DetachHealth();") && loaded.Contains("ViewModel.AttachMemoryHealth();") && unloaded.Contains("ViewModel.DetachMemoryHealth();"), "load starts automatic reads and unload releases them");
        Require(Member("OnTargetChanged").Contains("if (_attached)"), "unloaded target callback fence");
        Require(loaded.Contains("PlayerDeskAvailabilityChanged +=") && unloaded.Contains("PlayerDeskAvailabilityChanged -=") && Member("UpdateDeskAvailability").Contains("AutomationProperties.SetHelpText"), "disabled quick links get current accessible explanations with paired subscriptions");
        var shaderLink = Member("ShaderAction_Click");
        Require(shaderLink.Contains("CanUseCurrentHealthActions") && shaderLink.Contains("CanOpen(\"shader\")") && shaderLink.Contains("ViewModel.ShaderCacheNeedsAttention")
            && shaderLink.Contains("Frame.Navigate(typeof(ShaderRecoveryPage), \"dashboard\")") && shaderLink.Contains("NavigateByTag(\"shader\")"), "current permitted shader results forward to the right details, not a write");
        var jump = Member("JumpButton_Click");
        Require(Member("ComponentLink_Click").Contains("CanUseCurrentHealthActions") && Member("ComponentLink_Click").Contains("CanOpen(tag)") && jump.Contains("!CanOpen(tag)) return;")
            && jump.IndexOf("CanOpen(tag)", StringComparison.Ordinal) < jump.IndexOf("OpenToolShelf()", StringComparison.Ordinal)
            && jump.Contains("if (tag == \"toolsdesk\") App.MainWindow?.OpenToolShelf();") && jump.Contains("else App.MainWindow?.NavigateByTag(tag)"),
            "every quick button rechecks the live guard: All Tools opens the shelf, while the three actual destinations navigate by tag");
        var sourceVm = PlayerDeskSources.Code(Path.Combine(appDir, "ViewModels/DashboardViewModel.cs"));
        var runtimeLoad = PlayerDeskSources.Member(sourceVm, "LoadRuntimeHealthAsync");
        Require(runtimeLoad.Contains("RuntimeVersionInspection.ReadAsync") && runtimeLoad.Contains("CanApplyHealth(generation)") && runtimeLoad.Contains("PlayerDeskHealthPresentation.RuntimeNotice(versions)")
            && !runtimeLoad.Contains("Scan14") && !runtimeLoad.Contains("ServiceLocator.Guard"), "the real runtime loader uses the tested version-only projection after checking the generation, not the retired scan");
        Require(PlayerDeskSources.Member(sourceVm, "RefreshTargetDisplay").Contains("SetHealthTarget(target.Generation, target.IsCustom") && PlayerDeskSources.Member(sourceVm, "RefreshTargetDisplay").Contains("ServiceLocator.GameTarget.Current.Generation"), "actual target display binds the same current target generation tested by the reader");
        var switchCode = PlayerDeskSources.Code(Path.Combine(appDir, "Controls/HomeFrameSwitch.xaml.cs"));
        var request = PlayerDeskSources.Member(switchCode, "ModeSwitch_Toggled");
        var paint = PlayerDeskSources.Member(switchCode, "Paint");
        Require(request.Contains("_painting") && request.Contains("requested == frame.FrameModeEnabled") && request.Contains("FrameModeFlow.RunToggleAsync(root, frame, requested, OwnsRequest)")
            && paint.Contains("ModeSwitch.IsOn = frame.FrameModeEnabled") && paint.Contains("_painting = true") && !paint.Contains("RunToggleAsync")
            && !loaded.Contains("RunToggleAsync") && !PlayerDeskSources.Member(switchCode, "OnLoaded").Contains("RunToggleAsync"),
            "shared frame clicks use the guarded flow, loading/painting never dispatch, and cancel/failure display the real value");
        var app = XDocument.Load(Path.Combine(appDir, "App.xaml"));
        XName key = nameAttribute.Namespace + "Key";
        var plate=Named("HeroPlate"); var image=Named("HeroArtwork"); var signature=Named("ArtworkSignature");
        bool Uses(XElement e,string property,string token) => (string?)e.Attribute(property)=="{ThemeResource " + token + "}";
        Require(app.Descendants().Any(e => e.Name.LocalName=="ResourceDictionary" && (string?)e.Attribute("Source")=="ms-appx:///Themes/DeskAppearance.xaml")
            && Uses(plate,"Background","DeskP2HeroBrush") && brand.Descendants().Any(e=>Binds(e,"Text","DeskHeadline") && Uses(e,"Foreground","DeskP2HeroInkBrush"))
            && brand.Descendants().Any(e=>Binds(e,"Text","DeskDescription") && Uses(e,"Foreground","DeskP2HeroInkBrush")), "the live headline and explanation use the actual contrasted ink and its shared opaque plate");
        var artOpacity = xml.Descendants().Where(e => (string?)e.Attribute(key)=="DeskArtOpacity").ToDictionary(e=>(string)e.Parent!.Attribute(key)!,e=>e.Value);
        Require(image.Ancestors().Contains(plate) && !brand.Ancestors().Contains(image) && image.Descendants().Contains(signature) && Uses(signature,"Background","DeskP2HeroBrush")
            && Uses(image,"Opacity","DeskArtOpacity") && artOpacity["HighContrast"]=="0" && artOpacity["Default"]!="0" && artOpacity["Light"]!="0"
            && Named("ArtworkFeather").Ancestors().Contains(image), "hero artwork, feather and signature remain decorative, scoped apart from health text, and hidden in Windows contrast themes");
        Console.WriteLine($"Dashboard design: {states.Length * states.Length * states.Length} state combinations; automatic read/optional retry, guarded links, diagnostics, adaptive panels and accessibility wiring verified. Not a GUI or screen-scale validation.");
    }
    private static void Require(bool condition, string message)
    { if (!condition) throw new Exception(message); }
}
