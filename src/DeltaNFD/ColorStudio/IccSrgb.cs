using System;
using System.Collections.Generic;
using System.Text;
using static DeltaNFD.ColorStudio.IccBinary;

namespace DeltaNFD.ColorStudio;

internal static class IccSrgb
{
    internal static byte[] Create(int majorVersion)
    {
        if (majorVersion is not (2 or 4)) throw new ArgumentOutOfRangeException(nameof(majorVersion));
        var h = new byte[128];
        W32(h, 8, majorVersion == 2 ? 0x02400000u : 0x04300000u);
        WSig(h, 12, "mntr"); WSig(h, 16, "RGB "); WSig(h, 20, "XYZ ");
        DateTime utc = DateTime.UtcNow;
        W16(h, 24, utc.Year); W16(h, 26, utc.Month); W16(h, 28, utc.Day);
        W16(h, 30, utc.Hour); W16(h, 32, utc.Minute); W16(h, 34, utc.Second);
        WSig(h, 36, "acsp"); WSig(h, 40, "MSFT"); W32(h, 64, 1); // relative colorimetric
        W32(h, 68, 0xf6d6); W32(h, 72, 0x10000); W32(h, 76, 0xd32d); WSig(h, 80, "DNFD");
        const string name = "Delta NFD sRGB (SDR)", copyright = "Delta NFD - sRGB reference display";
        var tags = new List<IccTag>
        {
            new("desc", majorVersion == 4 ? IccText.Mluc(name) : IccText.V2Name(name)),
            new("cprt", majorVersion == 4 ? IccText.Mluc(copyright) : AsciiText(copyright)),
            new("wtpt", Xyz(0xf6d6, 0x10000, 0xd32d))
        };
        // Bradford D65 → PCS D50, row-major signed 15.16. Store the adaptation for absolute-intent CMMs.
        byte[] chad = Typed("sf32", 44);
        int[] a = [0x10c42, 0x05de, -0xcdb, 0x0793, 0xfd90, -0x45f, -0x25e, 0x03dc, 0xc06e];
        for (int i = 0; i < a.Length; i++) Wi32(chad, 8 + 4 * i, a[i]);
        tags.Add(new("chad", chad));
        byte[] trc;
        if (majorVersion == 4)
        {
            trc = Typed("para", 32); W16(trc, 8, 3); // y=(a*x+b)^g when x>=d; c*x otherwise
            int[] curve = [0x26666, 0xf2a7, 0x0d59, 0x13d0, 0x0a5b];
            for (int i = 0; i < curve.Length; i++) Wi32(trc, 12 + i * 4, curve[i]);
        }
        else
        {
            const int count = 4097; // v2: sample the piecewise sRGB EOTF; don't substitute a single gamma 2.2.
            trc = Typed("curv", 12 + count * 2); W32(trc, 8, count);
            for (int i = 0; i < count; i++) W16(trc, 12 + i * 2, ColorGrade.Quantize(IccMatrixProof.SrgbLinear((double)i / (count - 1))));
        }
        string[] names = ["r", "g", "b"];
        for (int c = 0; c < 3; c++)
        {
            var (x, y, z) = IccMatrixProof.SrgbColumn(c);
            tags.Add(new(names[c] + "XYZ", Xyz(x, y, z))); tags.Add(new(names[c] + "TRC", trc));
        }
        return Pack(h, tags);
    }

    private static byte[] Xyz(int x, int y, int z)
    { var b = Typed("XYZ ", 20); Wi32(b, 8, x); Wi32(b, 12, y); Wi32(b, 16, z); return b; }
    private static byte[] AsciiText(string value)
    { byte[] b = Typed("text", 8 + value.Length + 1); Encoding.ASCII.GetBytes(value, b.AsSpan(8)); return b; }
}
