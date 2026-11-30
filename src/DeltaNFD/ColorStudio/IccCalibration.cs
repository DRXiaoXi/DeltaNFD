using System;
using static DeltaNFD.ColorStudio.IccBinary;

namespace DeltaNFD.ColorStudio;

internal static class IccCalibration
{
    internal static ushort[] Identity()
    {
        var ramp = new ushort[768];
        for (int i = 0; i < ramp.Length; i++) ramp[i] = (ushort)((i % 256) * 257);
        return ramp;
    }

    internal static (ushort[] Ramp, string Description) Read(ReadOnlySpan<byte> b)
    {
        Need(b, 12, "vcgt");
        if (Sig(b) != "vcgt" || U32(b, 4) != 0) throw Bad("vcgt 类型头无效。");
        var ramp = new ushort[768];
        switch (U32(b, 8))
        {
            case 0:
                Need(b, 18, "vcgt 表");
                int channels = U16(b, 12), points = U16(b, 14), bytes = U16(b, 16);
                if (channels is not (1 or 3) || bytes is not (1 or 2))
                    throw Unsupported("vcgt 表仅支持 1 或 3 通道、8 或 16 位整数。");
                if (points < 2) throw Bad("vcgt 表至少需要两个采样点。");
                Sized(b, 18 + channels * points * bytes, "vcgt 表");
                for (int c = 0; c < channels; c++)
                {
                    var row = b.Slice(18 + c * points * bytes, points * bytes);
                    // Check the entire input, including points which a 256-entry hardware ramp would skip.
                    int last = -1;
                    for (int j = 0; j < points; j++)
                    {
                        int value = Sample(row, j, bytes);
                        if (last > value) throw Unsupported("vcgt 通道不是单调递增或持平的校准曲线。");
                        last = value;
                    }
                    for (int i = 0; i < 256; i++)
                    {
                        int pos = i * (points - 1), index = pos / 255, f = pos % 255;
                        int a = Sample(row, index, bytes), z = Sample(row, Math.Min(points - 1, index + 1), bytes);
                        ramp[c * 256 + i] = (ushort)((a * (255 - f) + z * f + 127) / 255);
                    }
                }
                if (channels == 1) { Array.Copy(ramp, 0, ramp, 256, 256); Array.Copy(ramp, 0, ramp, 512, 256); }
                return (ramp, $"vcgt 校准表 · {channels} 通道 × {points} 点 · {8 * bytes} 位");
            case 1:
                Sized(b, 48, "vcgt 公式");
                for (int c = 0; c < 3; c++)
                {
                    int p = 12 + 12 * c;
                    double gamma = Fixed(b, p), min = Fixed(b, p + 4), max = Fixed(b, p + 8);
                    if (gamma <= 0 || min < 0 || max > 1 || min > max) throw Bad("vcgt 公式的伽马或黑白点无效。");
                    for (int i = 0; i < 256; i++)
                        ramp[c * 256 + i] = ColorGrade.Quantize(min + (max - min) * Math.Pow(i / 255.0, gamma));
                }
                return (ramp, "vcgt 校准公式 · 三通道独立伽马与黑白点");
            default: throw Unsupported("未知的 vcgt 校准数据类型。");
        }
    }

    private static int Sample(ReadOnlySpan<byte> row, int i, int bytes) => bytes == 1 ? row[i] * 257 : U16(row, i * 2);

    internal static byte[] Write(ReadOnlySpan<ushort> ramp)
    {
        var b = Typed("vcgt", 18 + 768 * 2);
        W16(b, 12, 3); W16(b, 14, 256); W16(b, 16, 2);
        for (int i = 0; i < ramp.Length; i++) W16(b, 18 + i * 2, ramp[i]);
        return b;
    }
}
