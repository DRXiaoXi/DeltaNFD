using System.Globalization;
using DeltaNFD.ColorStudio;

namespace DeltaNFD.Controls;

internal enum NvEditField { Brightness, Contrast, Gamma, Vibrance, Hue }

internal static class NvDraftEdit
{
    internal static string Label(NvEditField f) => f switch { NvEditField.Brightness => "亮度", NvEditField.Contrast => "对比度", NvEditField.Gamma => "伽马", NvEditField.Vibrance => "数字鲜艳度", _ => "色调" };
    internal static string Number(decimal v, NvEditField f) => v.ToString(f == NvEditField.Gamma ? "0.00##########################" : "0", CultureInfo.InvariantCulture);
    internal static string Unit(NvEditField f) => f switch { NvEditField.Gamma => "", NvEditField.Hue => "°", _ => "%" };
    private static decimal Get(NvidiaColorChannel c, NvEditField f) => f switch { NvEditField.Brightness => c.Brightness, NvEditField.Contrast => c.Contrast, _ => c.Gamma };
    internal static decimal? Get(NvidiaColorPreset p, int channel, NvEditField f)
    {
        if (f == NvEditField.Vibrance) return p.DigitalVibrance;
        if (f == NvEditField.Hue) return p.Hue;
        if (channel is >= 1 and <= 3) return Get(channel == 1 ? p.Red : channel == 2 ? p.Green : p.Blue, f);
        var r = Get(p.Red, f);
        if (r != Get(p.Green, f) || r != Get(p.Blue, f)) return null;
        if (f == NvEditField.Gamma && (p.Red.ExactGamma != p.Green.ExactGamma || p.Red.ExactGamma != p.Blue.ExactGamma)) return null;
        return r;
    }
    internal static NvidiaColorPreset Set(NvidiaColorPreset p, int channel, NvEditField f, decimal v)
    {
        if (channel is < 0 or > 3) throw new ArgumentOutOfRangeException(nameof(channel));
        if (f == NvEditField.Gamma ? v is < 0.30m or > 2.80m : v != decimal.Truncate(v) || v < 0 || v > (f == NvEditField.Hue ? 359 : 100))
            throw new ArgumentOutOfRangeException(nameof(v));
        if (f == NvEditField.Vibrance) return p with { DigitalVibrance = (int)v };
        if (f == NvEditField.Hue) return p with { Hue = (int)v };
        NvidiaColorChannel Change(NvidiaColorChannel c, int n) => channel != 0 && channel != n ? c : f switch
        {
            NvEditField.Brightness => c with { Brightness = (int)v }, NvEditField.Contrast => c with { Contrast = (int)v },
            NvEditField.Gamma => c with { Gamma = v, ExactGamma = null }, _ => throw new ArgumentOutOfRangeException(nameof(f))
        };
        return p with { Red = Change(p.Red, 1), Green = Change(p.Green, 2), Blue = Change(p.Blue, 3) };
    }
    internal static string ManualValues(NvidiaColorPreset p, bool forClipboard = false)
    {
        string Line(string label, NvidiaColorChannel c)
        {
            var gamma = forClipboard && c.ExactGamma is { } exact && exact.Projection == c.Gamma ? exact.Text : Number(c.Gamma, NvEditField.Gamma);
            return $"{label}　亮度 {c.Brightness}% · 对比度 {c.Contrast}% · 伽马 {gamma}";
        }
        var channels = p.Red == p.Green && p.Red == p.Blue ? Line("全部通道", p.Red) : string.Join("\n", Line("红色", p.Red), Line("绿色", p.Green), Line("蓝色", p.Blue));
        return channels + $"\n整屏　数字鲜艳度 {p.DigitalVibrance}% · 色调 {p.Hue}°";
    }
}
