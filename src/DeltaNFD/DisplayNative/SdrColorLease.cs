using System.Buffers.Binary;
using System.Security.Cryptography;

namespace DeltaNFD.DisplayNative;

/// <summary>Read-only confirmation of one physical monitor, its current output route and its exact LUT.</summary>
public sealed class SdrColorTarget
{
    internal SdrColorTarget(SdrSample sample, string scope, long time) => (Sample, Scope, Issued) = (sample, scope, time);
    internal SdrSample Sample { get; }
    internal string Scope { get; }
    internal long Issued { get; }
    public string StableId => Sample.Route.StableId;
    public string Label => Sample.Route.Label;
}

/// <summary>A manual restore confirmation bound to a particular journal revision, owner and live target sample.</summary>
public readonly struct SdrRestoreToken
{
    private readonly string? _owner;
    internal SdrRestoreToken(string owner, string journal, SdrColorTarget target) => (_owner, Journal, BoundTarget) = (owner, journal, target);
    public string Owner => _owner ?? "";
    public SdrColorTarget Target => BoundTarget ?? throw new InvalidOperationException("缺少还原确认目标。");
    internal SdrColorTarget? BoundTarget { get; }
    internal string? Journal { get; }
}

/// <summary>Short-lived confirmation of the exact external reading; it grants no permission to write a display.</summary>
public sealed class SdrExternalStateToken
{
    internal SdrExternalStateToken(string owner, string journal, SdrColorTarget target) => (Owner, Journal, Target) = (owner, journal, target);
    public string Owner { get; }
    public SdrColorTarget Target { get; }
    internal string Journal { get; }
}

internal sealed record SdrRoute(string StableId, string Guard, string GdiName, string Label);
internal sealed record SdrSample(SdrRoute Route, ushort[] Rgb)
{
    internal bool Matches(SdrSample other) => Route.StableId == other.Route.StableId && Route.Guard == other.Route.Guard &&
        string.Equals(Route.GdiName, other.Route.GdiName, StringComparison.OrdinalIgnoreCase) && SdrColorLease.Equal(Rgb, other.Rgb);
}
internal readonly record struct SdrWriteResult(bool Entered, bool Accepted, string Detail);
internal interface ISdrDisplay
{
    SdrSample Read();
    // An Entered=false result specifically certifies that the setter was never invoked.
    // Any exception from an entered setter leaves the persisted write intent in force.
    SdrWriteResult SetChecked(SdrSample expected, ushort[] requested);
    SdrWriteResult SetChecked(SdrSample expected, ushort[] requested, Func<bool> confirmationIsCurrent) =>
        confirmationIsCurrent() ? SetChecked(expected, requested) : new(false, false, "玩家确认已过期。");
}

/// <summary>Opt-in, primary SDR output calibration. Does not associate/install ICC profiles or alter a game's rendering.</summary>
public sealed class SdrColorLease
{
    public const string ManualOwner = "manual", FrameOwner = "frame", UnknownOwner = "unknown";
    private readonly SdrJournal _store;
    private readonly ISdrDisplay _display;
    private readonly TimeProvider _time;

    public SdrColorLease(string dataDirectory) : this(dataDirectory, new WindowsSdrDisplay(), TimeProvider.System) { }
    internal SdrColorLease(string dataDirectory, ISdrDisplay display, TimeProvider? time = null) =>
        (_store, _display, _time) = (new SdrJournal(dataDirectory), display, time ?? TimeProvider.System);

    /// <summary>Only the journal is read. Null = no open responsibility; unknown = busy, damaged or unreadable.</summary>
    public string? Owner => Locked(() => Live(_store.Read())?.Owner, _ => UnknownOwner);

    /// <summary>Use for passive UI; never opens a display. This describes responsibility, not the current output.</summary>
    public (bool Success, string Message) RecordedStatus() => Operation(() =>
    {
        var saved = _store.Read();
        var record = Live(saved);
        return record is null ? Idle(saved) :
            (record.Phase == SdrPhase.Active, $"{record.Label}：{OwnerName(record.Owner)}{(record.Phase == SdrPhase.Active ? "已保存恢复记录（尚未核对当前输出）" : "有待核对的校准事务")}。");
    });

    /// <summary>Explicit read-only check. A missing journal never triggers display enumeration.</summary>
    public (bool Success, string Message) Status() => Operation(() =>
    {
        var saved = _store.Read();
        var record = Live(saved);
        if (record is null) return Idle(saved);
        var now = Read();
        _store.AssertUnchanged(saved);
        RequireSamePhysical(record, now);
        if (Equal(now.Rgb, record.Original)) return (false, $"{record.Label}：读数已是原三通道值；请用{OwnerName(record.Owner)}恢复入口核对并结束记录。");
        if (now.Route.Guard != record.Guard || !PlausiblyOwned(record, now.Rgb)) return Conflict(record);
        return record.Phase == SdrPhase.Active
            ? (true, $"{record.Label}：当前 3 × 256 项与{OwnerName(record.Owner)}校准逐项一致。")
            : (false, $"{record.Label}：上次操作未完成；已保留原始读数。请核对后重试或恢复。");
    });

    public (bool Success, string Message, SdrColorTarget? Target) InspectPrimary() => Locked<(bool, string, SdrColorTarget?)>(() =>
    {
        _ = _store.Read(); // An unreadable journal is not a clean slate.
        var sample = Read();
        return (true, $"{sample.Route.Label}：单一活动物理主屏，SDR 输出。", new(sample, _store.Scope, _time.GetTimestamp()));
    }, ex => (false, Failure(ex), null));

    public (bool Success, string Message) Apply(ushort[] rgb, string owner) => ApplyCore(rgb, owner, null);
    public (bool Success, string Message) Apply(ushort[] rgb, string owner, SdrColorTarget expected) =>
        expected is null ? (false, "缺少用于确认主屏身份的读数。") : ApplyCore(rgb, owner, expected);

    private (bool, string) ApplyCore(ushort[] rgb, string owner, SdrColorTarget? expected) => Operation(() =>
    {
        RequireOwner(owner);
        if (rgb is not { Length: 768 }) return (false, "校准曲线必须依次包含红、绿、蓝三组各 256 项。");
        var wanted = (ushort[])rgb.Clone();
        ValidateCurve(wanted);
        var saved = _store.Read();
        var prior = Live(saved);
        if (prior is not null && prior.Owner != owner) return OtherOwner(prior);
        if (prior?.Phase == SdrPhase.Restoring) return (false, "此前的恢复尚待核对；请先重试恢复。");
        if (expected is not null && !Fresh(expected)) return (false, "主屏确认已过期，请重新检查目标后再应用。");
        var now = Read();
        if (expected is not null && (!Fresh(expected) || !expected.Sample.Matches(now))) return (false, "确认已过期，或主屏身份、显示环境、校准读数已变，本次未写入。");
        if (prior is not null)
        {
            RequireSamePhysical(prior, now);
            if (prior.Phase == SdrPhase.Active && Equal(prior.Original, now.Rgb))
                return (false, "当前已是原始读数，请先通过原归属的恢复入口结束旧记录，再应用新校准。");
            if (now.Route.Guard != prior.Guard || !PlausiblyOwned(prior, now.Rgb)) return Conflict(prior);
            if (prior.Phase == SdrPhase.Applying && !Equal(wanted, prior.Desired))
                return (false, "上次应用尚未核对；请用原曲线重试，或先恢复原始读数。");
        }
        if (Equal(wanted, now.Rgb))
        {
            Confirm(now);
            if (expected != null && !Fresh(expected)) return (false, "校准确认已过期，请重新核对。");
            _store.AssertUnchanged(saved);
            if (prior is null) return (true, $"{now.Route.Label}：原读数已与所选曲线一致；未写入，也未取得恢复归属。");
            if (Equal(wanted, prior.Original)) return End(saved!, prior, now);
            if (prior.Phase != SdrPhase.Active) _store.Save(saved, prior with { Phase = SdrPhase.Active });
            return (true, $"{now.Route.Label}：所选校准已逐项核实，没有重复写入。");
        }
        var next = new SdrRecord(1, prior?.Id ?? Guid.NewGuid().ToString("N"), owner, SdrPhase.Applying,
            now.Route.StableId, now.Route.Guard, now.Route.Label, prior?.Original ?? now.Rgb, now.Rgb, wanted, null);
        return Write(saved, next, now, wanted, restoring: false, expected);
    });

    /// <summary>Review the particular open lease, before showing a destructive-action confirmation.</summary>
    public (bool Success, string Message, SdrRestoreToken? Token) InspectRestore(string owner) => Locked<(bool, string, SdrRestoreToken?)>(() =>
    {
        RequireOwner(owner);
        var saved = _store.Read();
        var record = Live(saved);
        if (record is null || record.Owner != owner) return (false, "没有与此归属匹配的恢复记录。", null);
        var now = Read();
        RequireSamePhysical(record, now);
        var atOriginal = Equal(record.Original, now.Rgb);
        if (!atOriginal && (now.Route.Guard != record.Guard || !PlausiblyOwned(record, now.Rgb)))
            return (false, Conflict(record).Item2, null);
        _store.AssertUnchanged(saved);
        var token = new SdrRestoreToken(owner, saved!.Digest, new(now, _store.Scope, _time.GetTimestamp()));
        return (true, $"目标：{record.Label}\n归属：{OwnerName(owner)}。" + (atOriginal
            ? "当前已是原值，确认后仅复核并结束本次记录。" : "确认后将恢复本次保存的红、绿、蓝各 256 项原始值。"), token);
    }, ex => (false, Failure(ex), null));

    /// <summary>Null means manual only. For a user-facing dialog use the reviewed-token overload; immediate owner cleanup need not show a dialog.</summary>
    public (bool Success, string Message) Restore(string? owner) => RestoreCore(owner ?? ManualOwner, null);
    public (bool Success, string Message) Restore(SdrRestoreToken token) => RestoreCore(token.Owner, token);
    private (bool Success, string Message) RestoreCore(string owner, SdrRestoreToken? receipt) => Operation(() =>
    {
        var bound = receipt?.BoundTarget;
        if (receipt.HasValue && (bound is null || !Fresh(bound))) return (false, "还原确认无效或已过期，请重新核对。");
        RequireOwner(owner);
        var saved = _store.Read();
        var record = Live(saved);
        if (receipt.HasValue && (record is null || record.Owner != owner || saved!.Digest != receipt.Value.Journal))
            return (false, "确认期间恢复记录或归属已换代，没有释放新记录。");
        if (record is null) return (true, "没有待恢复的 SDR 校准记录，未写入显示器。");
        if (record.Owner != owner) return OtherOwner(record);
        var now = Read();
        RequireSamePhysical(record, now);
        if (bound != null && (!Fresh(bound) || !bound.Sample.Matches(now))) return (false, "还原确认后目标、环境或曲线已变化，原记录仍保留。");
        if (Equal(now.Rgb, record.Original))
        {
            Confirm(now);
            if (bound != null && !Fresh(bound)) return (false, "还原确认已过期，原记录仍保留。");
            return End(saved!, record, now);
        }
        if (now.Route.Guard != record.Guard || !PlausiblyOwned(record, now.Rgb)) return Conflict(record);
        return Write(saved, record with { Phase = SdrPhase.Restoring, Before = now.Rgb }, now, record.Original, restoring: true, bound);
    });

    /// <summary>Only offers a separate no-hardware-write exit when the live owner/physical target and conflict can be identified.</summary>
    public (bool Success, string Message, SdrExternalStateToken? Token) InspectExternalChange(string owner) => Locked<(bool, string, SdrExternalStateToken?)>(() =>
    {
        RequireOwner(owner);
        var saved = _store.Read();
        var record = Live(saved);
        if (record is null || record.Owner != owner) return (false, "没有匹配此归属的待处理记录。", null);
        var now = Read();
        RequireSamePhysical(record, now);
        if (!External(record, now)) return (false, "当前读数仍可由正常恢复处理，请使用原恢复入口。", null);
        var token = new SdrExternalStateToken(owner, saved!.Digest, new(now, _store.Scope, _time.GetTimestamp()));
        return (true, $"{record.Label} 的显示环境或读数与记录不同。保留当前状态将只归档{OwnerName(owner)}记录，不会恢复原曲线。", token);
    }, ex => (false, Failure(ex), null));

    public (bool Success, string Message) KeepExternalState(SdrExternalStateToken token) => Operation(() =>
    {
        if (token is null || !Fresh(token.Target)) return (false, "外部读数的确认已过期，请重新核对。");
        var saved = _store.Read();
        var record = Live(saved);
        if (record is null || saved!.Digest != token.Journal || record.Owner != token.Owner)
            return (false, "恢复记录或归属已变化，本次未归档。");
        var now = Read();
        RequireSamePhysical(record, now);
        if (!External(record, now) || !token.Target.Sample.Matches(now)) return (false, "确认后显示状态已变化，本次未归档。");
        Confirm(now);
        if (!Fresh(token.Target)) return (false, "外部状态确认已过期，记录仍保留。");
        var kept = record with { Phase = SdrPhase.KeptExternal, Receipt = RampDigest(now.Rgb) };
        _store.ArchiveAndClose(saved, kept);
        return (true, $"{record.Label}：已保留玩家确认的当前状态，只归档了恢复记录；未写显示器，不代表恢复了原曲线。");
    });

    private (bool, string) Write(SdrSaved? previous, SdrRecord intent, SdrSample before, ushort[] requested, bool restoring, SdrColorTarget? confirmation)
    {
        // The original values and attempted values must be durably readable BEFORE crossing the native write boundary.
        var journal = _store.Save(previous, intent);
        SdrWriteResult result;
        using (var pin = _store.Pin(journal))
            result = _display.SetChecked(before, requested, () => confirmation == null || Fresh(confirmation));
        if (!result.Entered)
        {
            // Proven not entered, so do not adopt a concurrent external write, even one equal to the requested curve.
            _store.Save(journal, previous?.Record ?? intent with { Phase = SdrPhase.NotWritten });
            return (false, "写前复核未通过，本次未写显示器：" + result.Detail);
        }
        var after = Read();
        if (after.Route.StableId != before.Route.StableId || after.Route.Guard != before.Route.Guard || !Equal(after.Rgb, requested))
            return (false, $"{intent.Label}：调用后身份、环境或三通道读数不符，已保留恢复记录；未强制回写。{result.Detail}");
        Confirm(after);
        // FALSE can still change the device. Do not treat a false return as no-write or as a clean success.
        if (!result.Accepted) return (false, $"{intent.Label}：Windows 报告失败，但已回读到目标值；保留记录，请明确核对或恢复。{result.Detail}");
        if (restoring || Equal(requested, intent.Original)) return End(journal, intent, after);
        _store.Save(journal, intent with { Phase = SdrPhase.Active });
        return (true, $"{intent.Label}：已应用 SDR 输出校准，3 × 256 项回读一致；原始三通道值已保存。");
    }

    private (bool, string) End(SdrSaved journal, SdrRecord record, SdrSample now)
    {
        if (record.StableId != now.Route.StableId || !Equal(now.Rgb, record.Original)) throw new InvalidDataException("原始校准尚未逐项核实。");
        _store.Save(journal, record with { Phase = SdrPhase.Restored });
        return (true, $"{record.Label}：原始红、绿、蓝各 256 项已逐项核实，恢复记录已结束。");
    }

    private SdrSample Read()
    {
        var result = _display.Read();
        ValidateCurve(result.Rgb);
        return result;
    }
    private void Confirm(SdrSample expected)
    {
        if (!Read().Matches(expected)) throw new InvalidOperationException("连续读取的主屏身份、环境或校准值不同；请待显示稳定后重试。");
    }
    private bool Fresh(SdrColorTarget target)
    {
        var age = _time.GetElapsedTime(target.Issued);
        return target.Scope == _store.Scope && age >= TimeSpan.Zero && age <= TimeSpan.FromSeconds(60);
    }
    private static (bool, string) Idle(SdrSaved? saved) => saved?.Record.Phase == SdrPhase.KeptExternal
        ? (true, "没有待处理的校准；上次选择了保留外部状态，只归档记录，未还原原曲线。")
        : (true, "没有待恢复的 SDR 校准记录。");
    private static SdrRecord? Live(SdrSaved? saved) => saved?.Record is { Phase: SdrPhase.Applying or SdrPhase.Active or SdrPhase.Restoring } r ? r : null;
    private static bool PlausiblyOwned(SdrRecord r, ushort[] actual) => r.Phase switch
    {
        SdrPhase.Applying => Equal(actual, r.Before) || Equal(actual, r.Desired),
        SdrPhase.Restoring => Equal(actual, r.Before),
        SdrPhase.Active => Equal(actual, r.Desired),
        _ => false,
    };
    private static bool External(SdrRecord r, SdrSample now) => !Equal(r.Original, now.Rgb) && (r.Guard != now.Route.Guard || !PlausiblyOwned(r, now.Rgb));
    private static void RequireSamePhysical(SdrRecord r, SdrSample now)
    {
        if (r.StableId != now.Route.StableId) throw new InvalidOperationException($"不是原记录的{r.Label}；请接回原物理主屏，其他显示器保持不动。");
    }
    private static (bool, string) Conflict(SdrRecord r) => (false, $"{r.Label} 的输出环境或校准已发生外部变化；保留原记录，未覆盖当前值。可重新核对，或明确选择保留当前状态。");
    private static (bool, string) OtherOwner(SdrRecord r) => (false, $"校准由{OwnerName(r.Owner)}持有；请使用对应的恢复入口。");
    internal static string OwnerName(string owner) => owner == ManualOwner ? "手动" : "帧格";
    internal static void RequireOwner(string owner)
    {
        if (owner is not (ManualOwner or FrameOwner)) throw new ArgumentException("校准归属必须为手动或帧格。");
    }
    internal static void ValidateCurve(ushort[]? curve)
    {
        if (curve is not { Length: 768 }) throw new InvalidDataException("三通道校准读数长度不符。");
        for (var start = 0; start < 768; start += 256)
        {
            if (curve[start + 255] - curve[start] < 8192) throw new InvalidDataException("校准通道的亮度范围过小，未将其作为可还原的 SDR 曲线。");
            for (var i = start + 1; i < start + 256; i++)
                if (curve[i] < curve[i - 1]) throw new InvalidDataException("校准通道不是可确认的单调曲线。");
        }
    }
    internal static bool Equal(ushort[] a, ushort[] b) => a.AsSpan().SequenceEqual(b);
    internal static string RampDigest(ushort[] rgb)
    {
        var bytes = new byte[rgb.Length * 2];
        for (int i = 0; i < rgb.Length; ++i) BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(i * 2, 2), rgb[i]);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }
    private (bool Success, string Message) Operation(Func<(bool, string)> action) => Locked(action, ex => (false, Failure(ex)));
    private T Locked<T>(Func<T> run, Func<Exception, T> failed)
    {
        try { return _store.Exclusive(run); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return failed(ex); }
    }
    private static string Failure(Exception ex) => "校准未确认，请保留原记录并核对：" + ex.Message;
}
