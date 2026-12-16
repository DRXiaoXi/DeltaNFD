using DeltaNFD.DisplayNative;
using DeltaNFD.DisplayTools;
using DeltaNFD.Services.Backends;

namespace DeltaNFD.Services;

/// <summary>Editing and proofing never enter this class. Only an explicit button or a real frame transition changes an output.</summary>
internal sealed partial class ColorDisplayWorkspace
{
    private static readonly Lazy<ColorDisplayWorkspace> Instance = new(() => new(Path.Combine(AppDataPaths.Root, "ColorDisplay")));
    internal static ColorDisplayWorkspace Shared => Instance.Value;
    private readonly SdrColorLease _lease;
    private readonly ColorFollowStore _settings;
    private readonly SemaphoreSlim _serial = new(1, 1);
    private readonly Func<bool> _frameActive, _blocked, _resolutionActive;
    private ColorFollowRule? _rule;
    private string _prefError = "", _status = "";
    private int _transition;
    internal event Action? Changed;

    internal ColorDisplayWorkspace(string path, SdrColorLease? lease = null, Func<bool>? frameActive = null, Func<bool>? blocked = null,
        Func<bool>? resolutionActive = null, MhcProfileLease? nativeProfiles = null)
    {
        _lease = lease ?? new(path); _settings = new(path); _mhc = nativeProfiles ?? new(path);
        _frameActive = frameActive ?? (() => AppSettingsStore.ReadRequired().FrameModeActive);
        _blocked = blocked ?? (() => OfflineModeGuard.BlocksNormalAutomation);
        _resolutionActive = resolutionActive ?? (() => ScreenResolution.HasOutstanding);
        ReloadRule(); // Only product data; no system display probe during navigation.
    }
    private void ReloadRule()
    {
        try { Volatile.Write(ref _rule, _settings.Read()); Volatile.Write(ref _prefError, ""); }
        catch (Exception ex) { Volatile.Write(ref _rule, null); Volatile.Write(ref _prefError, "联动快照待核对：" + ex.Message); }
    }
    internal bool FollowColor => Volatile.Read(ref _rule)?.Enabled == true;
    internal string FollowStatus => Volatile.Read(ref _rule) is { Enabled: true } r
        ? "已同步 · " + r.DisplayLabel + "。在「一键帧格」里控制是否使用；修改草稿不会替换这份快照。" : Volatile.Read(ref _prefError) is { Length: > 0 } err ? err : "尚未同步到帧格；修改草稿不会改变屏幕。";
    // This is a temporary desktop ramp, not the persistent per-user Windows profile association.
    // An installed profile must not force a resident process, hold up shutdown or be undone on exit.
    internal bool HasColorObligation => _lease.Owner != null;
    internal bool IsBusy => _serial.CurrentCount == 0 || Volatile.Read(ref _transition) != 0;
    internal bool CanEditFollow => Allowed(() => !IsBusy && !_blocked() && !_frameActive() && (FollowColor || !HasNativeObligation));
    internal bool CanApplyColor => Allowed(() => !IsBusy && !_blocked() && !_resolutionActive() && !HasNativeObligation && (_lease.Owner is null or SdrColorLease.ManualOwner));
    internal bool CanRestoreColor => !IsBusy && HasColorObligation;
    private static bool Allowed(Func<bool> read) { try { return read(); } catch { return false; } }
    internal string ColorStatus => Volatile.Read(ref _status) is { Length: > 0 } text ? text : _lease.Owner switch
    {
        null => "没有本工具待还原的屏幕校准。", SdrColorLease.ManualOwner => "有手动校准记录，可核对或还原。",
        SdrColorLease.FrameOwner => "有帧格校准记录，可核对或还原。", _ => "校准记录待核对；未推断屏幕状态。"
    };
    internal void Transition(bool inProgress) { Volatile.Write(ref _transition, inProgress ? 1 : 0); Notify(); }

    // Transition(true) already prevents new follow edits. Let an editor admitted before that flag finish
    // publishing its rule before the caller checks consent. Color operations do not acquire _modeTransition;
    // this caller owns no display-output gate and holds no color lock while reading the preferences.
    internal async Task DrainBeforeFollowReviewAsync()
    {
        await _serial.WaitAsync().ConfigureAwait(false);
        _serial.Release();
    }

    private void Notify()
    {
        if (Changed is not { } handlers) return;
        foreach (Action a in handlers.GetInvocationList())
            try { a(); } catch (Exception ex) { Log.Warn("颜色状态通知：" + ex.Message); }
    }
    private void SetStatus(string value) { if (value.Length != 0) Volatile.Write(ref _status, value); }

    // This action saves a fixed recipe, bound to the display seen when it was saved. It does not install, associate or apply an ICC.
    internal string ConfigureColorFollow(bool enable, ushort[] ramp, SdrColorTarget? expected = null)
    {
        if (!_serial.Wait(0)) return "显示操作正在进行，请稍后保存。";
        try
        {
            using var gate = BackendOperationGate.EnterStart();
            if (_blocked() || _frameActive() || Volatile.Read(ref _transition) != 0) return "请在帧格停用且恢复完成后设置联动。";
            var id = ""; var label = "";
            if (enable)
            {
                if (HasNativeObligation) return NativeOwnsOutput;
                ramp = (ushort[])ramp.Clone(); ColorFollowStore.ValidateRamp(ramp);
                var inspection = _lease.InspectPrimary();
                if (!inspection.Success || inspection.Target is null) return inspection.Message;
                if (expected != null && (inspection.Target.StableId != expected.StableId || inspection.Target.Scope != expected.Scope)) return "确认期间主屏已变更，未保存联动。";
                id = inspection.Target.StableId; label = inspection.Target.Label;
            }
            _settings.Save(enable, id, label, ramp); ReloadRule();
            if (_rule is null) return FollowStatus;
            return enable ? "已保存并同步「" + label + "」的校准曲线，可在帧格页单独开关。" : "已取消同步；手动校准保持不变。";
        }
        catch (Exception ex) { return "校准联动未保存：" + ex.Message; }
        finally { _serial.Release(); Notify(); }
    }

    internal async Task<(bool Success, string Message, SdrColorTarget? Target)> ReviewTargetAsync()
    {
        SdrColorTarget? target = null;
        var result = await ExecuteAsync(() =>
        {
            if (_blocked() || Volatile.Read(ref _transition) != 0) return (false, "当前正在交接或切换帧格。");
            if (HasNativeObligation) return (false, NativeOwnsOutput);
            var inspection = _lease.InspectPrimary(); target = inspection.Target;
            return (inspection.Success, inspection.Message);
        }, userAction: true);
        return (result.Success, result.Message, target);
    }
    internal async Task<string> ApplyColorAsync(ushort[] ramp, SdrColorTarget? expected = null)
    {
        if (ramp is not { Length: 768 }) return "校准数据格式不正确。";
        var fixedRamp = (ushort[])ramp.Clone();
        var r = await ExecuteAsync(() =>
        {
            if (_blocked() || Volatile.Read(ref _transition) != 0) return (false, "当前正在交接、恢复或切换帧格，未应用颜色。");
            if (_resolutionActive()) return (false, "临时分辨率正在使用。两项需并用时，请先还原临时分辨率，再将两项同步到帧格，并在帧格页开启对应开关。");
            if (HasNativeObligation) return (false, NativeOwnsOutput);
            ColorFollowStore.ValidateRamp(fixedRamp);
            if (_lease.Owner is not (null or SdrColorLease.ManualOwner)) return (false, "请先核对或还原现有的帧格校准记录。");
            return expected == null ? _lease.Apply(fixedRamp, SdrColorLease.ManualOwner) : _lease.Apply(fixedRamp, SdrColorLease.ManualOwner, expected);
        }, userAction: true); return r.Message;
    }
    internal async Task<string> RestoreColorAsync() => (await ExecuteAsync(() => Volatile.Read(ref _transition) != 0
        ? (false, "请等待帧格切换完成。") : RestoreCore(null), userAction: true)).Message;
    internal async Task<(bool Success, string Message, SdrRestoreToken? Token)> ReviewRestoreAsync()
    {
        SdrRestoreToken? token = null;
        var result = await ExecuteAsync(() =>
        {
            if (Volatile.Read(ref _transition) != 0) return (false, "请等待帧格切换完成。");
            var owner = _lease.Owner;
            if (owner is not (SdrColorLease.ManualOwner or SdrColorLease.FrameOwner)) return (false, "没有可核对归属的校准记录。");
            var review = _lease.InspectRestore(owner); token = review.Token; return (review.Success, review.Message);
        }, userAction: true);
        return (result.Success, result.Message, token);
    }
    internal async Task<string> RestoreColorAsync(SdrRestoreToken reviewed) => (await ExecuteAsync(() => Volatile.Read(ref _transition) != 0
        ? (false, "帧格状态已变化，请重新核对。") : _lease.Restore(reviewed), userAction: true)).Message;
    internal async Task<string> CheckColorAsync() => (await ExecuteAsync(_lease.Status, userAction: true)).Message;

    internal async Task<(bool Success, string Message, SdrExternalStateToken? Token)> ReviewExternalAsync()
    {
        SdrExternalStateToken? token = null;
        var result = await ExecuteAsync(() =>
        {
            if (Volatile.Read(ref _transition) != 0) return (false, "请等待帧格切换完成。");
            var owner = _lease.Owner;
            if (owner is not (SdrColorLease.FrameOwner or SdrColorLease.ManualOwner)) return (false, "没有可复核归属的校准记录。");
            var review = _lease.InspectExternalChange(owner); token = review.Token; return (review.Success, review.Message);
        }, userAction: true);
        return (result.Success, result.Message, token);
    }
    internal async Task<string> KeepExternalAsync(SdrExternalStateToken token) => (await ExecuteAsync(() => Volatile.Read(ref _transition) != 0
        ? (false, "帧格状态已变化，请重新核对。") : _lease.KeepExternalState(token), userAction: true)).Message;

    private (bool Success, string Message) RestoreCore(string? onlyOwner)
    {
        var owner = _lease.Owner;
        if (owner == null) return (true, onlyOwner == null ? "没有本工具待还原的校准。" : "");
        if (owner == SdrColorLease.UnknownOwner) return (false, "未能读取校准责任；请在「颜色与显示」中核对，未改动屏幕。");
        if (onlyOwner != null && owner != onlyOwner) return (true, "保留手动校准；它不属于此次帧格。");
        return _lease.Restore(owner);
    }

    internal Task<(bool Success, string Message)> StartFollowAsync(string? expectedDigest = null) => ExecuteAsync(() =>
    {
        ReloadRule();
        if (_rule == null) return (false, FollowStatus);
        if (!_rule.Enabled) return expectedDigest is null ? (true, "") : (false, "ICC 同步已撤回，未应用校准。");
        var participation = FrameDisplayParticipation.Read(FrameDisplayLink.Calibration);
        if (!participation.HasValue) return (false, "ICC 校准开关待核对，未应用校准。");
        if (!participation.Value) return expectedDigest is null ? (true, "") : (false, "ICC 校准开关已关闭，未应用校准。");
        if (expectedDigest is not null && _rule.Digest != expectedDigest) return (false, "ICC 快照已变化，未应用未经确认的曲线。");
        if (HasNativeObligation) return (false, NativeOwnsOutput);
        if (_blocked()) return (false, "当前恢复流程阻止校准联动。");
        if (ScreenResolution.HasOutstanding && !ScreenResolution.IsFrameOwned) return (false, "已有手动或待核对的临时分辨率，帧格未接管校准。");
        if (_lease.Owner == SdrColorLease.ManualOwner) return (true, "保留现有手动校准；帧格未接管。");
        if (_lease.Owner != null) return (false, "上次校准尚待核对，帧格未重复应用。");
        var info = _lease.InspectPrimary();
        if (!info.Success || info.Target is null) return (false, info.Message);
        if (!string.Equals(info.Target.StableId, _rule.DisplayId, StringComparison.Ordinal)) return (false, "当前显示器不是登记联动的主屏，未应用校准。请停用帧格后重新保存。");
        return _lease.Apply(_rule.Ramp, SdrColorLease.FrameOwner, info.Target);
    });
    internal Task<(bool Success, string Message)> StopFollowAsync() => ExecuteAsync(() => RestoreCore(SdrColorLease.FrameOwner));
    internal Task<(bool Success, string Message)> RestoreForExitAsync() => ExecuteAsync(() => _lease.Owner == null ? (true, "") : RestoreCore(null));

    private async Task<(bool Success, string Message)> ExecuteAsync(Func<(bool Success, string Message)> action, bool userAction = false, bool nativeProfile = false)
    {
        if (userAction && !_serial.Wait(0)) return (false, "已有显示操作正在进行。");
        if (!userAction) await _serial.WaitAsync().ConfigureAwait(false);
        try
        {
            using var gate = BackendOperationGate.EnterStart();
            Notify();
            using var output = await DisplayOutputGate.EnterAsync().ConfigureAwait(false);
            var result = await Task.Run(action).ConfigureAwait(false);
            if (!nativeProfile) SetStatus(result.Message);
            return result;
        }
        catch (Exception ex)
        {
            var message = "颜色操作未完成：" + ex.Message;
            if (!nativeProfile) SetStatus(message);
            return (false, message);
        }
        finally { _serial.Release(); Notify(); }
    }
}
