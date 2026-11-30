using System;
using static DeltaNFD.ColorStudio.IccBinary;

namespace DeltaNFD.ColorStudio;

/// <summary>Device code → relative linear light in a matrix/TRC profile, inverted for PCS → target RGB.</summary>
internal static class IccToneCurve
{
    private const int Grid = 65536;

    internal static ushort[] Inverse(ReadOnlySpan<byte> b)
    {
        Need(b, 12, "TRC");
        if (U32(b, 4) != 0) throw Bad("TRC 保留字段非零。");
        double[] samples;
        ushort minimumCode = 0;
        switch (Sig(b))
        {
            case "curv":
                uint count = U32(b, 8);
                if (12UL + 2UL * count > (ulong)b.Length) throw Bad("curv 采样尺寸超过标记长度。");
                if (count > Grid) throw Unsupported("单条 TRC 超过 65536 个采样点。");
                Sized(b, 12 + (int)count * 2, "curv");
                if (count < 2)
                {
                    // count=0 is identity, count=1 encodes a u8Fixed8 gamma (not one table entry).
                    return Gamma(count == 0 ? 1 : U16(b, 12) / 256.0);
                }
                samples = new double[(int)count];
                for (int i = 0; i < samples.Length; i++)
                {
                    samples[i] = U16(b, 12 + i * 2) / 65535.0;
                    if (i != 0 && samples[i] < samples[i - 1]) throw Unsupported("表格 TRC 非单调，目标逆变换不唯一。");
                }
                break;
            case "para":
                int type = U16(b, 8);
                int countParams = type switch { 0 => 1, 1 => 3, 2 => 4, 3 => 5, 4 => 7, _ => throw Unsupported("未知参数 TRC 函数。") };
                if (U16(b, 10) != 0) throw Bad("para 保留字段非零。");
                Sized(b, 12 + 4 * countParams, "para");
                Span<double> p = stackalloc double[7];
                p.Clear();
                for (int i = 0; i < countParams; i++) p[i] = Fixed(b, 12 + i * 4);
                if (type == 0) return Gamma(p[0]);
                if (p[0] <= 0 || p[1] <= 0 || (type >= 3 && p[3] < 0)) throw Bad("参数 TRC 的指数、比例或线性斜率无效。");
                samples = new double[Grid];
                double threshold = type < 3 ? -p[2] / p[1] : p[4];
                // Inverse of the type-1/2 power branch at/below its floor is the *knee*, not device
                // code zero. Every point on the clipped toe has the same light value; CMMs use -b/a.
                if (type is 1 or 2) minimumCode = ColorGrade.Quantize(Math.Clamp(threshold, 0, 1));
                const double tolerance = 2.0 / 65535;
                double previousRaw = 0;
                bool wasUpper = false;
                for (int i = 0; i < Grid; i++)
                {
                    double x = i / 65535.0, y;
                    bool upper = x >= threshold;
                    if (upper)
                    {
                        double v = p[1] * x + p[2];
                        if (v < -tolerance) throw Bad("参数 TRC 的幂函数底数为负。");
                        y = Math.Pow(Math.Max(0, v), p[0]) + (type == 2 ? p[3] : type == 4 ? p[5] : 0);
                    }
                    else y = type switch { 1 => 0, 2 => p[3], 3 => p[3] * x, _ => p[3] * x + p[6] };
                    if (!double.IsFinite(y) || y < -tolerance || y > 1 + tolerance)
                        throw Unsupported("TRC 超出已支持的标准动态范围。");
                    // Quantized Rec. 601/709 coefficients can leave a <4/65535 downward step at
                    // their single type-3/4 junction. Close only this microscopic gap, not reversals elsewhere.
                    if (i != 0 && y + 1e-12 < previousRaw &&
                        !(type >= 3 && upper && !wasUpper && previousRaw - y <= 4.0 / 65535.0))
                        throw Unsupported("参数 TRC 非单调，目标逆变换不唯一。");
                    samples[i] = Math.Max(i == 0 ? 0 : samples[i - 1], Math.Clamp(y, 0, 1));
                    previousRaw = y; wasUpper = upper;
                }
                break;
            default: throw Unsupported("仅支持 curv 或 para 型 RGB 色调响应曲线。");
        }
        if (samples[^1] <= samples[0]) throw Bad("TRC 没有可逆的亮度范围。");
        if (minimumCode == 0 && samples[0] == 0)
        {
            // The zero-light toe may span multiple input codes even in tabulated or type-3/4 curves.
            // Start the inverse at the last black sample (just before light starts to rise).
            int lastBlack = 0;
            while (lastBlack + 1 < samples.Length && samples[lastBlack + 1] == 0) lastBlack++;
            minimumCode = ColorGrade.Quantize((double)lastBlack / (samples.Length - 1));
        }
        // For a tabulated function, invert its linearly interpolated segments, including plateau edges.
        // Walk once rather than doing a 65536 × source-length search for each user-provided curve.
        var result = new ushort[Grid];
        int j = 1;
        for (int i = 0; i < Grid; i++)
        {
            double y = i / 65535.0;
            if (y <= samples[0]) { result[i] = minimumCode; continue; }
            if (y >= samples[^1]) { result[i] = 65535; continue; }
            while (samples[j] < y) j++;
            double t = (y - samples[j - 1]) / (samples[j] - samples[j - 1]);
            result[i] = ColorGrade.Quantize((j - 1 + t) / (samples.Length - 1));
        }
        return result;
    }

    private static ushort[] Gamma(double exponent)
    {
        if (exponent <= 0) throw Bad("TRC 伽马必须大于零。");
        var result = new ushort[Grid];
        if (exponent == 1) { for (int i = 0; i < Grid; i++) result[i] = (ushort)i; }
        else { for (int i = 0; i < Grid; i++) result[i] = ColorGrade.Quantize(Math.Pow(i / 65535.0, 1 / exponent)); }
        return result;
    }
}
