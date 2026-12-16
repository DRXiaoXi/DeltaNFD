using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using static DeltaNFD.ColorStudio.IccBinary;

namespace DeltaNFD.ColorStudio;

/// <summary>Read-only input to the Windows hardware calibration loader. The complete original ICC,
/// not a conversion of its matrix or curves, is the unit of installation and content identity.</summary>
public sealed class Mhc2Profile
{
    private readonly byte[] _original;
    public string Name { get; }
    public string Sha256 { get; }
    public int MajorVersion => _original[8];
    public int LutEntries { get; }
    public byte[] CopyOriginal() => (byte[])_original.Clone();

    private Mhc2Profile(byte[] owned, string? name, int entries)
    {
        _original = owned;
        Sha256 = Convert.ToHexString(SHA256.HashData(owned)).ToLowerInvariant();
        Name = string.IsNullOrWhiteSpace(name) ? $"MHC2 显示配置 · {Sha256[..12]}" : name;
        LutEntries = entries;
    }

    /// <summary>A bounded ICC container without an MHC2 tag returns null for the ordinary ICC route.
    /// A present but malformed or disguised MHC2 is an error, never an invitation to install an SDR substitute.</summary>
    public static Mhc2Profile? TryImport(byte[] raw)
    {
        ArgumentNullException.ThrowIfNull(raw);
        if (raw.Length is < 132 or > IccDocument.MaxProfileBytes) throw Bad("文件大小须介于 132 字节与 16 MiB 之间。");
        var owned = (byte[])raw.Clone(); // Directory, hash and the proposed file all refer to a single immutable snapshot.
        if (U32(owned, 0) != owned.Length || Sig(owned, 36) != "acsp") throw Bad("文件大小或 ICC 签名不符。");
        var tags = Directory(owned); // Includes every directory entry, duplicate IDs, exact sharing and partial overlap.
        foreach (var t in tags)
            if ((t.Id == "MHC2") != (Sig(t.Data.Span) == "MHC2")) throw Bad("MHC2 标记签名与类型不匹配。");
        var map = tags.ToDictionary(t => t.Id, t => t.Data, StringComparer.Ordinal);
        if (!map.TryGetValue("MHC2", out var mhc)) return null;

        if (owned[8] is not (2 or 4) || Sig(owned, 12) != "mntr" || Sig(owned, 16) != "RGB " || Sig(owned, 20) is not ("XYZ " or "Lab "))
            throw new NotSupportedException("MHC2 须嵌在 ICC v2/v4 RGB 显示设备配置中。");
        if (U32(owned, 64) > 3 || Math.Abs(Fixed(owned, 68) - 0.9642) > 0.001 ||
            Math.Abs(Fixed(owned, 72) - 1) > 0.001 || Math.Abs(Fixed(owned, 76) - 0.8249) > 0.001)
            throw Bad("MHC2 配置的 ICC 渲染意图或 D50 连接空间光源无效。");
        if (owned[8] == 4 && owned.AsSpan(84, 16).IndexOfAnyExcept((byte)0) >= 0 && !owned.AsSpan(84, 16).SequenceEqual(ProfileId(owned)))
            throw Bad("MHC2 配置的非零 ICC v4 Profile ID 与原件不符。");

        // ST.2086: the public XYZ elements carry xy primaries, white and max full-frame luminance.
        // PCS-adapted wide-gamut colorants may have negative Z; they are not three [0,1] RGB tuples.
        foreach (string key in new[] { "rXYZ", "gXYZ", "bXYZ", "wtpt", "lumi" })
        {
            if (!map.TryGetValue(key, out var xyz)) throw Bad($"MHC2 缺少 ST.2086 标记 {key}。");
            var b = xyz.Span; Sized(b, 20, key);
            if (Sig(b) != "XYZ " || U32(b, 4) != 0) throw Bad($"{key} 不是有效的 XYZ 标记。");
            double x = Fixed(b, 8), y = Fixed(b, 12), z = Fixed(b, 16);
            if (y <= 0 || (key != "lumi" && x + y + z <= 0) || (key == "wtpt" && (x <= 0 || z <= 0)))
                throw Bad($"MHC2 配置的 {key} 色度或亮度无效。");
        }
        int entries = ValidateHardwareTag(mhc.Span, Fixed(map["lumi"].Span, 12));
        var inspected = new HashSet<ReadOnlyMemory<byte>>();
        foreach (var tag in tags)
        {
            CheckTagType(tag);
            if (inspected.Add(tag.Data)) CheckPayload(tag.Data);
        }
        string? name = null;
        if (map.TryGetValue("desc", out var desc))
        {
            // Some real v2 display profiles (including XC01) use a valid localized v4 text element.
            // Dispatch on the element actually present; do not change either the profile version or the bytes.
            name = IccText.ReadName(desc, Sig(desc.Span) == "mluc" ? 4 : 2);
            var safe = new StringBuilder();
            foreach (var rune in name.EnumerateRunes())
                if (Rune.GetUnicodeCategory(rune) is not (UnicodeCategory.Format or UnicodeCategory.Control or
                    UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)) safe.Append(rune.ToString());
            name = safe.ToString().Trim();
            if (name == "未命名 RGB 显示配置") name = null;
        }
        return new(owned, name, entries);
    }

    // Microsoft: https://learn.microsoft.com/windows/win32/wcs/display-calibration-mhc
    // MHC2 relative offsets are measured from the tag (not the file or its 36-byte header).
    private static int ValidateHardwareTag(ReadOnlySpan<byte> b, double fullFrame)
    {
        Need(b, 36, "MHC2");
        uint count = U32(b, 8);
        if (U32(b, 4) != 0 || count > 4096) throw Bad("MHC2 头保留位或 LUT 采样数无效（上限 4096）。");
        double minimum = Fixed(b, 12), peak = Fixed(b, 16);
        if (minimum < 0 || minimum >= fullFrame || fullFrame > peak) throw Bad("MHC2 最低、全屏和峰值亮度的范围或顺序无效。");
        uint matrix = U32(b, 20);
        var ranges = new List<(int Start, int End)>(4);
        if (matrix != 0)
        {
            int p = BoundedOffset(matrix, 48, 36, b.Length, "MHC2 矩阵"); ranges.Add((p, p + 48));
            // Exactly 12 signed 15.16 coefficients; all bit patterns are finite. Windows ignores column 4.
            // Do not require invertibility (a grayscale/black output is legal) or multiply in RGB↔XYZ again.
        }
        int lutBytes = 8 + 4 * (int)count;
        for (int channel = 0; channel < 3; channel++)
        {
            uint offset = U32(b, 24 + 4 * channel);
            if (offset == 0) continue; // Absent channel: leave it to the OS. Never dereference or synthesize values.
            int p = BoundedOffset(offset, (uint)lutBytes, 36, b.Length, "MHC2 通道表");
            if (matrix == offset || Sig(b, p) != "sf32" || U32(b, p + 4) != 0) throw Bad("MHC2 通道表类型、保留位或矩阵别名无效。");
            ranges.Add((p, p + lutBytes));
            for (int i = p + 8; i < p + lutBytes; i += 4)
                if (U32(b, i) > 65536) throw Bad("MHC2 通道表采样超出 S15Fixed16 的 [0, 1] 范围。");
            // Non-monotone, all-black, all-white, reversed and shared RGB tables remain exactly as provided.
        }
        CheckOverlaps(ranges);
        return (int)count;
    }

    private static int BoundedOffset(uint offset, ulong length, int floor, int bound, string label)
    {
        if ((offset & 3) != 0 || offset < floor || (ulong)offset + length > (ulong)bound) throw Bad($"{label} 偏移、长度或对齐无效。");
        return (int)offset;
    }

    private static void CheckTagType(IccTag tag)
    {
        string type = Sig(tag.Data.Span);
        bool ok = tag.Id switch
        {
            "desc" => type is "desc" or "mluc",
            "cprt" => type is "text" or "mluc",
            "rTRC" or "gTRC" or "bTRC" => type is "curv" or "para",
            "chad" => type == "sf32" && tag.Data.Length == 44,
            "cicp" => type == "cicp",
            "vcgt" => type == "vcgt",
            "bkpt" => type == "XYZ " && tag.Data.Length == 20,
            _ when tag.Id.StartsWith("A2B", StringComparison.Ordinal) || tag.Id.StartsWith("B2A", StringComparison.Ordinal)
                => type is "mft1" or "mft2" or "mAB " or "mBA ",
            _ when tag.Id.StartsWith("D2B", StringComparison.Ordinal) || tag.Id.StartsWith("B2D", StringComparison.Ordinal) => type == "mpet",
            _ => true
        };
        if (!ok) throw Bad($"MHC2 配置的附属标记 {tag.Id} 类型或长度无效。");
    }

    private static void CheckPayload(ReadOnlyMemory<byte> data)
    {
        var b = data.Span;
        string type = Sig(b);
        switch (type)
        {
            case "mluc": case "desc": case "dict":
                if (U32(b, 4) != 0) throw Bad("ICC 文本标记保留位非零。");
                IccText.CheckAuxiliary(data); return;
            case "curv": case "para": Sized(b, CurveSize(b), type); return;
            case "cicp": Sized(b, 12, type); if (b[11] > 1) throw Bad("CICP 范围标记无效。"); break;
            case "sf32": if ((b.Length - 8) % 4 != 0) throw Bad("sf32 数据不是完整的定点数组。"); break;
            case "XYZ ": if (b.Length < 20 || (b.Length - 8) % 12 != 0) throw Bad("XYZ 数据不是完整的三元组。"); break;
            case "text": Need(b, 9, type); break;
            case "mft1": case "mft2": ValidateLegacyLut(b, type == "mft2"); break;
            case "mAB ": case "mBA ": ValidateMultiLut(b, type == "mBA "); break;
            case "mpet": ValidateElementDirectory(b); break;
            case "vcgt":
                Need(b, 12, type);
                if (U32(b, 8) == 1) Sized(b, 48, type);
                else if (U32(b, 8) == 0)
                {
                    Need(b, 18, type);
                    int channels = U16(b, 12), points = U16(b, 14), width = U16(b, 16);
                    ulong size = 18 + (ulong)channels * (uint)points * (uint)width;
                    if (channels == 0 || points == 0 || width == 0 || size > (ulong)b.Length) throw Bad("附属 vcgt 表的尺寸无效。");
                    Sized(b, (int)size, type);
                }
                else throw Bad("附属 vcgt 的结构类型无效。");
                break;
            default: return; // ICC permits private tags. Their outer ranges are checked, their semantics belong to Windows.
        }
        if (U32(b, 4) != 0) throw Bad($"ICC 标记 {type} 的保留位非零。");
    }

    // Geometry only, not a transform evaluation. Never impose the SDR editor's invertibility or tone ranges here.
    private static int CurveSize(ReadOnlySpan<byte> b)
    {
        Need(b, 12, "TRC");
        if (U32(b, 4) != 0) throw Bad("ICC 曲线保留位非零。");
        if (Sig(b) == "curv")
        {
            uint count = U32(b, 8); ulong size = 12 + 2UL * count;
            if (size > (ulong)b.Length || (count == 1 && U16(b, 12) == 0)) throw Bad("ICC 曲线数组长度或伽马无效。");
            return (int)size;
        }
        if (Sig(b) != "para" || U16(b, 10) != 0) throw Bad("ICC 参数曲线头无效。");
        int countParams = U16(b, 8) switch { 0 => 1, 1 => 3, 2 => 4, 3 => 5, 4 => 7, _ => throw Bad("ICC 参数曲线函数编号无效。") };
        int n = 12 + 4 * countParams; Need(b, n, "para");
        if (Fixed(b, 12) <= 0) throw Bad("ICC 曲线指数必须为正。");
        return n;
    }

    private static void ValidateLegacyLut(ReadOnlySpan<byte> b, bool sixteen)
    {
        int header = sixteen ? 52 : 48; Need(b, header, "ICC LUT");
        int inputs = b[8], outputs = b[9], grid = b[10], bytes = sixteen ? 2 : 1;
        if (inputs is < 1 or > 15 || outputs is < 1 or > 15 || grid < 2 || b[11] != 0) throw Bad("ICC LUT 通道或格点无效。");
        int ins = sixteen ? U16(b, 48) : 256, outs = sixteen ? U16(b, 50) : 256;
        if (ins < 2 || outs < 2) throw Bad("ICC LUT 曲线尺寸无效。");
        long cells = outputs;
        for (int i = 0; i < inputs; i++) { cells *= grid; if (cells > b.Length) throw Bad("ICC LUT 网格越界。"); }
        long size = header + (inputs * ins + cells + outputs * outs) * bytes;
        if (size > b.Length) throw Bad("ICC LUT 数据越界。");
        Sized(b, (int)size, "ICC LUT");
    }

    private static void ValidateMultiLut(ReadOnlySpan<byte> b, bool reverse)
    {
        Need(b, 32, "多阶段 ICC LUT");
        int inputs = b[8], outputs = b[9];
        if (inputs is < 1 or > 15 || outputs is < 1 or > 15 || U16(b, 10) != 0) throw Bad("多阶段 ICC LUT 通道无效。");
        var ranges = new List<(int, int)>(5);
        for (int slot = 0; slot < 5; slot++)
        {
            uint offset = U32(b, 12 + slot * 4); if (offset == 0) continue;
            int p = BoundedOffset(offset, 0, 32, b.Length, "多阶段 ICC LUT");
            int n;
            if (slot == 1) n = 48; // 3x3 + three offsets
            else if (slot == 3)
            {
                var lut = b[p..]; Need(lut, 20, "ICC CLUT");
                if (lut[16] is not (1 or 2) || lut.Slice(17, 3).IndexOfAnyExcept((byte)0) >= 0) throw Bad("ICC CLUT 精度无效。");
                long cells = outputs * lut[16];
                for (int k = 0; k < inputs; k++) { cells *= lut[k]; if (lut[k] < 2 || cells > lut.Length) throw Bad("ICC CLUT 网格尺寸无效。"); }
                n = 20 + (int)cells;
            }
            else
            {
                int curves = (slot == 4) != reverse ? inputs : outputs;
                n = 0;
                for (int k = 0; k < curves; k++)
                {
                    var remaining = b[(p + n)..]; n += CurveSize(remaining);
                    if (k + 1 < curves) { n = Align4(n); if (n > b.Length - p) throw Bad("多阶段 ICC 曲线数组越界。"); }
                }
            }
            if (n > b.Length - p) throw Bad("多阶段 ICC 元素长度越界。");
            ranges.Add((p, p + n));
        }
        CheckOverlaps(ranges);
    }

    private static void ValidateElementDirectory(ReadOnlySpan<byte> b)
    {
        Need(b, 16, "mpet"); uint count = U32(b, 12);
        if (U16(b, 8) == 0 || U16(b, 10) == 0 || count > 4096 || 16 + 8UL * count > (ulong)b.Length)
            throw Bad("多进程元素目录数量或尺寸无效。");
        int end = 16 + 8 * (int)count; var ranges = new List<(int, int)>((int)count);
        for (int q = 16; q < end; q += 8)
        {
            uint n = U32(b, q + 4); int p = BoundedOffset(U32(b, q), n, end, b.Length, "ICC 处理元素");
            if (n < 12 || U32(b, p + 4) != 0) throw Bad("ICC 处理元素头无效。");
            ranges.Add((p, p + (int)n));
        }
        CheckOverlaps(ranges);
    }
}
