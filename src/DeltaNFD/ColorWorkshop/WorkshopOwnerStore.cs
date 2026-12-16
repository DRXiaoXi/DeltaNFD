using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;

namespace DeltaNFD.ColorWorkshop;

// This is the only projection handed to UI. Its local transaction id and public share code are not capabilities.
internal sealed record WorkshopOwnerReceipt(string LocalId, Uri Source, string? Id, string Title, string Kind, string Sha256, int Size,
    DateTimeOffset SavedUtc, string State, bool WithdrawalUnconfirmed);

// Never use a positional record for the private row: generated ToString/equality/JSON must not carry a capability.
internal sealed class WorkshopOwnerRow(WorkshopOwnerReceipt receipt, byte[] key) : IDisposable
{
    internal WorkshopOwnerReceipt Receipt { get; set; } = receipt;
    internal byte[] Key { get; private set; } = key;
    public void Dispose() { CryptographicOperations.ZeroMemory(Key); Key = []; }
}
internal sealed class WorkshopOwnerRows : List<WorkshopOwnerRow>, IDisposable
{
    public void Dispose() { foreach (var row in this) row.Dispose(); }
}

/// <summary>One bounded, private, atomic journal per canonical endpoint. No startup discovery or network.</summary>
internal sealed class WorkshopOwnerStore
{
    internal const int EnvelopeCap = 384 * 1024, EntryCap = 384;
    internal const string RelativePath = "ColorWorkshop/ownership-v1";
    private const uint Magic = 0x31525743; // CWR1 little endian, inside the authenticated envelope.
    private readonly string _vault, _directory, _file, _lock;
    private readonly byte[] _entropy;
    private readonly IWorkshopOwnerProtection _protection;
    internal Uri Source { get; }

    internal WorkshopOwnerStore(string root, Uri source, IWorkshopOwnerProtection protection)
    {
        Source = WorkshopRules.Endpoint(source.AbsoluteUri); _protection = protection;
        _entropy = SHA256.HashData(WorkshopRules.Utf8.GetBytes("DeltaNFD.ColorWorkshop.OwnerReceipts.v1\n" + Source.AbsoluteUri));
        _vault = WorkshopFiles.LocalPath(Path.Combine(root, RelativePath));
        _directory = Path.Combine(_vault, Convert.ToHexString(_entropy).ToLowerInvariant());
        _file = Path.Combine(_directory, "receipts.bin"); _lock = Path.Combine(_directory, "writer.lock");
    }
    private static InvalidDataException Bad() => new("本机归属收据损坏、来源不符或无法验证。旧记录保留，未据此发送投稿或撤回。");

    // An OS handle (not a thread-affine mutex) survives awaits. Readers see either complete journal
    // version; writers for the same endpoint serialize confirmation/check/withdraw even across processes.
    internal IDisposable Lock()
    {
        if (!OperatingSystem.IsWindows()) throw Bad();
        WorkshopFiles.CheckLinks(_directory, true);
        Directory.CreateDirectory(Path.GetDirectoryName(_vault)!);
        var user = User(); SecureDirectory(_vault, user); SecureDirectory(_directory, user);
        WorkshopFiles.CheckLinks(_lock, true);
        try
        {
            var handle = PrivateFile(_lock, FileMode.OpenOrCreate, FileShare.None, user);
            try { CheckFileSecurity(handle.GetAccessControl(), user); return handle; }
            catch { handle.Dispose(); throw; }
        }
        catch (IOException) { throw new InvalidDataException("本机收据正在被其他操作使用，或存储不可写。请稍后重试。"); }
    }
    [SupportedOSPlatform("windows")]
    private static SecurityIdentifier User() { using var identity = WindowsIdentity.GetCurrent(); return identity.User ?? throw Bad(); }
    [SupportedOSPlatform("windows")]
    private static void SecureDirectory(string path, SecurityIdentifier user)
    {
        var info = new DirectoryInfo(path);
        if (!info.Exists)
        {
            var security = new DirectorySecurity(); security.SetSecurityDescriptorSddlForm($"O:{user.Value}D:P(A;OICI;FA;;;{user.Value})(A;OICI;FA;;;SY)");
            info.Create(security);
        }
        WorkshopFiles.CheckLinks(path, false); CheckFileSecurity(info.GetAccessControl(), user);
    }
    [SupportedOSPlatform("windows")]
    private static FileStream PrivateFile(string path, FileMode mode, FileShare sharing, SecurityIdentifier user)
    {
        var security = new FileSecurity(); security.SetSecurityDescriptorSddlForm($"O:{user.Value}D:P(A;;FA;;;{user.Value})(A;;FA;;;SY)");
        return new FileInfo(path).Create(mode, FileSystemRights.FullControl, sharing, 4096, FileOptions.WriteThrough, security);
    }
    [SupportedOSPlatform("windows")]
    private static void CheckFileSecurity(FileSystemSecurity security, SecurityIdentifier user)
    {
        if (!security.AreAccessRulesProtected || security.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner || !owner.Equals(user)) throw Bad();
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier));
        bool hasUser = false;
        foreach (FileSystemAccessRule rule in rules)
        {
            if (rule.AccessControlType != AccessControlType.Allow) continue;
            var sid = (SecurityIdentifier)rule.IdentityReference;
            if (sid.Equals(user)) hasUser = true;
            else if (!sid.IsWellKnown(WellKnownSidType.LocalSystemSid)) throw Bad();
        }
        if (!hasUser) throw Bad();
    }
    private byte[] ReadRaw()
    {
        if (!OperatingSystem.IsWindows()) throw Bad();
        WorkshopFiles.CheckLinks(_file, false);
        var user = User(); CheckFileSecurity(new DirectoryInfo(_vault).GetAccessControl(), user); CheckFileSecurity(new DirectoryInfo(_directory).GetAccessControl(), user);
        using var s = new FileStream(_file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        CheckFileSecurity(s.GetAccessControl(), user);
        if (s.Length is < 1 or > EnvelopeCap) throw Bad();
        var bytes = new byte[(int)s.Length]; s.ReadExactly(bytes); if (s.ReadByte() != -1) throw Bad(); return bytes;
    }
    internal WorkshopOwnerRows Read()
    {
        byte[] cipher;
        try { cipher = ReadRaw(); }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }
        var plain = _protection.Unprotect(cipher, _entropy);
        try { return Decode(plain); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
    internal void Save(WorkshopOwnerRows rows)
    {
        if (!OperatingSystem.IsWindows()) throw Bad();
        byte[] plain = Encode(rows);
        try
        {
            byte[] cipher = _protection.Protect(plain, _entropy);
            if (cipher.Length is < 1 or > EnvelopeCap) throw Bad();
            string temp = Path.Combine(_directory, ".receipt-" + Guid.NewGuid().ToString("N") + ".tmp"); bool own = false;
            try
            {
                WorkshopFiles.CheckLinks(_file, true);
                using (var stream = PrivateFile(temp, FileMode.CreateNew, FileShare.None, User()))
                { own = true; stream.Write(cipher); stream.Flush(flushToDisk: true); }
                // Atomic replacement plus write-through, including the directory-entry promotion on Windows.
                // LocalPath has already admitted fully-qualified, non-UNC DOS paths only; the native
                // API still needs the extended-length spelling in hosts without a longPathAware manifest.
                if (!MoveFileExW(@"\\?\" + temp, @"\\?\" + _file, 0x1 | 0x8)) throw new IOException("本机归属收据未能耐久保存。");
                own = false;
                var check = _protection.Unprotect(ReadRaw(), _entropy);
                try { if (!CryptographicOperations.FixedTimeEquals(plain, check)) throw Bad(); }
                finally { CryptographicOperations.ZeroMemory(check); }
            }
            finally { if (own) File.Delete(temp); }
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool MoveFileExW(string existing, string target, uint flags);

    private byte[] Encode(WorkshopOwnerRows rows)
    {
        if (rows.Count > EntryCap) throw Bad();
        using var stream = new MemoryStream(2048 + rows.Count * 768);
        try
        {
            using (var w = new BinaryWriter(stream, WorkshopRules.Utf8, true))
            {
                w.Write(Magic); Text(w, Source.AbsoluteUri, 1100); w.Write(rows.Count);
                foreach (var row in rows)
                {
                    var r = row.Receipt; Validate(r, row.Key.Length);
                    Text(w, r.LocalId, 32); Text(w, r.Id ?? "", 32); Text(w, r.Kind, 8); Text(w, r.Title, 256); Text(w, r.Sha256, 64);
                    w.Write(r.Size); w.Write(r.SavedUtc.ToUnixTimeMilliseconds()); Text(w, r.State, 16); w.Write(r.WithdrawalUnconfirmed);
                    w.Write((byte)row.Key.Length); w.Write(row.Key);
                }
            }
            return stream.ToArray();
        }
        finally { CryptographicOperations.ZeroMemory(stream.GetBuffer()); }
    }
    private WorkshopOwnerRows Decode(byte[] bytes)
    {
        if (bytes.Length is <= 0 or > EnvelopeCap) throw Bad();
        var rows = new WorkshopOwnerRows(); var localIds = new HashSet<string>(StringComparer.Ordinal); var ids = new HashSet<string>(StringComparer.Ordinal);
        var commitments = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            using var s = new MemoryStream(bytes, writable: false); using var r = new BinaryReader(s, WorkshopRules.Utf8);
            if (r.ReadUInt32() != Magic || Text(r, 1100) != Source.AbsoluteUri) throw Bad();
            int count = r.ReadInt32(); if (count is < 0 or > EntryCap) throw Bad();
            for (int i = 0; i < count; i++)
            {
                string local = Text(r,32), id = Text(r,32), kind = Text(r,8), title = Text(r,256), sha = Text(r,64);
                int size = r.ReadInt32(); var date = DateTimeOffset.FromUnixTimeMilliseconds(r.ReadInt64()); string state = Text(r,16);
                byte flag = r.ReadByte(), keySize = r.ReadByte();
                var dto = new WorkshopOwnerReceipt(local, Source, id.Length == 0 ? null : id, title, kind, sha, size, date, state, flag == 1);
                Validate(dto, keySize);
                if (flag > 1 || !localIds.Add(local) || dto.Id != null && !ids.Add(id)) throw Bad();
                var key = r.ReadBytes(keySize); rows.Add(new(dto, key));
                if (key.Length != keySize || keySize != 0 && !commitments.Add(WorkshopRules.Digest(key))) throw Bad();
            }
            if (s.Position != s.Length) throw Bad(); return rows;
        }
        catch { rows.Dispose(); throw; }
    }
    private void Validate(WorkshopOwnerReceipt r, int keyLength)
    {
        if (r.Source.AbsoluteUri != Source.AbsoluteUri || !WorkshopRules.Hex(r.LocalId, 32) || !WorkshopRules.Hex(r.Sha256, 64) || WorkshopRules.Title(r.Title) != r.Title ||
            r.State is not ("unconfirmed" or "pending" or "published" or "withdrawn") || r.Size <= 0 || r.Size > WorkshopRules.Cap(r.Kind) ||
            (r.State == "unconfirmed" ? r.Id != null : !WorkshopRules.Hex(r.Id, 32)) || keyLength != (r.State == "withdrawn" ? 0 : 32) ||
            r.WithdrawalUnconfirmed && r.State is not ("pending" or "published")) throw Bad();
    }
    private static void Text(BinaryWriter w, string text, int max)
    {
        var b = WorkshopRules.Utf8.GetBytes(text); if (b.Length > max) throw Bad(); w.Write((ushort)b.Length); w.Write(b);
    }
    private static string Text(BinaryReader r, int max)
    {
        int length = r.ReadUInt16(); if (length > max) throw Bad(); var b = r.ReadBytes(length); if (b.Length != length) throw Bad(); return WorkshopRules.Utf8.GetString(b);
    }
}
