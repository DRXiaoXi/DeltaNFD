using System.ComponentModel;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.AccessControl;
using System.Security.Cryptography.X509Certificates;
using DeltaNFD.Services;
using Microsoft.Win32;

namespace DeltaNFD.Execution.Procman;

internal sealed record RtssInstallation(string Directory, string Version)
{
    private static readonly Version Minimum = new(7, 3, 5);
    private const string Publisher = "MICRO-STAR INTERNATIONAL CO., LTD.";
    internal string Profiles => Path.Combine(Directory, "Profiles");
    internal string Profile => Path.Combine(Profiles, DeltaForceLocator.GameProcessName + ".exe.cfg");
    private string Executable => Path.Combine(Directory, MainExecutable);
    private string Library => Path.Combine(Directory, "RTSSHooks64.dll");

    private const string MainExecutable = "RTSS.exe";
    private const string DefaultDirectory = "RivaTuner Statistics Server";

    internal static (bool Installed, bool RestartRequired) ReadInstallState()
    {
        if (Environment.GetEnvironmentVariable("DELTANFD_BACKEND_ISOLATED_ROOT") is not null) return default;
        var (directories, _) = ReadInstallDirectories();
        if (directories.Any(HasMainExecutable)) return (true, false);

        using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager")
            ?? throw new IOException("无法读取 Windows 的待重启文件操作。");
        return (false, new[] { "PendingFileRenameOperations", "PendingFileRenameOperations2" }.Any(name =>
            key.GetValue(name) switch
            {
                null => false,
                string[] paths => HasPendingFileOperation(directories, paths),
                _ => throw new IOException("Windows 的待重启文件操作格式无法识别。"),
            }));
    }

    internal static bool HasPendingFileOperation(IEnumerable<string> directories, IEnumerable<string> paths)
    {
        return paths.Any(entry =>
        {
            // Session Manager uses NT paths, sometimes prefixed with a delete or replace flag.
            var path = entry.StartsWith("*1", StringComparison.Ordinal) ? entry[2..] : entry.TrimStart('!');
            if (path.StartsWith(@"\??\", StringComparison.Ordinal)) path = path[4..];
            return directories.Any(directory => path.Equals(directory, StringComparison.OrdinalIgnoreCase)
                || path.StartsWith(directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        });
    }

    private static (string[] Directories, string[] ProgramRoots) ReadInstallDirectories()
    {
        var programs = new[] { Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.ProgramFiles }
            .Select(Environment.GetFolderPath).Where(Path.IsPathFullyQualified).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (programs.Length == 0) throw new IOException("无法确认 Program Files 路径。");

        var registrations = new List<(object? InstallDir, object? InstallPath)>();
        foreach (var view in new[] { RegistryView.Registry32, RegistryView.Registry64 })
        {
            using var hive = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            using var key = hive.OpenSubKey(@"Software\Unwinder\RTSS");
            if (key is not null)
                registrations.Add((key.GetValue("InstallDir", null, RegistryValueOptions.DoNotExpandEnvironmentNames),
                    key.GetValue("InstallPath", null, RegistryValueOptions.DoNotExpandEnvironmentNames)));
        }
        return (GetInstallDirectories(programs, registrations), programs);
    }

    internal static string[] GetInstallDirectories(string[] programRoots,
        IEnumerable<(object? InstallDir, object? InstallPath)> registrations)
    {
        const string invalid = "RTSS 注册表项存在但安装路径无法确认；请核对现有安装。";
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (registeredDir, registeredPath) in registrations)
        {
            if (registeredDir is null && registeredPath is null) throw new IOException(invalid);
            if (registeredDir is not null)
            {
                if (registeredDir is not string directory || !Path.IsPathFullyQualified(directory))
                    throw new IOException(invalid);
                directories.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)));
            }
            if (registeredPath is not null)
            {
                if (registeredPath is not string image || !Path.IsPathFullyQualified(image)
                    || !Path.GetFileName(image).Equals(MainExecutable, StringComparison.OrdinalIgnoreCase))
                    throw new IOException(invalid);
                directories.Add(Path.GetDirectoryName(Path.GetFullPath(image))!);
            }
        }
        if (directories.Any(directory => !IsSupportedInstallDirectory(directory, programRoots)))
            throw new IOException("RTSS 已注册在受支持目录之外；为保护现有配置，已停止安装。");
        directories.UnionWith(programRoots.Select(path => Path.Combine(path, DefaultDirectory)));
        return directories.ToArray();
    }

    internal static bool HasMainExecutable(string directory)
    {
        try { _ = File.GetAttributes(Path.Combine(directory, MainExecutable)); }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        return true;
    }

    /// <summary>Block duplicate starts while an installer is running, before registration appears.</summary>
    internal static bool IsInstallerRunning()
    {
        if (Environment.GetEnvironmentVariable("DELTANFD_BACKEND_ISOLATED_ROOT") is not null) return false;
        try
        {
            foreach (var name in new[] { "RTSSSetup737", "RTSSSetup" })
            {
                var processes = Process.GetProcessesByName(name);
                try { foreach (var process in processes) if (!process.HasExited) return true; }
                finally { foreach (var process in processes) process.Dispose(); }
            }
            return false;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or Win32Exception or InvalidOperationException)
        { throw new IOException("无法核对 RTSS 安装器进程，为避免重复安装已停止操作。", ex); }
    }

    internal static RtssInstallation? Discover()
    {
        var installation = VerifyInstalledProgram();
        if (installation is null) return null;
        RejectLink(installation.Profiles, isDirectory: true);
        CheckProtection(new DirectoryInfo(installation.Profiles).GetAccessControl());
        return installation;
    }

    internal static RtssInstallation? VerifyInstalledProgram()
    {
        // Never reach into a real third-party installation from an isolated backend test session.
        if (Environment.GetEnvironmentVariable("DELTANFD_BACKEND_ISOLATED_ROOT") is not null) return null;
        var (directories, programs) = ReadInstallDirectories();
        var found = directories.Where(HasMainExecutable).ToArray();
        if (found.Length == 0) return null;
        if (found.Length != 1) throw new IOException("找到多套 RTSS 安装，未确认应使用哪一套。");

        var root = found[0];
        for (var directory = new DirectoryInfo(root); directory is not null; directory = directory.Parent)
        {
            RejectLink(directory.FullName, isDirectory: true);
            if (directory.Parent is null) break;
            CheckProtection(directory.GetAccessControl());
            if (programs.Contains(directory.FullName, StringComparer.OrdinalIgnoreCase)) break;
        }
        var exe = Path.Combine(root, MainExecutable);
        RejectLink(exe, isDirectory: false);
        using var pin = new FileStream(exe, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (!Trusted(exe)) throw new IOException("RTSS 主程序发布者或签名未通过核验。");
        var info = FileVersionInfo.GetVersionInfo(exe);
        var version = new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart, info.FilePrivatePart);
        if (info.ProductName != "RTSS" || version.CompareTo(Minimum) < 0)
            throw new IOException("需要可识别且支持四种模式的 RTSS 7.3.5 或以上版本。");
        return new RtssInstallation(root, version.ToString());
    }

    internal static bool IsSupportedInstallDirectory(string directory, IEnumerable<string> programRoots)
    {
        if (!Path.IsPathFullyQualified(directory)) return false;
        string candidate;
        try { candidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)); }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        { return false; }

        foreach (var root in programRoots)
        {
            if (!Path.IsPathFullyQualified(root)) continue;
            string normalizedRoot;
            try { normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)); }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
            { continue; }

            // Require a strict descendant, not the root itself. The separator boundary prevents
            // similarly prefixed siblings such as "Program Files (x86)evil" from being accepted.
            var prefix = normalizedRoot.EndsWith(Path.DirectorySeparatorChar) || normalizedRoot.EndsWith(Path.AltDirectorySeparatorChar)
                ? normalizedRoot
                : normalizedRoot + Path.DirectorySeparatorChar;
            if (candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    internal static void RejectLink(string path, bool isDirectory)
    {
        var attributes = File.GetAttributes(path);
        if (attributes.HasFlag(FileAttributes.ReparsePoint) || attributes.HasFlag(FileAttributes.Directory) != isDirectory)
            throw new IOException("RTSS 路径包含链接或不是预期的文件类型。");
    }

    private static void CheckProtection(FileSystemSecurity security)
    {
        var descriptor = new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0);
        if (!Privileged(descriptor.Owner?.Value) || descriptor.DiscretionaryAcl is not { } acl)
            throw new IOException("RTSS 安装目录所有者或访问权限未通过核验。");
        const int write = (int)(FileSystemRights.Write | FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles
            | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership) | 0x50000000; // GENERIC_WRITE / GENERIC_ALL
        foreach (GenericAce rule in acl)
        {
            if (rule.AceFlags.HasFlag(AceFlags.InheritOnly)) continue;
            if (rule is not CommonAce { AceType: AceType.AccessAllowed or AceType.AccessDenied, IsCallback: false } ace
                || ace.AceType == AceType.AccessAllowed && (ace.AccessMask & write) != 0 && !Privileged(ace.SecurityIdentifier.Value))
                throw new IOException("RTSS 安装目录允许未受信任的权限，未写入或加载 SDK。");
        }
    }

    private static bool Privileged(string? sid) => sid is "S-1-5-18" or "S-1-5-32-544"
        or "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464"; // TrustedInstaller

    internal IRtssProfileReload OpenReload() => new NativeReload(Library);

    internal RtssServerIdentity? ReadServer()
    {
        using var current = Process.GetCurrentProcess();
        var processes = Process.GetProcessesByName("RTSS");
        try
        {
            RtssServerIdentity? server = null;
            foreach (var process in processes)
            {
                if (process.HasExited || process.SessionId != current.SessionId) continue;
                var image = GameTargetService.CanonicalPath(GameTargetService.ReadProcessPath(process.Id));
                if (!string.Equals(image, Executable, StringComparison.OrdinalIgnoreCase) || server is not null)
                    throw new IOException("当前 Windows 会话的 RTSS 进程身份不唯一，无法托管。");
                server = new(process.Id, process.StartTime.ToUniversalTime().Ticks);
            }
            return server;
        }
        finally
        {
            foreach (var process in processes) process.Dispose();
        }
    }

    internal void StartMinimized()
    {
        RejectLink(Executable, isDirectory: false);
        using var pin = new FileStream(Executable, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (!Trusted(Executable)) throw new IOException("RTSS 启动前的签名复核未通过。");
        using var started = Process.Start(new ProcessStartInfo(Executable)
        {
            WorkingDirectory = Directory,
            UseShellExecute = false,
            WindowStyle = ProcessWindowStyle.Minimized,
        }) ?? throw new IOException("RTSS 后台进程未能启动。");
    }

    internal static bool HasReadyServerMemory()
    {
        // RTSS SDK RTSSSharedMemory.h: read only the V2 signature and version.
        try
        {
            using var memory = MemoryMappedFile.OpenExisting("RTSSSharedMemoryV2", MemoryMappedFileRights.Read);
            using var header = memory.CreateViewAccessor(0, 8, MemoryMappedFileAccess.Read);
            return header.ReadUInt32(0) == 0x52545353 && header.ReadUInt32(4) >= 0x00020000;
        }
        catch (FileNotFoundException) { return false; }
    }

    // RTSS 7.3.5 SDK, RTSSProfileInterface.h: UpdateProfiles() is the public, void reload notification.
    // Do not use hook installation, injection, global flags, or profile save/reset exports.
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void UpdateProfiles();

    private sealed class NativeReload : IRtssProfileReload
    {
        private readonly FileStream _pin;
        private IntPtr _handle;
        private readonly UpdateProfiles _update;

        internal NativeReload(string dll)
        {
            if (RuntimeInformation.ProcessArchitecture != Architecture.X64) throw new IOException("RTSS 栏目需要 x64 后端。");
            RejectLink(dll, isDirectory: false);
            _pin = new FileStream(dll, FileMode.Open, FileAccess.Read, FileShare.Read);
            try
            {
                if (!Trusted(dll)) throw new IOException("RTSS SDK 库发布者或签名未通过核验。");
                _handle = LoadLibraryEx(dll, IntPtr.Zero, 0x800); // LOAD_LIBRARY_SEARCH_SYSTEM32 for dependencies
                if (_handle == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "无法加载已签名的 RTSS SDK 库。");
                if (!NativeLibrary.TryGetExport(_handle, "UpdateProfiles", out var export))
                    throw new IOException("此 RTSS 安装没有提供配置重载接口。");
                _update = Marshal.GetDelegateForFunctionPointer<UpdateProfiles>(export);
            }
            catch { Dispose(); throw; }
        }

        public void Request() => _update();

        public void Dispose()
        {
            try { if (_handle != IntPtr.Zero) NativeLibrary.Free(_handle); }
            finally { _handle = IntPtr.Zero; _pin.Dispose(); }
        }
    }

    private static bool Trusted(string path)
    {
        var file = new TrustFile { Size = (uint)Marshal.SizeOf<TrustFile>(), Path = path };
        var pointer = Marshal.AllocHGlobal(Marshal.SizeOf<TrustFile>());
        try
        {
            Marshal.StructureToPtr(file, pointer, false);
            var data = new TrustData { Size = (uint)Marshal.SizeOf<TrustData>(), Ui = 2, Choice = 1, File = pointer, Flags = 0x1000 };
            var action = new Guid("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");
            if (WinVerifyTrust(new IntPtr(-1), ref action, ref data) != 0) return false;
            using var signed = X509Certificate.CreateFromSignedFile(path);
            using var certificate = new X509Certificate2(signed);
            return certificate.GetNameInfo(X509NameType.SimpleName, false).Equals(Publisher, StringComparison.OrdinalIgnoreCase);
        }
        finally { Marshal.DestroyStructure<TrustFile>(pointer); Marshal.FreeHGlobal(pointer); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct TrustFile { public uint Size; [MarshalAs(UnmanagedType.LPWStr)] public string Path; public IntPtr Handle, Subject; }
    [StructLayout(LayoutKind.Sequential)]
    private struct TrustData
    {
        public uint Size; public IntPtr Policy, Sip; public uint Ui, Revocation, Choice; public IntPtr File;
        public uint State; public IntPtr StateData, Url; public uint Flags, Context; public IntPtr Signature;
    }
    [DllImport("wintrust.dll", ExactSpelling = true)] private static extern int WinVerifyTrust(IntPtr window, ref Guid action, ref TrustData data);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr LoadLibraryEx(string name, IntPtr file, uint flags);
}

internal interface IRtssProfileReload : IDisposable { void Request(); }
internal readonly record struct RtssServerIdentity(int Pid, long StartTimeUtcTicks);
