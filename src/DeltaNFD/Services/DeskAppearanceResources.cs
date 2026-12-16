using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace DeltaNFD.Services;

/// <summary>Update the two real WinUI dictionaries, not a detached copy and not a page-local replacement.</summary>
internal static class DeskAppearanceResources
{
    internal static void Apply(ResourceDictionary tokens, uint accent, bool translucent)
    {
        ApplyVariant((ResourceDictionary)tokens.ThemeDictionaries["Default"], DeskAppearancePalette.Create(accent, true, translucent));
        ApplyVariant((ResourceDictionary)tokens.ThemeDictionaries["Light"], DeskAppearancePalette.Create(accent, false, translucent));
        // HighContrast has live system color references. Never inject the user's accent into that dictionary.
    }

    private static void ApplyVariant(ResourceDictionary d, DeskAppearancePalette p)
    {
        void Set(string key, uint value) => SetColor((SolidColorBrush)d[key], AsColor(value));
        Set("DeskP2CanvasBrush", p.Canvas); Set("DeskP2CardBrush", p.Card); Set("DeskP2InsetBrush", p.Inset);
        Set("DeskP2RailBrush", p.Rail); Set("DeskP2StrokeBrush", p.Stroke); Set("DeskP2ControlStrokeBrush", p.ControlStroke);
        Set("DeskP4EditorBrush", p.Editor); Set("DeskP4SelectionHoverBrush", p.SelectionHover); Set("DeskP4SelectionPressedBrush", p.SelectionPressed);
        Set("DeskP2TextBrush", p.Text); Set("DeskP2MutedBrush", p.Muted);
        Set("DeskP2AccentBrush", p.Accent); Set("DeskP2AccentFillBrush", p.AccentFill); Set("DeskP2OnAccentBrush", p.OnAccent);
        Set("DeskP2AccentSoftBrush", p.AccentSoft); Set("DeskP2AccentHoverBrush", p.AccentHover); Set("DeskP2AccentPressedBrush", p.AccentPressed);
        Set("DeskP2HeroBrush", p.Hero); Set("DeskP2HeroInkBrush", p.HeroInk); Set("DeskP2HeroDetailBrush", p.HeroDetail);
        Set("DeskP2WallpaperShadeBrush", p.WallpaperShade);
        Set("DeskP2SuccessBrush", p.Success); Set("DeskP2InfoBrush", p.Info); Set("DeskP2CautionBrush", p.Caution); Set("DeskP2CriticalBrush", p.Critical);
        // Older templates can request Color rather than Brush. Live enabled states use the shared aliases above.
        void SetValue(string key, uint value) { var color = AsColor(value); if (!color.Equals(d[key])) d[key] = color; }
        SetValue("SystemAccentColor", p.AccentFill); SetValue("SystemAccentColorDark1", p.AccentFill);
        SetValue("SystemAccentColorDark2", p.Accent); SetValue("SystemAccentColorDark3", p.Accent);
        SetValue("SystemAccentColorLight1", p.Accent); SetValue("SystemAccentColorLight2", p.AccentFill); SetValue("SystemAccentColorLight3", p.Accent);
    }

    // Only roles actually referenced by retained native control brushes need an active mirror.
    private static readonly string[] NativeRoles = ["Card", "Inset", "Rail", "Stroke", "ControlStroke", "Text", "Muted", "Accent", "AccentFill", "OnAccent", "AccentSoft", "AccentHover", "AccentPressed", "Hero"];

    internal static void ApplyActiveVariant(ResourceDictionary tokens, bool dark, bool highContrast, bool nativeMaterial = false)
    {
        var variant = (ResourceDictionary)tokens.ThemeDictionaries[highContrast ? "HighContrast" : dark ? "Default" : "Light"];
        Color From(string key) => ((SolidColorBrush)variant[key]).Color;
        void Mirror(string name, string role) => SetColor((SolidColorBrush)tokens["DeskP2Live" + name + "Brush"], From("DeskP2" + role + "Brush"));
        // WinUI can keep SplitView.PaneBackground and checked/hover state resources from when the template was first created.
        // Mutate stable active instances; touching only the newly-selected dictionary left navigation dark in a light root.
        var canvas = From("DeskP2CanvasBrush");
        var clear = Microsoft.UI.Colors.Transparent;
        SetColor((SolidColorBrush)tokens["DeskWindowGroundBrush"], nativeMaterial && !highContrast ? clear : canvas);
        SetColor((SolidColorBrush)tokens["DeskContentCoatBrush"], nativeMaterial && !highContrast ? canvas : clear);
        SetColor((SolidColorBrush)tokens["DeskTitleCoatBrush"], nativeMaterial && !highContrast ? canvas : From("DeskP2CardBrush"));
        foreach (var role in NativeRoles) Mirror(role, role);
        void MirrorP4(string role) => SetColor((SolidColorBrush)tokens["DeskP4Live" + role + "Brush"], From("DeskP4" + role + "Brush"));
        MirrorP4("Editor"); MirrorP4("SelectionHover"); MirrorP4("SelectionPressed");
        SetColor((SolidColorBrush)tokens["DeskP4LiveSelectionMarkBrush"], From(highContrast ? "DeskP2OnAccentBrush" : "DeskP2AccentBrush"));
        Mirror("HoverText", highContrast ? "OnAccent" : "Text");
        Mirror("HoverFill", highContrast ? "AccentFill" : "AccentSoft");
        Mirror("NavSelected", highContrast ? "AccentFill" : "AccentSoft");
        SetColor((SolidColorBrush)tokens["DeskP2LiveNavSelectedHoverBrush"], From(highContrast ? "DeskP2AccentHoverBrush" : "DeskP4SelectionHoverBrush"));
        SetColor((SolidColorBrush)tokens["DeskP2LiveNavSelectedPressedBrush"], From(highContrast ? "DeskP2AccentPressedBrush" : "DeskP4SelectionPressedBrush"));
        Mirror("NavSelectedText", highContrast ? "OnAccent" : "Text");
        Mirror("PressCard", highContrast ? "AccentFill" : "Card");
        Mirror("PressInset", highContrast ? "AccentFill" : "Inset");
        Mirror("DisabledItem", highContrast ? "SystemDisabledText" : "Muted");
        // The old StaticResource progress and chip names alias these same instances.
        var soft = From("DeskP2AccentSoftBrush");
        if (tokens["HeroGradientBrush"] is LinearGradientBrush gradient && gradient.GradientStops.Count == 2)
        {
            var hero = From("DeskP2HeroBrush");
            if (!gradient.GradientStops[0].Color.Equals(hero)) gradient.GradientStops[0].Color = hero;
            if (!gradient.GradientStops[1].Color.Equals(soft)) gradient.GradientStops[1].Color = soft;
        }
    }

    private static void SetColor(SolidColorBrush brush, Color color) { if (!brush.Color.Equals(color)) brush.Color = color; }
    private static Color AsColor(uint c) => Color.FromArgb((byte)(c >> 24), (byte)(c >> 16), (byte)(c >> 8), (byte)c);
}
