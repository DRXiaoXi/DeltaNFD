using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeltaNFD.NvidiaColor;

internal sealed record NvRecord(int Version, long Revision, string Transaction, string OutputId, string Stamp, string Label,
    DvcRange? Range, int? DefaultHue, NvValues Original, NvValues Wanted, NvControl Pending, string Phase)
{
    [JsonIgnore] public bool Live => Pending != NvControl.None;
    internal bool MatchesContext(NvSample s) => s.Route.Output.Id == OutputId && s.RestoreIdentity == Stamp && s.Range == Range && s.DefaultHue == DefaultHue && s.Controls == Original.Flags;
}
internal sealed record NvSaved(NvRecord Record, string Tag);

/// <summary>Each physical output has a separate, bounded, atomically replaced record, scoped to the user's app data. No system registry writes.</summary>
internal sealed class NvColorJournal
{
    private static readonly byte[] Magic = "DeltaNFD-NV-DESKTOP/1\n"u8.ToArray();
    private static readonly JsonSerializerOptions Options = new() { MaxDepth = 6, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    private readonly string _dir;
    internal NvColorJournal(string dir)
    {
        if (!Path.IsPathFullyQualified(dir) || dir.StartsWith(@"\\", StringComparison.Ordinal)) throw new ArgumentException("恢复目录应为本机应用数据绝对路径。");
        _dir = Path.GetFullPath(dir);
    }
    internal T Locked<T>(Func<T> fn)
    {
        using var mutex = new Mutex(false, (OperatingSystem.IsWindows() ? @"Local\" : "") + "DeltaNFD.NvidiaDesktopColor.v1");
        bool locked; try { locked = mutex.WaitOne(0); } catch (AbandonedMutexException) { locked = true; }
        if (!locked) throw new IOException("另一显示操作正在处理，请稍后再试。");
        try { return fn(); } finally { mutex.ReleaseMutex(); }
    }
    private string PathFor(string id) => NvIdentity.ValidId(id) ? Path.Combine(_dir, id + ".nvlease") : throw new InvalidDataException("输出身份无效。");
    private bool Parents(bool create)
    {
        var dirs = new Stack<DirectoryInfo>(); for (DirectoryInfo? d = new(_dir); d != null; d = d.Parent) dirs.Push(d);
        bool root = true;
        while (dirs.TryPop(out var d))
        {
            FileAttributes a;
            try { a = File.GetAttributes(d.FullName); }
            catch (Exception e) when (!root && e is FileNotFoundException or DirectoryNotFoundException)
            {
                if (!create) return false;
                Directory.CreateDirectory(d.FullName); a = File.GetAttributes(d.FullName);
            }
            if ((a & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != FileAttributes.Directory) throw new IOException("恢复目录不是普通本地目录。");
            root = false;
        }
        return true;
    }
    private static NvSaved Decode(Stream s, string id)
    {
        if (s.Length is < 64 or > 8192) throw new InvalidDataException("恢复记录长度异常。");
        var b = new byte[(int)s.Length]; s.ReadExactly(b);
        if (b.Length <= Magic.Length + 32 || !b.AsSpan(0, Magic.Length).SequenceEqual(Magic)) throw new InvalidDataException("恢复记录的文件头无效。");
        var payload = b.AsMemory(Magic.Length + 32); var hash = SHA256.HashData(payload.Span);
        if (!CryptographicOperations.FixedTimeEquals(hash, b.AsSpan(Magic.Length, 32))) throw new InvalidDataException("恢复记录的校验和不符，保留原件。");
        using var doc = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 6 });
        static void Fields(JsonElement e, params string[] expected)
        {
            if (e.ValueKind != JsonValueKind.Object) throw new InvalidDataException("恢复记录字段有误。");
            var names = new HashSet<string>(expected, StringComparer.Ordinal);
            foreach (var p in e.EnumerateObject()) if (!names.Remove(p.Name)) throw new InvalidDataException("恢复记录有重复或未知字段。");
            if (names.Count != 0) throw new InvalidDataException("恢复记录字段不完整。");
        }
        var root = doc.RootElement;
        Fields(root, "Version", "Revision", "Transaction", "OutputId", "Stamp", "Label", "Range", "DefaultHue", "Original", "Wanted", "Pending", "Phase");
        Fields(root.GetProperty("Original"), "Vibrance", "Hue"); Fields(root.GetProperty("Wanted"), "Vibrance", "Hue");
        if (root.GetProperty("Range").ValueKind != JsonValueKind.Null) Fields(root.GetProperty("Range"), "Min", "Neutral", "Max");
        var v = root.Deserialize<NvRecord>(Options) ?? throw new InvalidDataException("恢复记录为空。"); Validate(v, id);
        return new(v, Convert.ToHexString(hash));
    }
    private static void Validate(NvRecord r, string id)
    {
        if (r.Version != 1 || r.Revision <= 0 || !Guid.TryParseExact(r.Transaction, "N", out var txn) || txn == Guid.Empty ||
            r.OutputId != id || !NvIdentity.ValidId(id) || !NvIdentity.ValidId(r.Stamp) || r.Label is null or { Length: 0 or > 160 } || r.Label.Any(char.IsControl) || r.Original == null || r.Wanted == null ||
            r.Original.Flags == NvControl.None || r.Wanted.Flags != r.Original.Flags || (r.Pending & ~r.Original.Flags) != 0 ||
            r.Phase is not ("applying" or "active" or "restoring" or "closed") || (r.Phase == "closed") != !r.Live)
            throw new InvalidDataException("本屏恢复记录字段无效。");
        if (r.Original.Vibrance.HasValue != (r.Range != null) || (r.Range != null && (!r.Range.Supports(r.Original.Vibrance!.Value) || !r.Range.Supports(r.Wanted.Vibrance!.Value))) ||
            r.Original.Hue.HasValue != r.DefaultHue.HasValue || r.Original.Hue is < 0 or > 359 || r.Wanted.Hue is < 0 or > 359 || r.DefaultHue is < 0 or > 359 ||
            r.Pending.HasFlag(NvControl.DigitalVibrance) && r.Original.Vibrance == r.Wanted.Vibrance || r.Pending.HasFlag(NvControl.Hue) && r.Original.Hue == r.Wanted.Hue)
            throw new InvalidDataException("原值、目标值或责任范围不符。");
    }
    internal NvSaved? Read(string id)
    {
        var p = PathFor(id); if (!Parents(false)) return null;
        try { if ((File.GetAttributes(p) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0) throw new IOException("恢复记录不是普通文件。"); }
        catch (FileNotFoundException) { return null; }
        using var s = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.Read); return Decode(s, id);
    }
    internal void Assert(string id, NvSaved? saved)
    { if (Read(id)?.Tag != saved?.Tag) throw new IOException("恢复记录已换代；原件保留。"); }
    internal FileStream Pin(NvSaved expected)
    {
        Assert(expected.Record.OutputId, expected);
        // Deny concurrent modification or replacement of the recovery proof during the actual setter.
        var pin = new FileStream(PathFor(expected.Record.OutputId), FileMode.Open, FileAccess.Read, FileShare.Read);
        try { if (Decode(pin, expected.Record.OutputId).Tag != expected.Tag) throw new IOException("恢复记录已被替换。"); return pin; }
        catch { pin.Dispose(); throw; }
    }
    internal NvSaved Save(NvSaved? previous, NvRecord r)
    {
        r = r with { Revision = checked((previous?.Record.Revision ?? 0) + 1) }; Validate(r, r.OutputId); Parents(true);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(r, Options); var hash = SHA256.HashData(bytes); var path = PathFor(r.OutputId);
        var temporary = Path.Combine(_dir, $".nv-{Guid.NewGuid():N}.tmp"); bool made = false;
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            { made = true; file.Write(Magic); file.Write(hash); file.Write(bytes); file.Flush(true); }
            Assert(r.OutputId, previous); File.Move(temporary, path, overwrite: previous != null); made = false;
            var saved = Read(r.OutputId);
            if (saved == null || saved.Tag != Convert.ToHexString(hash)) throw new IOException("落盘后未能重新验证完整原值；没有发出新的驱动操作。");
            return saved;
        }
        finally { if (made) { try { File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { } } }
    }
}
