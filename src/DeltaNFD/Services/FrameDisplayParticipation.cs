using System.Security.Cryptography;
using System.Text;
using DeltaNFD.Services.Backends;

namespace DeltaNFD.Services;

internal enum FrameDisplayLink { Resolution, Reticle, Calibration }

// These are next-session choices, never copies of the editor's presets or proof of a live lease.
// Separate records let a damaged switch or a concurrent write to another switch stay isolated.
internal static class FrameDisplayParticipation
{
    internal const string ResolutionFile = "FrameDisplay/resolution.pref";
    internal const string ReticleFile = "FrameDisplay/reticle.pref";
    internal const string CalibrationFile = "FrameDisplay/calibration.pref";
    internal static event Action? Saved;

    private static string FileFor(FrameDisplayLink item) => Path.Combine(AppDataPaths.Root, item switch
    {
        FrameDisplayLink.Resolution => ResolutionFile, FrameDisplayLink.Reticle => ReticleFile,
        FrameDisplayLink.Calibration => CalibrationFile, _ => throw new ArgumentOutOfRangeException(nameof(item))
    });
    private static byte[] Encode(FrameDisplayLink item, bool enabled) => Encoding.ASCII.GetBytes($"v1:{item}:{(enabled ? "on" : "off")}\n");

    private static bool OrdinaryDirectory(string path)
    {
        var dirs = new Stack<DirectoryInfo>();
        for (var dir = new DirectoryInfo(path); dir is not null; dir = dir.Parent) dirs.Push(dir);
        foreach (var dir in dirs)
        {
            FileAttributes attributes;
            try { attributes = File.GetAttributes(dir.FullName); }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
            if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != FileAttributes.Directory)
                throw new IOException("联动开关目录不是普通目录。");
        }
        return true;
    }

    // Only genuine absence means the legacy default (on *if registered*). Access errors, links,
    // swapped files, empty/truncated/unsupported data never constitute permission to start.
    private static bool ReadStrict(FrameDisplayLink item, bool requirePresent = false)
    {
        bool Missing() => requirePresent ? throw new IOException("联动开关保存后未找到记录。") : true;
        var path = FileFor(item);
        if (!OrdinaryDirectory(Path.GetDirectoryName(path)!)) return Missing();
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return Missing(); }
        if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            throw new IOException("联动开关记录不是普通文件。");
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (file.Length is < 1 or > 64) throw new InvalidDataException("联动开关记录大小异常。");
        Span<byte> bytes = stackalloc byte[(int)file.Length]; file.ReadExactly(bytes);
        if (bytes.SequenceEqual(Encode(item, false))) return false;
        if (bytes.SequenceEqual(Encode(item, true))) return true;
        throw new InvalidDataException("联动开关记录损坏或版本不受支持。");
    }
    internal static bool? Read(FrameDisplayLink item)
    {
        try { return ReadStrict(item); }
        catch (Exception ex) when (FrameDisplayFollowSummary.IsPreferenceError(ex)) { return null; }
    }

    // Called after mode admission. Compare the reviewed item only; independent item changes need not
    // invalidate a click. Serialize participating writers across instances and publish complete bytes.
    internal static void Set(FrameDisplayLink item, bool enabled, FrameDisplayFollowSummary reviewed, CancellationToken cancel = default, Action? recheckAdmission = null)
    {
        string path = Path.GetFullPath(FileFor(item));
        string id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())));
        using var writer = new Mutex(false, @"Local\DeltaNFD.FrameDisplay." + id);
        bool acquired;
        try { acquired = writer.WaitOne(TimeSpan.FromSeconds(2)); }
        catch (AbandonedMutexException) { acquired = true; }
        if (!acquired) throw new IOException("其他联动设置正在保存，请重试。");
        try
        {
            cancel.ThrowIfCancellationRequested();
            recheckAdmission?.Invoke();
            var current = FrameDisplayFollowSummary.Read();
            if (!current.Registered(item) || !current.Participates(item).HasValue || !current.SameItem(item, reviewed))
                throw new InvalidOperationException("同步项目或开关已变化，请核对后重试。");
            if (current.IsEnabled(item) == enabled) return;
            var directory = Path.GetDirectoryName(path)!;
            if (!OrdinaryDirectory(directory)) Directory.CreateDirectory(directory);
            if (!OrdinaryDirectory(directory)) throw new IOException("联动开关目录未就绪。");
            cancel.ThrowIfCancellationRequested();
            recheckAdmission?.Invoke();
            BackendEvidenceFiles.WriteBytes(path, Encode(item, enabled), overwrite: true);
            if (ReadStrict(item, requirePresent: true) != enabled) throw new IOException("联动开关保存后未通过回读。");
        }
        finally { writer.ReleaseMutex(); }
        foreach (Action observer in Saved?.GetInvocationList() ?? [])
            try { observer(); } catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
    }
}
