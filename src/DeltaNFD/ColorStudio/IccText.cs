using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using static DeltaNFD.ColorStudio.IccBinary;

namespace DeltaNFD.ColorStudio;

internal static class IccText
{
    private const int TextLimit = 1 << 20;
    private static readonly UnicodeEncoding Utf16BE = new(true, false, true);
    private static readonly UnicodeEncoding Utf16LE = new(false, false, true);
    private readonly record struct Localized(uint Locale, ReadOnlyMemory<byte> Bytes);
    private const uint EnUS = 0x656E5553, ZhCN = 0x7A68434E;

    internal static string CheckName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        name = name.Trim();
        if (name.Length == 0 || name.Length > 128 || name.Any(Unsuitable))
            throw new ArgumentException("配置名称须为 1 到 128 个字符，且不含控制字符。", nameof(name));
        try { _ = Utf16BE.GetByteCount(name); }
        catch (EncoderFallbackException ex) { throw new ArgumentException("配置名称含不完整的 Unicode 字符。", nameof(name), ex); }
        return name;
    }

    private static bool Unsuitable(char c) => char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format;

    // Imported text is display data, not a filename or markup. Keep the original payload for round trips.
    private static string ForDisplay(string s)
    {
        s = s.Trim('\0', '\uFEFF').Trim();
        var result = new StringBuilder(Math.Min(s.Length, 128));
        foreach (char c in s)
        {
            if (result.Length >= 128) break;
            if (!Unsuitable(c)) result.Append(c);
        }
        if (result.Length != 0 && char.IsHighSurrogate(result[^1])) result.Length--;
        string value = result.ToString().Trim();
        return value.Length == 0 ? "未命名 RGB 显示配置" : value;
    }

    private static List<Localized> ReadMluc(ReadOnlyMemory<byte> data)
    {
        var b = data.Span; Need(b, 16, "mluc");
        uint count = U32(b, 8), stride = U32(b, 12);
        if (U32(b, 4) != 0 || b.Length > TextLimit || count > 1024 || stride != 12 || 16UL + 12UL * count > (ulong)b.Length)
            throw Bad("mluc 记录表长度或数量异常。");
        int tableEnd = 16 + 12 * (int)count;
        var list = new List<Localized>((int)count);
        var locales = new HashSet<uint>();
        var ranges = new List<(int Start, int End)>();
        for (int p = 16; p < tableEnd; p += 12)
        {
            uint lang = U32(b, p), size = U32(b, p + 4), offset = U32(b, p + 8);
            if ((size & 1) != 0 || offset < tableEnd || (ulong)offset + size > (ulong)b.Length || !locales.Add(lang))
                throw Bad("mluc 翻译记录的语言、偏移或长度异常。");
            var text = data.Slice((int)offset, (int)size);
            list.Add(new(lang, text));
            if (size != 0) ranges.Add(((int)offset, (int)(offset + size)));
        }
        CheckOverlaps(ranges);
        var checkedStrings = new HashSet<ReadOnlyMemory<byte>>();
        foreach (var entry in list)
            if (checkedStrings.Add(entry.Bytes)) CheckUtf16(entry.Bytes.Span);
        return list;
    }

    private static int Choose(List<Localized> entries)
    {
        int best = -1, bestRank = int.MaxValue;
        for (int i = 0; i < entries.Count; i++)
        {
            if (entries[i].Bytes.IsEmpty) continue;
            uint loc = entries[i].Locale;
            int rank = loc == ZhCN ? 0 : (loc >> 16) == (ZhCN >> 16) ? 1 : loc == EnUS ? 2 : (loc >> 16) == (EnUS >> 16) ? 3 : 4;
            if (rank < bestRank) { bestRank = rank; best = i; }
        }
        return best;
    }

    private static string Utf16(ReadOnlySpan<byte> b, bool allowLegacyBom = false)
    {
        try
        {
            if (allowLegacyBom && b.Length >= 2 && U16(b, 0) == 0xFFFE) return Utf16LE.GetString(b[2..]);
            return Utf16BE.GetString(b);
        }
        catch (DecoderFallbackException) { throw Bad("名称含损坏的 Unicode 数据。"); }
    }

    private static void CheckUtf16(ReadOnlySpan<byte> data)
    {
        try { _ = Utf16BE.GetCharCount(data); }
        catch (DecoderFallbackException) { throw Bad("描述数据含损坏的 UTF-16 字符。"); }
    }

    internal static void CheckAuxiliary(ReadOnlyMemory<byte> data)
    {
        var b = data.Span;
        switch (Sig(b))
        {
            case "mluc": _ = ReadMluc(data); return;
            case "desc": _ = ReadName(data, 2); return;
            case "dict": break;
            default: return; // unknown/private payloads remain opaque and are never executed
        }
        Need(b, 16, "dict");
        uint count = U32(b, 8), stride = U32(b, 12);
        if (U32(b, 4) != 0 || b.Length > TextLimit || count > 4096 || stride is not (16 or 24 or 32) || 16UL + (ulong)stride * count > (ulong)b.Length)
            throw Bad("dict 描述目录的数量、尺寸或记录类型异常。");
        int end = 16 + (int)(stride * count);
        var ranges = new List<(int Start, int End)>();
        var parts = new List<(ReadOnlyMemory<byte> Part, bool Text)>();
        for (int p = 16; p < end; p += (int)stride)
            for (int k = 0; k < stride; k += 8)
            {
                uint offset = U32(b, p + k), size = U32(b, p + k + 4);
                if (size == 0 && offset == 0) continue;
                if (offset < end || (ulong)offset + size > (ulong)b.Length || (k < 16 && (size & 1) != 0))
                    throw Bad("dict 描述内容的偏移或尺寸越界。");
                if (size == 0) continue;
                ranges.Add(((int)offset, (int)(offset + size)));
                parts.Add((data.Slice((int)offset, (int)size), k < 16));
            }
        CheckOverlaps(ranges);
        var seen = new HashSet<(ReadOnlyMemory<byte>, bool)>();
        foreach (var part in parts)
            if (seen.Add(part))
            {
                if (part.Text) CheckUtf16(part.Part.Span);
                else if (part.Part.Length >= 8 && Sig(part.Part.Span) == "mluc") _ = ReadMluc(part.Part);
            }
    }

    internal static void CheckCopyright(ReadOnlyMemory<byte> data, int version)
    {
        if (Sig(data.Span) == "mluc" && version == 4) { _ = ReadMluc(data); return; }
        if (Sig(data.Span) == "text" && version == 2) { Need(data.Span, 9, "cprt"); return; }
        throw Bad("版权标记类型与 ICC 版本不一致。");
    }

    internal static string ReadName(ReadOnlyMemory<byte> data, int version)
    {
        var b = data.Span;
        if (version == 4 && Sig(b) == "mluc")
        {
            var list = ReadMluc(data);
            int i = Choose(list);
            return ForDisplay(i < 0 ? "" : Utf16(list[i].Bytes.Span));
        }
        if (version != 2 || Sig(b) != "desc") throw Bad("配置名称标记类型与 ICC 版本不一致。");
        Need(b, 12, "desc");
        uint ascii = U32(b, 8);
        if (ascii == 0 || b.Length > TextLimit || 12UL + ascii + 8 > (ulong)b.Length) throw Bad("v2 名称的 ASCII 长度异常。");
        var first = b.Slice(12, (int)ascii);
        int p = 12 + (int)ascii;
        uint units = U32(b, p + 4);
        ulong script = (ulong)p + 8 + 2UL * units;
        if (script + 3 > (ulong)b.Length) throw Bad("v2 名称的 Unicode 长度异常。");
        int scriptCount = b[(int)script + 2];
        if (scriptCount > 67 || script + 3 + (uint)scriptCount > (ulong)b.Length) throw Bad("v2 名称的 ScriptCode 长度异常。");
        if (units > 0)
        {
            string wide = Utf16(b.Slice(p + 8, 2 * (int)units), true).Trim('\0', '\uFEFF');
            if (!string.IsNullOrWhiteSpace(wide)) return ForDisplay(wide);
        }
        int nul = first.IndexOf((byte)0);
        return ForDisplay(Encoding.ASCII.GetString(nul < 0 ? first : first[..nul]));
    }

    private static byte[] WriteMluc(List<Localized> entries)
    {
        int p = 16 + entries.Count * 12;
        var offsets = new Dictionary<ReadOnlyMemory<byte>, int>();
        foreach (var entry in entries) if (offsets.TryAdd(entry.Bytes, p)) p = checked(p + entry.Bytes.Length);
        if (p > TextLimit) throw Bad("输出名称数据超过上限。");
        byte[] b = Typed("mluc", p);
        W32(b, 8, (uint)entries.Count); W32(b, 12, 12);
        for (int i = 0; i < entries.Count; i++)
        {
            var r = entries[i]; p = 16 + 12 * i;
            W32(b, p, r.Locale); W32(b, p + 4, (uint)r.Bytes.Length); W32(b, p + 8, (uint)offsets[r.Bytes]);
        }
        foreach (var pair in offsets) pair.Key.Span.CopyTo(b.AsSpan(pair.Value));
        return b;
    }

    internal static byte[] Mluc(string name) => WriteMluc([new(EnUS, Utf16BE.GetBytes(name))]);

    internal static byte[] Rename(ReadOnlyMemory<byte> old, int version, string name)
    {
        if (version == 2) return V2Name(name);
        var list = ReadMluc(old);
        int i = Choose(list);
        var text = Utf16BE.GetBytes(name);
        if (i < 0 && list.Count == 0) list.Add(new(EnUS, text));
        else { i = Math.Max(0, i); list[i] = new(list[i].Locale, text); }
        // Other locales, including their original code units, survive an edit to the displayed translation.
        return WriteMluc(list);
    }

    internal static byte[] V2Name(string name)
    {
        // v2 requires an invariant ASCII name and has a separate localized Unicode field. Generate a
        // deterministic readable ASCII fallback even when the chosen name consists only of Chinese text.
        var asciiName = new StringBuilder();
        foreach (var rune in name.EnumerateRunes())
            if (rune.IsAscii) asciiName.Append((char)rune.Value); else asciiName.Append($"U+{rune.Value:X4}");
        byte[] ascii = Encoding.ASCII.GetBytes(asciiName + "\0"), wide = Utf16BE.GetBytes(name + "\0");
        byte[] b = Typed("desc", 12 + ascii.Length + 8 + wide.Length + 70);
        W32(b, 8, (uint)ascii.Length); ascii.CopyTo(b, 12);
        int p = 12 + ascii.Length;
        W32(b, p + 4, (uint)(wide.Length / 2)); wide.CopyTo(b, p + 8);
        return b;
    }
}
