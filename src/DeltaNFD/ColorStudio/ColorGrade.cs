using System;

namespace DeltaNFD.ColorStudio;

/// <summary>Adjustments to the *output of the existing device ramp*, in normalized SDR code values.
/// Gamma greater than 1 lifts midtones. Contrast pivots at 0.5; brightness is additive; RGB gains are last.
/// These are calibration controls, not edits to the profile's characterization TRCs or primaries.</summary>
public sealed record ColorGrade(double Brightness = 0, double Contrast = 1, double Gamma = 1,
    double RedGain = 1, double GreenGain = 1, double BlueGain = 1)
{
    public bool IsNeutral => Brightness == 0 && Contrast == 1 && Gamma == 1 &&
        RedGain == 1 && GreenGain == 1 && BlueGain == 1;

    internal void Validate()
    {
        Check(Brightness, -0.25, 0.25, nameof(Brightness));
        Check(Contrast, 0.5, 1.5, nameof(Contrast));
        Check(Gamma, 0.5, 2, nameof(Gamma));
        Check(RedGain, 0.5, 1.5, nameof(RedGain));
        Check(GreenGain, 0.5, 1.5, nameof(GreenGain));
        Check(BlueGain, 0.5, 1.5, nameof(BlueGain));
    }

    internal void GradeInto(Span<ushort> ramp)
    {
        Validate();
        if (IsNeutral) return;
        double exponent = 1 / Gamma;
        for (int channel = 0; channel < 3; channel++)
        {
            double gain = channel switch { 0 => RedGain, 1 => GreenGain, _ => BlueGain };
            Span<ushort> values = ramp.Slice(channel * 256, 256);
            for (int i = 0; i < values.Length; i++)
            {
                double y = values[i] / 65535.0;
                if (Gamma != 1) y = Math.Pow(y, exponent);
                y = ((y - 0.5) * Contrast + 0.5 + Brightness) * gain;
                values[i] = Quantize(Math.Clamp(y, 0, 1));
            }
        }
    }

    internal static ushort Quantize(double unit) => (ushort)Math.Floor(unit * 65535.0 + 0.5);

    private static void Check(double value, double min, double max, string param)
    {
        if (!double.IsFinite(value) || value < min || value > max)
            throw new ArgumentOutOfRangeException(param, $"调色参数必须在 {min} 至 {max} 之间。");
    }
}
