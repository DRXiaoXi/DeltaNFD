using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DeltaForceFsrSwap;

internal enum GameProcessState
{
    Stopped,
    Running,
    UnidentifiedGame,
    Unknown,
}

internal static class GameInstallation
{
    internal const string DllName = "amd_fidelityfx_dx12.dll";
    private const string ExeName = "DeltaForceClient-Win64-Shipping.exe";
    private const StringComparison PathComparison = StringComparison.OrdinalIgnoreCase;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint FileReadAttributes = 0x80;
    private const uint FileShareAll = 7;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;

    internal static string Resolve(string selectedDirectory)
    {
        var root = NormalizeLocalPath(selectedDirectory.Trim().Trim('"'));
        RequireDirectoryTree(root);
        var candidates = new[]
        {
            root,
            Path.Combine(root, "Binaries", "Win64"),
            Path.Combine(root, "DeltaForce", "Binaries", "Win64"),
        };

        string? resolved = null;
        foreach (var candidate in candidates)
        {
            if (!HasGameDirectoryLayout(candidate) || !Directory.Exists(candidate))
                continue;

            var exe = Path.Combine(candidate, ExeName);
            var dll = Path.Combine(candidate, DllName);
            if (!File.Exists(exe) || !File.Exists(dll))
                continue;

            RequireDirectoryTree(candidate);
            RequireRegularFile(exe);
            RequireRegularFile(dll);
            var canonical = GetCanonicalDirectory(candidate);
            ValidateTargetDirectory(canonical);

            if (resolved is not null && !string.Equals(resolved, canonical, PathComparison))
                throw new IOException("找到多套游戏文件，请选择要操作的 Binaries\\Win64 目录。");

            resolved = canonical;
        }

        return resolved ?? throw new IOException(
            $"未找到同一目录下的 {ExeName} 和 {DllName}。请选择完整的游戏安装目录。");
    }

    internal static void ValidateTargetDirectory(string canonicalDirectory)
    {
        var directory = NormalizeLocalPath(canonicalDirectory);
        if (!HasGameDirectoryLayout(directory))
            throw new IOException("游戏文件必须位于 Binaries\\Win64 目录。");

        RequireDirectoryTree(directory);
        if (!string.Equals(directory, GetCanonicalDirectory(directory), PathComparison))
            throw new IOException("游戏目录的实际路径已经改变。");
    }

    internal static GameProcessState GetProcessState(string canonicalDirectory)
    {
        Process[] processes;
        try
        {
            processes = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(ExeName));
        }
        catch (Win32Exception)
        {
            return GameProcessState.Unknown;
        }
        catch (InvalidOperationException)
        {
            return GameProcessState.Unknown;
        }

        var expectedImage = Path.Combine(canonicalDirectory, ExeName);
        var state = GameProcessState.Stopped;
        try
        {
            foreach (var process in processes)
            {
                var match = InspectProcess(process, canonicalDirectory, expectedImage);
                if (match == GameProcessState.Running)
                    return GameProcessState.Running;
                if (match == GameProcessState.UnidentifiedGame)
                    state = GameProcessState.UnidentifiedGame;
            }

            return state;
        }
        finally
        {
            foreach (var process in processes)
                process.Dispose();
        }
    }

    private static GameProcessState InspectProcess(Process process, string expectedDirectory, string expectedImage)
    {
        try
        {
            using var handle = OpenProcess(ProcessQueryLimitedInformation, false, process.Id);
            var path = new StringBuilder(32768);
            var length = path.Capacity;
            if (handle.IsInvalid || !QueryFullProcessImageNameW(handle, 0, path, ref length))
                return StateOfUnreadableProcess(process);

            var image = StripDosPrefix(path.ToString());
            if (string.Equals(image, expectedImage, PathComparison))
                return GameProcessState.Running;
            if (!string.Equals(Path.GetFileName(image), ExeName, PathComparison))
                return GameProcessState.Stopped;

            // A launcher may use a DOS alias for the selected directory.
            var imageDirectory = Path.GetDirectoryName(image);
            if (imageDirectory is null)
                return StateOfUnreadableProcess(process);
            return string.Equals(GetCanonicalDirectory(imageDirectory), expectedDirectory, PathComparison)
                ? GameProcessState.Running
                : GameProcessState.Stopped;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return StateOfUnreadableProcess(process);
        }
    }

    private static GameProcessState StateOfUnreadableProcess(Process process)
    {
        try
        {
            return process.HasExited ? GameProcessState.Stopped : GameProcessState.UnidentifiedGame;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or UnauthorizedAccessException)
        {
            return GameProcessState.UnidentifiedGame;
        }
    }

    private static bool HasGameDirectoryLayout(string directory) =>
        string.Equals(Path.GetFileName(directory), "Win64", PathComparison)
        && string.Equals(Path.GetFileName(Path.GetDirectoryName(directory)), "Binaries", PathComparison);

    private static string NormalizeLocalPath(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal))
            throw new IOException("请选择本机磁盘上的游戏目录。");

        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var root = Path.GetPathRoot(fullPath);
        if (root is null || root.Length != 3 || root[1] != ':' || fullPath.AsSpan(2).Contains(':')
            || new DriveInfo(root).DriveType == DriveType.Network)
            throw new IOException("请选择本机磁盘上的游戏目录。");

        return fullPath;
    }

    private static void RequireDirectoryTree(string directory)
    {
        for (DirectoryInfo? current = new(directory); current is not null; current = current.Parent)
        {
            var attributes = File.GetAttributes(current.FullName);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"游戏目录含有链接或挂载点：{current.FullName}");
            if ((attributes & FileAttributes.Directory) == 0)
                throw new IOException($"目录不存在：{current.FullName}");
        }
    }

    private static void RequireRegularFile(string path)
    {
        if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            throw new IOException($"请选择普通文件，当前路径指向链接或目录：{path}");
    }

    private static string GetCanonicalDirectory(string directory)
    {
        using var handle = CreateFileW(directory, FileReadAttributes, FileShareAll, IntPtr.Zero,
            OpenExisting, FileFlagBackupSemantics, IntPtr.Zero);
        if (handle.IsInvalid)
            throw new IOException($"无法读取游戏目录的实际路径：{directory}", new Win32Exception());

        var path = new StringBuilder(32768);
        var length = GetFinalPathNameByHandleW(handle, path, (uint)path.Capacity, 0);
        if (length == 0 || length >= path.Capacity)
            throw new IOException($"无法确定游戏目录的实际路径：{directory}", new Win32Exception());

        return NormalizeLocalPath(StripDosPrefix(path.ToString()));
    }

    private static string StripDosPrefix(string path) =>
        path.StartsWith(@"\\?\UNC\", PathComparison) ? @"\\" + path[8..]
        : path.StartsWith(@"\\?\", PathComparison) ? path[4..] : path;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, StringBuilder path, ref int size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security,
        uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, uint capacity, uint flags);
}
