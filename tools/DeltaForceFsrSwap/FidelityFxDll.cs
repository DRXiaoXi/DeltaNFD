using System.IO;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;

namespace DeltaForceFsrSwap;

internal static class FidelityFxDll
{
    private static readonly Dictionary<string, string> Variants = new(StringComparer.Ordinal)
    {
        ["0DD77D9C78D1EF9BC330CF4697AB3FFE24BC1AA7850E4130263DC922107FBD75"] = "4.1.1b",
        ["036EC2F13B358107D1336450A1BC49E520225F620D3165548999C042BDEAF007"] = "Lite Exact",
        ["E2408608E31F1395DFA3E59DE86B920C984DFA235244A42D641ADCA3EBC73029"] = "Lite Lossy"
    };

    private static readonly string[] Exports =
        ["ffxConfigure", "ffxCreateContext", "ffxDestroyContext", "ffxDispatch", "ffxQuery"];

    internal static (string Name, string Hash) Identify(FileStream source)
    {
        string hash = Hash(source);
        if (!Variants.TryGetValue(hash, out string? name))
            throw new InvalidDataException("请选择 4.1.1b、Lite Exact 或 Lite Lossy 的原始 INT8 DLL。");

        ValidateExports(source, "amd_fidelityfx_upscaler_dx12.dll");
        return (name, hash);
    }

    internal static void ValidateOriginal(FileStream original) =>
        ValidateExports(original, GameInstallation.DllName);

    internal static string Hash(string path)
    {
        using FileStream stream = File.OpenRead(path);
        return Hash(stream);
    }

    internal static string Hash(Stream stream)
    {
        stream.Position = 0;
        string hash = Convert.ToHexString(SHA256.HashData(stream));
        stream.Position = 0;
        return hash;
    }

    private static void ValidateExports(FileStream stream, string dllName)
    {
        stream.Position = 0;
        using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
        var header = pe.PEHeaders.PEHeader;
        if (header?.Magic != PEMagic.PE32Plus || pe.PEHeaders.CoffHeader.Machine != Machine.Amd64 || !pe.PEHeaders.IsDll)
            throw new InvalidDataException("所选文件不是有效的 Windows x64 DLL。");

        var exports = pe.GetSectionData(header.ExportTableDirectory.RelativeVirtualAddress).GetReader(0, 40);
        exports.Offset = 12;
        var encodedName = pe.GetSectionData(exports.ReadInt32()).GetReader();
        int firstOrdinal = exports.ReadInt32();
        int functionCount = exports.ReadInt32();
        int nameCount = exports.ReadInt32();
        int functionsRva = exports.ReadInt32();
        int namesRva = exports.ReadInt32();
        int ordinalsRva = exports.ReadInt32();

        if (!ReadName(ref encodedName).Equals(dllName, StringComparison.OrdinalIgnoreCase) || firstOrdinal != 1 ||
            functionCount != Exports.Length || nameCount != Exports.Length)
            throw new InvalidDataException("DLL 的内部名称或 FidelityFX 接口与本工具支持的文件不匹配。");

        var functions = pe.GetSectionData(functionsRva).GetReader(0, 4 * functionCount);
        var names = pe.GetSectionData(namesRva).GetReader(0, 4 * nameCount);
        var ordinals = pe.GetSectionData(ordinalsRva).GetReader(0, 2 * nameCount);
        var seen = new HashSet<int>();
        for (int i = 0; i < nameCount; i++)
        {
            var name = pe.GetSectionData(names.ReadInt32()).GetReader();
            int ordinal = ordinals.ReadUInt16();
            if (ordinal >= functionCount || !seen.Add(ordinal) || ReadName(ref name) != Exports[ordinal])
                throw new InvalidDataException("FidelityFX 导出名或序号不匹配。");

            functions.Offset = 4 * ordinal;
            if (functions.ReadInt32() == 0)
                throw new InvalidDataException("FidelityFX 导出地址无效。");
        }

        stream.Position = 0;
    }

    private static string ReadName(ref System.Reflection.Metadata.BlobReader reader)
    {
        Span<byte> name = stackalloc byte[128];
        for (int i = 0; i < name.Length && reader.RemainingBytes > 0; i++)
        {
            byte value = reader.ReadByte();
            if (value == 0)
                return Encoding.ASCII.GetString(name[..i]);

            name[i] = value;
        }

        throw new InvalidDataException("DLL 导出名称无效。");
    }
}
