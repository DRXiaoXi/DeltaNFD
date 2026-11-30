using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeltaNFD.DisplayNative;

internal static class SdrPhase
{
    internal const string Applying = "applying", Active = "active", Restoring = "restoring", Restored = "restored", NotWritten = "not-written", KeptExternal = "kept-external";
}
internal sealed record SdrRecord(int Schema, string Id, string Owner, string Phase, string StableId, string Guard, string Label,
    ushort[] Original, ushort[] Before, ushort[] Desired, string? Receipt, long Revision = 0);
internal sealed record SdrSaved(SdrRecord Record, string Digest);

/// <summary>Under the caller's existing application DATA ROOT, no machine defaults or discovery fallback.</summary>
internal sealed class SdrJournal
{
    private const int MaxSize = 32 * 1024;
    private static readonly byte[] Magic = "DeltaNFD-SDR-lease/1\n"u8.ToArray();
    private static readonly JsonSerializerOptions Json = new() { MaxDepth = 8, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    private readonly string _directory, _path, _mutex;
    internal string Scope { get; }

    internal SdrJournal(string dataDirectory)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory) || !Path.IsPathFullyQualified(dataDirectory)) throw new ArgumentException("校准记录须使用应用的绝对数据目录。", nameof(dataDirectory));
        _directory = Path.Combine(Path.GetFullPath(dataDirectory), "SdrCalibration");
        _path = Path.Combine(_directory, "lease-v1.bin");
        Scope = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_path.ToUpperInvariant())));
        _mutex = (OperatingSystem.IsWindows() ? @"Local\" : "") + "DeltaNFD.SdrLease." + Scope;
    }

    internal T Exclusive<T>(Func<T> action)
    {
        using var mutex = new Mutex(false, _mutex);
        bool entered;
        try { entered = mutex.WaitOne(0); } catch (AbandonedMutexException) { entered = true; }
        if (!entered) throw new IOException("另一校准操作正在核对，请稍后再试。");
        try { return action(); } finally { mutex.ReleaseMutex(); }
    }

    internal SdrSaved? Read() => Directories(create: false) ? ReadFile(_path) : null;
    internal void AssertUnchanged(SdrSaved? expected)
    {
        if (Read()?.Digest != expected?.Digest) throw new IOException("操作期间恢复记录已变化；保留现存记录。");
    }
    internal FileStream Pin(SdrSaved expected)
    {
        AssertUnchanged(expected);
        // Windows deny-write/delete sharing keeps this verified recovery file in place while the native setter runs.
        var pin = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (Decode(pin).Digest != expected.Digest) throw new IOException("即将写入时恢复记录已换代。");
            return pin;
        }
        catch { pin.Dispose(); throw; }
    }
    internal SdrSaved Save(SdrSaved? expected, SdrRecord value)
    {
        value = value with { Revision = checked((expected?.Record.Revision ?? 0) + 1) };
        var bytes = Pack(value, out var digest);
        Directories(create: true);
        Put(_path, bytes, expected?.Digest, digest);
        return new(value, digest);
    }
    internal void ArchiveAndClose(SdrSaved current, SdrRecord kept)
    {
        AssertUnchanged(current);
        kept = kept with { Revision = checked(current.Record.Revision + 1) };
        var bytes = Pack(kept, out var digest);
        // Immutable per-receipt evidence: a crash before closing leaves the live obligation intact, and retry is idempotent.
        var archive = Path.Combine(_directory, $"kept-{kept.Id}-{digest}.bin");
        var prior = ReadFile(archive);
        if (prior is null) Put(archive, bytes, null, digest);
        else if (prior.Digest != digest) throw new InvalidDataException("保留外部状态的归档已变化。");
        Save(current, kept);
    }

    private void Put(string path, byte[] bytes, string? expected, string digest)
    {
        var temp = Path.Combine(_directory, $".lease-{Guid.NewGuid():N}.tmp");
        bool made = false;
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                made = true;
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            if (!Directories(false) || ReadFile(path)?.Digest != expected) throw new IOException("恢复记录在保存前已变化。");
            // Flush a same-directory temporary file, then replace by atomic rename. Never open a live record for truncation.
            File.Move(temp, path, overwrite: expected is not null);
            made = false;
            if (ReadFile(path)?.Digest != digest) throw new IOException("恢复记录落盘后重读校验失败。");
        }
        finally
        {
            if (made) { try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
        }
    }

    // Walk components explicitly: an inaccessible disk, broken link, file-as-directory or unsupported redirect must not look absent.
    private bool Directories(bool create)
    {
        if (OperatingSystem.IsWindows() && _directory.StartsWith(@"\\", StringComparison.Ordinal))
            throw new IOException("本机校准记录需要本地普通数据目录。");
        var dirs = new Stack<string>();
        for (DirectoryInfo? d = new(_directory); d is not null; d = d.Parent) dirs.Push(d.FullName);
        var root = true;
        while (dirs.TryPop(out var path))
        {
            FileAttributes attrs;
            try { attrs = File.GetAttributes(path); }
            catch (Exception ex) when (!root && ex is FileNotFoundException or DirectoryNotFoundException)
            {
                if (!create) return false;
                Directory.CreateDirectory(path);
                attrs = File.GetAttributes(path);
            }
            if ((attrs & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw new IOException("校准记录的目录包含重解析点或非目录项。");
            root = false;
        }
        return true;
    }

    private static SdrSaved? ReadFile(string path)
    {
        FileAttributes attrs;
        try { attrs = File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; } // Parent path already checked. No blanket File.Exists().
        if ((attrs & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0) throw new IOException("校准记录并非普通文件。");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Decode(stream);
    }
    private static SdrSaved Decode(FileStream stream)
    {
        if (stream.Length is <= 0 or > MaxSize) throw new InvalidDataException("校准记录长度异常。");
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        if (bytes.Length <= Magic.Length + 32 || !bytes.AsSpan(0, Magic.Length).SequenceEqual(Magic)) throw new InvalidDataException("校准记录版本或文件头错误。");
        var payload = bytes.AsSpan(Magic.Length + 32);
        var hash = SHA256.HashData(payload);
        if (!CryptographicOperations.FixedTimeEquals(hash, bytes.AsSpan(Magic.Length, 32))) throw new InvalidDataException("校准记录校验和不符。");
        using var doc = JsonDocument.Parse(bytes.AsMemory(Magic.Length + 32), new JsonDocumentOptions { MaxDepth = 8 });
        if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException("校准记录不是对象。");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in doc.RootElement.EnumerateObject())
            if (!names.Add(p.Name)) throw new InvalidDataException("校准记录包含重复字段。");
        if (names.Count != 12) throw new InvalidDataException("校准记录字段缺失或多余。");
        var data = doc.RootElement.Deserialize<SdrRecord>(Json) ?? throw new InvalidDataException("校准记录为空。");
        Validate(data);
        return new(data, Convert.ToHexString(hash));
    }

    private static byte[] Pack(SdrRecord record, out string digest)
    {
        Validate(record);
        var payload = JsonSerializer.SerializeToUtf8Bytes(record, Json);
        var hash = SHA256.HashData(payload);
        var bytes = new byte[Magic.Length + 32 + payload.Length];
        if (bytes.Length > MaxSize) throw new InvalidDataException("校准记录过大。");
        Magic.CopyTo(bytes, 0); hash.CopyTo(bytes, Magic.Length); payload.CopyTo(bytes, Magic.Length + 32);
        digest = Convert.ToHexString(hash);
        return bytes;
    }
    private static void Validate(SdrRecord r)
    {
        static bool Hash(string? v) => v is { Length: 64 } && v.All(char.IsAsciiHexDigit);
        if (r.Schema != 1 || r.Revision <= 0 || !Guid.TryParseExact(r.Id, "N", out var id) || id == Guid.Empty || !Hash(r.StableId) || !Hash(r.Guard) ||
            r.Label is null or { Length: 0 or > 180 } || r.Label.Any(char.IsControl) ||
            r.Phase is not (SdrPhase.Applying or SdrPhase.Active or SdrPhase.Restoring or SdrPhase.Restored or SdrPhase.NotWritten or SdrPhase.KeptExternal) ||
            (r.Phase == SdrPhase.KeptExternal ? !Hash(r.Receipt) : r.Receipt is not null)) throw new InvalidDataException("校准记录字段不完整或不受支持。");
        SdrColorLease.RequireOwner(r.Owner);
        SdrColorLease.ValidateCurve(r.Original); SdrColorLease.ValidateCurve(r.Before); SdrColorLease.ValidateCurve(r.Desired);
    }
}
