using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace DeltaNFD.ColorStudio;

// ICC is big-endian. Tags can share an entire payload (e.g. three TRCs); partial aliases are ambiguous.
internal readonly record struct IccTag(string Id, ReadOnlyMemory<byte> Data);

internal static class IccBinary
{
    internal const int MaxTags = 1024;
    internal static InvalidDataException Bad(string detail) => new($"ICC 数据无效：{detail}");
    internal static NotSupportedException Unsupported(string detail) => new($"此配置不适用于 SDR 矩阵工作台：{detail}");
    internal static ushort U16(ReadOnlySpan<byte> b, int p) => BinaryPrimitives.ReadUInt16BigEndian(b[p..]);
    internal static uint U32(ReadOnlySpan<byte> b, int p) => BinaryPrimitives.ReadUInt32BigEndian(b[p..]);
    internal static double Fixed(ReadOnlySpan<byte> b, int p) => BinaryPrimitives.ReadInt32BigEndian(b[p..]) / 65536.0;
    internal static string Sig(ReadOnlySpan<byte> b, int p = 0) => Encoding.Latin1.GetString(b.Slice(p, 4));
    internal static void W16(Span<byte> b, int p, int v) => BinaryPrimitives.WriteUInt16BigEndian(b[p..], checked((ushort)v));
    internal static void W32(Span<byte> b, int p, uint v) => BinaryPrimitives.WriteUInt32BigEndian(b[p..], v);
    internal static void Wi32(Span<byte> b, int p, int v) => BinaryPrimitives.WriteInt32BigEndian(b[p..], v);
    internal static void WSig(Span<byte> b, int p, string s) => Encoding.Latin1.GetBytes(s, b.Slice(p, 4));
    internal static int Align4(int n) => (n + 3) & ~3;
    internal static void Need(ReadOnlySpan<byte> b, int n, string label)
    {
        if (b.Length < n) throw Bad($"{label} 已截断。");
    }
    // Some producers count the (zero) alignment padding inside an element's length.
    internal static void Sized(ReadOnlySpan<byte> b, int n, string label)
    {
        if (b.Length < n || b.Length > Align4(n) || b[n..].IndexOfAnyExcept((byte)0) >= 0)
            throw Bad($"{label} 长度与声明不一致。");
    }
    internal static byte[] Typed(string type, int size)
    {
        var result = new byte[size]; WSig(result, 0, type); return result;
    }

    internal static List<IccTag> Directory(byte[] bytes)
    {
        uint count = U32(bytes, 128);
        if (count == 0 || count > MaxTags || 132UL + 12UL * count > (ulong)bytes.Length)
            throw Bad("标记目录数量或长度越界。");
        int endTable = 132 + (int)count * 12;
        var tags = new List<IccTag>((int)count);
        var ranges = new List<(int Start, int End)>((int)count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 132; i < endTable; i += 12)
        {
            string sig = Sig(bytes, i);
            uint offset = U32(bytes, i + 4), size = U32(bytes, i + 8);
            ulong end = (ulong)offset + size;
            if (!seen.Add(sig)) throw Bad("目录含重复的标记签名。");
            if ((offset & 3) != 0 || offset < endTable || size < 8 || end > (ulong)bytes.Length)
                throw Bad("标记偏移、对齐或长度越界。");
            tags.Add(new(sig, bytes.AsMemory((int)offset, (int)size)));
            ranges.Add(((int)offset, (int)end));
        }
        CheckOverlaps(ranges);
        return tags;
    }

    internal static void CheckOverlaps(List<(int Start, int End)> ranges)
    {
        ranges.Sort();
        for (int i = 1; i < ranges.Count; i++)
            if (ranges[i].Start < ranges[i - 1].End && ranges[i] != ranges[i - 1])
                throw Bad("数据段部分重叠；仅允许多个标记共用同一完整数据段。");
    }

    internal static byte[] Pack(ReadOnlySpan<byte> originalHeader, IReadOnlyList<IccTag> tags)
    {
        if (tags.Count > MaxTags) throw Bad("输出标记数量超过上限。");
        // Memory identity, offset and length are part of the key: shared source tags remain shared.
        var offsets = new Dictionary<ReadOnlyMemory<byte>, int>();
        int size = 132 + tags.Count * 12;
        foreach (IccTag tag in tags)
        {
            if (!offsets.TryAdd(tag.Data, size)) continue;
            int padded = Align4(tag.Data.Length);
            if (padded > IccDocument.MaxProfileBytes - size) throw Bad("输出配置超过 16 MiB。");
            size += padded;
        }
        var bytes = new byte[size];
        originalHeader[..128].CopyTo(bytes);
        W32(bytes, 0, (uint)size); W32(bytes, 128, (uint)tags.Count);
        for (int i = 0; i < tags.Count; i++)
        {
            int p = 132 + i * 12;
            WSig(bytes, p, tags[i].Id); W32(bytes, p + 4, (uint)offsets[tags[i].Data]);
            W32(bytes, p + 8, (uint)tags[i].Data.Length);
        }
        foreach (var pair in offsets) pair.Key.Span.CopyTo(bytes.AsSpan(pair.Value));
        SetProfileId(bytes);
        return bytes;
    }

    // ICC.1 §7.2.18: MD5 is the format's content ID, not an authenticity or security signature.
    // Hash the actual flags and rendering intent as *zero*, but keep their values in the file.
    internal static byte[] ProfileId(ReadOnlySpan<byte> profile)
    {
        ReadOnlySpan<byte> zero = new byte[16];
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        hash.AppendData(profile[..44]); hash.AppendData(zero[..4]);
        hash.AppendData(profile[48..64]); hash.AppendData(zero[..4]);
        hash.AppendData(profile[68..84]); hash.AppendData(zero);
        hash.AppendData(profile[100..]);
        return hash.GetHashAndReset();
    }

    internal static void SetProfileId(byte[] output)
    {
        Span<byte> field = output.AsSpan(84, 16);
        if (output[8] == 4) ProfileId(output).CopyTo(field);
        else field.Clear(); // ICC v2 reserves these bytes, even if a producer used them as an extension.
    }
}
