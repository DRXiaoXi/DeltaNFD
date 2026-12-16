using DeltaNFD.Services;

// No Windows settings/graphics API is called: the production BCL palette is the subject. The oracle
// independently composites sRGB, then uses the WCAG transfer curve. It does not call palette helpers.
internal static class PlayerDeskPaletteChecks
{
    private static readonly double[] Linear = Enumerable.Range(0,256).Select(i => {
        var s=i/255d; return s <= .04045 ? s / 12.92 : Math.Pow((s + .055) / 1.055, 2.4); }).ToArray();
    private static int Channel(uint c, int shift) => (int)((c >> shift) & 255);
    private static uint Opaque(uint c) => c | 0xff000000u;
    private static uint Composite(uint fg, uint bg, double opacity = 1)
    {
        var a=Channel(fg,24)/255d * opacity;
        uint C(int shift) => (uint)Math.Floor(.5 + (1-a)*Channel(bg,shift) + a*Channel(fg,shift));
        return 0xff000000u | C(16)<<16 | C(8)<<8 | C(0);
    }
    private static double Luma(uint c) => .2126*Linear[Channel(c,16)] + .7152*Linear[Channel(c,8)] + .0722*Linear[Channel(c,0)];
    private static double Contrast(uint ink,uint ground)
    {
        double a=Luma(Composite(ink,ground)), b=Luma(ground);
        return (Math.Max(a,b)+.05)/(Math.Min(a,b)+.05);
    }
    internal static void Run()
    {
        int admission=0, pairChecks=0, palettes=0;
        static void Need(bool ok,string why) { if (!ok) throw new InvalidOperationException(why); }
        bool[] both=[false,true];
        foreach(int idx in new[]{int.MinValue,-1,0,1,2,3,int.MaxValue}) foreach(bool hc in both)
        foreach(bool transparency in both) foreach(bool mica in both) foreach(bool acrylic in both)
        foreach(bool? saver in new bool?[]{false,true,null}) foreach(bool remote in both)
        {
            var allowed=!hc && transparency && saver==false && !remote;
            var expected = allowed && idx is 0 or 1 && acrylic ? DeskBackdropKind.Acrylic :
                allowed && idx==0 && mica ? DeskBackdropKind.Mica : DeskBackdropKind.Solid;
            Need(DeskAppearancePalette.SelectBackdrop(idx,hc,transparency,mica,acrylic,saver,remote)==expected,
                $"auto prioritizes live acrylic; explicit glass never substitutes wallpaper: {idx}/{hc}/{transparency}/{mica}/{acrylic}/{saver}/{remote}"); admission++;
        }
        Need(Math.Abs(Contrast(0xff000000,0xffffffff)-21)<1e-9 && Math.Abs(Contrast(0xff808080,0xff808080)-1)<1e-9 &&
             Composite(0x80ffffff,0xff000000)==0xff808080,"oracle sanity (white/black, same tone, half-white over black)");
        uint[] gamut=[0,1,51,102,153,204,254,255];
        var accents=(from r in gamut from g in gamut from b in gamut select Opaque(r<<16|g<<8|b)).Concat(new uint[]{
            0xff5EB0FF,0xffF97316,0xff0FF796,0xffA78BFA,0xffF472B6,0xffFBBF24,0xff22D3EE,0xff94A3B8,0xff777777,0xff767676}).Distinct().ToArray();
        var minima = new Dictionary<string,double>(StringComparer.Ordinal); var failing = new List<string>();
        uint accent=0; bool dark=false, glass=false;
        void Pair(string name,uint fg,uint bg,double threshold=4.5)
        {
            double ratio=Contrast(fg,bg); pairChecks++;
            minima[name]=Math.Min(minima.GetValueOrDefault(name,double.PositiveInfinity),ratio);
            if(ratio < threshold && failing.Count<12) failing.Add($"{name}: {ratio:F3} < {threshold:F1}; #{accent:X8}, dark={dark}, translucent={glass}; ink={fg:X8}, effective background={bg:X8}");
        }
        foreach(var d in both) foreach(var t in both)
        {
            dark=d; glass=t; var accentInks=new HashSet<uint>(); var actionFills=new HashSet<uint>();
            foreach(var hue in accents)
            {
                accent=hue; var p=DeskAppearancePalette.Create(hue,dark,glass); palettes++;
                Need(DeskAppearancePalette.Create(hue & 0xffffffu,dark,glass)==p,"picker alpha is not a surface-opacity control");
                Need(new[]{p.Canvas,p.Card,p.Inset,p.Rail}.All(c=>glass ? Channel(c,24) is >0 and <255 : Channel(c,24)==255),"solid preference uses opaque surfaces; glass does not make content invisible");
                accentInks.Add(p.Accent); actionFills.Add(p.AccentFill);
                Pair("body/hero",p.HeroInk,p.Hero); Pair("detail/hero",p.HeroDetail,p.Hero);
                foreach (uint desktop in new uint[] { 0xff000000, 0xffffffff, 0xff7811aa })
                {
                    uint heroComposite = Composite(p.Hero, desktop);
                    Pair("body/hero-glass", p.HeroInk, heroComposite);
                    Pair("detail/hero-glass", p.HeroDetail, heroComposite);
                }
                Pair("on-accent/fill",p.OnAccent,p.AccentFill); Pair("on-accent/hover",p.OnAccent,p.AccentHover); Pair("on-accent/pressed",p.OnAccent,p.AccentPressed);
                Pair("accent/soft",p.Accent,p.AccentSoft);
                var surfaces=new HashSet<uint> {p.AccentSoft};
                foreach(uint desktop in new uint[]{0xff000000,0xffffffff,0xff7811aa})
                {
                    uint canvas=Composite(p.Canvas,desktop); surfaces.Add(canvas);
                    foreach(var image in new uint[]{0xff000000,0xffffffff,0xffff00ff}) foreach(var dim in new[]{0d,.55d,1d})
                    {
                        // The opacity is applied to the picture+shade group, not twice to its children.
                        uint picture=Composite(p.WallpaperShade,image,dim);
                        uint under=Composite(picture,desktop,DeskAppearancePalette.WallpaperOpacity);
                        // Active: image is below a single content plate. Solid: image remains over its opaque ground.
                        uint work=glass ? Composite(p.Canvas,under) : Composite(picture,canvas,DeskAppearancePalette.WallpaperOpacity);
                        uint rail=Composite(p.Rail,desktop); surfaces.Add(work); surfaces.Add(rail);
                        foreach(var panel in new[]{p.Card,p.Inset,p.Rail}) { surfaces.Add(Composite(panel,work)); surfaces.Add(Composite(panel,canvas)); }
                        surfaces.Add(Composite(p.Inset,rail)); surfaces.Add(Composite(p.Card,rail));
                    }
                }
                foreach(var background in surfaces)
                {
                    Pair("body/surface",p.Text,background); Pair("secondary/surface",p.Muted,background); Pair("accent/surface",p.Accent,background);
                    Pair("control-edge/surface",p.ControlStroke,background,3); Pair("action-fill/surface",p.AccentFill,background,3);
                    Pair("success/surface",p.Success,background); Pair("information/surface",p.Info,background); Pair("caution/surface",p.Caution,background); Pair("error/surface",p.Critical,background);
                }
                Need(p.AccentHover!=p.AccentFill && p.AccentPressed!=p.AccentFill && p.AccentHover!=p.AccentPressed,"distinct enabled interaction states: "+hue.ToString("X8"));
            }
            Need(accentInks.Count>20 && actionFills.Count>20,"custom accents actually recolor ink and action backgrounds, rather than falling back to one constant color");
        }
        Console.WriteLine($"Appearance: {admission} material-policy cases, {palettes} real palettes ({accents.Length} accents × light/dark × opaque/translucent), {pairChecks} independent sRGB contrast samples.");
        Console.WriteLine("Worst ratios: "+string.Join(", ",minima.Select(kv=>$"{kv.Key}={kv.Value:F3}")));
        Need(failing.Count==0,string.Join(Environment.NewLine,failing));
        Console.WriteLine("Text >= 4.5:1, control edges/fill >= 3:1; high-contrast/suppressed/unsupported effects select solid. OS-defined high-contrast colors, actual material composition and real monitor pixels are not simulated here.");
    }
}
