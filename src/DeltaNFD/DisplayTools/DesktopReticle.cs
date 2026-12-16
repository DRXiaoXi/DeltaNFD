namespace DeltaNFD.DisplayTools;

internal interface IReticleSurface
{
    bool Start(); bool Update(ReticleStyle style); bool Stop(); bool Finished { get; } string Error { get; }
}

internal sealed class ReticleOwnership(Func<ReticleStyle, IReticleSurface> create)
{
    private readonly object _sync = new();
    private IReticleSurface? _window;
    private ReticleStyle? _rendered, _manual, _frame;
    private string _lastError = "";
    private bool _frameSuppressed;
    private long _version;
    internal bool HasWindow { get { lock (_sync) return _window is { Finished:false }; } }
    internal ReticleStyle? DisplayedStyle { get { lock (_sync) return HasWindow ? _rendered : null; } }
    internal (bool Active, bool Manual, bool Frame, string Error, long Version) Status
    {
        get { lock (_sync) return (DisplayedStyle is not null, _manual is not null, _frame is not null,
            _window is { Error.Length:>0 } w ? w.Error : _lastError, _version); }
    }

    // Editing is neither activation nor a change of ownership. In particular, a queued edit must
    // not recreate a closed window, attach to a new frame session, or promote a frame mark to manual.
    internal (bool Success,string Message) EditVisible(long expected,ReticleStyle style)
    {
        lock (_sync)
        {
            if (expected!=_version || _rendered is null || !HasWindow || (_manual ?? _frame) is null)
                return (false,"桌面准星已隐藏或归属已变化，此次编辑仅用于预览。");
            if (!style.Valid) return (false,"准星样式无效，保留上一次样式。");
            var result=Paint(style);
            if (result.Success) { if (_manual is not null) _manual=style; else _frame=style; }
            return result;
        }
    }
    internal (bool Success,string Message) Set(bool manual, ReticleStyle? wanted)
    {
        lock (_sync)
        {
            if (wanted is { Valid:false }) return (false,"准星样式无效，保留上一次样式。");
            if (_window is { Finished:true })
            {
                // A genuine output loss / external close ended that HWND's leases. Releasing the
                // other owner is not permission to reopen a dead manual mark; repeated frame callbacks
                // in this cycle may not reopen it either. A new explicit show still works.
                _frameSuppressed |= _frame is not null;
                _window=null; _manual=_frame=_rendered=null; ++_version;
            }
            if (!manual && wanted is not null && _frameSuppressed) return (true, "");
            if (!manual && wanted is null) _frameSuppressed=false;
            // Repeated notifications for the same running frame are not a new owner; preserve its live edit
            // and do not invalidate an otherwise-current edit or hide confirmation.
            if (!manual && wanted is not null && _frame is not null && HasWindow) return (true,"");
            if ((manual ? _manual!=wanted : _frame!=wanted) || (wanted is not null && !HasWindow)) ++_version;
            var effective=manual ? wanted ?? _frame : _manual ?? wanted;
            var result=Render(effective);
            // Do not claim a new owner on a failed paint. An explicit release still revokes that
            // owner's lease even when cleanup has to be retried (HasWindow retains the obligation).
            if (result.Success || wanted is null) { if (manual) _manual=wanted; else _frame=wanted; }
            return result;
        }
    }
    internal (bool Success,string Message) HideNow(long expected)
    {
        lock (_sync)
        {
            if (expected!=_version) return (false,"准星归属已变化，请重新核对。");
            _frameSuppressed |= _frame is not null;
            ++_version; _manual=_frame=null; return Render(null);
        }
    }
    internal (bool Success,string Message) Clear()
    {
        lock (_sync) { ++_version; _frameSuppressed=false; _manual = _frame = null; return Render(null); }
    }
    private (bool Success,string Message) Paint(ReticleStyle wanted)
    {
        try
        {
            if (wanted!=_rendered || _window!.Error.Length!=0)
            {
                if (!_window!.Update(wanted)) return Fail(_window.Error is {Length:>0} error ? error : "桌面准星未更新，保留上一次样式。");
                _rendered=wanted;
            }
            _lastError=""; return (true,"");
        }
        catch (Exception ex) { return Fail("桌面准星未更新，保留上一次样式：" + ex.Message); }
    }
    private (bool Success,string Message) Render(ReticleStyle? wanted)
    {
        try
        {
            if (wanted is null)
            {
                bool hadWindow=_window is not null;
                if (_window is { Finished:false } previous && !previous.Stop()) return Fail("桌面准星尚未关闭，请重试。");
                _rendered=null; _window=null; _lastError=""; return (true,hadWindow ? "已关闭桌面准星。" : "");
            }
            if (HasWindow) return _rendered is not null ? Paint(wanted) : Fail("桌面准星仍在收尾，请先隐藏后重试。");
            _rendered=null; _window=create(wanted);
            if (!_window.Start()) return Fail("桌面准星未显示。" + _window.Error);
            _rendered=wanted; _lastError=""; return (true,"桌面准星已显示。");
        }
        catch (Exception ex) { return Fail("桌面准星操作未完成：" + ex.Message); }
    }
    private (bool Success,string Message) Fail(string message) { _lastError=message; return (false,message); }
}

internal static class DesktopReticle
{
    internal static event Action? Changed;
    // Worker notifications only post to the view's dispatcher; the HWND thread never waits for the UI.
    private static void Notify()
    {
        if (Changed is not {} listeners) return;
        foreach (Action listener in listeners.GetInvocationList())
        {
            try { listener(); } catch (Exception) { /* A departing view must not affect the HWND or its owner. */ }
        }
    }
    private sealed class Surface(ReticleStyle style) : IReticleSurface
    {
        private readonly ReticleWindow _native = new(style, changed:Notify);
        public bool Start() => _native.Start();
        public bool Update(ReticleStyle next) => _native.Update(next);
        public bool Stop() => _native.Stop();
        public bool Finished => _native.Finished;
        public string Error => _native.Error;
    }
    private static readonly ReticleOwnership Owner = new(s => new Surface(s));
    internal static bool HasLiveWindow => Owner.HasWindow;
    internal static ReticleStyle? DisplayedStyle => Owner.DisplayedStyle;
    internal static (bool Active,bool Manual,bool Frame,string Error,long Version) Status => Owner.Status;
    internal static (bool Success,string Message) EditVisible(long expected, ReticleStyle style) => Owner.EditVisible(expected,style);
    internal static (bool Success,string Message) HideNow(long expected) { var r=Owner.HideNow(expected); Notify(); return r; }
    internal static (bool Success,string Message) SetFrameActive(bool active, ReticleStyle? expectedStyle = null)
    {
        try
        {
            ReticleStyle? wanted = null;
            if (active)
            {
                var saved = Services.FrameDisplayFollowSummary.Read();
                const Services.FrameDisplayLink item = Services.FrameDisplayLink.Reticle;
                if (!saved.ScreenKnown || (saved.Registered(item) && !saved.Participates(item).HasValue)) return (false,"桌面准星同步或开关待核对，未显示准星。");
                if (!saved.IsEnabled(item)) return expectedStyle is null ? (true,"") : (false,"准星同步已变化，未显示准星。");
                if (expectedStyle is not null && expectedStyle != saved.Reticle) return (false,"准星样式已变化，未显示未经确认的样式。");
                wanted = expectedStyle ?? saved.Reticle;
            }
            // A stop releases the frame owner without consulting any current settings, even on read failure.
            var r=Owner.Set(false, wanted); Notify(); return r;
        }
        catch (Exception ex) { return (false, "桌面准星偏好读取失败：" + ex.Message); }
    }
    internal static (bool Success,string Message) SetManual(ReticleStyle? style) { var r=Owner.Set(true,style); Notify(); return r; }
    internal static (bool Success,string Message) Shutdown() { var r=Owner.Clear(); Notify(); return r; }
}
