namespace DeltaNFD.Services;

/// <summary>Subscription state only. No polling, process lookup, system write or executor retry.</summary>
internal sealed class GameObservationState : IDisposable
{
    private readonly Func<CancellationToken, Task> _observe;
    private readonly Func<CancellationToken, Task> _automate;
    private readonly Func<bool> _blocked;
    private readonly Func<DateTimeOffset> _clock;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _stateGate = new();
    private int _connectionPauses;
    private int _connectionGeneration;
    private int _connecting, _disposed;
    private (bool? Running, DateTimeOffset At)? _fallback;
    internal GameObservationState(Func<CancellationToken, Task> observe, Func<CancellationToken, Task> automate,
        Func<bool> blocked, Func<DateTimeOffset>? clock = null)
    { _observe = observe; _automate = automate; _blocked = blocked; _clock = clock ?? (() => DateTimeOffset.UtcNow); }

    internal event Action? Changed;
    internal CpuFrameStatusSnapshot? Latest { get; private set; }
    internal string Failure { get; private set; } = "正在连接只读游戏状态观测。";
    internal string AutomationFailure { get; private set; } = "";
    internal bool IsConnecting => Volatile.Read(ref _connecting) != 0;
    internal bool HasBackendObservation => ReadDelta(Latest, _clock()) is not null;
    internal bool CanUseReadOnlyFallback => _disposed == 0 && _connectionPauses == 0 && !IsConnecting && !_blocked() && !HasBackendObservation;
    internal bool? DeltaRunning => _blocked() ? null : ReadDelta(Latest, _clock())
        ?? (_fallback is { } sample && sample.At <= _clock().AddSeconds(2)
            && _clock() - sample.At <= TimeSpan.FromSeconds(10) ? sample.Running : null);

    // Read-only Delta presence for page access and display. Never manufacture a backend/automation snapshot.
    internal void AcceptFallback(bool? running, DateTimeOffset at)
    {
        lock (_stateGate)
        {
            if (!CanUseReadOnlyFallback) return;
            _fallback = (running, at);
            Notify();
        }
    }
    // A Delta probe can update presence, but can never establish custom target identity or automation.
    internal bool? DisplayRunning(bool custom, string executablePath)
    {
        if (!custom) return DeltaRunning;
        var snapshot = Latest;
        return snapshot is { IsCustomTarget: true, MonitorRunning: true }
            && !string.IsNullOrWhiteSpace(executablePath)
            && string.Equals(snapshot.TargetExecutablePath, executablePath, StringComparison.OrdinalIgnoreCase)
            && Fresh(snapshot, _clock()) && !_blocked() ? snapshot.GameRunning : null;
    }

    internal bool? TargetRunning
    {
        get
        {
            var snapshot = Latest;
            var now = _clock();
            return !Fresh(snapshot, now) || _blocked() ? null
                : snapshot!.IsCustomTarget ? snapshot.MonitorRunning ? snapshot.GameRunning : null : ReadDelta(snapshot, now);
        }
    }
    internal string Detail => DeltaRunning is not null ? "" : Failure.Length > 0 ? Failure
        : Latest?.DeltaForceObservationError is { Length: > 0 } error ? error : "尚未收到新鲜、可靠的三角洲运行状态。";

    internal static bool Fresh(CpuFrameStatusSnapshot? snapshot, DateTimeOffset now) => snapshot is not null
        && snapshot.Module == "cpuframe" && snapshot.UpdatedUtc <= now.AddSeconds(2) && now - snapshot.UpdatedUtc <= TimeSpan.FromSeconds(10);
    internal static bool? ReadDelta(CpuFrameStatusSnapshot? snapshot, DateTimeOffset now) => Fresh(snapshot, now)
        && snapshot!.DeltaForceObservedUtc is { } observed && observed <= now.AddSeconds(2)
        && now - observed <= TimeSpan.FromSeconds(10) ? snapshot.DeltaForceRunning : null;

    internal void Accept(CpuFrameStatusSnapshot snapshot)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        if (_blocked()) { Unavailable("脱机或恢复流程中，普通游戏观测未启动。"); return; }
        if (snapshot.Module != "cpuframe") { Unavailable("收到的游戏状态来源不匹配。"); return; }
        if (snapshot.UpdatedUtc > _clock().AddSeconds(2)) { Unavailable("游戏状态时间异常，请重新确认。"); return; }
        lock (_stateGate)
        {
            if (Volatile.Read(ref _disposed) != 0 || Latest is { } previous && snapshot.UpdatedUtc < previous.UpdatedUtc) return;
            Latest = snapshot;
            if (HasBackendObservation) _fallback = null;
            Failure = "";
            if (snapshot.MonitorRunning) AutomationFailure = "";
            Notify();
        }
    }
    internal void Unavailable(string reason)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        lock (_stateGate) { Latest = null; _fallback = null; Failure = reason; Notify(); }
    }

    // Bootstrap retains the existing normal automation behavior. Explicit reconnect is observation-only;
    // it must never replay a failed/unknown mutation or erase the retained recovery evidence.
    internal async Task ConnectAsync(bool bootstrapAutomation = false)
    {
        if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _connectionPauses) != 0
            || Interlocked.CompareExchange(ref _connecting, 1, 0) != 0) return;
        CancellationTokenSource? connection = null;
        var generation = 0;
        try
        {
            lock (_stateGate)
            {
                if (_disposed != 0 || _connectionPauses != 0) return;
                connection = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                generation = _connectionGeneration;
            }
            var token = connection.Token;
            if (_blocked()) { Unavailable("脱机或恢复流程中，请先完成核对；未启动普通游戏观测。"); return; }
            Failure = "正在重新确认三角洲运行状态。"; Notify();
            await _observe(token).ConfigureAwait(false);
            if (bootstrapAutomation && !token.IsCancellationRequested
                && generation == Volatile.Read(ref _connectionGeneration)
                && Volatile.Read(ref _connectionPauses) == 0 && !_blocked())
            {
                try { await _automate(token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                catch (Exception ex)
                {
                    AutomationFailure = ex.Message;
                    Log.Warn("游戏只读观测保留，帧格自动执行未启动：" + ex.Message);
                }
            }
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested || connection?.IsCancellationRequested == true) { }
        catch (Exception ex) { Unavailable("游戏状态连接失败：" + ex.Message); Log.Warn(Failure); }
        finally
        {
            connection?.Dispose();
            Interlocked.Exchange(ref _connecting, 0);
            if (Volatile.Read(ref _disposed) == 0) Notify();
        }
    }

    internal IDisposable PauseConnections()
    {
        // Revoke a delayed bootstrap, not an already submitted IPC request. Its cancellation could
        // create an unknown operation; the existing handover instead drains that request safely.
        lock (_stateGate) { _connectionPauses++; _connectionGeneration++; _fallback = null; }
        return new ConnectionPause(this);
    }
    private sealed class ConnectionPause(GameObservationState owner) : IDisposable
    {
        private GameObservationState? _owner = owner;
        public void Dispose()
        {
            var state = Interlocked.Exchange(ref _owner, null);
            if (state is null) return;
            bool shouldNotify;
            lock (state._stateGate)
            {
                state._connectionPauses--;
                shouldNotify = state._disposed == 0 && state._connectionPauses == 0;
            }
            if (shouldNotify) state.Notify();
            // Resuming only permits a future explicit connection; never replay an automatic write.
        }
    }
    private void Notify()
    {
        foreach (Action handler in Changed?.GetInvocationList() ?? [])
            try { handler(); } catch (Exception ex) { Log.Error("游戏观测状态订阅失败", ex); }
    }
    public void Dispose() { if (Interlocked.Exchange(ref _disposed, 1) == 0) _cts.Cancel(); }
}
