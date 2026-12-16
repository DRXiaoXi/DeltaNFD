using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using static DeltaNFD.ColorStudio.IccBinary;

namespace DeltaNFD.ColorStudio;

/// <summary>Creates a derived Windows MHC2 ICC in memory. No color profile is installed and no file, device
/// or underlying profile is modified. Pass the original selection each time to edit relative to the same baseline.</summary>
public static class Mhc2Editor
{
    private const int MinEditedEntries = 1024;
    private const int One = 1 << 16; // MHC2 s15Fixed16: full scale is 0x00010000, not a VCGT ushort.

    public static Mhc2Profile CreateCopy(Mhc2Profile original, ColorGrade grade, string name)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(grade);
        ArgumentNullException.ThrowIfNull(name);
        grade.Validate();
        // An existing profile's sanitized display label is always allowed unchanged. Enforce authoring
        // limits only when the user actually enters a new name.
        bool rename = !string.Equals(original.Name, name, StringComparison.Ordinal);
        if (rename)
        {
            name = IccText.CheckName(name);
            foreach (var rune in name.EnumerateRunes())
                if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or
                    UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                    throw new ArgumentException("配置名称应为单行可见文字。", nameof(name));
            if (name == "未命名 RGB 显示配置")
                throw new ArgumentException("这是读取器为缺失名称保留的占位文字，请为派生副本另取名称。", nameof(name));
            rename = !string.Equals(original.Name, name, StringComparison.Ordinal);
        }

        // Keep even padding, untouched private text, noncanonical v2 reserved bytes and optional zero v4 ID.
        if (!rename && grade.IsNeutral) return original;
        byte[] snapshot = original.CopyOriginal();
        var tags = Directory(snapshot);
        int mhc = tags.FindIndex(t => t.Id == "MHC2");
        if (mhc < 0) throw Bad("编辑基线不含 MHC2 标记。");
        if (!grade.IsNeutral) tags[mhc] = new("MHC2", GradeCalibration(tags[mhc].Data.Span, grade));

        int desc = tags.FindIndex(t => t.Id == "desc");
        if (desc < 0)
        {
            // A display fallback name is content-addressed and would otherwise change under the edit.
            tags.Add(new("desc", original.MajorVersion == 2 ? IccText.V2Name(name) : IccText.Mluc(name)));
        }
        else
        {
            ReadOnlyMemory<byte> data = tags[desc].Data;
            bool localized = Sig(data.Span) == "mluc";
            // Preserve a hash-derived label when the source had empty/non-displayable localized text.
            // Materialize that label before a new hash is calculated; otherwise the confirmed title changes.
            bool fallback = original.Name == $"MHC2 显示配置 · {original.Sha256[..12]}";
            if (rename || fallback)
                tags[desc] = new("desc", localized ? RenameLocalized(data, name) : IccText.V2Name(name));
        }
        // Original directory order, unknown payloads and shared ICC tag references are retained by Pack.
        // It regenerates the v4 MD5 per ICC.1, or zeroes the v2 reserved field. No vcgt is added or altered.
        byte[] packed = Pack(snapshot, tags);
        var result = Mhc2Profile.TryImport(packed) ?? throw Bad("原生 MHC2 编辑副本复核失败。");
        if (!string.Equals(result.Name, name, StringComparison.Ordinal)) throw Bad("派生 MHC2 名称回读与所选名称不一致。");
        return result;
    }

    // Microsoft MHC2, stage 3b: work on the wire-code correction's OUTPUT. The OS already owns the
    // signaling transfer function (including HDR PQ/HLG) and XYZ conversions; neither belongs here.
    private static byte[] GradeCalibration(ReadOnlySpan<byte> source, ColorGrade grade)
    {
        int oldCount = (int)U32(source, 8);
        // Align output sample intervals to input intervals. A narrow notch/peak at an original knot
        // remains exactly at a knot, even for a sparse table whose size does not divide 1023.
        int count = oldCount >= MinEditedEntries ? oldCount : oldCount < 2 ? MinEditedEntries :
            1 + ((MinEditedEntries - 1 + oldCount - 2) / (oldCount - 1)) * (oldCount - 1);
        int matrix = (int)U32(source, 20), next = 36 + (matrix == 0 ? 0 : 48);
        int rowBytes = 8 + 4 * count;
        var result = new byte[next + 3 * rowBytes];
        source[..20].CopyTo(result); // Microsoft tag/type and both ST.2086 luminances, byte-for-byte.
        W32(result, 8, (uint)count);
        if (matrix != 0)
        {
            W32(result, 20, 36);
            source.Slice(matrix, 48).CopyTo(result.AsSpan(36)); // Including ignored column four.
        }
        Span<int> rowOffsets = stackalloc int[3];
        bool commonUnchanged = grade.Gamma == 1 && grade.Contrast == 1 && grade.Brightness == 0;
        double exponent = 1.0 / grade.Gamma;
        for (int c = 0; c < 3; c++)
        {
            int oldOffset = (int)U32(source, 24 + 4 * c);
            double gain = c == 0 ? grade.RedGain : c == 1 ? grade.GreenGain : grade.BlueGain;
            // Unaffected missing channels keep their native null (identity) representation, not a synthesized ramp.
            if ((oldCount == 0 || oldOffset == 0) && commonUnchanged && gain == 1) { rowOffsets[c] = 0; continue; }
            Span<byte> row = result.AsSpan(next, rowBytes);
            row.Clear(); WSig(row, 0, "sf32");
            for (int j = 0; j < count; j++)
            {
                double y = BaseSample(source, oldOffset, oldCount, j, count);
                if (grade.Gamma != 1) y = Math.Pow(y, exponent);
                y = ((y - 0.5) * grade.Contrast + 0.5 + grade.Brightness) * gain;
                int word = (int)Math.Floor(Math.Clamp(y, 0, 1) * One + 0.5);
                Wi32(row, 8 + 4 * j, word);
            }
            // A shared original table can diverge under individual gains. Share only if the entire result agrees.
            int offset = next;
            for (int other = 0; other < c; other++)
            {
                int previous = rowOffsets[other];
                if (previous != 0 && result.AsSpan(previous, rowBytes).SequenceEqual(row)) { offset = previous; break; }
            }
            rowOffsets[c] = offset;
            W32(result, 24 + 4 * c, (uint)offset);
            if (offset == next) next += rowBytes;
        }
        if (next != result.Length) Array.Resize(ref result, next);
        return result;
    }

    private static double BaseSample(ReadOnlySpan<byte> b, int offset, int oldCount, int j, int newCount)
    {
        if (offset == 0 || oldCount == 0) return (double)j / (newCount - 1);
        if (oldCount == 1) return U32(b, offset + 8) / (double)One; // Explicit singleton is constant, not null/identity.
        int d = newCount - 1;
        int k = Math.DivRem(j * (oldCount - 1), d, out int remainder);
        double lo = U32(b, offset + 8 + 4 * k);
        if (remainder == 0) return lo / One;
        double hi = U32(b, offset + 8 + 4 * (k + 1));
        return ((d - remainder) * lo + remainder * hi) / (d * (double)One);
    }

    private static byte[] RenameLocalized(ReadOnlyMemory<byte> old, string name)
    {
        // The standard editor rewrites its selected locale, preserving unrelated translations. Some native
        // files also have an invariant locale that repeats that exact old name. Rename those copies together:
        // otherwise the OS, picking another of these equivalent locales, can keep displaying the old title.
        var renamed = IccText.Rename(old, 4, name);
        if (U32(old.Span, 8) == 0) return renamed;
        int records = (int)U32(old.Span, 8), selected = -1;
        var equalities = new Dictionary<(ReadOnlyMemory<byte>, ReadOnlyMemory<byte>), bool>();
        bool Equal(ReadOnlyMemory<byte> lhs, ReadOnlyMemory<byte> rhs)
        {
            if (lhs.Equals(rhs)) return true;
            if (!equalities.TryGetValue((lhs, rhs), out bool match))
                equalities[(lhs, rhs)] = match = lhs.Span.SequenceEqual(rhs.Span);
            return match;
        }
        for (int i = 0; i < records; i++)
            if (!Equal(TextRecord(old, i), TextRecord(renamed, i))) { selected = i; break; }
        if (selected < 0) return renamed;
        var previous = TextRecord(old, selected); var replacement = TextRecord(renamed, selected);
        if (previous.IsEmpty) return renamed;
        var payloads = new ReadOnlyMemory<byte>[records];
        var offsetByMemory = new Dictionary<ReadOnlyMemory<byte>, int>();
        int size = 16 + 12 * records;
        for (int i = 0; i < records; i++)
        {
            var text = TextRecord(old, i);
            if (Equal(text, previous)) text = replacement;
            payloads[i] = text;
            if (offsetByMemory.TryAdd(text, size)) size = checked(size + text.Length);
        }
        if (size > (1 << 20)) throw Bad("派生 ICC 名称过大。");
        byte[] output = Typed("mluc", size);
        W32(output, 8, (uint)records); W32(output, 12, 12);
        for (int i = 0; i < records; i++)
        {
            int p = 16 + 12 * i; W32(output, p, U32(old.Span, p));
            W32(output, p + 4, (uint)payloads[i].Length); W32(output, p + 8, (uint)offsetByMemory[payloads[i]]);
        }
        foreach (var pair in offsetByMemory) pair.Key.Span.CopyTo(output.AsSpan(pair.Value));
        return output;
    }
    private static ReadOnlyMemory<byte> TextRecord(ReadOnlyMemory<byte> blob, int index)
    {
        int p = 16 + 12 * index;
        return blob.Slice((int)U32(blob.Span, p + 8), (int)U32(blob.Span, p + 4));
    }
}
