using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DeltaNFD.DisplayNative;

/// <summary>Windows' display-profile manager, not a GPU gamma writer. Read never installs, associates or changes scope.</summary>
internal sealed partial class WindowsMhcNative : IMhcProfileNative
{
    private const int Mib = 1024 * 1024;
    private const string Prefix = "DeltaNFD-MHC2-";
    private sealed record Reading(MhcCcdRoute Route, MhcSnapshot State, string ColorDirectory);

    public MhcSnapshot Read(string proposedName) => StableRead(proposedName).State;

    private static Reading StableRead(string proposedName)
    {
        _ = Proposal(proposedName);
        try
        {
            // There is no atomic profile-list API. Never construct a confirmation from mixed before/after reads.
            var a = ReadOnce(proposedName); var b = ReadOnce(proposedName);
            if (a.Route != b.Route || !PathEq(a.ColorDirectory, b.ColorDirectory) || !a.State.Matches(b.State) ||
                b.Route != WindowsSdrDisplay.MhcPrimary()) throw new IOException("主屏、用户、显示模式或配置文件在读取中发生变化，请重新核对。");
            return b;
        }
        catch (EntryPointNotFoundException) { throw new IOException("此 Windows 版本未提供完整的 MHC2 能力及按显示源管理 ICC 的接口，保持原设置。"); }
        catch (DllNotFoundException) { throw new IOException("Windows 颜色管理组件不可用，保持原设置。"); }
    }
    private static Reading ReadOnce(string proposedName)
    {
        var r = WindowsSdrDisplay.MhcPrimary();
        Hr(ColorProfileGetDisplayUserScope(r.TargetAdapter, r.SourceId, out int scope), "读取当前生效的颜色配置作用域");
        if (scope != UserScope && scope != SystemScope) throw new IOException("Windows 返回了未知的配置文件作用域。");
        var caps = new MhcCaps { Size = (uint)Marshal.SizeOf<MhcCaps>() };
        Hr(ColorProfileGetDeviceCapabilities(UserScope, r.TargetAdapter, r.SourceId, 2, ref caps), "读取 MHC2 硬件和驱动能力");
        if (caps.Size != 20 || caps.Supported == 0 || caps.LutEntries is < 2 or > 1048576 || caps.Rows is < 3 or > 4 || caps.Columns is < 3 or > 4)
            throw new IOException("当前主屏的 GPU/驱动未报告完整的 Windows MHC2 矩阵和一维校准表能力，未改动默认配置。");
        // ColorProfileGetDisplayUserScope is the documented authority for modern LUID/source operations. The legacy
        // getter is needed ONLY for a legacy scope change. Do not read, copy or toggle a disconnected monitor's preference.
        if (scope == SystemScope) RequireLegacyScope(r, false);
        var files = new StoreFiles(); var user = Table(UserScope); var system = Table(SystemScope);
        var guard = S256($"{r.Guard}|{caps.LutEntries}|{caps.Rows}|{caps.Columns}");
        var state = new MhcSnapshot(r.StableId, guard, r.Label, r.Sid, scope == UserScope, r.Hdr, user, system, files.Optional(proposedName)).Freeze(proposedName);
        return new(r, state, files.DirectoryName);

        MhcTable Table(int selected)
        {
            IntPtr list = IntPtr.Zero; uint count;
            MhcFile[] associated;
            try
            {
                Hr(ColorProfileGetDisplayList(selected, r.TargetAdapter, r.SourceId, out list, out count), "读取目标屏幕的配置文件关联清单");
                if (count > 256 || (count != 0 && list == IntPtr.Zero)) throw new IOException("Windows 返回了不完整的 ICC 关联名单。");
                associated = new MhcFile[count];
                for (var i = 0; i < associated.Length; i++) associated[i] = files.Required(CopyName(Marshal.ReadIntPtr(list, checked(i * IntPtr.Size))));
            }
            finally { if (list != IntPtr.Zero) _ = LocalFree(list); } // Icm.h: the returned pointer-table BUFFER has one LocalFree.
            return new(associated, Default(StandardSubtype), Default(ExtendedSubtype));

            MhcFile? Default(int subtype)
            {
                IntPtr name = IntPtr.Zero;
                try
                {
                    int hr = ColorProfileGetDisplayDefault(selected, r.TargetAdapter, r.SourceId, CptIcc, subtype, out name);
                    // Confirmed absence for this API: FILE_NOT_FOUND on a valid live source (including an empty
                    // successful association list), or the explicit WCS 'not associated'. Never swallow access errors,
                    // missing list files, route failure, E_FAIL, or an arbitrary null pointer returned on S_OK.
                    if (name == IntPtr.Zero && hr is unchecked((int)0x80070002) or unchecked((int)0x800707DF)) return null;
                    Hr(hr, "读取目标屏幕指定模式的默认 ICC");
                    return files.Required(CopyName(name));
                }
                finally { if (name != IntPtr.Zero) _ = LocalFree(name); }
            }
        }
    }
    private static void RequireLegacyScope(MhcCcdRoute r, bool expected)
    {
        // The WCS setter needs the monitor device. Historical entries are harmless once both routes identify the active device.
        if (!r.CanSwitchLegacyScope) throw new IOException("Windows 颜色配置与当前主屏的设备记录未能对应，无法自动切换用户作用域。请在 Windows 颜色管理中选中主屏，勾选「使用我对此设备的设置」后重新核对。");
        if (!WcsGetUsePerUserProfiles(r.MonitorKey, MonitorClass, out var current)) throw Win("读取该物理屏的用户配置开关");
        if ((current != 0) != expected) throw new IOException("物理屏用户开关与 Windows 当前生效的作用域不一致，未切换任何设置。");
    }

    public MhcWrite ChangeChecked(MhcSnapshot expected, string proposedName, MhcOp op, MhcFile? file, string? installSourcePath, Func<bool> confirmationIsCurrent)
    {
        bool entered = false;
        try
        {
            var proposal = Proposal(proposedName); var e = expected.Freeze(proposedName);
            if (op is MhcOp.EnablePerUser or MhcOp.DisablePerUser ? file != null : file == null)
                return new(false, false, "配置文件操作参数不完整。");
            if ((op == MhcOp.Install) != (installSourcePath != null)) return new(false, false, "安装来源与当前操作不符。");
            var reading = StableRead(proposedName); var s = reading.State; var r = reading.Route;
            if (!e.Matches(s)) return new(false, false, "确认后目标屏幕、文件、用户或关联已变化，未调用系统写入。");
            using var filePin = PinIfRequired();
            if (op is MhcOp.EnablePerUser or MhcOp.DisablePerUser)
            {
                if (s.UsePerUser == (op == MhcOp.EnablePerUser) || !s.User.Same(s.System))
                    return new(false, false, "用户与系统的原关联或两个模式的默认不同，切换作用域可能损失原配置。");
                RequireLegacyScope(r, s.UsePerUser);
            }
            else if (op != MhcOp.Install)
            {
                if (!s.UsePerUser || !MhcFile.Same(s.Installed, proposal)) return new(false, false, "原件或当前用户作用域已变化。");
                if (op == MhcOp.Add && (!MhcFile.Same(file, proposal) || s.User.Has(proposal))) return new(false, false, "未新增已存在或非本次的关联。");
                if (op == MhcOp.Remove && (!MhcFile.Same(file, proposal) || !s.User.Has(proposal))) return new(false, false, "仅撤去本次哈希专名且仍存在的用户关联。");
                if (op == MhcOp.SetDefault && !s.User.Has(file!)) return new(false, false, "待选默认不在当前用户明确关联的文件清单中。");
            }
            // Pin the exact source/stored file while performing the final independent read and one OS primitive.
            // Windows provides no multi-resource CAS; the lease independently checks both scopes and all hashes after every call.
            var final = ReadOnce(proposedName);
            if (op is MhcOp.EnablePerUser or MhcOp.DisablePerUser) RequireLegacyScope(final.Route, s.UsePerUser);
            if (!s.Matches(final.State) || r != final.Route || r != WindowsSdrDisplay.MhcPrimary() || !PathEq(reading.ColorDirectory, final.ColorDirectory) || !confirmationIsCurrent())
                return new(false, false, "最后核对时目标或确认已失效，没有提交设置。");
            switch (op)
            {
                case MhcOp.Install:
                    entered = true;
                    if (!InstallColorProfileW(IntPtr.Zero, installSourcePath!)) throw Win("安装经哈希核验的原始 ICC");
                    break;
                case MhcOp.EnablePerUser:
                case MhcOp.DisablePerUser:
                    entered = true;
                    if (!WcsSetUsePerUserProfiles(r.MonitorKey, MonitorClass, op == MhcOp.EnablePerUser)) throw Win("切换该物理屏的用户作用域");
                    break;
                case MhcOp.Add:
                    entered = true; Hr(ColorProfileAddDisplayAssociation(UserScope, file!.Name, r.TargetAdapter, r.SourceId, false, r.Hdr), "新增当前用户的目标模式关联"); break;
                case MhcOp.SetDefault:
                    entered = true; Hr(ColorProfileSetDisplayDefaultAssociation(UserScope, file!.Name, CptIcc, r.Hdr ? ExtendedSubtype : StandardSubtype, r.TargetAdapter, r.SourceId), "选择当前用户的目标模式默认 ICC"); break;
                case MhcOp.Remove:
                    entered = true; Hr(ColorProfileRemoveDisplayAssociation(UserScope, file!.Name, r.TargetAdapter, r.SourceId, r.Hdr), "撤去本次的当前用户关联"); break;
                default: return new(false, false, "未知的颜色配置操作。");
            }
            // Accepted only means that Windows accepted the primitive, not that pixels, LUT, or even readback match.
            return new(true, true, "Windows 已接收此步；须独立回读当前显示目标、两个作用域和文件摘要。");

            FileStream? PinIfRequired()
            {
                if (file == null) return null;
                string path;
                if (op == MhcOp.Install)
                {
                    if (s.Installed != null || !MhcFile.Same(file, proposal) || !IsLocalFull(installSourcePath!) || !PathEq(Path.GetFileName(installSourcePath), proposal.Name) ||
                        PathEq(Path.GetDirectoryName(installSourcePath), reading.ColorDirectory)) throw new IOException("安装源不是已确认的原字节专名，或系统目录已出现同名文件。");
                    path = installSourcePath!;
                }
                else path = Path.Combine(reading.ColorDirectory, StoreFiles.Leaf(file.Name, reading.ColorDirectory));
                var pin = OpenPinned(path);
                try
                {
                    if (!MhcFile.Same(file, new(file.Name, Convert.ToHexString(SHA256.HashData(pin))))) throw new IOException("原 ICC 或待恢复的已安装配置在写前发生变化。");
                    pin.Position = 0; return pin;
                }
                catch { pin.Dispose(); throw; }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new(entered, false, ex switch { EntryPointNotFoundException or DllNotFoundException => "Windows 不支持所需 ICC 操作。",
                UnauthorizedAccessException => "Windows 不允许访问此配置源或颜色库，保持记录。", _ => ex.Message });
        }
    }
    private static MhcFile Proposal(string name)
    {
        if (name is null || name.Length != Prefix.Length + 64 + 4 || !name.StartsWith(Prefix, StringComparison.Ordinal) || !name.EndsWith(".icc", StringComparison.Ordinal))
            throw new InvalidDataException("仅接受由原 ICC 完整 SHA-256 命名的本工具配置文件。");
        var f = MhcFile.Proposed(name.Substring(Prefix.Length, 64));
        return f.Name == name ? f : throw new InvalidDataException("ICC 安装专名不规范。");
    }
    private static readonly HashSet<string> Reserved = new(["CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$", "CLOCK$"], StringComparer.OrdinalIgnoreCase);
    private static bool PathEq(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private static bool IsLocalFull(string s) => !string.IsNullOrWhiteSpace(s) && Path.IsPathFullyQualified(s) && s.Length >= 3 && char.IsAsciiLetter(s[0]) && s[1] == ':' && s[2] == '\\';
    private static string S256(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    private static void Hr(int code, string step) { if (code != 0) throw new IOException($"{step}未获确认（HRESULT 0x{code:X8}）。"); }
    private static IOException Win(string step) => new($"{step}失败（Windows {Marshal.GetLastPInvokeError()}）。");
    private static string CopyName(IntPtr p)
    {
        if (p == IntPtr.Zero) throw new IOException("Windows 返回了空的配置文件名称。");
        for (int n = 0; n < 32767; n++) if (Marshal.ReadInt16(p, checked(n * 2)) == 0)
            return n == 0 ? throw new IOException("Windows 返回了空的配置文件名称。") : Marshal.PtrToStringUni(p, n)!;
        throw new IOException("Windows 返回的配置文件名称过长。");
    }
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, [Out] StringBuilder name, uint chars, uint flags);
    private static FileStream OpenPinned(string path)
    {
        if (!IsLocalFull(path) || !PathEq(Path.GetFullPath(path), path)) throw new IOException("配置来源不是本机规范绝对路径。");
        if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device)) != 0)
            throw new IOException("ICC 来源是链接、设备或目录，保持原设置。");
        var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            // Resolve the open handle, not just the initial path, to exclude junction/redirect races and paths outside the color store.
            var b = new StringBuilder(32768); uint used = GetFinalPathNameByHandleW(f.SafeFileHandle, b, (uint)b.Capacity, 0);
            if (used == 0 || used >= b.Capacity || !PathEq(b.ToString(), @"\\?\" + path) || f.Length is < 128 or > 16 * Mib)
                throw new IOException("ICC 文件真实位置或大小未获确认。");
            return f;
        }
        catch { f.Dispose(); throw; }
    }
    private sealed class StoreFiles
    {
        internal string DirectoryName { get; }
        private readonly Dictionary<string, MhcFile> _read = new(StringComparer.OrdinalIgnoreCase);
        private long _bytes;
        internal StoreFiles()
        {
            var b = new StringBuilder(32768); uint size = (uint)b.Capacity * 2;
            if (!GetColorDirectoryW(IntPtr.Zero, b, ref size)) throw Win("读取系统 ICC 库目录");
            var d = Path.TrimEndingDirectorySeparator(b.ToString());
            if (!IsLocalFull(d) || !PathEq(d, Path.GetFullPath(d)) || (File.GetAttributes(d) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != FileAttributes.Directory)
                throw new IOException("Windows 颜色库不是已确认的本机普通目录。");
            DirectoryName = d;
        }
        internal static string Leaf(string response, string directory)
        {
            var name = response;
            if (IsLocalFull(response))
            {
                if (!PathEq(Path.GetFullPath(response), response) || !PathEq(Path.GetDirectoryName(response), directory)) throw new IOException("Windows 关联指向系统颜色库以外的位置，未做更改。");
                name = Path.GetFileName(response);
            }
            var first = name.Split('.')[0].TrimEnd(' ');
            var reservedCom = first.Length == 4 && (first.StartsWith("LPT", StringComparison.OrdinalIgnoreCase) || first.StartsWith("COM", StringComparison.OrdinalIgnoreCase)) && (char.IsAsciiDigit(first[3]) || "¹²³".Contains(first[3]));
            if (name.Length is 0 or > 255 || name != Path.GetFileName(name) || name.EndsWith(' ') || name.EndsWith('.') || name.Any(c => char.IsControl(c) || "\\/:*?\"<>|".Contains(c)) ||
                Reserved.Contains(first) || reservedCom || !(PathEq(Path.GetExtension(name), ".icc") || PathEq(Path.GetExtension(name), ".icm")))
                throw new IOException("Windows 返回的关联不是可唯一核对的 ICC / ICM 文件名。");
            return name;
        }
        internal MhcFile Required(string response) => Optional(response) ?? throw new IOException("已关联的 ICC 文件不在系统颜色库中，未推断它为无默认。");
        internal MhcFile? Optional(string response)
        {
            string leaf = Leaf(response, DirectoryName);
            if (_read.TryGetValue(leaf, out var old)) return old;
            try
            {
                using var f = OpenPinned(Path.Combine(DirectoryName, leaf));
                if ((_bytes += f.Length) > 64L * Mib) throw new IOException("本屏关联的原配置总量超出核对预算，保持所有关联。");
                var result = new MhcFile(leaf, Convert.ToHexString(SHA256.HashData(f))); _read.Add(leaf, result); return result;
            }
            catch (FileNotFoundException) { return null; } // Missing leaf only; do NOT treat directory/access/IO failure as absent.
            catch (UnauthorizedAccessException) { throw new IOException("对已安装配置文件没有足够的只读访问权限。"); }
        }
    }
}
