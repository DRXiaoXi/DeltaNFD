using System.Security.Cryptography;
using DeltaNFD.Services;

namespace DeltaNFD.ColorWorkshop;

/// <summary>One fresh capability per confirmed POST, never inferred from public metadata or reused
/// for a different endpoint/submission. There is no timer, startup recovery, replay or remote listing.</summary>
internal sealed class WorkshopOwnership
{
    private readonly string _root;
    private readonly IWorkshopOwnerProtection _protection;
    internal static WorkshopOwnership Current() => new(AppDataPaths.Root);
    internal WorkshopOwnership(string appDataRoot) : this(appDataRoot, new WorkshopOwnerProtection()) { }
    internal WorkshopOwnership(string appDataRoot, IWorkshopOwnerProtection protection)
    { _root = WorkshopFiles.LocalPath(appDataRoot); _protection = protection; }
    private WorkshopOwnerStore Store(Uri source) => new(_root, source, _protection);

    internal IReadOnlyList<WorkshopOwnerReceipt> List(Uri source)
    {
        var store = Store(source);
        using var rows = Local(store.Read, "本机归属记录未能打开。请使用原 Windows 账户，勿覆盖或移除收据。");
        return rows.Select(x => x.Receipt).OrderByDescending(x => x.SavedUtc).ThenBy(x => x.LocalId, StringComparer.Ordinal).ToArray();
    }

    internal Task<WorkshopEntry> UploadAsync(WorkshopHttp api, WorkshopDraft draft, string publicTitle, CancellationToken cancel)
        => Task.Run(async () =>
    {
        var title = WorkshopRules.Title(publicTitle); var store = Store(api.Source);
        var caps = await api.OwnerCapabilitiesAsync(cancel).ConfigureAwait(false);
        if (!caps.Withdraw || !caps.Receipt) throw new InvalidDataException("此工坊未提供新版自助撤回和私有收据核对接口。未上传方案，请先升级或选择其他工坊。");
        cancel.ThrowIfCancellationRequested();
        using var locked = Local(store.Lock, "未能锁定本机归属库。请检查文件夹权限或稍后重试；没有发送投稿。");
        using var rows = Local(store.Read, "本机归属记录未能打开，未发送投稿。请先核对原账户和收据。");
        if (rows.Any(x => x.Receipt.State == "unconfirmed" && x.Receipt.Kind == draft.Kind && x.Receipt.Sha256 == draft.Sha256 && x.Receipt.Size == draft.Size && x.Receipt.Title == title))
            throw new InvalidDataException("这份方案已有未确认的投稿。请在“我的投稿”核对原记录，未重复提交。");
        if (rows.Count >= WorkshopOwnerStore.EntryCap)
        {
            var terminal = rows.Where(x => x.Receipt.State == "withdrawn").MinBy(x => x.Receipt.SavedUtc);
            if (terminal == null) throw new InvalidDataException("此工坊的本机归属收据已达上限，未上传。仍在使用或尚待核对的凭证均已保留。");
            terminal.Dispose(); rows.Remove(terminal); // Never discard an outstanding credential to make space.
        }
        cancel.ThrowIfCancellationRequested();
        var date = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var fresh = new WorkshopOwnerRow(new(Guid.NewGuid().ToString("N"), store.Source, null, title, draft.Kind, draft.Sha256, draft.Size, date, "unconfirmed", false), RandomNumberGenerator.GetBytes(32));
        rows.Add(fresh);
        Persist(store, rows, "本机未能预存并读回撤回凭证，未发送投稿。请先检查本机收据目录。");
        if (cancel.IsCancellationRequested)
        {
            rows.Remove(fresh); fresh.Dispose(); Persist(store, rows, "投稿尚未发出，但预记录未能清理，请在“我的投稿”核对。"); cancel.ThrowIfCancellationRequested();
        }
        WorkshopEntry entry;
        try { entry = await api.UploadCoreAsync(draft, title, WorkshopRules.Digest(fresh.Key), cancel).ConfigureAwait(false); }
        catch (Exception e) when (Recoverable(e))
        {
            // Even a reverse proxy can lose the origin's successful response. A private read-only
            // reconciliation is the only supported recovery; never re-send the payload from this state.
            throw new InvalidDataException("投稿未取得可验证的归属回执，本机预记录已保留。请在“我的投稿”核对；不会自动重传。");
        }
        Bind(rows, fresh, entry);
        Persist(store, rows, "工坊已返回收件回执，但本机未确认记账完成。请在“我的投稿”核对找回，勿重新上传。");
        return entry;
    }, cancel);

    internal Task<WorkshopOwnerReceipt> CheckAsync(WorkshopHttp api, WorkshopOwnerReceipt receipt, CancellationToken cancel)
        => Task.Run(async () =>
    {
        var store = ForReceipt(api, receipt);
        using var handle = Local(store.Lock, "本机归属库正在使用或不可写，未发送核对请求。");
        using var rows = Local(store.Read, "本机归属收据未能验证，未向工坊发送凭证。");
        var row = Find(rows, receipt); if (row.Receipt.State == "withdrawn") return row.Receipt;
        var caps = await api.OwnerCapabilitiesAsync(cancel).ConfigureAwait(false);
        if (!caps.Receipt) throw new InvalidDataException("此工坊未提供私有收据核对接口。原记录保留，未发送凭证或再次投稿。");
        cancel.ThrowIfCancellationRequested();
        // Only the original exact endpoint receives its key (once per explicit lookup).
        var entry = await api.CheckOwnerWireAsync(row.Key, cancel).ConfigureAwait(false);
        Bind(rows, row, entry);
        Persist(store, rows, "已收到私有核对回执，但本机更新未确认。原记录保留，请先检查存储后重新核对。");
        return row.Receipt;
    }, cancel);

    internal Task WithdrawAsync(WorkshopHttp api, WorkshopOwnerReceipt receipt, CancellationToken cancel) => Task.Run(async () =>
    {
        var store = ForReceipt(api, receipt);
        using var handle = Local(store.Lock, "本机归属库正在使用或不可写，未发出撤回请求。");
        using var rows = Local(store.Read, "本机归属收据未能验证，未发送撤回凭证。");
        var row = Find(rows, receipt); var saved = row.Receipt;
        if (saved.State == "withdrawn") throw new InvalidDataException("这条记录已有明确的撤回回执，没有再次发送请求。");
        if (saved.Id == null || saved.State == "unconfirmed" || saved.WithdrawalUnconfirmed)
            throw new InvalidDataException("请先核对这条投稿的归属与当前状态；尚未发送撤回请求。");
        if (!await api.SupportsOwnerWithdrawalAsync(cancel).ConfigureAwait(false)) throw new InvalidDataException("此工坊未提供自助撤回接口；原记录保留，未发送撤回凭证。");
        cancel.ThrowIfCancellationRequested();
        row.Receipt = saved with { WithdrawalUnconfirmed = true };
        Persist(store, rows, "本机未能预存撤回意图，没有发送撤回请求。");
        if (cancel.IsCancellationRequested)
        {
            row.Receipt = saved; Persist(store, rows, "撤回请求尚未发送，但本地记录未确认，请先核对。"); cancel.ThrowIfCancellationRequested();
        }
        try { await api.WithdrawWireAsync(saved.Id, row.Key, cancel).ConfigureAwait(false); }
        catch (Exception e) when (Recoverable(e))
        { throw new InvalidDataException("没有取得与该分享码匹配的明确撤回回执。未找到、已删除、网络中断或凭证不符均不代表本次成功；本机保留记录，请核对状态。"); }
        row.Receipt = saved with { State = "withdrawn", WithdrawalUnconfirmed = false }; row.Dispose();
        // Once the origin has positively answered, finish the local commit even if its UI just left.
        Persist(store, rows, "工坊已确认撤回，但本机记账未确认。请保留原记录并核对；后续的未找到响应本身不证明撤回成功。");
    }, cancel);

    private WorkshopOwnerStore ForReceipt(WorkshopHttp api, WorkshopOwnerReceipt supplied)
    {
        if (supplied.Source?.AbsoluteUri != api.Source.AbsoluteUri || !WorkshopRules.Hex(supplied.LocalId,32))
            throw new InvalidDataException("这条本机收据不属于当前完整工坊地址；未向该地址发送凭证。");
        return Store(api.Source);
    }
    private static WorkshopOwnerRow Find(WorkshopOwnerRows rows, WorkshopOwnerReceipt expected)
    {
        var row = rows.SingleOrDefault(x => x.Receipt.LocalId == expected.LocalId);
        // Match the exact immutable snapshot the user selected, not just its local or public id.
        if (row == null || row.Receipt != expected) throw new InvalidDataException("本机收据已变化或缺失。请刷新“我的投稿”并重新确认，没有代用其他投稿的凭证。");
        return row;
    }
    private static void Bind(WorkshopOwnerRows rows, WorkshopOwnerRow row, WorkshopEntry entry)
    {
        var r = row.Receipt;
        if (r.Source.AbsoluteUri != entry.Source.AbsoluteUri || r.Id != null && r.Id != entry.Id || r.Kind != entry.Kind ||
            r.Title != entry.Title || r.Sha256 != entry.Sha256 || r.Size != entry.Size || entry.State is not ("pending" or "published") ||
            rows.Any(x => !ReferenceEquals(x, row) && x.Receipt.Id == entry.Id))
            throw new InvalidDataException("工坊回执与原投稿不符，未绑定其他投稿或认定成功。请保留原记录并核对。");
        row.Receipt = r with { Id = entry.Id, State = entry.State, WithdrawalUnconfirmed = false };
    }
    private static bool Recoverable(Exception e) => e is not (OutOfMemoryException or AccessViolationException);
    // Never propagate native, ACL, path, raw HTTP or codec detail (including inner exceptions) into the UI/log path.
    private static T Local<T>(Func<T> action, string message)
    { try { return action(); } catch (Exception e) when (Recoverable(e)) { throw new InvalidDataException(message); } }
    private static void Persist(WorkshopOwnerStore store, WorkshopOwnerRows rows, string message) => Local(() => { store.Save(rows); return true; }, message);
}
