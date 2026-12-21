using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;

namespace DeltaNFD.Controls;

/// <summary>玩家工作台的导航图形。Key 只选择本地绘制的轮廓，不是路由、路径或可解析的用户标记。</summary>
public static class DeskToolIcons
{
    public static readonly DependencyProperty KeyProperty = DependencyProperty.RegisterAttached(
        "Key", typeof(string), typeof(DeskToolIcons), new PropertyMetadata(null, OnKeyChanged));

    public static string GetKey(DependencyObject element) => (string?)element.GetValue(KeyProperty) ?? "";
    public static void SetKey(DependencyObject element, string value) => element.SetValue(KeyProperty, value);

    /// <summary>A new visual per owner: NavigationView and search results may show the same address simultaneously.</summary>
    public static IconElement Create(string key)
    {
        var icon = new PathIcon { Width = 20, Height = 20 };
        SetKey(icon, key ?? "");
        return icon;
    }

    // Package IDs are route identities, not artwork. Only the existing manifest vocabulary selects a variant.
    public static string PluginKey(string? manifestIcon) => manifestIcon switch
    {
        "report" => "plugin-icon:report", "settings" => "plugin-icon:settings", "activity" => "plugin-icon:activity",
        "tools" => "plugin-icon:tools", _ => "plugin-icon:puzzle"
    };

    private static void OnKeyChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        if (sender is not PathIcon icon) return;
        // PathIcon paints Data using the native inherited Foreground, including selection and contrast themes.
        // Keep the labelled control in the automation tree, never its decorative drawing.
        icon.IsHitTestVisible = false;
        AutomationProperties.SetAccessibilityView(icon, AccessibilityView.Raw);
        icon.SizeChanged -= IconSizeChanged;
        Draw(icon, args.NewValue as string, ScaleFor(icon.ActualWidth > 0 ? icon.ActualWidth : icon.Width,
            icon.ActualHeight > 0 ? icon.ActualHeight : icon.Height));
        icon.SizeChanged += IconSizeChanged;
    }

    // PathIcon clips Data in its native coordinate system: Width and Height alone don't scale a 24-unit path.
    // Use the actual slot, not DPI or text scale: XAML handles DPI, and a template may resize the same icon.
    private static double ScaleFor(double width, double height) =>
        Math.Min(double.IsFinite(width) && width > 0 ? width : 24, double.IsFinite(height) && height > 0 ? height : 24) / 24;

    private static void IconSizeChanged(object sender, SizeChangedEventArgs args)
    {
        var icon = (PathIcon)sender;
        var scale = ScaleFor(args.NewSize.Width, args.NewSize.Height);
        if (((icon.Data?.Transform as ScaleTransform)?.ScaleX ?? 1) != scale)
            Draw(icon, GetKey(icon), scale);
    }

    private static void Draw(PathIcon icon, string? key, double scale)
    {
        // Install a complete geometry in one step; don't mutate a live path's transform during re-measure.
        var data = (Geometry)XamlBindingHelper.ConvertValue(typeof(Geometry), Grid24 + Contour(key));
        if (scale != 1) data.Transform = new ScaleTransform { ScaleX = scale, ScaleY = scale };
        icon.Data = data;
    }

    // Closed contours on one 24-unit grid; around two units of ink with open counters at 16 DIP.
    // Zero-area corner figures fix the optical box rather than stretching each silhouette to the edges.
    private const string Grid24 = "F0 M0,0 L0,0 Z M24,24 L24,24 Z ";
    private const string Puzzle = "M3 5 Q3 4 4 4 H9 C9 0 15 0 15 4 H20 V9 C24 9 24 15 20 15 V20 H14 C14 16 10 16 10 20 H3 Z M5 6 V18 H8.4 C9.6 13.6 14.4 13.6 15.6 18 H18 V13 H20 C22 13 22 11 20 11 H18 V6 H13 V4.4 C13 2.6 11 2.6 11 4.4 V6 Z";
    private const string Page = "M5 3 H15 L20 8 V21 H5 Z M7 5 V19 H18 V10 H13 V5 Z M15 5.8 V8 H17.2 Z";

    private static string Contour(string? key) => key switch
    {
        // Main destinations: house, film gate + start, controller, toolbox, rewind clock, conversation.
        "dashboard" => "M1.5 10.6 L11 2.9 Q12 2 13 2.9 L22.5 10.6 21.2 12.2 20 11.2 V21 H14 V14 H10 V21 H4 V11.2 L2.8 12.2 Z M6 9.6 V19 H8 V12 H16 V19 H18 V9.6 L12 4.7 Z",
        "frame" => "M4 3 H20 Q22 3 22 5 V19 Q22 21 20 21 H4 Q2 21 2 19 V5 Q2 3 4 3 Z M7 5 H4 V7 H7 Z M13.5 5 H10.5 V7 H13.5 Z M20 5 H17 V7 H20 Z M20 9 H4 V15 H20 Z M7 17 H4 V19 H7 Z M13.5 17 H10.5 V19 H13.5 Z M20 17 H17 V19 H20 Z M10 9.7 L15 12 10 14.3 Z",
        "playdesk" => "M7.4 5.2 C4.8 5.2 3.1 7.1 2.4 10.3 L1.3 15.9 C.5 20.5 4.9 22.3 8.1 18.6 L9.6 17 H14.4 L15.9 18.6 C19.1 22.3 23.5 20.5 22.7 15.9 L21.6 10.3 C20.9 7.1 19.2 5.2 16.6 5.2 Z M7.4 7.2 H16.6 C18.1 7.2 19.1 8.4 19.6 10.7 L20.7 16.3 C21.2 18.9 19.3 19.5 17.4 17.3 L15.3 15 H8.7 L6.6 17.3 C4.7 19.5 2.8 18.9 3.3 16.3 L4.4 10.7 C4.9 8.4 5.9 7.2 7.4 7.2 Z M7 8.5 H9 V10.5 H11 V12.4 H9 V14.4 H7 V12.4 H5 V10.5 H7 Z M16.9 8.5 A1.25 1.25 0 1 1 16.9 11 A1.25 1.25 0 1 1 16.9 8.5 Z M14.5 11.5 A1.25 1.25 0 1 1 14.5 14 A1.25 1.25 0 1 1 14.5 11.5 Z",
        "shelf" => "M8 6 V4.5 Q8 2 10.5 2 H13.5 Q16 2 16 4.5 V6 H19 Q22 6 22 9 V18.5 Q22 21 19.5 21 H4.5 Q2 21 2 18.5 V9 Q2 6 5 6 Z M10 6 H14 V4.5 Q14 4 13.4 4 H10.6 Q10 4 10 4.5 Z M4 8 V11.8 L10 13 V11.7 H14 V13 L20 11.8 V9 Q20 8 19 8 Z M4 14 V18.5 Q4 19 4.6 19 H19.4 Q20 19 20 18.5 V14 L14 15.2 V16 H10 V15.2 Z",
        "historydesk" => "M5 5.4 A9.5 9.5 0 1 1 3.5 17 L5.3 16 A7.5 7.5 0 1 0 6.5 6.9 L9.8 7.1 9.7 9.1 2.6 8.7 3 1.8 5 2 Z M11 6.8 H13 V11.6 L16.7 13.8 15.7 15.5 11 12.8 Z",
        "helpdesk" => "M6 3 H18 Q22 3 22 7 V14 Q22 18 18 18 H11 L5 22 V18 Q2 17.5 2 14 V7 Q2 3 6 3 Z M6 5 Q4 5 4 7 V14 Q4 16 6 16 H7 V18.4 L10.4 16 H18 Q20 16 20 14 V7 Q20 5 18 5 Z M8.8 8.8 Q9.2 6.3 12.1 6.3 C15.8 6.3 16.6 10 13.6 11.6 Q12.8 12 12.8 12.7 H10.9 Q10.9 11 12.4 10.1 C14.3 9.1 13.7 8 12.1 8 Q10.9 8 10.5 9.3 Z M11.9 13.3 A1.05 1.05 0 1 1 11.9 15.4 A1.05 1.05 0 1 1 11.9 13.3 Z",
        "settings" => "M9.2 2 H14.8 L15.4 4.8 17 5.7 19.6 4.9 22.2 9.4 20.1 11.3 V12.8 L22.2 14.6 19.6 19.1 17 18.3 15.4 19.2 14.8 22 H9.2 L8.6 19.2 7 18.3 4.4 19.1 1.8 14.6 3.9 12.8 V11.3 L1.8 9.4 4.4 4.9 7 5.7 8.6 4.8 Z M10.8 4 L10.3 6.2 7.3 8 5.3 7.3 4.4 8.9 5.9 10.4 V13.7 L4.4 15.1 5.3 16.7 7.3 16 10.3 17.8 10.8 20 H13.2 L13.7 17.8 16.7 16 18.7 16.7 19.6 15.1 18.1 13.7 V10.4 L19.6 8.9 18.7 7.3 16.7 8 13.7 6.2 13.2 4 Z M12 8 A4 4 0 1 1 12 16 A4 4 0 1 1 12 8 Z M12 10 A2 2 0 1 1 12 14 A2 2 0 1 1 12 10 Z",

        // A group is not its first tool: flag / monitor / cartridge / tower / import tray.
        "group:play" => "M4 2 H6 V3.5 C10 1.4 12.2 2.1 15.2 3.4 Q18.3 4.8 21.2 2.8 V14.5 Q17.6 16.5 13.6 14.7 C10.8 13.4 9.1 13.4 6 15 V22 H4 Z M6 5.8 V12.8 C9.3 11.4 11.4 11.5 14.5 13 Q17 14.2 19.2 13.2 V6 Q17 6.7 14.3 5.5 C11.3 4.1 9.6 3.9 6 5.8 Z",
        "group:graphics" => "M4 3 H20 Q22 3 22 5 V15 Q22 17 20 17 H13 V19 H17 V21 H7 V19 H11 V17 H4 Q2 17 2 15 V5 Q2 3 4 3 Z M4 5 V15 H20 V5 Z M6 12.2 L9.5 8.4 12.2 11 15.3 7.8 18.6 11.2 17.3 12.5 15.3 10.4 12.3 13.7 9.6 11.1 7.4 13.5 Z",
        "group:game" => "M5 2 H15.7 L20 6.3 V20 Q20 22 18 22 H6 Q4 22 4 20 V3 Q4 2 5 2 Z M6 4 V20 H18 V7.1 L14.9 4 Z M8 6 H13.8 L16 8.2 V13 H8 Z M10 8 V11 H14 V9 L13 8 Z M8 15 H10 V18 H8 Z M12 15 H14 V18 H12 Z",
        "group:system" => "M6 2 H18 Q20 2 20 4 V20 Q20 22 18 22 H6 Q4 22 4 20 V4 Q4 2 6 2 Z M6 4 V20 H18 V4 Z M8 6 H16 V8 H8 Z M8 10 H16 V12 H8 Z M12 14.5 A1.6 1.6 0 1 1 12 17.7 A1.6 1.6 0 1 1 12 14.5 Z",
        "group:imports" => "M11 2 H13 V8 L15.5 5.5 17 7 12 12 7 7 8.5 5.5 11 8 Z M5.3 9 H7.4 L5 15 H9.3 L10.4 17 H13.6 L14.7 15 H19 L16.6 9 H18.7 L22 16.7 V21 H2 V16.7 Z M4 17 V19 H20 V17 H15.8 L14.8 19 H9.2 L8.2 17 Z",
        "group:all" => "M3 3 H10.5 V10.5 H3 Z M5 5 V8.5 H8.5 V5 Z M13.5 3 H21 V10.5 H13.5 Z M15.5 5 V8.5 H19 V5 Z M3 13.5 H10.5 V21 H3 Z M5 15.5 V19 H8.5 V15.5 Z M13.5 13.5 H21 V21 H13.5 Z M15.5 15.5 V19 H19 V15.5 Z",

        // FPS gauge, processor, mechanical metronome.
        "rtss" => "M3.1 18.2 A10 10 0 1 1 20.9 18.2 L19.8 19.8 H4.2 Z M5.2 17.8 H18.8 A8 8 0 1 0 5.2 17.8 Z M10.7 14.7 L16.5 8.8 17.6 9.8 13 16.3 Q11.8 17.3 10.8 16.4 Q10.1 15.8 10.7 14.7 Z M11 6 H13 V8.6 H11 Z M5.8 10.2 L7 8.8 8.9 10.6 7.7 12 Z",
        "lab" => "M7 2 H9 V5 H11 V2 H13 V5 H15 V2 H17 V5 H19 V7 H22 V9 H19 V11 H22 V13 H19 V15 H22 V17 H19 V19 H17 V22 H15 V19 H13 V22 H11 V19 H9 V22 H7 V19 H5 V17 H2 V15 H5 V13 H2 V11 H5 V9 H2 V7 H5 V5 H7 Z M7 7 V17 H17 V7 Z M9 9 H15 V15 H9 Z M11 11 V13 H13 V11 Z",
        "clock" => "M10.3 2 H13.7 L15.8 8.8 14.2 10.8 12.3 4 H11.7 L7.3 18 H16.7 L15.3 13.6 16.9 11.6 19.4 19.2 V22 H4.6 V19.2 Z M10.1 15.2 L18.1 5.8 19.7 7.1 11.6 16.6 Z",

        // Painter's palette, PCI board + fan, shader layers, display-name mask.
        "color-display" => "M12 2 C6.3 2 2 6.4 2 12 C2 17.6 6.4 22 12.2 22 C15.3 22 16.9 20.4 16.3 18.2 L15.8 16.8 C15.5 16 16.1 15.5 17.3 15.5 H18.5 C21 15.5 22 13.9 22 11.6 C22 6.5 17.8 2 12 2 Z M12 4 C16.7 4 20 7.5 20 11.6 Q20 13.5 18.4 13.5 H17.3 C14.7 13.5 13.1 15.2 13.9 17.4 L14.4 18.8 C14.6 19.6 13.7 20 12.2 20 C7.7 20 4 16.5 4 12 C4 7.5 7.5 4 12 4 Z M7.6 9.2 A1.3 1.3 0 1 1 7.6 11.8 A1.3 1.3 0 1 1 7.6 9.2 Z M11.5 6.2 A1.3 1.3 0 1 1 11.5 8.8 A1.3 1.3 0 1 1 11.5 6.2 Z M16 7.5 A1.3 1.3 0 1 1 16 10.1 A1.3 1.3 0 1 1 16 7.5 Z",
        "nvsettings" => "M1.5 3 H5 V5 H20.5 Q22 5 22 6.5 V16 Q22 17.5 20.5 17.5 H16.8 V20 H10 V17.5 H5 V21 H3 V5 H1.5 Z M5 7 V15.5 H20 V7 Z M10 7.6 A3.7 3.7 0 1 1 10 15 A3.7 3.7 0 1 1 10 7.6 Z M10 9.6 A1.7 1.7 0 1 1 10 13 A1.7 1.7 0 1 1 10 9.6 Z M15 10 H18.5 V12 H15 Z",
        "shader" => "M12 2 L22.4 7.2 12 12.4 1.6 7.2 Z M12 4.3 L6 7.2 12 10.1 18 7.2 Z M2.7 10.9 L12 15.5 21.3 10.9 22.3 12.8 12 17.9 1.7 12.8 Z M2.7 16 L12 20.6 21.3 16 22.3 17.9 12 23 1.7 17.9 Z",
        "spoof" => "M2.2 4.2 Q6.7 7.8 12 5.7 Q17.3 7.8 21.8 4.2 V10.7 Q21.6 17.8 12 22 Q2.4 17.8 2.2 10.7 Z M4.3 7.8 V10.7 Q4.4 16.4 12 19.7 Q19.6 16.4 19.7 10.7 V7.8 Q16.1 9.1 12 7.8 Q7.9 9.1 4.3 7.8 Z M6 10 L10.1 11.6 9.6 13.5 5.5 12 Z M13.9 11.6 L18 10 18.5 12 14.4 13.5 Z",

        // Recording slate, linked runtime books, component shield.
        "fsr4" => "M2 2 H10 V4 H4 V10 H2 Z M14 2 H22 V10 H20 V4 H14 Z M2 14 H4 V20 H10 V22 H2 Z M20 14 H22 V22 H14 V20 H20 Z M7 7 H17 V17 H7 Z M9 9 V15 H15 V9 Z",
        "deltagc" => "M2 3 H4 V19 H22 V21 H2 Z M5 13 H8 L11 5 L15 15 L17 10 H22 V12 H18.4 L15 20 L11 10 L9.4 15 H5 Z",
        "gamemods" => "M2 6 L19.8 2 21 7.5 3.4 11.5 H22 V19.5 Q22 21 20.5 21 H3.5 Q2 21 2 19.5 V10.6 Z M4.3 7.5 L4.6 9.2 7.9 8.5 6.2 7.1 Z M8.8 6.5 L10.5 7.9 13.5 7.2 11.8 5.8 Z M14.3 5.3 L16 6.7 18.6 6.1 18.2 4.4 Z M4 13.5 V19 H20 V13.5 Z M10 14.2 L14.4 16.2 10 18.4 Z",
        "runtime" => "M2.5 4 H8.8 V21 H2.5 Z M4.5 6 V16 H6.8 V6 Z M4.5 18 V19 H6.8 V18 Z M10.2 3 H15.5 V21 H10.2 Z M12.2 5 V15.8 H13.5 V5 Z M12.2 18 V19 H13.5 V18 Z M15.8 5 L19.6 4.2 23 19.8 18.5 20.8 Z M18 6.7 L20 18.5 20.8 18.3 18.2 6.6 Z",
        "ace" => "M12 1.5 Q16.2 4.4 21 4.8 V11 C21 16.2 17.2 20 12 22.4 C6.8 20 3 16.2 3 11 V4.8 Q7.8 4.4 12 1.5 Z M12 3.9 Q8.7 6.1 5 6.6 V11 Q5 16.7 12 20.1 Q19 16.7 19 11 V6.6 Q15.3 6.1 12 3.9 Z M7.3 11.6 L8.8 10.2 11 12.5 15.3 8.2 16.8 9.6 11 15.5 Z",

        // System sliders, process hierarchy, extension plug.
        "system" => "M2 5 H6 V3 H11 V5 H22 V7 H11 V9 H6 V7 H2 Z M7.8 4.8 V7.2 H9.2 V4.8 Z M2 11 H14 V9 H19 V11 H22 V13 H19 V15 H14 V13 H2 Z M15.8 10.8 V13.2 H17.2 V10.8 Z M2 17 H7 V15 H12 V17 H22 V19 H12 V21 H7 V19 H2 Z M8.8 16.8 V19.2 H10.2 V16.8 Z",
        "process" => "M3 3 H10 V8 H7.5 V11 H13 V9 H21 V15 H13 V13 H7.5 V18 H13 V16 H21 V22 H13 V20 H5.5 V8 H3 Z M5 5 V6 H8 V5 Z M15 11 V13 H19 V11 Z M15 18 V20 H19 V18 Z",
        "plugins" => "M7 2 H9 V7 H15 V2 H17 V7 H19 V11 Q19 16.7 13 18 V19 Q13 22 10 22 H6 V20 H10 Q11 20 11 19 V18 Q5 16.7 5 11 V7 H7 Z M7 9 V11 Q7 15.6 12 16.1 Q17 15.6 17 11 V9 Z",

        // Existing package manifest vocabulary. A plug-in's own string never becomes geometry or a URI.
        "plugin-icon:report" => Page + " M8.7 14 H10.4 V17.5 H8.7 Z M11.4 11.8 H13.1 V17.5 H11.4 Z M14.1 13.1 H15.8 V17.5 H14.1 Z",
        "plugin-icon:settings" => "M8 2.5 A4.5 4.5 0 1 1 8 11.5 A4.5 4.5 0 1 1 8 2.5 Z M8 4.5 A2.5 2.5 0 1 1 8 9.5 A2.5 2.5 0 1 1 8 4.5 Z M7 13 H9 V21 H7 Z M15 3 H17 V11 H15 Z M16 12.5 A4.5 4.5 0 1 1 16 21.5 A4.5 4.5 0 1 1 16 12.5 Z M16 14.5 A2.5 2.5 0 1 1 16 19.5 A2.5 2.5 0 1 1 16 14.5 Z",
        "plugin-icon:activity" => "M2 11 H6 L9.3 3.1 H11.2 L13.5 17.1 16.3 10.8 H22 V13 H17.8 L14.4 21 H12.5 L10.1 7.2 7.5 13.2 H2 Z",
        "plugin-icon:tools" => "M14.3 2.2 C10.4 2 7.7 5 8.4 8.9 L2.4 15.4 C.3 17.9 2.1 21.7 5.3 21.6 Q6.6 21.6 7.6 20.5 L14.1 13.7 C18.9 14.6 22.4 10.7 21.5 6 L17.1 10.1 14.5 9.5 14 7 18.4 2.8 Q16.5 2 14.3 2.2 Z M10.6 9.4 C9.8 6.5 11.2 4.7 13.8 4.3 L11.8 6.3 12.8 11.2 17.7 12.2 19.7 10.3 Q18.1 13.3 13.4 11.5 L6.1 19.1 C4.8 20.4 2.7 18.5 4 17 Z",
        "plugin-icon:puzzle" => Puzzle,

        // Small contextual marks use the same optical grid and inherited ink.
        "toolsdesk" or "search" => "M10.2 2 A8.2 8.2 0 1 1 10.2 18.4 A8.2 8.2 0 1 1 10.2 2 Z M10.2 4.1 A6.1 6.1 0 1 1 10.2 16.3 A6.1 6.1 0 1 1 10.2 4.1 Z M16 17.6 L17.6 16 22.5 20.9 20.9 22.5 Z",
        "target" => "M11 2 H13 V4 A8.1 8.1 0 0 1 20 11 H22 V13 H20 A8.1 8.1 0 0 1 13 20 V22 H11 V20 A8.1 8.1 0 0 1 4 13 H2 V11 H4 A8.1 8.1 0 0 1 11 4 Z M12 6 A6 6 0 1 1 12 18 A6 6 0 1 1 12 6 Z M12 9.5 A2.5 2.5 0 1 1 12 14.5 A2.5 2.5 0 1 1 12 9.5 Z",
        "memory" => "M2 5 H22 V10.5 Q19.4 12 22 13.5 V17 H20 V20 H18 V17 H16 V20 H14 V17 H12 V20 H10 V17 H8 V20 H6 V17 H3 V13.5 Q5.4 12 2 10.5 Z M4 7 V9.4 Q7.3 12 5 14.4 V15 H19.7 Q17.7 12.1 20 9.4 V7 Z M7.6 8.7 H11 V13.3 H7.6 Z M13 8.7 H16.4 V13.3 H13 Z",
        "open" => "M8 4.2 L9.5 2.7 18.8 12 9.5 21.3 8 19.8 15.8 12 Z",
        "lock" => "M7 9 V7 A5 5 0 1 1 17 7 V9 H18 Q20 9 20 11 V20 Q20 22 18 22 H6 Q4 22 4 20 V11 Q4 9 6 9 Z M9 9 H15 V7 A3 3 0 1 0 9 7 Z M6 11 V20 H18 V11 Z M11 13.5 H13 V17.5 H11 Z",
        _ when key?.StartsWith("plugin:", StringComparison.Ordinal) == true => Puzzle,
        _ => Page
    };
}
