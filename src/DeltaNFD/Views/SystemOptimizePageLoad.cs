using DeltaNFD.Services;

namespace DeltaNFD.Views;

/// <summary>UI-thread presentation gate. Only immutable raw inspection data is shared; a view and its write lease never are.</summary>
internal sealed class SystemOptimizePageLoad(Func<bool> ownsPage, Func<Task> prepareView)
{
    private int _visit, _readyRevision = -1;
    private bool _attached, _reading;
    private Task _work = Task.CompletedTask;
    private string _viewError = "";
    internal event Action? Changed;
    internal bool Attached => _attached && ownsPage();
    internal bool Ready => Attached && !_reading && OptimizationScan.Snapshot is { Phase: OptimizationLoadPhase.Ready } state && state.Revision == _readyRevision;
    internal bool MayEdit(bool leaseAvailable, bool? deltaRunning) => Ready && leaseAvailable && deltaRunning == false;
    internal bool Busy => Attached && _reading;
    internal bool CanRetry => Attached && !_reading && !Ready;
    internal string Title => Ready ? "项目已读取" : Busy ? "正在加载系统优化" : "系统优化尚未就绪";
    internal string Detail
    {
        get
        {
            var state = OptimizationScan.Snapshot;
            if (_viewError.Length > 0) return _viewError;
            if (state.Phase == OptimizationLoadPhase.Failed) return state.Error + " 可重新读取。";
            if (_reading && state.Phase == OptimizationLoadPhase.Ready) return "正在准备设置清单与备份摘要…";
            return state.Message;
        }
    }

    internal Task EnterAsync()
    {
        if (!ownsPage()) return Task.CompletedTask;
        if (_attached) return _work;
        _attached = true;
        return ReadAsync(false);
    }
    internal void Leave()
    {
        if (!_attached) return;
        _attached = false; _visit++; _readyRevision = -1; _reading = false; _viewError = "";
        Changed?.Invoke();
    }
    internal void ReportProjectionFailure(string message)
    {
        if (!Attached) return;
        _readyRevision = -1; _viewError = message; Changed?.Invoke();
    }
    internal Task ReadAsync(bool refresh)
    {
        if (!Attached) return Task.CompletedTask;
        if (_reading) return _work;
        var visit = ++_visit;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _work = completion.Task; _readyRevision = -1; _reading = true; _viewError = "";
        _ = FinishAsync();
        return completion.Task;

        async Task FinishAsync()
        {
            try
            {
                Changed?.Invoke(); // Close input synchronously, before starting/joining the actual request.
                if (visit != _visit || !Attached) return;
                var scan = refresh ? OptimizationScan.RunAsync() : OptimizationScan.RunIfNotScannedAsync();
                var revision = OptimizationScan.Snapshot.Revision;
                bool Current() => visit == _visit && Attached && OptimizationScan.Snapshot is { Phase: OptimizationLoadPhase.Ready } s && s.Revision == revision;
                await scan;
                if (!Current()) return;
                await prepareView();
                if (Current()) _readyRevision = revision;
            }
            catch (Exception ex) { if (visit == _visit) _viewError = "设置清单未能载入：" + ex.Message + " 请重新读取。"; }
            finally
            {
                if (visit == _visit) { _reading = false; Changed?.Invoke(); }
                completion.TrySetResult();
            }
        }
    }
}
