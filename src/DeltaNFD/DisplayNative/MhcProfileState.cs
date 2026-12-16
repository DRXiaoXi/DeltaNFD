using System.Text.Json.Serialization;

namespace DeltaNFD.DisplayNative;

// The bridge never returns an invented default: null means a positively observed absence in that scope/subtype.
// Guard binds the local physical route, active mode and session, not the preference fields we intend to change.
internal sealed record MhcFile([property: JsonRequired] string Name, [property: JsonRequired] string Sha256)
{
    internal static MhcFile Proposed(string sha) => ValidHash(sha)
        ? new($"DeltaNFD-MHC2-{sha.ToUpperInvariant()}.icc", sha.ToUpperInvariant())
        : throw new InvalidDataException("原始 ICC 的 SHA-256 无效。");
    internal static bool ValidHash(string? s) => s is { Length: 64 } && s.All(char.IsAsciiHexDigit);
    internal static bool Same(MhcFile? a, MhcFile? b) => a is null || b is null ? a is null && b is null :
        StringComparer.OrdinalIgnoreCase.Equals(a.Name, b.Name) && StringComparer.OrdinalIgnoreCase.Equals(a.Sha256, b.Sha256);
    internal MhcFile Checked()
    {
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > 255 || Name is "." or ".." || Name.EndsWith('.') || Name.EndsWith(' ') ||
            Name.Any(c => char.IsControl(c) || "\\/:*?\"<>|".Contains(c)) || !ValidHash(Sha256))
            throw new InvalidDataException("Windows 配置文件名或文件摘要缺失、不明确。");
        return this with { Sha256 = Sha256.ToUpperInvariant() };
    }
}

internal sealed record MhcTable([property: JsonRequired] MhcFile[] Associated, [property: JsonRequired] MhcFile? Standard, [property: JsonRequired] MhcFile? Extended)
{
    internal MhcTable Freeze()
    {
        if (Associated is null || Associated.Length > 256) throw new InvalidDataException("配置文件关联列表缺失或过长。");
        var items = Associated.Select(f => f?.Checked() ?? throw new InvalidDataException("配置文件关联项缺失。"))
            .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        if (items.Select(f => f.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != items.Length)
            throw new InvalidDataException("Windows 返回了重复/不明确的配置文件关联。");
        return new(items, Standard?.Checked(), Extended?.Checked());
    }
    internal MhcFile? Default(bool extended) => extended ? Extended : Standard;
    internal MhcTable WithDefault(bool extended, MhcFile? v) => extended ? this with { Extended = v } : this with { Standard = v };
    internal bool Has(MhcFile v) => Associated.Any(f => MhcFile.Same(f, v));
    internal bool Same(MhcTable b) => MhcFile.Same(Standard, b.Standard) && MhcFile.Same(Extended, b.Extended) &&
        Associated.Length == b.Associated.Length && Associated.All(b.Has);
}

internal sealed record MhcSnapshot([property: JsonRequired] string StableId, [property: JsonRequired] string Guard,
    [property: JsonRequired] string Label, [property: JsonRequired] string UserSid, [property: JsonRequired] bool UsePerUser,
    [property: JsonRequired] bool ExtendedMode, [property: JsonRequired] MhcTable User, [property: JsonRequired] MhcTable System,
    [property: JsonRequired] MhcFile? Installed)
{
    internal MhcSnapshot Freeze(string proposedName)
    {
        static bool Text(string? t, int n) => !string.IsNullOrWhiteSpace(t) && t.Length <= n && !t.Any(char.IsControl);
        if (!Text(StableId, 256) || !Text(Guard, 512) || !Text(Label, 256) || !Text(UserSid, 200) || User is null || System is null)
            throw new InvalidDataException("目标显示器、当前会话或用户作用域的身份不完整。");
        var s = this with { User = User.Freeze(), System = System.Freeze(), Installed = Installed?.Checked() };
        if (s.Installed is not null && !StringComparer.OrdinalIgnoreCase.Equals(s.Installed.Name, proposedName))
            throw new InvalidDataException("Windows 配置文件存储返回了其他名称。");
        var files = s.User.Associated.Concat(s.System.Associated).Cast<MhcFile?>().Concat([s.User.Standard, s.User.Extended, s.System.Standard, s.System.Extended, s.Installed])
            .OfType<MhcFile>();
        foreach (var group in files.GroupBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (group.Any(f => !MhcFile.Same(f, group.First())) || (StringComparer.OrdinalIgnoreCase.Equals(group.Key, proposedName) && s.Installed is null))
                throw new InvalidDataException("同名系统配置文件存在不一致的内容或安装读数。");
        }
        return s;
    }
    internal bool SameDomain(MhcSnapshot b) => StableId == b.StableId && UserSid == b.UserSid && ExtendedMode == b.ExtendedMode;
    internal bool SameTarget(MhcSnapshot b) => SameDomain(b) && Guard == b.Guard;
    internal bool Matches(MhcSnapshot b) => SameTarget(b) && UsePerUser == b.UsePerUser && User.Same(b.User) && System.Same(b.System) && MhcFile.Same(Installed, b.Installed);
}

internal enum MhcOp { Install, EnablePerUser, DisablePerUser, Add, SetDefault, Remove }
internal readonly record struct MhcWrite(bool Entered, bool Accepted, string Detail);
internal interface IMhcProfileNative
{
    MhcSnapshot Read(string proposedName);
    // Re-read the whole expected snapshot and recheck the confirmation immediately before the single primitive.
    // Entered=false certifies no setter was entered; an exception or Entered=true does not certify no mutation.
    MhcWrite ChangeChecked(MhcSnapshot expected, string proposedName, MhcOp op, MhcFile? file, string? installSourcePath, Func<bool> confirmationIsCurrent);
}

/// <summary>A one-shot, in-process confirmation of a particular profile, journal revision and physical display reading.</summary>
public sealed class MhcReview
{
    public bool Success { get; }
    public string Message { get; }
    internal MhcProfileLease? Issuer { get; }
    internal MhcSnapshot? Sample { get; }
    internal string? Digest { get; }
    internal string? Sha { get; }
    internal bool Restoring { get; }
    internal bool KeepingExternal { get; }
    internal long Generation { get; }
    internal long Issued { get; }
    private int _used;
    private MhcReview(string message) => Message = message;
    internal static MhcReview Fail(string message) => new(message);
    internal MhcReview(string message, MhcProfileLease issuer, MhcSnapshot sample, string? digest, string sha, bool restoring, long generation, long issued, bool keepingExternal = false)
    { (Message, Issuer, Sample, Digest, Sha, Restoring, Generation, Issued, KeepingExternal) = (message, issuer, sample, digest, sha, restoring, generation, issued, keepingExternal); Success = true; }
    internal bool Take() => Interlocked.Exchange(ref _used, 1) == 0;
}
