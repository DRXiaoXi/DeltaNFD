using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using static DeltaNFD.ColorStudio.IccBinary;

namespace DeltaNFD.ColorStudio;

/// <summary>An immutable, bounded RGB display profile. Matrix/TRC characterization and video-card
/// calibration are separate. This class works only with buffers; it never installs profiles or changes a display.</summary>
public sealed class IccDocument
{
    public const int MaxProfileBytes = 16 * 1024 * 1024;
    public const int MaxPreviewPixels = 16 * 1024 * 1024;
    private readonly byte[] _source;
    private readonly List<IccTag> _tags;
    private readonly ushort[] _baseRamp;
    private readonly IccMatrixProof _proof;

    public string Name { get; }
    public int MajorVersion => _source[8];
    public bool HasCalibration { get; }
    public string CalibrationDescription { get; }

    public static IccDocument CreateSrgb() => CreateSrgb(4);
    public static IccDocument CreateSrgb(int majorVersion) => new(IccSrgb.Create(majorVersion));

    public static IccDocument Import(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length is < 132 or > MaxProfileBytes) throw Bad("文件大小须介于 132 字节与 16 MiB 之间。");
        // Own a stable snapshot; caller buffers (and exports) must never alias the internal profile data.
        return new((byte[])bytes.Clone());
    }

    private IccDocument(byte[] owned)
    {
        _source = owned;
        if (U32(owned, 0) != owned.Length || Sig(owned, 36) != "acsp") throw Bad("文件大小或 acsp 签名不符。");
        if (MajorVersion is not (2 or 4)) throw Unsupported("仅支持 ICC v2 或 v4。");
        if (Sig(owned, 12) != "mntr" || Sig(owned, 16) != "RGB " || Sig(owned, 20) != "XYZ ")
            throw Unsupported("须为 RGB 显示器配置，使用 XYZ 连接空间；打印、设备链接及 LUT 配置不在此模式中。");
        if (U32(owned, 64) > 3) throw Bad("渲染意图编号无效。");
        if (Math.Abs(Fixed(owned, 68) - 0.9642) > 0.001 || Math.Abs(Fixed(owned, 72) - 1) > 0.001 ||
            Math.Abs(Fixed(owned, 76) - 0.8249) > 0.001) throw Bad("文件头连接空间光源不是 D50。");
        _tags = Directory(owned);
        var map = _tags.ToDictionary(x => x.Id, x => x.Data, StringComparer.Ordinal);
        foreach (var tag in _tags) CheckPipeline(tag);
        foreach (string required in new[] { "desc", "cprt", "wtpt", "rXYZ", "gXYZ", "bXYZ", "rTRC", "gTRC", "bTRC" })
            if (!map.ContainsKey(required)) throw Bad($"缺少 RGB 显示配置必需标记 {required}。");
        var white = map["wtpt"].Span;
        Sized(white, 20, "wtpt");
        if (Sig(white) != "XYZ " || U32(white, 4) != 0 || Fixed(white, 8) <= 0 || Fixed(white, 12) <= 0 || Fixed(white, 16) <= 0)
            throw Bad("介质白点 wtpt 无效。");
        if (map.TryGetValue("chad", out var adaptation))
        {
            Sized(adaptation.Span, 44, "chad");
            if (Sig(adaptation.Span) != "sf32" || U32(adaptation.Span, 4) != 0) throw Bad("色适应矩阵 chad 无效。");
        }
        if (MajorVersion == 4 && owned.AsSpan(84, 16).IndexOfAnyExcept((byte)0) >= 0 && !owned.AsSpan(84, 16).SequenceEqual(ProfileId(owned)))
            throw Bad("v4 配置的非零 Profile ID 与内容不符。");
        Name = IccText.ReadName(map["desc"], MajorVersion);
        IccText.CheckCopyright(map["cprt"], MajorVersion);
        var inspected = new HashSet<ReadOnlyMemory<byte>> { map["desc"], map["cprt"] };
        foreach (var tag in _tags)
            if (inspected.Add(tag.Data)) IccText.CheckAuxiliary(tag.Data);
        HasCalibration = map.TryGetValue("vcgt", out var calibration);
        (_baseRamp, CalibrationDescription) = HasCalibration ? IccCalibration.Read(calibration.Span) :
            (IccCalibration.Identity(), "无 vcgt 校准表 · 仅 ICC 色域与色调描述");
        _proof = new IccMatrixProof(map);
    }

    private static void CheckPipeline(IccTag tag)
    {
        string id = tag.Id, type = Sig(tag.Data.Span);
        if (id.StartsWith("A2B", StringComparison.Ordinal) || id.StartsWith("B2A", StringComparison.Ordinal) ||
            id.StartsWith("D2B", StringComparison.Ordinal) || id.StartsWith("B2D", StringComparison.Ordinal) ||
            type is "mft1" or "mft2" or "mAB " or "mBA " or "mpet")
            throw Unsupported("检测到 LUT / 多阶段色彩变换，不会用矩阵冒充该变换。");
        if (id is "MHC2" or "MS00") throw Unsupported("包含 Windows 高级颜色校准或 WCS 变换。");
        if (id == "cicp")
        {
            var b = tag.Data.Span; Sized(b, 12, "cicp");
            if (type != "cicp" || U32(b, 4) != 0) throw Bad("cicp 类型头无效。");
            if (b[9] is not (1 or 2 or 4 or 5 or 6 or 7 or 8 or 13 or 14 or 15) || b[10] != 0 || b[11] != 1)
                throw Unsupported("CICP 指示 HDR、非 RGB 或非全范围编码。");
        }
    }

    /// <summary>Exactly 768 channel-major unsigned 16-bit values, R[256], G[256], B[256].
    /// With no vcgt and a neutral grade this is an identity preview, not an instruction to reset a monitor.</summary>
    public ushort[] BuildRamp(ColorGrade grade)
    {
        ArgumentNullException.ThrowIfNull(grade);
        var ramp = (ushort[])_baseRamp.Clone(); grade.GradeInto(ramp); return ramp;
    }

    /// <summary>Sample the full relative-colorimetric transform plus the edited vcgt at all 256 neutral sRGB
    /// inputs (n,n,n). A 1D desktop curve can approximate this gray axis, not general cross-channel mixing.</summary>
    public ushort[] BuildNeutralToneRamp(ColorGrade grade) => _proof.NeutralAxis(BuildRamp(grade));

    /// <summary>Ignore up to 16/65535 (about 1/16 of an 8-bit step) of fixed-point/profile-rounding noise.
    /// This is an advisory no-extra-tone test for device UI, not a replacement for verifying a hardware readback.</summary>
    public static bool IsEffectivelyIdentityRamp(ReadOnlySpan<ushort> ramp)
    {
        if (ramp.Length != 768) throw new ArgumentException("校准表须为 R、G、B 各 256 项。", nameof(ramp));
        for (int k = 0; k < ramp.Length; k++)
            if (Math.Abs(ramp[k] - (k % 256) * 257) > 16) return false;
        return true;
    }

    /// <summary>Keep the original characterization and unedited tags. An unchanged formula, high-resolution
    /// table, or absence of calibration round-trips as such. An edit writes exactly the previewed device ramp.</summary>
    public byte[] Export(ColorGrade grade, string name)
    {
        ArgumentNullException.ThrowIfNull(grade);
        grade.Validate(); name = IccText.CheckName(name);
        bool rename = !string.Equals(name, Name, StringComparison.Ordinal);
        if (!rename && grade.IsNeutral)
        {
            var unchanged = (byte[])_source.Clone(); SetProfileId(unchanged); return unchanged;
        }
        var output = new List<IccTag>(_tags.Count + 1);
        byte[]? replacementRamp = grade.IsNeutral ? null : IccCalibration.Write(BuildRamp(grade));
        foreach (var tag in _tags)
        {
            if (tag.Id == "desc" && rename) output.Add(new("desc", IccText.Rename(tag.Data, MajorVersion, name)));
            else if (tag.Id == "vcgt" && replacementRamp != null) output.Add(new("vcgt", replacementRamp));
            else output.Add(tag);
        }
        if (!HasCalibration && replacementRamp != null) output.Add(new("vcgt", replacementRamp));
        return Pack(_source, output);
    }

    /// <summary>Relative-colorimetric sRGB → D50 PCS → target encoded RGB, followed by the proposed video ramp.
    /// Clips out-of-gamut coordinates; no perceptual mapping, BPC, HDR, or measured monitor appearance is implied.
    /// Input/output must be independent BGRA8 buffers; alpha is preserved. Cancellation leaves the caller's source intact.</summary>
    public void ApplyProofBgra32(ReadOnlySpan<byte> source, Span<byte> destination, ColorGrade grade,
        bool premultiplied = false, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _proof.Apply(source, destination, BuildRamp(grade), premultiplied, cancellationToken);
    }

    /// <summary>Preview just the public 1D calibration ramp on SDR BGRA8 code values, without ICC gamut conversion.
    /// Use a distinct destination for a comparison. Exact in-place processing is also supported.</summary>
    public static void ApplyBgra32(ReadOnlySpan<byte> source, Span<byte> destination, ReadOnlySpan<ushort> ramp,
        bool premultiplied = false, CancellationToken cancellationToken = default)
        => IccPixels.Calibrate(source, destination, ramp, premultiplied, cancellationToken);
}
