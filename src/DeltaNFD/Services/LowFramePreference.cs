using System.Security.Cryptography;
using System.Text;
using DeltaNFD.Services.Backends;

namespace DeltaNFD.Services;

/// <summary>Only the user's preferred UI for the next manual start; never a frame session or a start permit.</summary>
internal static class LowFramePreference
{
    internal const string FileName = "FrameLowOccupancy.pref";
    internal readonly record struct Snapshot(bool Enabled, Guid Revision);
    internal static bool Enabled => Read().Enabled;
    private static string FilePath => Path.Combine(AppDataPaths.Root, FileName);

    // Only genuine absence means the default (off). A future version, truncated record or
    // unreadable path must not silently turn a previously requested lightweight start into a normal one.
    internal static Snapshot Read() => WithRecordLock(ReadCore);

    private static Snapshot ReadCore(string path)
    {
        for (var dir = new DirectoryInfo(Path.GetDirectoryName(path)!); dir is not null; dir = dir.Parent)
        {
            try
            {
                if ((File.GetAttributes(dir.FullName) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != FileAttributes.Directory)
                    throw new IOException("低占用模式的偏好目录不是普通目录。");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return default; }
        catch (DirectoryNotFoundException) { return default; }
        if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            throw new IOException("低占用模式的偏好记录不是普通文件。");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        // v1:0:<32 hex digits>\n. The revision also invalidates consent across an off/on round trip.
        Span<byte> bytes = stackalloc byte[38];
        if (stream.Length == bytes.Length)
        {
            stream.ReadExactly(bytes);
            var text = Encoding.ASCII.GetString(bytes);
            if (text.StartsWith("v1:", StringComparison.Ordinal) && text[3] is '0' or '1' && text[4] == ':' && text[^1] == '\n'
                && Guid.TryParseExact(text.AsSpan(5, 32), "N", out var id) && id != Guid.Empty)
                return new(text[3] == '1', id);
        }
        throw new InvalidDataException("低占用模式的偏好记录损坏或版本不受支持，已保留原文件。请备份并核对 " + FileName + " 后重试。");
    }

    internal static Snapshot SetEnabled(bool enabled, Snapshot? expected = null, CancellationToken cancel = default) => WithRecordLock(path =>
    {
        cancel.ThrowIfCancellationRequested();
        var current = ReadCore(path);
        if (expected is { } reviewed && reviewed != current) throw new IOException("低占用模式选项已变化，请重新核对。");
        if (current.Enabled == enabled) return current;
        var next = new Snapshot(enabled, Guid.NewGuid());
        var bytes = Encoding.ASCII.GetBytes($"v1:{(enabled ? '1' : '0')}:{next.Revision:N}\n");
        cancel.ThrowIfCancellationRequested();
        BackendEvidenceFiles.WriteBytes(path, bytes, overwrite: true);
        if (ReadCore(path) != next) throw new IOException("低占用模式选项保存后未通过回读，请重新核对。");
        return next;
    });

    // Win32 replacement of an open file can fail even for a read handle sharing DELETE. Coordinate
    // both readers and writers, including a preparing child, without holding any lock across await.
    private static T WithRecordLock<T>(Func<string, T> action)
    {
        var path = Path.GetFullPath(FilePath);
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())));
        using var gate = new Mutex(false, @"Local\DeltaNFD.LowFramePreference." + id);
        bool acquired;
        try { acquired = gate.WaitOne(TimeSpan.FromSeconds(2)); }
        catch (AbandonedMutexException) { acquired = true; }
        if (!acquired) throw new IOException("低占用模式选项正在读写，请稍后重试。");
        try { return action(path); }
        finally { gate.ReleaseMutex(); }
    }
}

public sealed partial class FrameService
{
    // Keep even a concurrent non-UI frame start out of the preference transaction. This operation
    // does not initialize a backend, apply a frame feature or change any other application setting.
    internal LowFramePreference.Snapshot SetLowFramePreference(bool enabled, LowFramePreference.Snapshot reviewed, CancellationToken cancel)
    {
        using var operation = BackendOperationGate.EnterStart();
        if (!_modeTransition.Wait(0)) throw new InvalidOperationException("帧格正在切换，请稍后再修改低占用模式。");
        try
        {
            if (FrameModeEnabled) throw new InvalidOperationException("帧格已开启，请先关闭帧格再修改低占用模式。");
            if (OfflineModeGuard.BlocksNormalAutomation) throw new InvalidOperationException("脱机或恢复流程正在运行，请稍后再修改低占用模式。");
            return LowFramePreference.SetEnabled(enabled, reviewed, cancel);
        }
        finally { _modeTransition.Release(); }
    }
}
