using System.Buffers.Binary;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DeltaNFD.Execution.Procman;

/// <summary>Identify an RTSS image by handle. Identifying an image does not authorize using its directory.</summary>
internal static class RtssManualLocation
{
    internal const string ReadOnlyHint = "已定位 RTSS，但此位置的所有者或权限未能证明普通账户不可改写。本工具不会读取或写入游戏配置、启动或托管此处的 RTSS；请在 RTSS 中设置，或选择受管理员保护的安装目录。";
    internal const string MissingProfiles = "已定位 RTSS 主程序，但安装目录缺少 Profiles 文件夹。请先在 RTSS 中保存应用配置，或核对安装是否完整，再刷新；本工具不会创建文件夹。";
    internal const string MissingGame = "已找到 Profiles 文件夹，但没有三角洲专用 .cfg。请在 RTSS 中添加 DeltaForceClient-Win64-Shipping.exe 并保存，再刷新。";
    internal const string GameFile = DeltaNFD.Services.DeltaForceLocator.GameProcessName + ".exe.cfg";
    private const string DeviceHint = "请选择本机固定硬盘的普通绝对路径；不支持网络、映射盘、设备路径、链接或路径别名。";
    private static readonly HashSet<string> Devices = new(StringComparer.OrdinalIgnoreCase)
    { "CON", "PRN", "AUX", "NUL", "CLOCK$", "CONIN$", "CONOUT$" };

    internal static string NormalizeSelection(string path, bool isExecutable)
    {
        if (string.IsNullOrEmpty(path) || path.Length is < 4 or > 4096 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\')
            throw new IOException(DeviceHint);
        if (!isExecutable && path.EndsWith('\\')) path = path[..^1];
        var parts = path[3..].Split('\\');
        if (parts.Length > 48 || parts.Any(p => !IsRegularName(p))) throw new IOException(DeviceHint);
        if (isExecutable && (!parts[^1].Equals("RTSS.exe", StringComparison.OrdinalIgnoreCase) || parts.Length == 1))
            throw new IOException("请选择安装目录中的 RTSS.exe 主程序，不是安装器、其他 EXE 或盘根。 ");
        var result = isExecutable ? path[..path.LastIndexOf('\\')] : path;
        return char.ToUpperInvariant(result[0]) + result[1..];
    }

    private static bool IsRegularName(string part)
    {
        if (part.Length is < 1 or > 255 || part is "." or ".." || part[^1] is ' ' or '.' ||
            part.Any(c => char.IsControl(c) || c is ':' or '/' or '\\' or '<' or '>' or '"' or '|' or '*' or '?')) return false;
        var stem = part.Split('.')[0].TrimEnd(' ');
        return !Devices.Contains(stem) && !(stem.Length == 4 && "0123456789¹²³".Contains(stem[3]) &&
            (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)));
    }

    internal sealed record Identity(string Directory, string NativeDirectory, string FileIdentity, string Version, bool Protected);
    private sealed class UnprotectedAclException() : IOException(ReadOnlyHint);
    internal sealed class WritableComponentException(string relative) : IOException($"安装中的“{relative}”可由普通账户改写，已暂停后台启动和 SDK 重载。");

    internal sealed class Lease : IDisposable
    {
        private readonly List<SafeFileHandle> _chain = [];
        private SafeFileHandle _directory => _chain[^2];
        internal SafeFileHandle Image => _chain[^1];
        internal Identity Target { get; }
        internal string ImagePath => Path.Combine(Target.NativeDirectory, "RTSS.exe");

        internal Lease(string directory)
        {
            try
            {
                directory = NormalizeSelection(directory, false);
                var drive = directory[..3];
                var volume = Volume(drive);
                var root = CreateFileW(volume, MetadataAccess, ShareReadWrite, 0, 3, 0x02200000, 0); // BACKUP_SEMANTICS | OPEN_REPARSE_POINT
                _chain.Add(root);
                if (root.IsInvalid) throw IoError("打开固定卷根目录", Marshal.GetLastWin32Error());
                var (_, actualRoot) = Describe(root, volume, directory: true);
                var protectedTree = Protected(root, ancestorsMayCreateSiblings: true);
                var native = actualRoot;
                var relative = directory[3..].Split('\\');
                var directoryId = "";
                for (var i = 0; i < relative.Length; ++i)
                {
                    var next = OpenChild(_chain[^1], relative[i], readData: false, share: ShareReadWrite);
                    _chain.Add(next);
                    var (info, canonical) = Describe(next, Path.Combine(native, relative[i]), directory: true);
                    directoryId = Key(info);
                    native = canonical;
                    protectedTree &= Protected(next); // no user-writable ancestor other than the root's new-sibling exception
                }
                var exe = OpenChild(_chain[^1], "RTSS.exe", readData: true, share: ShareRead);
                _chain.Add(exe);
                var (file, canonicalExe) = Describe(exe, Path.Combine(native, "RTSS.exe"), directory: false);
                if (file.SizeHigh != 0 || file.SizeLow is 0 or > 64 * 1024 * 1024) throw new IOException("RTSS 主程序文件大小异常。 ");
                protectedTree &= Protected(exe);
                if (!RtssInstallation.Trusted(canonicalExe, exe)) throw new IOException("RTSS 主程序发布者或数字签名未通过核验。 ");
                // Do not re-open this name for version information, load an image/MUI or consult a sibling file.
                // This is particularly important when ordinary users control the selected directory.
                var version = ReadSignedVersion(exe);
                Target = new(drive + native[actualRoot.Length..], native,
                    directoryId + "/" + Key(file) + $"/{file.WriteHigh:X8}{file.WriteLow:X8}/{file.SizeLow:X8}", version.ToString(), protectedTree);
            }
            catch { Dispose(); throw; }
        }

        internal void RequireProtected()
        {
            if (!Target.Protected) throw new IOException(ReadOnlyHint);
        }

        internal SafeFileHandle OpenProfiles()
        {
            RequireProtected();
            try { return CheckedChild(_directory, Target.NativeDirectory, "Profiles", directory: true, readData: false); }
            catch (FileNotFoundException ex) { throw new DirectoryNotFoundException(MissingProfiles, ex); }
            catch (DirectoryNotFoundException ex) { throw new DirectoryNotFoundException(MissingProfiles, ex); }
        }

        internal SafeFileHandle OpenGame(SafeFileHandle profiles, bool readData)
        {
            try { return CheckedChild(profiles, Path.Combine(Target.NativeDirectory, "Profiles"), GameFile, false, readData); }
            catch (FileNotFoundException ex) { throw new FileNotFoundException(MissingGame, ex); }
        }

        internal string Preview()
        {
            if (!Target.Protected) return ReadOnlyHint;
            using var profiles = OpenProfiles();
            using var game = OpenGame(profiles, readData: false); // metadata only; do not parse/backup a profile on selection
            return "已核验 RTSS 主程序并找到三角洲专用配置。保存位置后可刷新查看；此次定位未启动 RTSS 或更改配置。";
        }

        internal SafeFileHandle OpenLibrary() => CheckedChild(_directory, Target.NativeDirectory, "RTSSHooks64.dll", false, readData: true);

        private static SafeFileHandle CheckedChild(SafeFileHandle parent, string parentPath, string name, bool directory, bool readData)
        {
            var handle = OpenChild(parent, name, readData, directory ? ShareReadWrite : ShareRead);
            try
            {
                Describe(handle, Path.Combine(parentPath, name), directory);
                CheckProtection(Descriptor(handle));
                return handle;
            }
            catch { handle.Dispose(); throw; }
        }

        // Signed software may consult private libraries/plugins/configuration in its own tree. Check more
        // than the main image before a privileged start or SDK load. Never enumerate an untrusted directory.
        internal void CheckRuntimeTree()
        {
            RequireProtected();
            var budget = 16384;
            Visit(_directory, Target.NativeDirectory, 0);
            void Visit(SafeFileHandle parent, string parentPath, int depth)
            {
                if (depth > 24) throw new IOException("RTSS 安装目录层级过深，已停止核验。 ");
                foreach (var child in Directory.EnumerateFileSystemEntries(parentPath))
                {
                    if (--budget < 0) throw new IOException("RTSS 安装目录项目过多，已停止核验。 ");
                    var name = Path.GetFileName(child);
                    if (!IsRegularName(name)) throw new IOException(DeviceHint);
                    using var handle = OpenChild(parent, name, false, ShareReadWrite);
                    var (info, canonical) = Describe(handle, child, directory: null);
                    var relative = canonical[(Target.NativeDirectory.Length + 1)..];
                    try { CheckProtection(Descriptor(handle)); }
                    catch (UnprotectedAclException) when (!CoreComponent(relative)) { throw new WritableComponentException(relative); }
                    if (((FileAttributes)info.Attributes & FileAttributes.Directory) != 0) Visit(handle, canonical, depth + 1);
                }
            }
        }

        // Failure on any object used for the file operation itself must never select the file-only branch.
        private static bool CoreComponent(string name) => name.Equals("RTSS.exe", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("RTSSHooks64.dll", StringComparison.OrdinalIgnoreCase) || name.Equals("Profiles", StringComparison.OrdinalIgnoreCase) ||
            name.Equals(@"Profiles\" + GameFile, StringComparison.OrdinalIgnoreCase);

        public void Dispose()
        {
            for (var i = _chain.Count - 1; i >= 0; i--) _chain[i].Dispose();
            _chain.Clear();
        }
    }

    // Backups intentionally live in per-user storage. Do not follow a changed ancestor to create a directory
    // or write/read a replacement by name with the backend's credentials. Only ever create this new leaf file.
    internal static string WriteBackup(string directory, string name, byte[] bytes)
    {
        directory = NormalizeSelection(directory, false);
        if (!IsRegularName(name)) throw new IOException(DeviceHint);
        var chain = new List<SafeFileHandle>();
        try
        {
            var actual = Volume(directory[..3]);
            var root = CreateFileW(actual, MetadataAccess, ShareReadWrite, 0, 3, 0x02200000, 0);
            chain.Add(root);
            if (root.IsInvalid) throw IoError("打开备份卷", Marshal.GetLastWin32Error());
            Describe(root, actual, directory: true);
            var parts = directory[3..].Split('\\');
            for (var i = 0; i < parts.Length; i++)
            {
                var next = i == parts.Length - 1 ? CreateChild(chain[^1], parts[i], directory: true) : OpenChild(chain[^1], parts[i], false, ShareReadWrite);
                chain.Add(next);
                (_, actual) = Describe(next, Path.Combine(actual, parts[i]), directory: true);
            }
            using var copy = CreateChild(chain[^1], name, directory: false);
            Describe(copy, Path.Combine(actual, name), directory: false);
            using var stream = new FileStream(copy, FileAccess.ReadWrite);
            stream.Write(bytes); stream.Flush(true);
            stream.Position = 0;
            var verified = new byte[bytes.Length];
            stream.ReadExactly(verified);
            if (stream.Length != bytes.Length || !verified.AsSpan().SequenceEqual(bytes)) throw new IOException("RTSS 原配置备份回读不一致。");
            return Path.Combine(directory, name);
        }
        finally { for (var i = chain.Count - 1; i >= 0; i--) chain[i].Dispose(); }
    }

    private static string Key(FileInfoNative file) => $"{file.Volume:X8}:{file.High:X8}{file.Low:X8}";

    // Open one component relative to the already inspected directory, not a full path through mutable ancestors.
    // OBJ_DONT_REPARSE + FILE_OPEN_REPARSE_POINT also fail closed for a concurrently replaced link.
    private static SafeFileHandle OpenChild(SafeFileHandle parent, string name, bool readData, uint share) =>
        Relative(parent, name, MetadataAccess | (readData ? 1u : 0u), share, 1, 0);
    private static SafeFileHandle CreateChild(SafeFileHandle parent, string name, bool directory) => directory
        ? Relative(parent, name, MetadataAccess, ShareReadWrite, 3, 1) // FILE_OPEN_IF | FILE_DIRECTORY_FILE
        : Relative(parent, name, MetadataAccess | 3, 0, 2, 0x40); // FILE_CREATE | FILE_NON_DIRECTORY_FILE; new, never overwrite

    private static SafeFileHandle Relative(SafeFileHandle parent, string name, uint access, uint share, uint disposition, uint options)
    {
        if (!IsRegularName(name)) throw new IOException(DeviceHint);
        var chars = Marshal.StringToHGlobalUni(name);
        var namePtr = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());
        try
        {
            var length = checked((ushort)(name.Length * 2));
            Marshal.StructureToPtr(new UnicodeString { Length = length, Capacity = (ushort)(length + 2), Buffer = chars }, namePtr, false);
            var attributes = new ObjectAttributes { Size = Marshal.SizeOf<ObjectAttributes>(), Root = parent.DangerousGetHandle(), Name = namePtr, Flags = 0x1040 };
            var status = NtCreateFile(out var result, access, ref attributes, out _, 0, 0, share, disposition, options | 0x00200020, 0, 0);
            GC.KeepAlive(parent);
            if (status >= 0 && !result.IsInvalid) return result;
            result.Dispose();
            throw IoError("核对所选目录中的 " + name, (int)RtlNtStatusToDosError(status));
        }
        finally { Marshal.FreeHGlobal(namePtr); Marshal.FreeHGlobal(chars); }
    }

    private static (FileInfoNative Info, string Canonical) Describe(SafeFileHandle handle, string expected, bool? directory)
    {
        if (GetFileType(handle) != 1 || !GetFileInformationByHandle(handle, out var info)) throw new IOException("未能确认 RTSS 路径的本机文件身份。 ");
        var attributes = (FileAttributes)info.Attributes;
        var isDirectory = (attributes & FileAttributes.Directory) != 0;
        if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device | FileAttributes.Offline)) != 0 || directory.HasValue && directory != isDirectory)
            throw new IOException("RTSS 路径包含链接、离线项或不是所选的文件类型。 ");
        if (!isDirectory && info.Links != 1) throw new IOException("RTSS 路径包含多硬链接或链接数不明的文件。 ");
        if (isDirectory && (!GetFileInformationByHandleEx(handle, 23, out uint caseFlags, 4) || caseFlags != 0))
            throw new IOException("RTSS 目录启用了区分大小写，或其路径规则未能确认。 ");
        var b = new StringBuilder(8192);
        var used = GetFinalPathNameByHandleW(handle, b, (uint)b.Capacity, 1); // VOLUME_NAME_GUID, normalized
        if (used == 0 || used >= b.Capacity || !b.ToString().Equals(expected, StringComparison.OrdinalIgnoreCase)) throw new IOException(DeviceHint);
        return (info, b.ToString());
    }

    private static string Volume(string drive)
    {
        var target = new StringBuilder(4096);
        if (QueryDosDeviceW(drive[..2], target, target.Capacity) == 0) throw new IOException(DeviceHint);
        const string prefix = @"\Device\HarddiskVolume";
        var mapping = target.ToString();
        if (!mapping.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || mapping.Length <= prefix.Length || !mapping[prefix.Length..].All(char.IsAsciiDigit))
            throw new IOException(DeviceHint);
        var volume = new StringBuilder(128);
        if (GetDriveTypeW(drive) != 3 || !GetVolumeNameForVolumeMountPointW(drive, volume, volume.Capacity)) throw new IOException(DeviceHint);
        var root = volume.ToString();
        const string volumePrefix = @"\\?\Volume{";
        if (!root.StartsWith(volumePrefix, StringComparison.OrdinalIgnoreCase) || !root.EndsWith(@"}\", StringComparison.Ordinal) ||
            !Guid.TryParseExact(root[volumePrefix.Length..^2], "D", out _)) throw new IOException(DeviceHint);
        target.Clear();
        if (QueryDosDeviceW(root[4..^1], target, target.Capacity) == 0 || !mapping.Equals(target.ToString(), StringComparison.OrdinalIgnoreCase)) throw new IOException(DeviceHint);
        return root;
    }

    internal static void CheckProtection(RawSecurityDescriptor security, bool ancestorsMayCreateSiblings = false)
    {
        if (security.Owner is null || !security.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclPresent) || security.DiscretionaryAcl is not { } acl)
            throw new IOException("未能核验 RTSS 路径的完整所有者和 DACL。");
        if (!Privileged(security.Owner.Value)) throw new UnprotectedAclException();
        var writes = (int)(FileSystemRights.Write | FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles |
            FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership) | 0x50000000; // generic all/write
        // A normal Windows system-volume root allows creating a new directory, not exchanging an existing
        // administrator-owned child. DELETE_CHILD, WRITE_ATTRIBUTES, WRITE_DAC, DELETE etc. are never exempted.
        if (ancestorsMayCreateSiblings) writes &= ~(int)(FileSystemRights.CreateFiles | FileSystemRights.CreateDirectories);
        foreach (GenericAce rule in acl)
        {
            if ((rule.AceFlags & AceFlags.InheritOnly) != 0) continue;
            if (rule is not CommonAce { AceType: AceType.AccessAllowed or AceType.AccessDenied, IsCallback: false } ace)
                throw new IOException("RTSS 路径包含未能核验的 ACL 类型。");
            if (ace.AceType == AceType.AccessAllowed && (ace.AccessMask & writes) != 0 && !Privileged(ace.SecurityIdentifier.Value)) throw new UnprotectedAclException();
        }
    }

    private static bool Privileged(string? sid) => sid is "S-1-5-18" or "S-1-5-32-544" or "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
    private static bool Protected(SafeFileHandle handle, bool ancestorsMayCreateSiblings = false)
    {
        try { CheckProtection(Descriptor(handle), ancestorsMayCreateSiblings); return true; }
        catch (IOException) { return false; } // identity only; never permission to consume configuration
    }

    internal static void CheckCreatedFile(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var info) || info.Links != 1 || ((FileAttributes)info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            throw new IOException("未能确认 RTSS 临时文件的身份。 ");
        CheckProtection(Descriptor(handle));
    }

    private static RawSecurityDescriptor Descriptor(SafeFileHandle handle)
    {
        var code = GetSecurityInfo(handle, 1, 5, out _, out _, out _, out _, out var descriptor); // owner + DACL, same object
        if (code != 0) throw new IOException("所选路径的所有者或访问权限未能读取。 ");
        try
        {
            var size = GetSecurityDescriptorLength(descriptor);
            if (size is < 20 or > 131072) throw new IOException("所选路径的访问权限格式异常。 ");
            var bytes = new byte[size];
            Marshal.Copy(descriptor, bytes, 0, bytes.Length);
            return new RawSecurityDescriptor(bytes, 0);
        }
        finally { LocalFree(descriptor); }
    }

    private static IOException IoError(string action, int error) => error switch
    {
        2 => new FileNotFoundException(action + "：文件未找到。"),
        3 => new DirectoryNotFoundException(action + "：目录未找到。"),
        5 => new IOException(action + "：访问被拒绝。"),
        32 or 33 => new IOException(action + "：文件正在被其他程序修改，请稍后再试。"),
        _ => new IOException($"{action}失败（Windows 错误 {error}），请核对目录、文件类型及链接。"),
    };

    // Read the signed image's bounded PE RT_VERSION entry without mapping/executing it as a module.
    private static Version ReadSignedVersion(SafeFileHandle handle)
    {
        // The lease keeps its original SafeFileHandle live while this non-owning synchronous stream is in use.
        using var borrowed = new SafeFileHandle(handle.DangerousGetHandle(), ownsHandle: false);
        using var stream = new FileStream(borrowed, FileAccess.Read);
        using var pe = new PEReader(stream);
        var table = pe.PEHeaders.PEHeader?.ResourceTableDirectory ?? throw InvalidVersion();
        if (table.Size is < 24 or > 16 * 1024 * 1024) throw InvalidVersion();
        var resource = pe.GetSectionData(table.RelativeVirtualAddress).GetContent(0, table.Size).ToArray();
        var type = ResourceChildren(resource, 0).SingleOrDefault(e => e.Id == 16);
        if (!type.Dir) throw InvalidVersion();
        var names = ResourceChildren(resource, type.Offset);
        if (names.Length != 1 || !names[0].Dir) throw InvalidVersion();
        Version? version = null;
        foreach (var language in ResourceChildren(resource, names[0].Offset))
        {
            if (language.Dir) throw InvalidVersion();
            var rva = U32(resource, language.Offset);
            var size = U32(resource, language.Offset + 4);
            var offset = (long)rva - table.RelativeVirtualAddress;
            if (size is < 40 or > 1024 * 1024 || offset < 0 || offset + size > resource.Length) throw InvalidVersion();
            var next = VersionBlock(resource.AsSpan((int)offset, (int)size));
            if (version is not null && next != version) throw InvalidVersion();
            version = next;
        }
        GC.KeepAlive(handle);
        return version ?? throw InvalidVersion();
    }

    // A handle-based static export check keeps the original SDK gate even when no module is loaded.
    internal static bool HasReloadExport(SafeFileHandle handle)
    {
        using var borrowed = new SafeFileHandle(handle.DangerousGetHandle(), ownsHandle: false);
        using var file = new FileStream(borrowed, FileAccess.Read);
        if (file.Length is < 64 or > 64 * 1024 * 1024) return false;
        file.Position = 0;
        using var pe = new PEReader(file);
        var head = pe.PEHeaders;
        if (head.CoffHeader.Machine != Machine.Amd64 || !head.CoffHeader.Characteristics.HasFlag(Characteristics.Dll) || head.PEHeader is null) return false;
        var export = head.PEHeader.ExportTableDirectory;
        if (export.Size is < 40 or > 16 * 1024 * 1024 || export.RelativeVirtualAddress <= 0) return false;
        var b = pe.GetSectionData(export.RelativeVirtualAddress).GetContent(0, 40).AsSpan();
        var functions = checked((int)U32(b, 20)); var names = checked((int)U32(b, 24));
        if (names is < 1 or > 8192 || functions is < 1 or > 65536) return false;
        var funcs = pe.GetSectionData(checked((int)U32(b, 28))).GetContent(0, functions * 4).AsSpan();
        var strings = pe.GetSectionData(checked((int)U32(b, 32))).GetContent(0, names * 4).AsSpan();
        var ordinals = pe.GetSectionData(checked((int)U32(b, 36))).GetContent(0, names * 2).AsSpan();
        ReadOnlySpan<byte> wanted = "UpdateProfiles\0"u8;
        for (var i = 0; i < names; i++)
        {
            var s = pe.GetSectionData(checked((int)U32(strings, i * 4)));
            if (s.Length < wanted.Length || !s.GetContent(0, wanted.Length).AsSpan().SequenceEqual(wanted)) continue;
            var ordinal = U16(ordinals, i * 2);
            if (ordinal >= functions) return false;
            var rva = U32(funcs, ordinal * 4);
            // Do not accept forwarded exports: even a file-only save must not imply trusting another library.
            if (rva == 0 || (long)rva >= export.RelativeVirtualAddress && (long)rva < (long)export.RelativeVirtualAddress + export.Size) return false;
            GC.KeepAlive(handle);
            return head.SectionHeaders.Any(h => h.SectionCharacteristics.HasFlag(SectionCharacteristics.MemExecute) &&
                rva >= h.VirtualAddress && rva < (long)h.VirtualAddress + Math.Min(h.VirtualSize, h.SizeOfRawData));
        }
        GC.KeepAlive(handle);
        return false;
    }

    private static (uint Id, bool Dir, int Offset)[] ResourceChildren(byte[] b, int offset)
    {
        var count = U16(b, offset + 12) + U16(b, offset + 14);
        if (count is < 1 or > 1024 || (long)offset + 16 + count * 8 > b.Length) throw InvalidVersion();
        var results = new (uint, bool, int)[count];
        for (var i = 0; i < count; ++i)
        {
            var at = offset + 16 + i * 8;
            var next = U32(b, at + 4);
            if ((next & 0x7fffffff) > b.Length - 16) throw InvalidVersion();
            results[i] = (U32(b, at), (next & 0x80000000) != 0, (int)(next & 0x7fffffff));
        }
        return results;
    }

    private readonly record struct Block(string Key, int End, int Value, int Bytes, int Children);
    private static Block ParseBlock(ReadOnlySpan<byte> b, int at, int limit)
    {
        if (at < 0 || at + 6 > limit) throw InvalidVersion();
        var end = at + U16(b, at);
        if (end <= at || end > limit) throw InvalidVersion();
        var text = at + 6;
        var cursor = text;
        while (cursor + 2 <= end && U16(b, cursor) != 0) cursor += 2;
        if (cursor + 2 > end || cursor - text > 512) throw InvalidVersion();
        var start = (cursor + 2 + 3) & ~3;
        var bytes = U16(b, at + 2) * (U16(b, at + 4) == 1 ? 2 : 1);
        if (bytes > 0 && start + bytes > end) throw InvalidVersion();
        return new(Encoding.Unicode.GetString(b[text..cursor]), end, start, bytes, (start + bytes + 3) & ~3);
    }

    private static Version VersionBlock(ReadOnlySpan<byte> b)
    {
        var root = ParseBlock(b, 0, b.Length);
        if (root.Key != "VS_VERSION_INFO" || root.Bytes < 52 || U32(b, root.Value) != 0xfeef04bd) throw InvalidVersion();
        var ms = U32(b, root.Value + 8); var ls = U32(b, root.Value + 12);
        var version = new Version((int)(ms >> 16), (int)(ms & 65535), (int)(ls >> 16), (int)(ls & 65535));
        var found = false;
        for (var i = root.Children; i + 6 <= root.End;)
        {
            var file = ParseBlock(b, i, root.End); i = (file.End + 3) & ~3;
            if (file.Key != "StringFileInfo") continue;
            for (var j = file.Children; j + 6 <= file.End;)
            {
                var lang = ParseBlock(b, j, file.End); j = (lang.End + 3) & ~3;
                for (var k = lang.Children; k + 6 <= lang.End;)
                {
                    var value = ParseBlock(b, k, lang.End); k = (value.End + 3) & ~3;
                    if (value.Key != "ProductName") continue;
                    if (!RtssInstallation.IsSupportedProduct(Encoding.Unicode.GetString(b.Slice(value.Value, value.Bytes)).TrimEnd('\0'), version)) throw InvalidVersion();
                    found = true;
                }
            }
        }
        return found ? version : throw InvalidVersion();
    }

    private static IOException InvalidVersion() => new("需要产品名称为 RTSS、版本为 7.3.5 或以上的原版主程序。 ");
    private static ushort U16(ReadOnlySpan<byte> b, int p) => BinaryPrimitives.ReadUInt16LittleEndian(b.Slice(p, 2));
    private static uint U32(ReadOnlySpan<byte> b, int p) => BinaryPrimitives.ReadUInt32LittleEndian(b.Slice(p, 4));

    private const uint MetadataAccess = 0x120080; // SYNCHRONIZE | READ_CONTROL | FILE_READ_ATTRIBUTES (no writes)
    private const uint ShareRead = 1, ShareReadWrite = 3;
    [StructLayout(LayoutKind.Sequential)] private struct FileInfoNative { public uint Attributes, CreatedLow, CreatedHigh, AccessLow, AccessHigh, WriteLow, WriteHigh, Volume, SizeHigh, SizeLow, Links, High, Low; }
    [StructLayout(LayoutKind.Sequential)] private struct UnicodeString { public ushort Length, Capacity; public nint Buffer; }
    [StructLayout(LayoutKind.Sequential)] private struct ObjectAttributes { public int Size; public nint Root, Name; public uint Flags; public nint Security, Quality; }
    [StructLayout(LayoutKind.Sequential)] private struct IoStatus { public nint Status, Information; }
    [DllImport("ntdll.dll")] private static extern int NtCreateFile(out SafeFileHandle handle, uint access, ref ObjectAttributes attributes, out IoStatus status, nint allocation, uint fileAttributes, uint share, uint disposition, uint options, nint ea, uint eaLength);
    [DllImport("ntdll.dll")] private static extern uint RtlNtStatusToDosError(int status);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint mode, uint flags, nint template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, uint length, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern uint GetDriveTypeW(string drive);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool GetVolumeNameForVolumeMountPointW(string mount, StringBuilder name, int length);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern uint QueryDosDeviceW(string name, StringBuilder target, int length);
    [DllImport("kernel32.dll")] private static extern uint GetFileType(SafeFileHandle handle);
    [DllImport("kernel32.dll")] private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInfoNative info);
    [DllImport("kernel32.dll")] private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int type, out uint information, uint size);
    [DllImport("advapi32.dll")] private static extern uint GetSecurityInfo(SafeFileHandle handle, int type, uint information, out nint owner, out nint group, out nint dacl, out nint sacl, out nint descriptor);
    [DllImport("advapi32.dll")] private static extern uint GetSecurityDescriptorLength(nint descriptor);
    [DllImport("kernel32.dll")] private static extern nint LocalFree(nint memory);
}
