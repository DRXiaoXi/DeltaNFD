using System;
using System.Buffers;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using static DeltaNFD.ColorStudio.IccBinary;

namespace DeltaNFD.ColorStudio;

internal sealed class IccMatrixProof
{
    // sRGB D65 primaries transformed to the ICC D50 PCS via Bradford, rounded to s15Fixed16.
    // Rows in the file are XYZ tags (columns of the RGB→XYZ matrix). Same values for the new profile and proof source.
    internal static (int X, int Y, int Z) SrgbColumn(int c) => c switch
    {
        0 => (0x6fa0, 0x38f5, 0x0390), 1 => (0x6297, 0xb787, 0x18d9), _ => (0x249f, 0x0f84, 0xb6c3)
    };
    internal static double SrgbLinear(double x) => x <= 0.04045 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4);
    private readonly Vector3[][] _contribution = [new Vector3[256], new Vector3[256], new Vector3[256]];
    private const int BelowBlack = 65536;
    private readonly ushort[][] _inverse = new ushort[3][];
    private readonly ushort[] _negativeCode = new ushort[3];

    internal IccMatrixProof(Dictionary<string, ReadOnlyMemory<byte>> tags)
    {
        var m = new double[9];
        var cache = new Dictionary<ReadOnlyMemory<byte>, ushort[]>();
        for (int c = 0; c < 3; c++)
        {
            string prefix = c == 0 ? "r" : c == 1 ? "g" : "b";
            var xyz = tags[prefix + "XYZ"].Span;
            Sized(xyz, 20, prefix + "XYZ");
            if (Sig(xyz) != "XYZ " || U32(xyz, 4) != 0) throw Bad("RGB 色度标记的类型无效。");
            for (int k = 0; k < 3; k++)
            {
                double value = Fixed(xyz, 8 + 4 * k);
                if (Math.Abs(value) > 8) throw Unsupported("色度矩阵数值超出 SDR 显示配置范围。");
                m[k * 3 + c] = value;
            }
            var trc = tags[prefix + "TRC"];
            if (!cache.TryGetValue(trc, out var inverse)) cache[trc] = inverse = IccToneCurve.Inverse(trc.Span);
            _inverse[c] = inverse;
            // A type-3/4 parametric inverse takes the lower linear branch below black. If its toe is
            // flat, a negative out-of-gamut coordinate clips to code 0, unlike light exactly equal to 0.
            _negativeCode[c] = Sig(trc.Span) == "para" && U16(trc.Span, 8) is 3 or 4 ? (ushort)0 : inverse[0];
        }
        double[] inverseM = Inverse3(m);
        for (int c = 0; c < 3; c++)
        {
            var (x, y, z) = SrgbColumn(c);
            // Inverse device matrix × source matrix; neither normalize nor apply chad again: both are PCS D50.
            double row(int n) => ((inverseM[n] * x + inverseM[n + 1] * y + inverseM[n + 2] * z) / 65536.0) * 65535.0;
            Vector3 column = new((float)row(0), (float)row(3), (float)row(6));
            for (int i = 0; i < 256; i++) _contribution[c][i] = column * (float)SrgbLinear(i / 255.0);
        }
    }

    private static double[] Inverse3(double[] m)
    {
        double a = m[0], b = m[1], c = m[2], d = m[3], e = m[4], f = m[5], g = m[6], h = m[7], i = m[8];
        double[] adj = [e*i-f*h, c*h-b*i, b*f-c*e, f*g-d*i, a*i-c*g, c*d-a*f, d*h-e*g, b*g-a*h, a*e-b*d];
        double det = a * adj[0] + b * adj[3] + c * adj[6];
        if (Math.Abs(det) < 1e-8) throw Unsupported("RGB 色度矩阵不可逆或接近奇异。");
        for (int j = 0; j < 9; j++) adj[j] /= det;
        return adj;
    }

    internal ushort[] NeutralAxis(ReadOnlySpan<ushort> ramp)
    {
        var result = new ushort[768];
        for (int i = 0; i < 256; i++)
        {
            Vector3 linear = _contribution[0][i] + _contribution[1][i] + _contribution[2][i];
            for (int c = 0; c < 3; c++)
            {
                int j = Index(c == 0 ? linear.X : c == 1 ? linear.Y : linear.Z);
                int word = j == BelowBlack ? _negativeCode[c] : _inverse[c][j];
                ushort value = Calibrated(word, ramp.Slice(c * 256, 256));
                int k = c * 256 + i;
                if (i != 0 && value < result[k - 1])
                    throw Unsupported("此配置的灰轴非单调，不适合转为桌面三通道 1D 校准。");
                result[k] = value;
            }
        }
        return result;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ushort Calibrated(int word, ReadOnlySpan<ushort> row)
    {
        int k = word / 257, frac = word - k * 257;
        return frac == 0 ? row[k] : (ushort)((row[k] * (257 - frac) + row[k + 1] * frac + 128) / 257);
    }

    internal void Apply(ReadOnlySpan<byte> src, Span<byte> dst, ReadOnlySpan<ushort> ramp, bool premultiplied, CancellationToken token)
    {
        IccPixels.Check(src, dst, false, token);
        const int grid = BelowBlack + 1;
        byte[] rented = ArrayPool<byte>.Shared.Rent(3 * grid);
        try
        {
            // Compose inverse target TRC and the very same 16-bit video ramp used by the device path.
            // One 192-KiB pooled table per call; no per-pixel allocations or powers and no full-frame copy here.
            for (int c = 0; c < 3; c++)
            {
                token.ThrowIfCancellationRequested();
                var inv = _inverse[c]; var row = ramp.Slice(c * 256, 256); var encoded = rented.AsSpan(c * grid, grid);
                for (int j = 0; j < BelowBlack; j++)
                    encoded[j] = (byte)((Calibrated(inv[j], row) + 128) / 257);
                encoded[BelowBlack] = (byte)((Calibrated(_negativeCode[c], row) + 128) / 257);
            }
            var cr = _contribution[0]; var cg = _contribution[1]; var cb = _contribution[2];
            for (int p = 0; p < src.Length; p += 4)
            {
                if ((p & 0xFFFF) == 0) token.ThrowIfCancellationRequested();
                int alpha = src[p + 3], r = src[p + 2], g = src[p + 1], b = src[p];
                if (premultiplied && alpha != 255)
                {
                    if (alpha == 0) { dst.Slice(p, 4).Clear(); continue; }
                    r = IccPixels.Straight(r, alpha); g = IccPixels.Straight(g, alpha); b = IccPixels.Straight(b, alpha);
                }
                Vector3 linear = cr[r] + cg[g] + cb[b];
                r = rented[Index(linear.X)]; g = rented[grid + Index(linear.Y)]; b = rented[2 * grid + Index(linear.Z)];
                if (premultiplied && alpha != 255)
                { r = IccPixels.Premultiply(r, alpha); g = IccPixels.Premultiply(g, alpha); b = IccPixels.Premultiply(b, alpha); }
                dst[p] = (byte)b; dst[p + 1] = (byte)g; dst[p + 2] = (byte)r; dst[p + 3] = (byte)alpha;
            }
        }
        finally { ArrayPool<byte>.Shared.Return(rented); }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Index(float v) => v < -1e-7f ? BelowBlack : (int)Math.Clamp(v + 0.5f, 0, 65535);
}

internal static class IccPixels
{
    internal static void Check(ReadOnlySpan<byte> source, Span<byte> destination, bool allowInPlace, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (source.Length != destination.Length || (source.Length & 3) != 0 || source.Length / 4 > IccDocument.MaxPreviewPixels)
            throw new ArgumentException("须传入同尺寸 BGRA8 缓冲区，最多 16777216 个像素。");
        if (source.Overlaps(destination, out int offset) && (!allowInPlace || offset != 0))
            throw new ArgumentException("输入与输出缓冲区重叠。");
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int Straight(int c, int a) => Math.Min(255, (c * 255 + a / 2) / a);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static byte Premultiply(int c, int a) => (byte)((c * a + 127) / 255);

    internal static void Calibrate(ReadOnlySpan<byte> source, Span<byte> destination, ReadOnlySpan<ushort> ramp, bool premultiplied, CancellationToken token)
    {
        Check(source, destination, true, token);
        if (ramp.Length != 768) throw new ArgumentException("校准表须为 R、G、B 各 256 项。", nameof(ramp));
        Span<byte> map = stackalloc byte[768];
        for (int k = 0; k < map.Length; k++) map[k] = (byte)((ramp[k] + 128) / 257);
        for (int p = 0; p < source.Length; p += 4)
        {
            if ((p & 0xFFFF) == 0) token.ThrowIfCancellationRequested();
            int b = source[p], g = source[p + 1], r = source[p + 2]; byte a = source[p + 3];
            if (!premultiplied || a == 255)
            { destination[p] = map[512 + b]; destination[p + 1] = map[256 + g]; destination[p + 2] = map[r]; }
            else if (a == 0) destination.Slice(p, 3).Clear();
            else
            {
                destination[p] = Premultiply(map[512 + Straight(b, a)], a);
                destination[p + 1] = Premultiply(map[256 + Straight(g, a)], a);
                destination[p + 2] = Premultiply(map[Straight(r, a)], a);
            }
            destination[p + 3] = a;
        }
    }
}
