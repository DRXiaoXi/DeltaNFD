using System.Security.Cryptography;
using DeltaNFD.ColorStudio;

namespace DeltaNFD.DisplayNative;

internal readonly record struct MhcStep(MhcOp Op, MhcFile? File = null);

// Deterministic before/after predicates are defined independently of the native result. A previously unknown
// readback can never authorize the next write or become a new restore baseline. Only this active subtype is edited.
internal static class MhcRules
{
    internal static bool Applied(MhcSnapshot s, MhcFile p) => MhcFile.Same(s.Installed, p) && s.UsePerUser && s.User.Has(p) && MhcFile.Same(s.User.Default(s.ExtendedMode), p);
    internal static bool EffectiveAlready(MhcSnapshot s, MhcFile p) => Applied(s, p) || (!s.UsePerUser && MhcFile.Same(s.Installed, p) && MhcFile.Same(s.System.Default(s.ExtendedMode), p));
    internal static bool Restored(MhcSnapshot origin, MhcSnapshot now, MhcFile p) => origin.SameDomain(now) && origin.UsePerUser == now.UsePerUser && origin.User.Same(now.User) && origin.System.Same(now.System) &&
        (MhcFile.Same(origin.Installed, now.Installed) || (origin.Installed is null && MhcFile.Same(p, now.Installed)));
    internal static bool Within(MhcSnapshot o, MhcSnapshot n, MhcFile p)
    {
        if (!o.SameDomain(n) || !o.System.Same(n.System) || (o.UsePerUser && !n.UsePerUser) || !MhcFile.Same(o.User.Default(!o.ExtendedMode), n.User.Default(!o.ExtendedMode))) return false;
        if ((o.Installed is not null && !MhcFile.Same(o.Installed, p)) || (n.Installed is not null && !MhcFile.Same(n.Installed, p)) || (o.Installed is not null && n.Installed is null)) return false;
        var oldDefault = o.User.Default(o.ExtendedMode); var current = n.User.Default(n.ExtendedMode);
        if (!MhcFile.Same(oldDefault, current) && !MhcFile.Same(p, current)) return false;
        if (o.User.Has(p) && !n.User.Has(p)) return false;
        return o.User.Associated.Where(f => !MhcFile.Same(f, p)).All(n.User.Has) && n.User.Associated.Where(f => !MhcFile.Same(f, p)).All(o.User.Has);
    }
    internal static MhcStep? ApplyStep(MhcSnapshot s, MhcFile p)
    {
        if (s.Installed is null) return new(MhcOp.Install, p);
        if (!MhcFile.Same(s.Installed, p)) throw new IOException("系统配置库有同名不同内容的文件，保留原件。");
        if (!s.UsePerUser) return new(MhcOp.EnablePerUser);
        if (!s.User.Has(p)) return new(MhcOp.Add, p);
        return MhcFile.Same(s.User.Default(s.ExtendedMode), p) ? null : new(MhcOp.SetDefault, p);
    }
    internal static MhcStep? RestoreStep(MhcSnapshot o, MhcSnapshot n, MhcFile p)
    {
        if (Restored(o, n, p)) return null;
        if (!Within(o, n, p) || !n.UsePerUser) throw Conflict();
        var prior = o.User.Default(o.ExtendedMode); var current = n.User.Default(n.ExtendedMode);
        if (!MhcFile.Same(prior, current))
        {
            if (!MhcFile.Same(current, p)) throw Conflict();
            // Re-select the original only if it previously belonged to this exact user's association list.
            // Otherwise removal of our own newly added association must expose the original inherited/empty default.
            if (prior is not null && o.User.Has(prior) && n.User.Has(prior)) return new(MhcOp.SetDefault, prior);
            if (!o.User.Has(p) && n.User.Has(p)) return new(MhcOp.Remove, p);
            throw new InvalidDataException("原默认未显式关联，也没有本次新增的关联可供撤去；保留记录。");
        }
        if (!o.User.Has(p) && n.User.Has(p)) return new(MhcOp.Remove, p);
        if (!o.UsePerUser && n.UsePerUser && o.User.Same(n.User)) return new(MhcOp.DisablePerUser);
        throw Conflict();
    }
    internal static void CanRestoreAfterApply(MhcSnapshot s, MhcFile p)
    {
        if (s.Installed is not null && !MhcFile.Same(s.Installed, p)) throw new IOException("发现同名不同内容的已安装配置文件，未覆盖原件。");
        // WcsSetUsePerUserProfiles(TRUE) initializes the user's association list from the system list.
        // A dormant, different list could be lost on activation. Refuse before even installing the candidate.
        if (!s.UsePerUser && !s.User.Same(s.System)) throw new IOException("启用用户作用域会复制系统关联，现存用户列表或默认与系统不同；保留原设置。");
        var prior = s.User.Default(s.ExtendedMode);
        // Removing an added default can select some other association. There is no independent clear-default
        // primitive to reconstruct a formerly empty default among a nonempty list of unspecified subtypes.
        if (prior is null && s.User.Associated.Length != 0) throw new IOException("本模式没有显式默认，但屏幕已有其他关联；系统可能在撤去新默认时自动改选，保留原设置。");
        if (s.User.Has(p) && !MhcFile.Same(prior, p) && (prior is null || !s.User.Has(prior)))
            throw new IOException("该配置已由其他来源关联，而原默认为空或继承；系统没有独立清除默认的操作，保留原关联。");
    }
    internal static bool IntentValid(MhcRecord r)
    {
        if (r.Pending is null) return r.Argument is null;
        if (r.Phase is not (MhcPhase.Applying or MhcPhase.Restoring)) return false;
        var expected = r.Phase == MhcPhase.Applying ? ApplyStep(r.Before, r.Profile) : RestoreStep(r.Original, r.Before, r.Profile);
        return expected is { } step && step.Op == r.Pending && MhcFile.Same(step.File, r.Argument);
    }
    internal static bool Effect(MhcRecord r, MhcSnapshot after)
    {
        if (r.Pending is null || !Within(r.Original, after, r.Profile)) return false;
        var b = r.Before; var p = r.Profile;
        switch (r.Pending)
        {
            case MhcOp.Install: return (b with { Installed = p }).Matches(after);
            case MhcOp.EnablePerUser: return (b with { UsePerUser = true }).Matches(after);
            case MhcOp.DisablePerUser: return (b with { UsePerUser = false }).Matches(after);
            case MhcOp.Add:
                var added = b.User with { Associated = [.. b.User.Associated, p] };
                return (b with { User = added }).Matches(after) || (b with { User = added.WithDefault(b.ExtendedMode, p) }).Matches(after);
            case MhcOp.SetDefault: return (b with { User = b.User.WithDefault(b.ExtendedMode, r.Argument) }).Matches(after);
            case MhcOp.Remove:
                var kept = b.User with { Associated = b.User.Associated.Where(x => !MhcFile.Same(x, p)).ToArray() };
                if (MhcFile.Same(b.User.Default(b.ExtendedMode), p)) kept = kept.WithDefault(b.ExtendedMode, r.Original.User.Default(b.ExtendedMode));
                return (b with { User = kept }).Matches(after);
            default: return false;
        }
    }
    // Persisted evidence survives a reboot's ephemeral adapter LUID, session or timing change. Rebinding
    // never relaxes physical identity, user, active subtype or a single preference/file hash. Review ->
    // commit and every live native step remain strictly bound to the new, fully captured route Guard.
    internal static bool SameStored(MhcSnapshot s, MhcSnapshot n) => s.SameDomain(n) && (s with { Guard = n.Guard }).Matches(n);
    internal static bool Known(MhcRecord r, MhcSnapshot n) => r.Original.SameDomain(n) && (SameStored(r.Before, n) ||
        Effect(r with { Before = r.Before with { Guard = n.Guard } }, n) || Restored(r.Original, n, r.Profile));
    internal static IOException Conflict() => new("物理目标、用户、作用域、原默认或关联与事务记录不符；未覆盖外部更改，恢复记录保留。");
}

/// <summary>Persistent, manual, per-user Windows MHC2 profile association. No process exit hook, LUT write or system profile deletion.</summary>
public sealed class MhcProfileLease
{
    private readonly MhcProfileJournal _store;
    private readonly IMhcProfileNative _native;
    private readonly TimeProvider _time;
    private long _generation;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(2);
    public MhcProfileLease(string directory) : this(directory, new WindowsMhcNative()) { }
    internal MhcProfileLease(string directory, IMhcProfileNative native, TimeProvider? time = null) =>
        (_store, _native, _time) = (new(directory), native ?? throw new ArgumentNullException(nameof(native)), time ?? TimeProvider.System);

    // Passive UI never enumerates monitors and never creates a record or touches Windows preferences.
    public bool HasObligation => Run(() => Open(_store.Read()), _ => true);
    public string RecordedStatus => Run(() => _store.Read()?.Record switch
    {
        null => "没有待恢复的 MHC2 配置。",
        { Phase: MhcPhase.Closed } => "上次 MHC2 事务已结束；没有待恢复的显示偏好。",
        { Phase: MhcPhase.KeptExternal } => "已按确认保留外部设置并归档原始记录，没有执行系统还原。", 
        { Phase: MhcPhase.Active } r => $"{CleanName(r.Original.Label)}：已记录 MHC2 关联；当前系统状态尚未核对。",
        { } r => $"{CleanName(r.Original.Label)}：上次 MHC2 操作未完成，请显式核对或还原。"
    }, ex => "MHC2 恢复记录不明，已保留原记录并阻止新的应用：" + ex.Message);

    public MhcReview ReviewApply(Mhc2Profile profile) => Review(false, profile);
    public MhcReview ReviewRestore() => Review(true, null);

    // A deliberately separate no-hardware-write exit. A monitor change, unreadable evidence, or our profile
    // still serving as the effective default is not permission to abandon the old responsibility.
    private static bool External(MhcRecord r, MhcSnapshot now) => r.Original.SameDomain(now) && !MhcRules.Known(r, now) &&
        !MhcFile.Same((now.UsePerUser ? now.User : now.System).Default(now.ExtendedMode), r.Profile);
    public MhcReview ReviewKeepExternal()
    {
        var generation = Interlocked.Increment(ref _generation);
        return Run(() =>
        {
            var saved = _store.Read(); if (!Open(saved)) return MhcReview.Fail("没有活动的 MHC2 记录。");
            var r = saved!.Record; var s = Read(r.Profile);
            if (!External(r, s)) return MhcReview.Fail("未识别到可独立保留的外部默认；原配置仍为默认或目标未确认，请使用正常还原。");
            _store.AssertCurrent(saved);
            var seen = DisplayDefault((s.UsePerUser ? s.User : s.System).Default(s.ExtendedMode));
            var message = $"目标：{DisplayTarget(s)}；当前 Windows 用户。\n当前默认：{seen}；作用域：{(s.UsePerUser ? "当前用户" : "系统继承")}。\n保留外部配置仅归档原基线和本次读数、结束本次记录，不还原默认，也不撤去可能剩余的关联、已装文件或用户作用域。";
            return new MhcReview(message, this, s, saved.Digest, r.Profile.Sha256, false, generation, _time.GetTimestamp(), true);
        }, ex => MhcReview.Fail(ex.Message));
    }
    public (bool Success, string Message) KeepExternal(MhcReview review) => Run<(bool, string)>(() =>
    {
        if (review is null || !review.Success || !ReferenceEquals(review.Issuer, this) || !review.Take() || !review.KeepingExternal || !Fresh(review) || review.Sample is null)
            return (false, "缺少对当前外部配置的一次性确认。");
        var saved = _store.Read(); if (!Open(saved) || review.Digest != saved!.Digest) throw new IOException("确认后 MHC2 记录已换代。");
        var r = saved.Record; var now = Read(r.Profile);
        if (!review.Sample.Matches(now) || !External(r, now)) throw MhcRules.Conflict();
        _store.ArchiveAndClose(saved, now, () => Fresh(review) && now.Matches(Read(r.Profile)));
        return (true, $"{CleanName(now.Label)}：已归档原值并保留外部配置；没有改动系统默认、作用域、关联或文件。");
    }, ex => (false, ex.Message), true);
    private MhcReview Review(bool restoring, Mhc2Profile? profile)
    {
        var generation = Interlocked.Increment(ref _generation);
        return Run(() =>
        {
            var saved = _store.Read(); var active = Open(saved) ? saved!.Record : null;
            if (restoring && active is null) return MhcReview.Fail("没有待还原的 MHC2 记录。");
            var p = restoring ? active!.Profile : MhcFile.Proposed((profile ?? throw new ArgumentNullException(nameof(profile))).Sha256);
            if (!restoring && active is not null && (!MhcFile.Same(p, active.Profile) || active.Phase != MhcPhase.Active))
                return MhcReview.Fail("已有 MHC2 恢复责任，请先核对并还原原记录。");
            var s = Read(p);
            if (active is not null && !MhcRules.Known(active, s)) throw MhcRules.Conflict();
            if (restoring) _ = MhcRules.RestoreStep(active!.Original, s, p);
            else if (active is not null && (!MhcRules.SameStored(active.Before, s) || !MhcRules.Applied(s, p))) throw MhcRules.Conflict();
            else if (!MhcRules.EffectiveAlready(s, p)) MhcRules.CanRestoreAfterApply(s, p);
            _store.AssertCurrent(saved);
            var name = restoring ? "已记录的原始 MHC2 ICC" : CleanName(profile!.Name);
            var current = DisplayDefault((s.UsePerUser ? s.User : s.System).Default(s.ExtendedMode));
            var original = restoring ? active!.Original : s;
            var originalDefault = DisplayDefault(original.User.Default(s.ExtendedMode));
            var message = $"目标：{DisplayTarget(s)}；当前 Windows 用户。\n模式：{(s.ExtendedMode ? "扩展颜色" : "标准颜色")}。\n当前：{(s.UsePerUser ? "当前用户" : "系统继承")}，{current}。\n配置：{name}\nSHA-256：{p.Sha256}\n" + (restoring
                ? $"还原本次保存的用户默认（{originalDefault}）、原关联及作用域；原来已有的关联和系统库文件保留。"
                : "仅为此物理显示器选择当前用户的原始 ICC；本操作可能安装配置文件。还原会保留系统库文件，撤回本次更改的默认、作用域及新增关联。");
            return new MhcReview(message, this, s, saved?.Digest, p.Sha256, restoring, generation, _time.GetTimestamp());
        }, ex => MhcReview.Fail(ex.Message));
    }
    public (bool Success, string Message) Apply(MhcReview review, Mhc2Profile profile) => Execute(review, profile, false);
    public (bool Success, string Message) Restore(MhcReview review) => Execute(review, null, true);
    private (bool Success, string Message) Execute(MhcReview review, Mhc2Profile? profile, bool restoring) => Run<(bool, string)>(() =>
    {
        if (review is null || !review.Success || !ReferenceEquals(review.Issuer, this) || !review.Take() || review.KeepingExternal || review.Restoring != restoring || !Fresh(review) || review.Sample is null)
            return (false, "MHC2 确认缺失、过期或已经使用，请重新核对。");
        var saved = _store.Read(); if (saved?.Digest != review.Digest) throw new IOException("确认后 MHC2 记录已换代。");
        var active = Open(saved) ? saved!.Record : null;
        if (restoring && active is null) return (false, "确认的 MHC2 恢复记录已不存在。");
        var p = restoring ? active!.Profile : MhcFile.Proposed((profile ?? throw new ArgumentNullException(nameof(profile))).Sha256);
        if (!StringComparer.OrdinalIgnoreCase.Equals(review.Sha, p.Sha256)) return (false, "确认后所选 ICC 已改变。");
        byte[]? originalBytes = null;
        if (!restoring)
        {
            originalBytes = profile!.CopyOriginal();
            if (originalBytes.Length is < 132 or > 16 * 1024 * 1024 || !MhcFile.Same(p, MhcFile.Proposed(Convert.ToHexString(SHA256.HashData(originalBytes)))))
                return (false, "原文件字节与确认的 MHC2 摘要不符。");
        }
        var now = Read(p);
        if (!Fresh(review) || !review.Sample.Matches(now)) throw MhcRules.Conflict();
        if (active is not null && !MhcRules.Known(active, now)) throw MhcRules.Conflict();
        if (!restoring)
        {
            if (active is not null && (active.Phase != MhcPhase.Active || !MhcFile.Same(active.Profile, p) || !MhcRules.SameStored(active.Before, now) || !MhcRules.Applied(now, p))) throw MhcRules.Conflict();
            if (MhcRules.EffectiveAlready(now, p))
            {
                Confirm(now, p, review, saved);
                return (true, active is null ? "原 ICC 已经是有效默认，未更改系统或取得恢复归属。" : "已核对同一原始 ICC，无需重复应用。");
            }
            MhcRules.CanRestoreAfterApply(now, p);
        }
        else _ = MhcRules.RestoreStep(active!.Original, now, p);
        var r = new MhcRecord(1, restoring ? active!.Id : Guid.NewGuid().ToString("N"), 0, restoring ? MhcPhase.Restoring : MhcPhase.Applying,
            p, restoring ? active!.Original : now, now, null, null);
        var intent = _store.Save(saved, r);
        // Each operation changes at most one of: installation, user scope, user association, active subtype default.
        for (var count = 0; count <= 5; ++count)
        {
            r = intent.Record;
            var step = restoring ? MhcRules.RestoreStep(r.Original, now, p) : MhcRules.ApplyStep(now, p);
            if (step is null)
            {
                if (!(restoring ? MhcRules.Restored(r.Original, now, p) : MhcRules.Applied(now, p))) throw MhcRules.Conflict();
                Confirm(now, p, review, intent);
                _store.Save(intent, r with { Before = now, Phase = restoring ? MhcPhase.Closed : MhcPhase.Active });
                return (true, restoring ? $"{CleanName(now.Label)}：已还原原作用域、关联和默认；系统配置库文件未删除。" : $"{CleanName(now.Label)}：Windows 已回读当前用户的原始 ICC 默认关联；未测量屏幕实际亮度。");
            }
            if (!Fresh(review)) throw new IOException("确认已过期，请重新核对或还原已有记录。");
            var op = step.Value;
            intent = _store.Save(intent, r with { Before = now, Pending = op.Op, Argument = op.File });
            MhcWrite result;
            using (var journalPin = _store.Pin(intent))
            using (var sourcePin = op.Op == MhcOp.Install ? _store.Source(p, originalBytes!) : null)
            {
                if (!Fresh(review) || !now.Matches(Read(p))) throw MhcRules.Conflict();
                result = _native.ChangeChecked(now.Freeze(p.Name), p.Name, op.Op, op.File, sourcePin?.Name, () => Fresh(review));
            }
            var after = Read(p);
            _store.AssertCurrent(intent);
            if (!result.Entered || !result.Accepted || !MhcRules.Effect(intent.Record, after))
            {
                if (!restoring && !result.Entered && r.Original.Matches(now) && now.Matches(after) && after.Matches(Read(p)))
                    _store.Save(intent, r with { Phase = MhcPhase.Closed, Before = after, Pending = null, Argument = null });
                return (false, $"{CleanName(now.Label)}：步骤 {op.Op} 未获 Windows 与完整读回共同确认；已停止后续操作。{result.Detail}");
            }
            intent = _store.Save(intent, intent.Record with { Before = after, Pending = null, Argument = null }); now = after;
        }
        throw new IOException("MHC2 操作未在预定步骤内完成，已保留恢复记录。");
    }, ex => (false, "MHC2 操作未完成：" + ex.Message), true);

    /// <summary>Explicit, read-only verification. An idle, invalid or unknown journal does not probe a monitor.</summary>
    public (bool Success, string Message) Check() => Run<(bool, string)>(() =>
    {
        var saved = _store.Read(); if (!Open(saved)) return (true, "没有待恢复的 MHC2 显示偏好。");
        var r = saved!.Record; var now = Read(r.Profile); _store.AssertCurrent(saved);
        if (!MhcRules.Known(r, now)) throw MhcRules.Conflict();
        if (r.Phase == MhcPhase.Active && MhcRules.SameStored(r.Before, now) && MhcRules.Applied(now, r.Profile)) return (true, $"{CleanName(now.Label)}：用户作用域、默认及关联与已确认的原 ICC 一致。");
        return (false, MhcRules.Restored(r.Original, now, r.Profile) ? "当前读数已回到原设置；请确认还原以结束记录。" : "已识别未完成的 MHC2 步骤；请确认还原，本次核对未写入。");
    }, ex => (false, ex.Message));

    private static bool Open(MhcSaved? s) => s is not null && s.Record.Phase is not (MhcPhase.Closed or MhcPhase.KeptExternal);
    private static string CleanName(string? name)
    {
        // These strings may come from profile text or plug-and-play metadata. Bidi overrides, line controls
        // and invisible separators must not impersonate any other line of the confirmation dialog.
        var clean = new string((name ?? "").Where(c => !char.IsControl(c) && char.GetUnicodeCategory(c) is not
            (System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator)).Take(96).ToArray()).Trim();
        return clean.Length == 0 ? "未命名" : clean;
    }
    private static string DisplayTarget(MhcSnapshot s) { var id = CleanName(s.StableId); return $"{CleanName(s.Label)} · {id[..Math.Min(8, id.Length)]}"; }
    private static string DisplayDefault(MhcFile? f) => f is null ? "无显式默认" : MhcFile.Same(f, MhcFile.Proposed(f.Sha256)) ? $"MHC2 · {f.Sha256[..12]}" : CleanName(f.Name);
    private bool Fresh(MhcReview r)
    {
        var age = _time.GetElapsedTime(r.Issued, _time.GetTimestamp());
        return r.Generation == Volatile.Read(ref _generation) && age >= TimeSpan.Zero && age < Lifetime;
    }
    private MhcSnapshot Read(MhcFile p) => _native.Read(p.Name).Freeze(p.Name);
    private void Confirm(MhcSnapshot expected, MhcFile p, MhcReview review, MhcSaved? saved)
    { if (!expected.Matches(Read(p)) || !Fresh(review)) throw MhcRules.Conflict(); _store.AssertCurrent(saved); }
    private T Run<T>(Func<T> action, Func<Exception, T> failed, bool writer = false)
    { try { return _store.Locked(action, writer); } catch (Exception ex) when (ex is not OutOfMemoryException) { return failed(ex); } }
}
