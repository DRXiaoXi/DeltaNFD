using System.Globalization;
using System.Xml.Linq;
using DeltaNFD.Services;

// Source contracts only: the color contrast numbers are computed separately against production code;
// this phase checks which of those roles is actually referenced by the window, editor and controls.
internal static class PlayerDeskAppearanceWiringChecks
{
    internal static void Run()
    {
        var dir=PlayerDeskSources.AppDirectory;
        XElement Xml(string key)=>XElement.Load(Path.Combine(dir,key));
        string Code(string key)=>PlayerDeskSources.Code(Path.Combine(dir,key));
        XNamespace x="http://schemas.microsoft.com/winfx/2006/xaml";
        XElement Named(XElement parent,string name)=>parent.DescendantsAndSelf().Single(e=>(string?)e.Attribute(x+"Name")==name);
        XElement Key(XElement parent,string key)=>parent.Elements().Single(e=>(string?)e.Attribute(x+"Key")==key);
        static bool Uses(XElement node,string property,string key)=>(string?)node.Attribute(property)=="{ThemeResource "+key+"}";
        static string Fn(string code,string name)=>PlayerDeskSources.Member(code,name);
        int n=0; void Check(bool ok,string why) { if(!ok) throw new InvalidDataException(why); n++; }
        var app=Xml("App.xaml"); var dict=Xml("Themes/DeskAppearance.xaml");
        Check(app.Descendants().Count(e=>(string?)e.Attribute("Source")=="ms-appx:///Themes/DeskAppearance.xaml")==1,"the palette is actually imported once at application scope");
        var variants=dict.Elements().Single(e=>e.Name.LocalName=="ResourceDictionary.ThemeDictionaries");
        var hc=Key(variants,"HighContrast");
        foreach(var (system,roles) in new[]{("WindowColor","Canvas Card Inset Rail AccentSoft Hero WallpaperShade"),
            ("WindowTextColor","Stroke ControlStroke Text Muted Accent HeroInk HeroDetail Success Info Caution Critical"),
            ("HighlightColor","AccentFill AccentHover AccentPressed"),("HighlightTextColor","OnAccent"),("GrayTextColor","SystemDisabledText")})
            foreach(var role in roles.Split(' ')) Check(Uses(Key(hc,"DeskP2"+role+"Brush"),"Color","SystemColor"+system), "contrast theme uses the paired OS color, not user color: "+role);
        var apply=Code("Services/DeskAppearanceResources.cs"); var colors=Fn(apply,"Apply");
        Check(colors.Contains("ThemeDictionaries[\"Default\"]") && colors.Contains("ThemeDictionaries[\"Light\"]") && !colors.Contains("HighContrast"),"recoloring theme palettes does not overwrite system contrast colors");
        Check(Key(hc,"DeskP2WallpaperOpacity").Value=="0" && new[]{"Light","Default"}.All(t=>double.Parse(Key(Key(variants,t),"DeskP2WallpaperOpacity").Value,CultureInfo.InvariantCulture)==DeskAppearancePalette.WallpaperOpacity),"wallpaper opacity used by actual XAML matches the numeric compositor; high contrast suppresses artwork");
        var aliases=dict.Elements().Where(e=>e.Name.LocalName=="StaticResource").ToDictionary(e=>(string)e.Attribute(x+"Key")!,e=>(string)e.Attribute("ResourceKey")!);
        foreach(var (alias,role) in new[]{("NavigationViewDefaultPaneBackground","Rail"),("NavigationViewExpandedPaneBackground","Rail"),("NavigationViewItemForeground","Text"),
            ("NavigationViewItemBackgroundSelected","NavSelected"),("NavigationViewItemBackgroundSelectedPointerOver","NavSelectedHover"),("NavigationViewItemBackgroundSelectedPressed","NavSelectedPressed"),
            ("NavigationViewItemForegroundSelected","NavSelectedText"),("NavigationViewItemForegroundSelectedPointerOver","NavSelectedText"),("NavigationViewItemForegroundSelectedPressed","NavSelectedText"),
            ("NavigationViewItemForegroundDisabled","DisabledItem"),("AccentButtonForeground","OnAccent"),("ToggleSwitchKnobFillOn","OnAccent"),("ToggleSwitchKnobFillOnPointerOver","OnAccent"),
            ("ToggleSwitchKnobFillOnPressed","OnAccent"),("NavigationViewItemBackgroundPointerOver","HoverFill"),("NavigationViewItemForegroundPointerOver","HoverText")})
            Check(aliases.TryGetValue(alias,out var target) && target=="DeskP2Live"+role+"Brush" && Key(dict,target).Name.LocalName=="SolidColorBrush","cached active native alias resolves to the correct live brush: "+alias);
        var mirror=Fn(apply,"ApplyActiveVariant");
        Check(mirror.Contains("highContrast ? \"HighContrast\" : dark ? \"Default\" : \"Light\"") && mirror.Contains("SetColor((SolidColorBrush)tokens[")
            && mirror.Contains("Mirror(\"DisabledItem\", highContrast ? \"SystemDisabledText\" : \"Muted\")")
            && mirror.Contains("Mirror(\"NavSelected\", highContrast ? \"AccentFill\" : \"AccentSoft\")")
            && mirror.Contains("Mirror(\"NavSelectedText\", highContrast ? \"OnAccent\" : \"Text\")"),
            "native brushes are updated in place from actual active colors including user-chosen HC disabled text and glass/HC nav selection");
        var shell=Xml("MainWindow.xaml"); var root=Named(shell,"RootGrid"); var layer=Named(root,"DeskWallpaperLayer");
        Check((string?)root.Attribute("Background")=="{StaticResource DeskWindowGroundBrush}" && Uses(layer,"Opacity","DeskP2WallpaperOpacity") && layer.Parent==root
            && (string?)layer.Attribute("IsHitTestVisible")=="False" && Named(layer,"DeskWallpaperCrop").Parent?.Name.LocalName=="Grid.Clip"
            && new[]{"BgImage","BgDim"}.All(n=>Named(layer,n).Parent==layer) && Uses(Named(layer,"BgDim"),"Background","DeskP2WallpaperShadeBrush"),"one decorative picture + shade group can never paint the reserved glass area");
        var nav=Named(root,"NavView");var contentPlate=nav.Descendants().Single(e=>(string?)e.Attribute(x+"Key")=="NavigationViewContentBackground");
        Check((string?)nav.Attribute("Background")=="Transparent" && (string?)Named(root,"ContentFrame").Attribute("Background")=="Transparent" && (string?)contentPlate.Attribute("ResourceKey")=="DeskContentCoatBrush"
            && mirror.Contains("nativeMaterial && !highContrast ? clear : canvas") && mirror.Contains("nativeMaterial && !highContrast ? canvas : clear"),"native shell uses exactly one readable coat, not a whole-window blanket on top of the content plate; solid mode paints its ground under art");
        var native=Code("MainWindow.Appearance.cs"); var refresh=Fn(native,"RefreshDeskAppearance"); var actual=Fn(native,"ApplyDeskAppearance");
        Check(refresh.Contains("AppSettingsStore.Read()") && !refresh.Contains("Update(") && !actual.Contains("AppSettingsStore.Update") && !actual.Contains("Navigate") && actual.Contains("DeskAppearancePalette.SelectBackdrop(")
            && actual.Contains("ConnectDeskBackdrop(candidate, out var nativeReason)") && actual.Contains("actual != DeskBackdropKind.Solid") && actual.Contains("DeskAppearanceResources.ApplyActiveVariant(") && actual.Contains("UpdateDeskWallpaperClip();") && Fn(native,"UpdateDeskWallpaperClip").Contains("DeskWallpaperCrop.Rect = bounds"),"system events read previous preferences and select from connected material, without navigating, writing the image preference or granting destructive actions");
        var connect=Fn(native,"ConnectDeskBackdrop");
        var aero=Code("Services/DeskAeroBackdrop.cs"); var attach=Fn(aero,"OnTargetConnected"); var release=Fn(aero,"Release");
        Check(attach.Contains("new MicaController()") && connect.Contains("new DeskAeroBackdrop(") && connect.Contains("_deskBackdrop = DeskBackdropKind.Solid") && connect.Contains("SystemBackdrop = null"),"both automatic and explicit materials use observed native controllers; connection failure falls back to solid");
        Check(attach.Contains("new DesktopAcrylicController") && attach.Contains("DesktopAcrylicKind.Base") && attach.Contains("!_controller.AddSystemBackdropTarget(connectedTarget)") && release.Contains("controller.RemoveAllSystemBackdropTargets()") && release.Contains(".Dispose()"), "one native desktop target with deterministic detach");
        var sync=Fn(aero,"SyncSystemAppearance"); var defaultsChanged=Fn(aero,"OnDefaultSystemBackdropConfigurationChanged");
        Check(attach.Contains("_configuration = new SystemBackdropConfiguration { IsInputActive = presented }") && attach.Contains("_controller.SetSystemBackdropConfiguration(_configuration)") && attach.Contains("SyncSystemAppearance(connectedTarget, xamlRoot, _configuration)") && defaultsChanged.Contains("SyncSystemAppearance(target, xamlRoot, _configuration)") && !defaultsChanged.Contains("SetSystemBackdropConfiguration"),"only our own stable rendering policy is attached; focus changes never replace it with WinUI's default policy");
        Check(sync.Contains("defaults = GetDefaultSystemBackdropConfiguration(") && sync.Contains("material.Theme = defaults.Theme") && sync.Contains("material.IsHighContrast = defaults.IsHighContrast") && sync.Contains("material.HighContrastBackgroundColor = defaults.HighContrastBackgroundColor") && !sync.Contains("IsInputActive") && !System.Text.RegularExpressions.Regex.IsMatch(aero,@"defaults\.\w+\s*=(?!=)"),"WinUI configuration is read-only; preserve theme and both high-contrast values, not input activity");
        var presentation=Fn(Code("MainWindow.Presentation.cs"),"RefreshWindowPresentation"); var setPresented=Fn(aero,"SetPresented");
        Check(connect.Contains("bool presented = IsUiPresented") && connect.Contains("glass.SetPresented(presented)") && setPresented.Contains("material.IsInputActive = value") && presentation.IndexOf("if (_uiWasPresented == presented) return;",StringComparison.Ordinal)>=0 && presentation.IndexOf("QueueDeskAppearance();",StringComparison.Ordinal)>presentation.IndexOf("_uiWasPresented = presented;",StringComparison.Ordinal),"visible inactive windows retain the material and hidden/minimized windows suspend it without polling");
        Check(!new[]{"SetForegroundWindow(","SetActiveWindow(","SetFocus(",".Activate(",".Focus(","SendInput(","AttachThreadInput("}.Any(s=>aero.Contains(s)||native.Contains(s)),"appearance never takes input or reactivates the window");
        Check(connect.Contains("state != SystemBackdropState.Active || !hasMaterialBrush") && connect.Contains("SystemBackdrop is not DeskAeroBackdrop glass") && aero.Contains("_controller?.State") && aero.Contains("_target?.SystemBackdrop is { } brush && brush is not Windows.UI.Composition.CompositionColorBrush") && connect.Contains("SystemBackdropState.HighContrast") && connect.Contains("SystemBackdropState.Fallback when !presented") && actual.Contains("PowerManager.EnergySaverStatus") && actual.Contains("AdvancedEffectsEnabled") && actual.Contains("DeskAppearanceSystemWatch.IsRemoteSession"),"only an active attached native material yields translucent paint; accessibility, remote, battery and transparency still win");
        var waitForBrush=Fn(aero,"TrackPendingBrush");
        Check(connect.Contains("glass.TrackPendingBrush(state == SystemBackdropState.Active && !hasMaterialBrush)") && waitForBrush.Contains("!waiting || !presented || _target is null") && waitForBrush.Contains("_brushChecks >= 7") && waitForBrush.Contains("_brushCheck.IsRepeating = false") && release.Contains("timer.Stop()") && release.Contains("timer.Tick -= OnBrushCheck"),"a delayed SDK brush gets bounded connection-only rechecks, cancelled when hidden, ready or disconnected");
        foreach(var k in new[]{"TextControlBackground","TextControlBackgroundFocused","ComboBoxBackground","ComboBoxDropDownBackground","NumberBoxPopupBackground","FlyoutPresenterBackground","ContentDialogBackground"})
            Check(aliases.TryGetValue(k,out var paint) && paint=="DeskP4LiveEditorBrush" && Key(dict,paint).Name.LocalName=="SolidColorBrush","native editing and transient surfaces have an opaque plate independent of the shell: "+k);
        Check(Uses(Key(hc,"DeskP4EditorBrush"),"Color","SystemColorWindowColor") && Uses(Key(hc,"DeskP4SelectionHoverBrush"),"Color","SystemColorHighlightColor") && Uses(Key(hc,"DeskP4SelectionPressedBrush"),"Color","SystemColorHighlightColor"),"P4 editor and selection states preserve the system contrast pairs");
        var bg=Fn(Code("MainWindow.Presentation.cs"),"ApplyBackgroundImage");
        Check(bg.Contains("BackgroundManager.DimOpacity") && bg.Contains("BgDim.Opacity = dim") && !bg.Contains("BgDim.Background ="),"user dim changes an opacity without replacing the semantic theme-dependent shade");
        var dashboard=Code("Views/DashboardPage.xaml.cs");
        Check(Fn(dashboard,"Page_Loaded").Contains("AttachArtworkTone()") && Fn(dashboard,"Page_Unloaded").Contains("DetachArtworkTone()") && Fn(dashboard,"FollowArtworkTone").Contains("SolidColorBrush.ColorProperty")
            && Fn(dashboard,"PaintArtworkFeather").Contains("tone.Color") && Fn(dashboard,"DetachArtworkTone").Contains("UnregisterPropertyChangedCallback"),"decorative feather updates from the active object and unsubscribes without altering read-only health behavior");
        var editor=Xml("Views/SettingsPage.Appearance.xaml"); var settings=Xml("Views/SettingsPage.xaml");
        Check(Named(settings,"AppearanceEditor").Name.LocalName=="SettingsAppearanceEditor","settings hosts the real production editor");
        foreach(var (picker,handler,options) in new[]{("AppearanceThemePicker","Theme_SelectionChanged","浅色 深色 跟随系统"),("AppearanceMaterialPicker","Material_SelectionChanged","跟随系统 通透玻璃 实色")})
        {
            var node=Named(editor,picker); Check(node.Name.LocalName=="ComboBox" && (string?)node.Attribute("SelectionChanged")==handler && node.Attribute("AutomationProperties.Name")!=null
                && node.Elements().Select(e=>(string?)e.Attribute("Content")).SequenceEqual(options.Split(' ')),"persisted indices map to the actually displayed native options: "+picker);
        }
        var swatch=editor.Descendants().Single(e=>(string?)e.Attribute("Click")=="AccentSwatch_Click");
        Check((string?)swatch.Attribute("Tag")=="{x:Bind Hex}" && (string?)swatch.Attribute("AutomationProperties.ItemStatus")=="{x:Bind SelectionStatus, Mode=OneWay}" && swatch.Attribute("AutomationProperties.Name")!=null,"selected swatch is identified by name and selected state, not color alone");
        var editorCs=Code("Views/SettingsPage.Appearance.xaml.cs"); var host=Code("Views/SettingsPage.xaml.cs"); var snapshot=Fn(editorCs,"ShowAppearance");
        Check(snapshot.Contains("_showingSnapshot = true") && snapshot.Contains("finally { _showingSnapshot = false;") && editorCs.Contains("_hasSnapshot && !_showingSnapshot") && !editorCs.Contains("AppSettingsStore") && !editorCs.Contains("BackgroundManager"),"repainting the real controls does not call persistence and suppresses selector/slider events even on a failed refresh");
        foreach(var handler in new[]{"Theme_SelectionChanged","Material_SelectionChanged","Wallpaper_Toggled","Dim_ValueChanged","AccentSwatch_Click","ChooseImage_Click","ResetImage_Click","CustomAccent_Click"})
            Check(Fn(editorCs,handler).Contains("AcceptsEdits"),"only user changes after the first snapshot can send input: "+handler);
        var shown=Fn(host,"RefreshAppearanceEditor"); var commit=Fn(host,"ChangeAppearance"); var pickerCode=Fn(host,"ChooseCustomAccent");
        Check(shown.Contains("AppSettingsStore.Read()") && shown.Contains("ViewModel.ReadAppearancePreferences(settings)") && shown.Contains("AppearanceEditor.ShowAppearance(") && !shown.Contains("UpdateRequired") && !shown.Contains("Navigate"),"settings reloads current committed preferences without being interpreted as a user edit");
        Check(commit.Contains("catch (Exception") && commit.IndexOf("edit();",StringComparison.Ordinal)<commit.IndexOf("RefreshAppearanceEditor()",StringComparison.Ordinal) && commit.Contains("ShowNotice(message)") && !commit.Contains("Navigate"),"failed disk write is followed by committed UI state + notice, without reopening the page");
        Check(pickerCode.Contains("ContentDialogResult.Primary && IsLoaded") && pickerCode.IndexOf("ContentDialogResult.Primary",StringComparison.Ordinal)<pickerCode.IndexOf("ApplyAccent(picker.Color)",StringComparison.Ordinal),"cancelling the custom picker or leaving the page cannot persist a pending color");
        Check(Uses(Named(editor,"AppearancePreview"),"Background","DeskP2CanvasBrush") && !Named(editor,"AppearancePreview").Descendants().Any(e=>e.Name.LocalName=="Button") && Named(editor,"DimSlider").Attribute("ValueChanged")?.Value=="Dim_ValueChanged", "preview reflects real tokens without interactive fake controls; dim uses a single named user slider");
        Console.WriteLine($"Appearance UI wiring: {n} XAML and member-local contracts, paired OS contrast roles, actual native keys, guarded editor and shell; source only, not a claim about monitor pixels.");
    }
}
