using System.ComponentModel;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using DeltaNFD.Services;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace DeltaNFD.Execution.Procman;

internal sealed record RtssInstallation(string Directory, string Version)
{
    private static readonly Version Minimum = new(7, 3, 5);
    private const string Publisher = "MICRO-STAR INTERNATIONAL CO., LTD.";
    internal string Profiles => Path.Combine(Directory, "Profiles");
    internal string Profile => Path.Combine(Profiles, RtssManualLocation.GameFile);
    internal RtssManualLocation.Identity? Identity { get; private init; }
    internal bool FromManualSelection { get; private init; }
    private string Executable => Path.Combine(Directory, MainExecutable);

    private const string MainExecutable = "RTSS.exe";
    private const string DefaultDirectory = "RivaTuner Statistics Server";

    internal static (bool Installed, bool RestartRequired) ReadInstallState()
    {
        if (Environment.GetEnvironmentVariable("DELTANFD_BACKEND_ISOLATED_ROOT") is not null) return default;
        var selected = ReadDirectoryOverride();
        if (selected.Length != 0)
        {
            // A stale/invalid selection is not evidence that RTSS is absent. Never fall back to an installer.
            _ = VerifySelected(selected, manual: true);
            return (true, false);
        }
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

    internal static RtssInstallation? Discover() => VerifyInstalledProgram();

    internal static string ReadDirectoryOverride() => RtssLocationPreference.ReadSettings().RtssDirectoryOverride
        ?? throw new IOException("RTSS 保存的位置格式异常，请重新选择或明确切回自动查找。");

    internal static RtssInstallation? VerifyInstalledProgram()
    {
        if (Environment.GetEnvironmentVariable("DELTANFD_BACKEND_ISOLATED_ROOT") is not null) return null;
        var selected = ReadDirectoryOverride();
        if (selected.Length != 0) return VerifySelected(selected, manual: true);
        var (directories, _) = ReadInstallDirectories();
        var root = ChooseAutomatic(directories.Where(HasMainExecutable).ToArray());
        return root is null ? null : VerifySelected(root, manual: false);
    }

    internal static string? ChooseAutomatic(string[] found) => found.Length switch
    {
        0 => null, 1 => found[0], _ => throw new IOException("找到多套 RTSS 安装，请手动选择要使用的安装目录或 RTSS.exe。"),
    };

    internal static bool IsSupportedProduct(string? productName, Version version) => productName == "RTSS" && version >= Minimum;

    internal static RtssLocationProbe ProbeManual(string path, bool isExecutable)
    {
        try
        {
            var directory = RtssManualLocation.NormalizeSelection(path, isExecutable);
            if (Environment.GetEnvironmentVariable("DELTANFD_BACKEND_ISOLATED_ROOT") is not null)
                throw new IOException("隔离后端中不读取真实 RTSS 安装。");
            using var lease = new RtssManualLocation.Lease(directory);
            string message;
            try { message = lease.Preview(); }
            catch (IOException ex) { message = "主程序位置已核验。" + ex.Message; }
            return new() { ProtocolVersion = RtssLocationProbe.CurrentVersion, Verified = true, Directory = lease.Target.Directory, Message = message };
        }
        catch (Exception ex) { return new() { ProtocolVersion = RtssLocationProbe.CurrentVersion, Message = "所选 RTSS 位置未通过核验：" + ex.Message }; }
    }

    private static RtssInstallation VerifySelected(string directory, bool manual)
    {
        try
        {
            using var lease = new RtssManualLocation.Lease(directory);
            if (!manual) lease.RequireProtected();
            return new(lease.Target.Directory, lease.Target.Version) { Identity = lease.Target, FromManualSelection = manual };
        }
        catch (Exception ex) when (manual) { throw new IOException("已指定的 RTSS 位置未通过核验；请重新选择或切回自动查找。" + ex.Message, ex); }
    }

    // Only internal dependency-injected fixtures lack an identity. Actual discovery never returns one without it.
    internal RtssManualLocation.Lease? Reopen()
    {
        if (Identity is null) return null;
        var lease = new RtssManualLocation.Lease(Directory);
        if (lease.Target == Identity) return lease;
        lease.Dispose();
        throw new IOException("RTSS 安装位置、文件或权限已变化，请刷新后重新确认。");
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

    internal IRtssProfileReload OpenReload() => new NativeReload(this);

    private static SafeFileHandle VerifiedSdk(RtssManualLocation.Lease lease)
    {
        var sdk = lease.OpenLibrary();
        try
        {
            if (!Trusted(Path.Combine(lease.Target.NativeDirectory, "RTSSHooks64.dll"), sdk) || !RtssManualLocation.HasReloadExport(sdk))
                throw new IOException("RTSS SDK 库发布者、签名或原版 x64 重载接口未通过核验。");
            return sdk;
        }
        catch { sdk.Dispose(); throw; }
    }

    internal void CheckManagedRuntime()
    {
        using var lease = Reopen() ?? throw new IOException("缺少已经核验的 RTSS 安装身份。");
        using var sdk = VerifiedSdk(lease);
        lease.CheckRuntimeTree(); // metadata only, no library load
    }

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
                // Do not open an arbitrary path supplied by an unrelated same-name process to canonicalize it.
                using var handle = OpenProcess(0x101000, false, process.Id); // synchronize + query-limited, no process modifications
                var buffer = new System.Text.StringBuilder(8192);
                var length = buffer.Capacity;
                if (handle.IsInvalid || !QueryFullProcessImageNameW(handle, 0, buffer, ref length) || !GetProcessTimes(handle, out var creation, out _, out _, out _))
                    throw new IOException("当前会话的 RTSS 进程身份未能确认，请关闭其他 RTSS 后重试。");
                var image = buffer.ToString();
                if ((!string.Equals(image, Executable, StringComparison.OrdinalIgnoreCase) &&
                     (Identity is null || !string.Equals(image, Path.Combine(Identity.NativeDirectory, MainExecutable), StringComparison.OrdinalIgnoreCase))) || server is not null)
                    throw new IOException("当前会话有另一位置或多个 RTSS 进程；请仅保留所选安装后再保存或托管。");
                if (WaitForSingleObject(handle, 0) != 258) throw new IOException("RTSS 进程状态已变化，请刷新重试。");
                server = new(process.Id, DateTime.FromFileTimeUtc(creation).Ticks);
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
        using var lease = Reopen() ?? throw new IOException("缺少已经核验的 RTSS 主程序身份。");
        using var sdk = VerifiedSdk(lease);
        lease.CheckRuntimeTree();
        if (ReadServer() is not null) throw new IOException("RTSS 进程状态已变化，已跳过重复启动，请刷新。");
        var start = new ProcessStartInfo(lease.ImagePath)
        {
            WorkingDirectory = lease.Target.NativeDirectory,
            UseShellExecute = false,
            WindowStyle = ProcessWindowStyle.Minimized,
        };
        // The child must not search an inherited, user-editable PATH for missing libraries or helpers.
        start.Environment["PATH"] = Environment.SystemDirectory + ";" + Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        using var started = Process.Start(start) ?? throw new IOException("RTSS 后台进程未能启动。");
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
        private readonly RtssManualLocation.Lease _lease;
        private readonly SafeFileHandle? _pin;
        private IntPtr _handle;
        private readonly UpdateProfiles? _update;
        private readonly RtssInstallation _installation;
        private readonly RtssServerIdentity? _server;
        public bool Requested { get; private set; }
        public bool CanReload => _update is not null;
        public string DeferredReason { get; private set; } = "所选 RTSS 未运行，将在下次启动后读取。";

        internal NativeReload(RtssInstallation installation)
        {
            if (RuntimeInformation.ProcessArchitecture != Architecture.X64) throw new IOException("RTSS 栏目需要 x64 后端。");
            _installation = installation;
            _lease = installation.Reopen() ?? throw new IOException("缺少已经核验的 RTSS 安装身份。");
            try
            {
                _server = installation.ReadServer(); // a different installation in this session is a pre-write failure
                _pin = VerifiedSdk(_lease); // still required, including for the file-only route
                if (_server is null) return; // no server, no code load and no broadcast
                try { _lease.CheckRuntimeTree(); }
                catch (RtssManualLocation.WritableComponentException ex)
                {
                    // Only an ancillary writable component can downgrade explicit manual edits. Unknown ACL,
                    // links, wrong SDK/exports and an untrusted dedicated cfg keep their pre-write failures.
                    DeferredReason = ex.Message + " 请自行重新打开所选 RTSS，让它读取专用配置。";
                    EnsureTarget();
                    return;
                }
                EnsureTarget();
                var dll = Path.Combine(_lease.Target.NativeDirectory, "RTSSHooks64.dll");
                _handle = LoadLibraryEx(dll, IntPtr.Zero, 0x800); // LOAD_LIBRARY_SEARCH_SYSTEM32 for dependencies
                if (_handle == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "无法加载已签名的 RTSS SDK 库。");
                if (!NativeLibrary.TryGetExport(_handle, "UpdateProfiles", out var export))
                    throw new IOException("此 RTSS 安装没有提供配置重载接口。");
                _update = Marshal.GetDelegateForFunctionPointer<UpdateProfiles>(export);
            }
            catch { Dispose(); throw; }
        }

        public void EnsureTarget()
        {
            if (_installation.ReadServer() != _server) throw new IOException("当前 Windows 会话的 RTSS 已退出或切换，未继续操作。");
        }

        public void Request()
        {
            EnsureTarget();
            if (_update is null) return;
            _update();
            EnsureTarget();
            Requested = true;
        }

        public void Dispose()
        {
            try { if (_handle != IntPtr.Zero) NativeLibrary.Free(_handle); }
            finally { _handle = IntPtr.Zero; _pin?.Dispose(); _lease.Dispose(); }
        }
    }

    internal static bool Trusted(string path, SafeFileHandle pin)
    {
        // Bind publisher extraction to the verified signature of this open handle, not a second lookup by name.
        var file = new TrustFile { Size = (uint)Marshal.SizeOf<TrustFile>(), Path = path, Handle = pin.DangerousGetHandle() };
        var pointer = Marshal.AllocHGlobal(Marshal.SizeOf<TrustFile>());
        var data = new TrustData { Size = (uint)Marshal.SizeOf<TrustData>(), Ui = 2, Choice = 1, File = pointer, Flags = 0x1000, State = 1 };
        var action = new Guid("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");
        try
        {
            Marshal.StructureToPtr(file, pointer, false);
            if (WinVerifyTrust(new IntPtr(-1), ref action, ref data) != 0 || data.StateData == 0) return false;
            var provider = WTHelperProvDataFromStateData(data.StateData);
            var signer = provider == 0 ? 0 : WTHelperGetProvSignerFromChain(provider, 0, false, 0);
            var leaf = signer == 0 ? 0 : WTHelperGetProvCertFromChain(signer, 0);
            if (leaf == 0) return false;
            var context = Marshal.PtrToStructure<ProviderCertHeader>(leaf).Certificate;
            if (context == 0) return false;
            using var certificate = new X509Certificate2(context);
            return certificate.GetNameInfo(X509NameType.SimpleName, false).Equals(Publisher, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (data.StateData != 0) { data.State = 2; _ = WinVerifyTrust(new IntPtr(-1), ref action, ref data); }
            Marshal.DestroyStructure<TrustFile>(pointer); Marshal.FreeHGlobal(pointer);
            GC.KeepAlive(pin);
        }
    }

    [StructLayout(LayoutKind.Sequential)] private struct ProviderCertHeader { public uint Size; public IntPtr Certificate; }
    [DllImport("wintrust.dll", ExactSpelling = true)] private static extern nint WTHelperProvDataFromStateData(nint state);
    [DllImport("wintrust.dll", ExactSpelling = true)] private static extern nint WTHelperGetProvSignerFromChain(nint provider, uint signer, bool counterSigner, uint counterSignerIndex);
    [DllImport("wintrust.dll", ExactSpelling = true)] private static extern nint WTHelperGetProvCertFromChain(nint signer, uint index);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct TrustFile { public uint Size; [MarshalAs(UnmanagedType.LPWStr)] public string Path; public IntPtr Handle, Subject; }
    [StructLayout(LayoutKind.Sequential)]
    private struct TrustData
    {
        public uint Size; public IntPtr Policy, Sip; public uint Ui, Revocation, Choice; public IntPtr File;
        public uint State; public IntPtr StateData, Url; public uint Flags, Context; public IntPtr Signature;
    }
    [DllImport("kernel32.dll", SetLastError = true)] private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageNameW(SafeProcessHandle handle, uint flags, System.Text.StringBuilder path, ref int length);
    [DllImport("kernel32.dll")] private static extern bool GetProcessTimes(SafeProcessHandle handle, out long created, out long exited, out long kernel, out long user);
    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint timeout);
    [DllImport("wintrust.dll", ExactSpelling = true)] private static extern int WinVerifyTrust(IntPtr window, ref Guid action, ref TrustData data);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr LoadLibraryEx(string name, IntPtr file, uint flags);
}

internal interface IRtssProfileReload : IDisposable
{
    void EnsureTarget() { }
    void Request();
    bool Requested => true;
    bool CanReload => true;
    string DeferredReason => "所选 RTSS 未运行，将在下次启动后读取。";
}
internal readonly record struct RtssServerIdentity(int Pid, long StartTimeUtcTicks);
