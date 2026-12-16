using System.Globalization;
using DeltaNFD.ColorStudio;

namespace DeltaNFD.Controls;

internal static class ColorProofFiles
{
    internal static async Task<byte[]> ReadIccAsync(string path, CancellationToken token)
    {
        if (Path.GetExtension(path).ToLowerInvariant() is not (".icc" or ".icm")) throw new InvalidDataException("请选择 ICC 或 ICM 配置文件。");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length is < 128 or > IccDocument.MaxProfileBytes) throw new InvalidDataException("ICC 文件长度不正确（上限 16 MiB）。");
        var bytes = new byte[(int)stream.Length];
        await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        return bytes;
    }

    // FolderPicker only selects a directory. A save picker which creates/truncates its result would
    // silently replace a previous profile before we even received the path. Stage + no-replace rename
    // means cancellation, a disk error or a racing process cannot clobber an original or a namesake.
    internal static async Task<string> ExportNewAsync(string folder, string name, byte[] bytes, CancellationToken token)
    {
        if (bytes.Length is < 128 or > IccDocument.MaxProfileBytes) throw new InvalidDataException("ICC 导出大小不正确。");
        token.ThrowIfCancellationRequested();
        var directory = Path.GetFullPath(folder);
        var stem = FileStem(name);
        var temp = Path.Combine(directory, $".color-studio-{Guid.NewGuid():N}.tmp");
        bool ownTemp = false;
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous))
            {
                ownTemp = true;
                await stream.WriteAsync(bytes, token).ConfigureAwait(false);
                await stream.FlushAsync(token).ConfigureAwait(false);
            }
            for (int i = 1; i <= 1000; i++)
            {
                token.ThrowIfCancellationRequested();
                var path = Path.Combine(directory, i == 1 ? $"{stem}.icc" : $"{stem} ({i}).icc");
                try { File.Move(temp, path, overwrite: false); ownTemp = false; return path; }
                catch (IOException) when (File.Exists(path) || Directory.Exists(path)) { }
            }
            throw new IOException("相同名称的文件过多，请修改 ICC 名称后再导出。");
        }
        finally { if (ownTemp) File.Delete(temp); }
    }

    private static string FileStem(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string(name.Trim().Select(c => invalid.Contains(c) || char.IsControl(c) ? '-' : c).ToArray()).Trim(' ', '.');
        // A prefix also removes Windows device names (CON, AUX, COM¹, …) from consideration.
        if (clean.Length > 72)
        {
            var indexes = StringInfo.ParseCombiningCharacters(clean);
            clean = clean[..indexes.Last(i => i <= 72)].TrimEnd(' ', '.');
        }
        return clean.Length == 0 ? "ICC-草稿" : "ICC-" + clean;
    }
}
