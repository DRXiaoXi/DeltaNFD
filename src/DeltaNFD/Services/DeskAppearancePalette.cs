namespace DeltaNFD.Services;

internal enum DeskBackdropKind { Solid, Mica, Acrylic }

/// <summary>Window-independent sRGB tokens. Values are straight (not premultiplied) 0xAARRGGBB.</summary>
internal sealed record DeskAppearancePalette(
    uint Canvas, uint Card, uint Inset, uint Rail, uint Stroke, uint ControlStroke, uint Text, uint Muted,
    uint Accent, uint AccentFill, uint OnAccent, uint AccentSoft, uint AccentHover, uint AccentPressed,
    uint Hero, uint HeroInk, uint HeroDetail, uint WallpaperShade,
    uint Success, uint Info, uint Caution, uint Critical, uint Editor, uint SelectionHover, uint SelectionPressed)
{
    internal const double WallpaperOpacity = 0.18;
    private const uint Black = 0xff000000, White = 0xffffffff;

    internal static DeskBackdropKind SelectBackdrop(int materialIndex, bool highContrast, bool transparencyEnabled,
        bool micaSupported, bool acrylicSupported, bool? energySaver = false, bool remoteSession = false) =>
        (highContrast || !transparencyEnabled || energySaver != false || remoteSession) ? DeskBackdropKind.Solid : materialIndex switch
    {
        0 or 1 when acrylicSupported => DeskBackdropKind.Acrylic,
        0 when micaSupported => DeskBackdropKind.Mica, // automatic only; never substitute wallpaper for explicitly requested glass
        _ => DeskBackdropKind.Solid
    };

    internal static DeskAppearancePalette Create(uint accent, bool dark, bool translucent)
    {
        accent |= 0xff000000; // Custom picker alpha is not a text/window opacity setting.
        uint Tone(uint night, uint day, double tint) => Mix(dark ? night : day, accent, tint);
        uint Surface(uint color, byte alpha) => (color & 0x00ffffff) | ((translucent ? (uint)alpha : 255u) << 24);

        // Separate reading plates for content and rail, both directly over the native material. There
        // is no whole-window pigment beneath them. Cards use a cool lifted frost over the canvas.
        var canvas = Surface(translucent ? Tone(0xff08111a, 0xfff5f9fc, 0.018) : Tone(0xff101a23, 0xffedf2f4, 0.026), dark ? (byte)0x96 : (byte)0x8e);
        var card = Surface(translucent ? Tone(0xff2a3d4f, 0xffffffff, 0.040) : Tone(0xff1d2b36, 0xfffcfdfd, 0.024), dark ? (byte)0x4e : (byte)0x6e);
        var inset = Surface(translucent ? Tone(0xff314658, 0xffe4eef5, 0.048) : Tone(0xff273642, 0xffe6ecef, 0.034), dark ? (byte)0x6a : (byte)0x78);
        var rail = Surface(translucent ? Tone(0xff0b1520, 0xffeef5fa, 0.024) : Tone(0xff15242e, 0xffe7eef1, 0.060), dark ? (byte)0xa2 : (byte)0x98);
        var editor = Tone(0xff1c2833, 0xfffafcfd, 0.018); // opaque, including popups that live outside our canvas
        var soft = Tone(0xff223444, 0xffdfedf7, dark ? 0.22 : 0.16);
        // Move toward the contrasting pole: a custom accent identical to the soft plate must still have distinct states.
        var selectionHover = Mix(soft, dark ? White : Black, 0.055);
        var selectionPress = Mix(soft, dark ? White : Black, 0.11);
        var edge = dark ? White : Black;
        // Native mode: optional art and its dimmer are BELOW either reading plate. The worst
        // possible combined native+art color is still the pole. Solid mode keeps art OVER its
        // opaque canvas. Bound both reading paths and arbitrary panel nesting, independent of DWM.
        var wall = translucent ? Over(canvas, edge) : Mix(canvas, edge, WallpaperOpacity);
        var railWall = translucent ? Over(rail, edge) : rail;
        uint[] bounds = [wall, railWall, Over(card, wall), Over(inset, wall), Over(card, railWall), Over(inset, railWall), card, inset, rail, soft, editor, selectionHover, selectionPress];
        uint BoundChannel(int shift) => dark ? bounds.Max(c => (c >> shift) & 255) : bounds.Min(c => (c >> shift) & 255);
        var bound = 0xff000000 | (BoundChannel(16) << 16) | (BoundChannel(8) << 8) | BoundChannel(0);
        uint Ink(uint start, double ratio = 4.6) => Readable(start, dark, bound, ratio);
        var text = Ink(dark ? 0xfff3f7fa : 0xff14232c, 5.4);
        var muted = Ink(dark ? 0xffb6c6d0 : 0xff44545e);
        var ink = Ink(accent);
        var onAccent = dark ? 0xff0a1620 : White;
        // Allocate extra contrast for the two enabled interaction states; each uses a different shared brush.
        var fill = Readable(Mix(accent, dark ? Black : White, 0.055), dark, onAccent, 6.9);
        fill = Readable(fill, dark, bound, 3.15);
        uint State(double t) => Readable(Mix(fill, onAccent, t), dark, onAccent, 4.65);
        var heroBase = Tone(0xff162a3a, 0xffd8eaf6, dark ? 0.24 : 0.20);
        var hero = Surface(heroBase, dark ? (byte)0xd8 : (byte)0xdc);
        var heroBound = translucent ? Over(hero, edge) : heroBase;
        // Diagnostic hue never follows the user's accent; only its lightness may move to keep the text readable.
        uint Status(uint night, uint day) => Ink(dark ? night : day);
        var heroInk = Readable(dark ? 0xfff6fafb : 0xff142730, dark, heroBound, 6.2);
        var heroDetail = Readable(Tone(0xffcbdde5, 0xff354d5a, 0.57), dark, heroBound, 4.7);
        var stroke = translucent
            ? Surface(dark ? Mix(0xffd8ecff, accent, 0.14) : Mix(0xff1d364a, accent, 0.12), dark ? (byte)0x38 : (byte)0x2e)
            : Tone(0xff415361, 0xffb4c3cc, 0.07);
        return new(canvas, card, inset, rail, stroke,
            Ink(dark ? 0xff899ba6 : 0xff657780, 3.05), text, muted, ink, fill, onAccent, soft, State(0.085), State(0.175),
            hero, heroInk, heroDetail, dark ? 0xff0e1720 : 0xfff7fafb,
            Status(0xff82d9ae, 0xff146348), Status(0xffa7ceff, 0xff25588d),
            Status(0xffffcc78, 0xff87510d), Status(0xffffa9aa, 0xffa52c39), editor, selectionHover, selectionPress);
    }

    private static uint Readable(uint source, bool lighten, uint surface, double ratio)
    {
        var target = lighten ? (Luminance(surface) + 0.05) * ratio - 0.05 : (Luminance(surface) + 0.05) / ratio - 0.05;
        bool Meets(uint c) => lighten ? Luminance(c) >= target : Luminance(c) <= target;
        if (Meets(source)) return source;
        var pole = lighten ? White : Black;
        int low = 0, high = 255;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (Meets(Mix(source, pole, middle / 255d))) high = middle;
            else low = middle + 1;
        }
        return Mix(source, pole, high / 255d);
    }

    private static uint Over(uint foreground, uint opaqueBackground) => Mix(opaqueBackground, foreground, (foreground >> 24) / 255d);

    private static uint Mix(uint a, uint b, double amount)
    {
        uint Channel(int shift)
        {
            var left = (a >> shift) & 255;
            var right = (b >> shift) & 255;
            return (uint)Math.Round(left * (1 - amount) + right * amount, MidpointRounding.AwayFromZero);
        }
        return 0xff000000 | (Channel(16) << 16) | (Channel(8) << 8) | Channel(0);
    }

    private static double Luminance(uint rgb)
    {
        double Linear(int shift)
        {
            var s = ((rgb >> shift) & 255) / 255d;
            return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Linear(16) + 0.7152 * Linear(8) + 0.0722 * Linear(0);
    }
}
