using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeltaNFD.DisplayNative;

internal enum MhcPhase { Applying, Active, Restoring, Closed, KeptExternal }
internal sealed record MhcRecord([property: JsonRequired] int Schema, [property: JsonRequired] string Id,
    [property: JsonRequired] long Revision, [property: JsonRequired] MhcPhase Phase, [property: JsonRequired] MhcFile Profile,
    [property: JsonRequired] MhcSnapshot Original, [property: JsonRequired] MhcSnapshot Before,
    [property: JsonRequired] MhcOp? Pending, [property: JsonRequired] MhcFile? Argument, [property: JsonRequired] string? Receipt = null);
internal sealed record MhcSaved(MhcRecord Record, string Digest);

// Same local app root, filesystem inheritance, mutex / write-through / CAS / pinned read pattern as SdrJournal.
// The dedicated directory is created only once a confirmed operation saves its first recovery record.
internal sealed class MhcProfileJournal
{
    private const int MaxRecord = 2 * 1024 * 1024, MaxIcc = 16 * 1024 * 1024;
    private static readonly byte[] Magic = "DeltaNFD-MHC2-lease/1\n"u8.ToArray();
    private readonly string _directory, _path, _mutex;
    internal MhcProfileJournal(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory)) throw new ArgumentException("MHC2 需要本机应用的绝对数据目录。", nameof(directory));
        _directory = Path.Combine(Path.GetFullPath(directory), "MhcProfiles");
        _path = Path.Combine(_directory, "lease-v1.bin");
        var scope = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_path.ToUpperInvariant())));
        _mutex = (OperatingSystem.IsWindows() ? @"Local\" : "") + "DeltaNFD.MhcProfile.Lease." + scope;
    }
    internal T Locked<T>(Func<T> op, bool writer)
    {
        static T OneMutex(string name, Func<T> action)
        {
            using var m = new Mutex(false, name); bool entered;
            try { entered = m.WaitOne(0); } catch (AbandonedMutexException) { entered = true; }
            if (!entered) throw new IOException("另一项配置文件操作正在执行，请稍后重试。");
            try { return action(); } finally { m.ReleaseMutex(); }
        }
        // Serialize the read/intent/set/read sequence even if two app instances use distinct optional data roots.
        return writer ? OneMutex((OperatingSystem.IsWindows() ? @"Local\" : "") + "DeltaNFD.MhcProfile.DisplayWriter.v1", () => OneMutex(_mutex, op)) : OneMutex(_mutex, op);
    }
    internal MhcSaved? Read()
    {
        if (!Directories(false)) return null;
        var marked = HasMarker();
        if (!RegularExists(_path))
        {
            // A crash between initial directory creation / temp flush and the very first atomic rename
            // cannot have entered the native bridge: no setter runs before the permanent marker + journal.
            var entries = Directory.EnumerateFileSystemEntries(_directory).Take(33).ToArray();
            if (!marked && entries.Length <= 32 && entries.All(p =>
                Path.GetFileName(p) is { Length: 41 } n && n.StartsWith(".mhc-", StringComparison.Ordinal) && n.EndsWith(".tmp", StringComparison.Ordinal) &&
                Guid.TryParseExact(n.Substring(5, 32), "N", out _) && RegularExists(p))) return null;
            throw new InvalidDataException("MHC2 恢复记录缺失或目录中有未知资料；请保留原记录核对。");
        }
        using var f = File.Open(_path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var saved = Decode(f);
        if (!marked && !(saved.Record is { Revision: 1, Phase: MhcPhase.Applying, Pending: null })) throw new InvalidDataException("MHC2 恢复记录的初始化标记缺失。");
        if (saved.Record.Phase == MhcPhase.KeptExternal) VerifyArchive(saved.Record.Id, saved.Record.Receipt!);
        return saved;
    }
    internal void AssertCurrent(MhcSaved? expected)
    {
        if (Read()?.Digest != expected?.Digest) throw new IOException("MHC2 恢复记录在确认后发生变化。");
    }
    internal FileStream Pin(MhcSaved expected)
    {
        AssertCurrent(expected);
        var f = File.Open(_path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try { if (Decode(f).Digest != expected.Digest) throw new IOException("落盘的 MHC2 记录已换代。"); return f; }
        catch { f.Dispose(); throw; }
    }
    internal MhcSaved Save(MhcSaved? expected, MhcRecord next)
    {
        next = next with { Revision = checked((expected?.Record.Revision ?? 0) + 1) };
        Validate(next);
        var payload = JsonSerializer.SerializeToUtf8Bytes(next, DeltaNFD.Services.DeltaNfdJsonRegistration.MhcJournal.MhcRecord);
        if (payload.Length > MaxRecord - Magic.Length - 32) throw new InvalidDataException("MHC2 恢复记录超出大小限制。");
        var hash = SHA256.HashData(payload); var digest = Convert.ToHexString(hash);
        AssertCurrent(expected); Directories(true);
        if (expected is not null) EnsureMarker();
        WriteAtomically(_path, expected is not null, f => { f.Write(Magic); f.Write(hash); f.Write(payload); }, () =>
        {
            if (expected is not null) AssertCurrent(expected);
            else if (RegularExists(_path)) throw new IOException("新的 MHC2 恢复记录已出现。");
        });
        EnsureMarker();
        var read = Read();
        return read?.Digest == digest ? read : throw new IOException("MHC2 恢复记录落盘后未通过重读校验。");
    }
    private bool HasMarker()
    {
        var path = Path.Combine(_directory, "initialized-v1"); if (!RegularExists(path)) return false;
        using var f = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (f.Length != Magic.Length) throw new InvalidDataException("MHC2 初始化标记损坏。");
        var b = new byte[Magic.Length]; f.ReadExactly(b);
        if (!b.AsSpan().SequenceEqual(Magic)) throw new InvalidDataException("MHC2 初始化标记损坏。"); return true;
    }
    private void EnsureMarker()
    {
        if (HasMarker()) return;
        var path = Path.Combine(_directory, "initialized-v1"); WriteAtomically(path, false, f => f.Write(Magic), () => { if (HasMarker()) throw new IOException("MHC2 初始化标记已变化。"); });
        if (!HasMarker()) throw new IOException("MHC2 初始化标记未持久保存。");
    }
    internal void ArchiveAndClose(MhcSaved current, MhcSnapshot observed, Func<bool> stillConfirmed)
    {
        AssertCurrent(current);
        var data = JsonSerializer.SerializeToUtf8Bytes(new DeltaNFD.Services.MhcArchivePayload(1, current.Digest, current.Record, observed), DeltaNFD.Services.DeltaNfdJsonRegistration.MhcJournal.MhcArchivePayload);
        var digest = Convert.ToHexString(SHA256.HashData(data)); var id = current.Record.Id;
        if (data.Length > MaxRecord * 2) throw new InvalidDataException("外部配置收据过大。");
        var path = Path.Combine(_directory, $"kept-{id}-{digest}.json");
        if (!RegularExists(path)) WriteAtomically(path, false, f => f.Write(data), () => AssertCurrent(current));
        VerifyArchive(id, digest);
        if (!stillConfirmed()) throw new IOException("外部配置再次变化或确认过期，保留原恢复责任。");
        Save(current, current.Record with { Phase = MhcPhase.KeptExternal, Pending = null, Argument = null, Receipt = digest });
    }
    private void VerifyArchive(string id, string digest)
    {
        var path = Path.Combine(_directory, $"kept-{id}-{digest}.json"); if (!RegularExists(path)) throw new InvalidDataException("外部配置归档缺失。");
        using var f = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (f.Length is <= 0 or > MaxRecord * 2 || Convert.ToHexString(SHA256.HashData(f)) != digest) throw new InvalidDataException("外部配置归档校验失败。");
    }
    internal FileStream Source(MhcFile profile, byte[] bytes)
    {
        if (!Directories(false) || bytes.Length is < 132 or > MaxIcc || !MhcFile.Same(profile, MhcFile.Proposed(Convert.ToHexString(SHA256.HashData(bytes)))))
            throw new InvalidDataException("MHC2 安装来源不是已确认的原始 ICC。");
        var path = Path.Combine(_directory, profile.Name);
        if (!RegularExists(path)) WriteAtomically(path, false, f => f.Write(bytes), () =>
        { if (RegularExists(path)) throw new IOException("ICC 来源文件已出现，未覆盖既有文件。"); });
        if (!Directories(false) || !RegularExists(path)) throw new IOException("ICC 来源路径已变化。");
        var pin = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (pin.Length != bytes.Length || !string.Equals(Convert.ToHexString(SHA256.HashData(pin)), profile.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("同名 ICC 来源文件的内容已变，未覆盖它。");
            pin.Position = 0; return pin;
        }
        catch { pin.Dispose(); throw; }
    }
    private void WriteAtomically(string path, bool replace, Action<FileStream> fill, Action check)
    {
        var temp = Path.Combine(_directory, $".mhc-{Guid.NewGuid():N}.tmp"); bool ours = false;
        try
        {
            using (var f = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            { ours = true; fill(f); f.Flush(true); }
            if (!Directories(false)) throw new IOException("MHC2 目录在保存时发生变化。");
            check(); File.Move(temp, path, overwrite: replace); ours = false;
        }
        finally { if (ours) { try { if (Directories(false) && RegularExists(temp)) File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { } } }
    }
    private bool Directories(bool create)
    {
        if (OperatingSystem.IsWindows() && _directory.StartsWith(@"\\", StringComparison.Ordinal)) throw new IOException("MHC2 恢复记录需要本地普通目录。");
        var chain = new Stack<string>();
        for (DirectoryInfo? d = new(_directory); d is not null; d = d.Parent) chain.Push(d.FullName);
        bool isRoot = true;
        while (chain.TryPop(out var path))
        {
            FileAttributes attrs;
            try { attrs = File.GetAttributes(path); }
            catch (Exception ex) when (!isRoot && ex is FileNotFoundException or DirectoryNotFoundException)
            {
                if (!create) return false;
                Directory.CreateDirectory(path); attrs = File.GetAttributes(path);
            }
            if ((attrs & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory) throw new IOException("MHC2 数据目录经过重解析点或非目录项。");
            isRoot = false;
        }
        return true;
    }
    private static bool RegularExists(string path)
    {
        FileAttributes attrs;
        try { attrs = File.GetAttributes(path); } catch (FileNotFoundException) { return false; }
        if ((attrs & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) throw new IOException("MHC2 数据项不是普通文件。");
        return true;
    }
    private static MhcSaved Decode(FileStream f)
    {
        if (f.Length <= Magic.Length + 32 || f.Length > MaxRecord) throw new InvalidDataException("MHC2 恢复记录长度异常。");
        var b = new byte[(int)f.Length]; f.ReadExactly(b);
        if (!b.AsSpan(0, Magic.Length).SequenceEqual(Magic)) throw new InvalidDataException("未知的 MHC2 恢复记录版本。");
        var data = b.AsMemory(Magic.Length + 32); var hash = SHA256.HashData(data.Span);
        if (!CryptographicOperations.FixedTimeEquals(hash, b.AsSpan(Magic.Length, 32))) throw new InvalidDataException("MHC2 恢复记录校验失败。");
        using var doc = JsonDocument.Parse(data, new JsonDocumentOptions { MaxDepth = 12 });
        static void Unique(JsonElement e)
        {
            if (e.ValueKind == JsonValueKind.Object)
            {
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var p in e.EnumerateObject()) { if (!names.Add(p.Name)) throw new InvalidDataException("MHC2 恢复记录含重复字段。"); Unique(p.Value); }
            }
            else if (e.ValueKind == JsonValueKind.Array) foreach (var p in e.EnumerateArray()) Unique(p);
        }
        Unique(doc.RootElement);
        var record = doc.RootElement.Deserialize(DeltaNFD.Services.DeltaNfdJsonRegistration.MhcJournal.MhcRecord) ?? throw new InvalidDataException("MHC2 恢复记录为空。");
        Validate(record); return new(record, Convert.ToHexString(hash));
    }
    private static void Validate(MhcRecord r)
    {
        if (r.Schema != 1 || r.Revision <= 0 || !Guid.TryParseExact(r.Id, "N", out var id) || id == Guid.Empty || r.Profile is null || r.Original is null || r.Before is null ||
            !Enum.IsDefined(r.Phase) || (r.Phase == MhcPhase.KeptExternal ? !MhcFile.ValidHash(r.Receipt) : r.Receipt is not null) || !MhcFile.Same(r.Profile.Checked(), MhcFile.Proposed(r.Profile.Sha256))) throw new InvalidDataException("MHC2 恢复记录的身份不完整。");
        var origin = r.Original.Freeze(r.Profile.Name); var before = r.Before.Freeze(r.Profile.Name);
        if (!MhcRules.Within(origin, before, r.Profile) || (r.Phase == MhcPhase.Closed && !MhcRules.Restored(origin, before, r.Profile)) ||
            (r.Phase == MhcPhase.Active && !MhcRules.Applied(before, r.Profile)) || !MhcRules.IntentValid(r))
            throw new InvalidDataException("MHC2 恢复记录的阶段或可更改范围不明确。");
    }
}
