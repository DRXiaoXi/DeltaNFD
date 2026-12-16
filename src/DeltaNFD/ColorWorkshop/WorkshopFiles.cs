using System.Buffers;
using DeltaNFD.Services;

namespace DeltaNFD.ColorWorkshop;

internal static class WorkshopFiles
{
    // Content-Length alone is not a bound. Read at most limit+1, even for chunked responses,
    // growing source files, or a stream whose length metadata is absent or wrong.
    internal static async Task<byte[]> ReadBoundedAsync(Stream input, int limit, long? declared, CancellationToken cancel)
    {
        if (limit is < 1 or > WorkshopRules.IccCap || declared is < 0 || declared > limit) throw new InvalidDataException("文件或响应超过工坊读取上限。");
        int cap = declared.HasValue ? (int)declared : limit;
        using var output = new MemoryStream(declared.HasValue ? cap : Math.Min(cap, 8192));
        byte[] scratch = ArrayPool<byte>.Shared.Rent(Math.Min(Math.Max(1, cap), 32 * 1024));
        try
        {
            while (true)
            {
                cancel.ThrowIfCancellationRequested();
                int remaining = cap - (int)output.Length;
                int read = await input.ReadAsync(scratch.AsMemory(0, Math.Min(scratch.Length, remaining + 1)), cancel).ConfigureAwait(false);
                if (read == 0) break;
                if (read > remaining) throw new InvalidDataException("实际内容超过声明大小或工坊读取上限。");
                output.Write(scratch, 0, read);
            }
            if (declared != null && output.Length != declared) throw new InvalidDataException("文件或响应未完整接收。");
            return output.ToArray();
        }
        finally { ArrayPool<byte>.Shared.Return(scratch, clearArray: true); }
    }

    internal static async Task<WorkshopDraft> OpenPickedAsync(string path, CancellationToken cancel)
    {
        string full = LocalPath(path), kind = WorkshopRules.KindForFile(full);
        CheckLinks(full, lastMayBeMissing: false);
        using var file = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read, 32768, FileOptions.Asynchronous | FileOptions.SequentialScan);
        byte[] bytes = await ReadBoundedAsync(file, WorkshopRules.Cap(kind), file.Length, cancel).ConfigureAwait(false);
        return await Task.Run(() => new WorkshopDraft(kind, bytes), cancel).ConfigureAwait(false);
    }

    // Do not derive a path from a title or Content-Disposition. A chosen folder, strictly parsed id,
    // canonical extension and no-replace promotion mean an existing file is never truncated.
    internal static async Task<string> SaveNewAsync(string folder, WorkshopDownload download, CancellationToken cancel)
    {
        string dir = LocalPath(folder); CheckLinks(dir, lastMayBeMissing: false);
        var entry = download.Entry;
        string stem = "Color-" + WorkshopRules.Id(entry.Id), ext = WorkshopRules.Extension(entry.Kind);
        var temp = Path.Combine(dir, ".workshop-" + Guid.NewGuid().ToString("N") + ".tmp"); bool own = false;
        try
        {
            cancel.ThrowIfCancellationRequested();
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 32768, FileOptions.Asynchronous))
            {
                own = true;
                await output.WriteAsync(download.Copy(), cancel).ConfigureAwait(false);
                await output.FlushAsync(cancel).ConfigureAwait(false);
            }
            for (int n = 1; n <= 1000; n++)
            {
                cancel.ThrowIfCancellationRequested();
                var leaf = stem + (n == 1 ? "" : $" ({n})") + ext;
                var target = Path.Combine(dir, leaf);
                try { File.Move(temp, target, overwrite: false); own = false; return leaf; }
                catch (IOException) when (File.Exists(target) || Directory.Exists(target)) { }
            }
            throw new IOException("此目录同名文件过多。");
        }
        finally { if (own) File.Delete(temp); }
    }

    // Desktop pickers can also return UNC, device namespaces and paths through a mount point. These
    // actions are explicitly local; don't contact a share, read an alternate data stream or follow a link.
    internal static string LocalPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal) ||
            path.Any(char.IsControl) || OperatingSystem.IsWindows() && (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path.AsSpan(2).Contains(':')))
            throw new InvalidDataException("请选择本机普通文件或目录，不使用共享、设备路径或数据流。");
        var full = Path.GetFullPath(path);
        if (OperatingSystem.IsWindows() && new DriveInfo(Path.GetPathRoot(full)!).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram or DriveType.CDRom))
            throw new InvalidDataException("请选择本机磁盘上的文件或目录。");
        return full;
    }
    internal static void CheckLinks(string path, bool lastMayBeMissing)
    {
        // Check ancestor first, before attempting to inspect a leaf below a reparse point.
        var chain = new Stack<string>();
        for (string? p = path; p != null; p = Path.GetDirectoryName(p)) chain.Push(p);
        while (chain.TryPop(out var p))
        {
            try { if ((File.GetAttributes(p) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("本地路径含链接或重解析项。请另选本机普通文件夹。"); }
            catch (FileNotFoundException) when (lastMayBeMissing) { return; }
            catch (DirectoryNotFoundException) when (lastMayBeMissing) { return; }
        }
    }
}

// The only persisted workshop preference is its validated endpoint. No history, identities, file
// paths, titles, downloads or credentials are cached on disk by opening or browsing the panel.
internal sealed class WorkshopEndpointStore
{
    internal const string RelativePath = "ColorWorkshop/endpoint.txt";
    private readonly string _path;
    internal WorkshopEndpointStore(string root) => _path = WorkshopFiles.LocalPath(Path.Combine(root, RelativePath));
    internal static WorkshopEndpointStore Current() => new(AppDataPaths.Root);
    internal Uri Read()
    {
        WorkshopFiles.CheckLinks(_path, lastMayBeMissing: true);
        try
        {
            using var s = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (s.Length is < 1 or > 4096) throw new InvalidDataException("保存的工坊地址已损坏。");
            var buf = new byte[(int)s.Length]; s.ReadExactly(buf);
            if (s.ReadByte() != -1) throw new InvalidDataException("保存的工坊地址发生变化。");
            return WorkshopRules.Endpoint(WorkshopRules.Utf8.GetString(buf));
        }
        catch (FileNotFoundException) { return WorkshopRules.Endpoint(WorkshopRules.DefaultEndpoint); }
        catch (DirectoryNotFoundException) { return WorkshopRules.Endpoint(WorkshopRules.DefaultEndpoint); }
    }
    internal Uri Save(string input)
    {
        var value = WorkshopRules.Endpoint(input);
        var dir = Path.GetDirectoryName(_path)!;
        WorkshopFiles.CheckLinks(_path, lastMayBeMissing: true); Directory.CreateDirectory(dir); WorkshopFiles.CheckLinks(dir, false);
        var temp = Path.Combine(dir, ".endpoint-" + Guid.NewGuid().ToString("N") + ".tmp"); bool own = false;
        try
        {
            using (var s = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                own = true; s.Write(WorkshopRules.Utf8.GetBytes(value.AbsoluteUri)); s.Flush(true);
            }
            File.Move(temp, _path, overwrite: true); own = false; return value;
        }
        finally { if (own) File.Delete(temp); }
    }
}
