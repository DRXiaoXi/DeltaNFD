using DeltaNFD.ColorStudio;
using DeltaNFD.DisplayNative;

namespace DeltaNFD.Services;

internal sealed partial class ColorDisplayWorkspace
{
    private readonly MhcProfileLease _mhc;
    private const string NativeOwnsOutput = "原生 ICC 配置有待还原的记录。请先在「ICC 调色」核对或还原 Windows 配置，再使用 SDR 桌面曲线。";

    // Passive properties only inspect application records. Opening a page must neither enumerate monitors
    // nor install, associate or replay a profile, even after a crash or an externally changed default.
    internal bool HasNativeObligation => _mhc.HasObligation;
    internal bool CanApplyNativeProfile => Allowed(() => !IsBusy && NativeDenied(restore: false) is null);
    internal bool CanRestoreNativeProfile => Allowed(() => !IsBusy && HasNativeObligation && NativeDenied(restore: true) is null);
    internal string NativeProfileStatus
    {
        get
        {
            try
            {
                string? reason = NativeDenied(restore: HasNativeObligation);
                var recorded = _mhc.RecordedStatus;
                return reason is null ? recorded : recorded + "\n" + reason;
            }
            catch (Exception ex) { return "原生 ICC 状态待核对：" + ex.Message; }
        }
    }

    private string? NativeDenied(bool restore)
    {
        if (Volatile.Read(ref _transition) != 0) return "正在切换帧格，请稍后再试。";
        if (_resolutionActive()) return "请先还原临时分辨率，再更改显示器的 Windows 配置。";
        if (_lease.Owner != null) return "请先在「应用与还原」还原或核对原有的 SDR 桌面曲线，以免两种校准叠加。";
        if (restore) return null;
        if (_blocked()) return "当前正在交接或恢复，请完成后再设置 Windows 配置。";
        if (_frameActive()) return "请先停用帧格，再为显示器设置原生 ICC。";
        if (HasNativeObligation) return "请先核对并还原上次的 Windows 配置，再选择新的默认项。";
        if (Volatile.Read(ref _rule) is null) return FollowStatus;
        if (FollowColor) return "请先在「应用与还原」关闭「同步校准曲线到帧格」，再设置原生 ICC。";
        return null;
    }

    private async Task<MhcReview> ReviewNativeAsync(Func<MhcReview> review, bool restore)
    {
        MhcReview? ticket = null;
        var result = await ExecuteAsync(() =>
        {
            if (!restore) ReloadRule();
            if (NativeDenied(restore) is { } denied) return (false, denied);
            ticket = review();
            return (ticket.Success, ticket.Message);
        }, userAction: true, nativeProfile: true).ConfigureAwait(false);
        return result.Success && ticket != null ? ticket : MhcReview.Fail(result.Message);
    }
    internal Task<MhcReview> ReviewNativeApplyAsync(Mhc2Profile profile) => ReviewNativeAsync(() => _mhc.ReviewApply(profile), restore: false);
    internal Task<MhcReview> ReviewNativeRestoreAsync() => ReviewNativeAsync(_mhc.ReviewRestore, restore: true);
    internal Task<MhcReview> ReviewNativeKeepExternalAsync() => ReviewNativeAsync(_mhc.ReviewKeepExternal, restore: true);

    internal async Task<string> ApplyNativeAsync(MhcReview review, Mhc2Profile profile) => (await ExecuteAsync(() =>
    {
        ReloadRule();
        if (NativeDenied(restore: false) is { } denied) return (false, denied);
        return _mhc.Apply(review, profile);
    }, userAction: true, nativeProfile: true).ConfigureAwait(false)).Message;
    internal async Task<string> RestoreNativeAsync(MhcReview review) => (await ExecuteAsync(() =>
        NativeDenied(restore: true) is { } denied ? (false, denied) : _mhc.Restore(review),
        userAction: true, nativeProfile: true).ConfigureAwait(false)).Message;
    internal async Task<string> KeepNativeExternalAsync(MhcReview review) => (await ExecuteAsync(() =>
        NativeDenied(restore: true) is { } denied ? (false, denied) : _mhc.KeepExternal(review),
        userAction: true, nativeProfile: true).ConfigureAwait(false)).Message;
    internal async Task<string> CheckNativeAsync() => (await ExecuteAsync(_mhc.Check, userAction: true, nativeProfile: true).ConfigureAwait(false)).Message;
}
