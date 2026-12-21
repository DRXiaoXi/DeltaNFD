using DeltaNFD.Services;
using DeltaNFD.Services.Backends;

namespace DeltaNFD.ViewModels;

public partial class DashboardViewModel
{
    // A canceled OS read can still be running. Returning to this page (even in a new VM) waits for it to drain.
    private static readonly SemaphoreSlim HealthReadSlot = new(1, 1);
    private CancellationTokenSource? _healthRequest;
    private int _healthGeneration, _healthAttachment, _healthPauseEpoch, _observedPauseEpoch;
    private bool _healthAttached;
    private bool _healthRefreshPending = true;
    private bool _healthStateObserved;
    private bool? _lastHealthGameState;
    private long? _healthTargetGeneration, _healthDirectoryRevision;
    private bool _healthCustomTarget;
    private Func<long>? _currentTargetGeneration;
    private DateTimeOffset? _healthCheckedAt;
    private PlayerDeskCheckStep _healthStep;
    private HealthValues? _healthBefore;
    private sealed record HealthValues(DashboardHealthState Shader, string ShaderText, DashboardHealthState Ace, string AceText,
        DashboardHealthState Runtime, string RuntimeText, bool CacheAttention, bool ShaderActionAllowed);

    private static bool HealthDirectoryReady => App.MainWindow?.StartupGameDirectoryCheckCompleted == true;
    private static long CurrentDirectoryRevision => App.MainWindow?.PlayerDeskDirectoryRevision ?? 0;
    private bool HealthTargetMatches => (_currentTargetGeneration is null || _currentTargetGeneration() == _healthTargetGeneration)
        && _healthDirectoryRevision == CurrentDirectoryRevision;
    private bool HealthReady => _healthAttached && _healthStateObserved && _lastHealthGameState == false
        && PageBackendSessions.Manager.DeltaRunning == false && _observedPauseEpoch == Volatile.Read(ref _healthPauseEpoch)
        && HealthDirectoryReady && HealthTargetMatches;
    internal bool HealthRefreshAvailable => HealthReady && _healthRequest is null;
    public bool CanUseCurrentHealthActions => HealthRefreshAvailable && !_healthRefreshPending && _healthCheckedAt.HasValue;
    private string HealthPauseReason => (PageBackendSessions.Manager.DeltaRunning == true
        ? "三角洲运行中，组件检测已暂停。" : "三角洲运行状态待确认，组件检测暂缓。")
        + (_healthCheckedAt.HasValue ? "显示上次组件结果；" : "当前目标尚无组件记录；")
        + (PageBackendSessions.Manager.DeltaRunning == true ? "内存占用独立更新。" : "内存独立读取，等级待确认。");
    private bool CanApplyHealth(int generation) => generation == _healthGeneration && _healthRequest is not null && HealthReady;

    partial void UpdateDeskPresentation();
    partial void NotifyHealthActionVisibility();
    private void PublishHealthConditions()
    {
        OnPropertyChanged(nameof(CanRefreshHealth));
        OnPropertyChanged(nameof(CanUseCurrentHealthActions));
        OnPropertyChanged(nameof(HealthSummary));
        NotifyHealthActionVisibility();
        UpdateDeskPresentation();
    }

    // The delegate reads the already selected in-memory target. An async continuation must check the authority,
    // not just the last Changed event: the UI delivery of a target change may still be queued.
    internal void SetHealthTarget(long generation, bool isCustom, Func<long> currentGeneration)
    {
        _currentTargetGeneration = currentGeneration;
        if (currentGeneration() != generation) return;
        if (_healthTargetGeneration == generation && _healthCustomTarget == isCustom)
        {
            OnPlayerDeskDirectoryChanged();
            return;
        }
        _healthTargetGeneration = generation;
        _healthCustomTarget = isCustom;
        _healthDirectoryRevision = CurrentDirectoryRevision;
        ResetHealthContext();
        _ = RefreshHealthWhenReadyAsync();
    }

    internal void OnPlayerDeskDirectoryChanged()
    {
        if (SyncHealthDirectory()) _ = RefreshHealthWhenReadyAsync();
    }
    private bool SyncHealthDirectory()
    {
        var revision = CurrentDirectoryRevision;
        if (_healthDirectoryRevision is null) { _healthDirectoryRevision = revision; return false; }
        if (_healthDirectoryRevision == revision) return false;
        _healthDirectoryRevision = revision;
        ResetHealthContext();
        return true;
    }
    private void ResetHealthContext()
    {
        // A checkpoint for a different executable or installation list must never be restored.
        InvalidateHealthRequest(discardResults: true);
        PublishHealthConditions();
    }
    private void ClearHealthResults()
    {
        _healthCheckedAt = null;
        _healthBefore = null;
        ShaderCacheNeedsAttention = false;
        ShaderActionAllowed = false;
        ShaderHealthState = AceHealthState = _healthCustomTarget ? DashboardHealthState.NotApplicable : DashboardHealthState.Information;
        ShaderStatusText = AceStatusText = _healthCustomTarget ? GameTargetService.DeltaOnlyMessage : "尚未检测";
        RuntimeHealthState = DashboardHealthState.Information;
        RuntimeStatusText = "";
        LastHealthCheckText = "尚未检测";
    }

    private void InvalidateHealthRequest(bool discardResults = false)
    {
        _healthGeneration++;
        _healthRefreshPending = true;
        var canceled = _healthRequest;
        _healthRequest = null;
        _healthStep = PlayerDeskCheckStep.None;
        canceled?.Cancel(); // Only cancels a queued admission, never pretends an outstanding native read stopped.
        if (discardResults) ClearHealthResults(); else RestoreHealthBefore();
        IsHealthScanning = false;
    }

    public void AttachHealth()
    {
        if (_healthAttached) return;
        SyncHealthDirectory();
        _healthAttachment++;
        _healthAttached = true;
        _healthStateObserved = false;
        PageBackendSessions.Manager.Changed -= OnHealthManagerState;
        PageBackendSessions.Manager.Changed += OnHealthManagerState;
        _ = OnHealthGameState(PageBackendSessions.Manager.DeltaRunning);
    }
    public void DetachHealth()
    {
        if (!_healthAttached) return;
        _healthAttached = false;
        _healthAttachment++;
        PageBackendSessions.Manager.Changed -= OnHealthManagerState;
        _healthStateObserved = false;
        InvalidateHealthRequest();
        PublishHealthConditions();
    }
    private void OnHealthManagerState()
    {
        var attachment = _healthAttachment;
        if (!_healthAttached) return;
        // Block a late publication even if a start/disconnect and subsequent exit both happen before the UI callback.
        if (PageBackendSessions.Manager.DeltaRunning != false) Interlocked.Increment(ref _healthPauseEpoch);
        if (_dispatcher is not null && !_dispatcher.HasThreadAccess)
        {
            _dispatcher.TryEnqueue(() =>
            {
                if (_healthAttached && attachment == _healthAttachment) _ = OnHealthGameState(PageBackendSessions.Manager.DeltaRunning);
            });
            return;
        }
        _ = OnHealthGameState(PageBackendSessions.Manager.DeltaRunning);
    }
    private Task OnHealthGameState(bool? running, bool wakePending = false)
    {
        if (!_healthAttached) return Task.CompletedTask;
        var epoch = Volatile.Read(ref _healthPauseEpoch);
        var interrupted = _healthStateObserved && _lastHealthGameState == false && _observedPauseEpoch != epoch;
        var changed = !_healthStateObserved || _lastHealthGameState != running || interrupted;
        if (changed)
        {
            _healthStateObserved = true;
            _lastHealthGameState = running;
            _observedPauseEpoch = epoch;
            if (running != false || interrupted) InvalidateHealthRequest();
            PublishHealthConditions();
        }
        return (changed || wakePending) && running == false ? TryStartPendingHealth() : Task.CompletedTask;
    }
    private void RestoreHealthBefore()
    {
        if (!HealthTargetMatches) { ClearHealthResults(); return; }
        if (_healthBefore is { } saved)
        {
            ShaderHealthState = saved.Shader; ShaderStatusText = saved.ShaderText;
            AceHealthState = saved.Ace; AceStatusText = saved.AceText;
            RuntimeHealthState = saved.Runtime; RuntimeStatusText = saved.RuntimeText;
            ShaderCacheNeedsAttention = saved.CacheAttention;
            ShaderActionAllowed = saved.ShaderActionAllowed;
            _healthBefore = null;
        }
        if (ShaderHealthState == DashboardHealthState.Checking) { ShaderHealthState = DashboardHealthState.Information; ShaderStatusText = "尚未检测"; }
        if (AceHealthState == DashboardHealthState.Checking) { AceHealthState = DashboardHealthState.Information; AceStatusText = "尚未检测"; }
        if (RuntimeHealthState == DashboardHealthState.Checking) { RuntimeHealthState = DashboardHealthState.Information; RuntimeStatusText = "尚未检测"; }
    }

    /// <summary>Manual refresh. Memory keeps its own observation and is never gated on a component result.</summary>
    public Task RefreshHealthAsync()
    {
        if (!_healthAttached) return Task.CompletedTask;
        RefreshMemoryHealth();
        RefreshRuntimeDetectionPreference();
        if (_healthRequest is null) _healthRefreshPending = true;
        return RefreshHealthWhenReadyAsync();
    }

    /// <summary>Loaded, the startup directory check, target changes and game exit consume the same pending refresh.</summary>
    public Task RefreshHealthWhenReadyAsync()
    {
        if (!_healthAttached) return Task.CompletedTask;
        SyncHealthDirectory();
        return OnHealthGameState(PageBackendSessions.Manager.DeltaRunning, wakePending: true);
    }
    private Task TryStartPendingHealth()
    {
        if (!_healthRefreshPending || _healthRequest is not null || !HealthReady) return Task.CompletedTask;
        _healthRefreshPending = false; // An ordinary read failure is terminal until a new user/lifecycle request.
        if (_healthCustomTarget && !RuntimeUiEnabled)
        {
            PublishHealthConditions();
            return Task.CompletedTask; // No applicable probes: do not invent a completion time.
        }
        return ReadHealthOnceAsync();
    }

    private void SetHealthStep(int generation, PlayerDeskCheckStep step)
    {
        if (generation != _healthGeneration || _healthStep == step) return;
        _healthStep = step;
        UpdateDeskPresentation();
    }

    private async Task ReadHealthOnceAsync()
    {
        var generation = ++_healthGeneration;
        var request = _healthRequest = new CancellationTokenSource();
        var admitted = false;
        try
        {
            if (!HealthReadSlot.Wait(0))
            {
                SetHealthStep(generation, PlayerDeskCheckStep.WaitingForReader);
                PublishHealthConditions();
                await HealthReadSlot.WaitAsync(request.Token);
            }
            admitted = true;
            if (!CanApplyHealth(generation)) return;
            _healthBefore = new(ShaderHealthState, ShaderStatusText, AceHealthState, AceStatusText,
                RuntimeHealthState, RuntimeStatusText, ShaderCacheNeedsAttention, ShaderActionAllowed);
            _healthStep = _healthCustomTarget ? PlayerDeskCheckStep.Runtime : PlayerDeskCheckStep.Shader;
            IsHealthScanning = true;
            PublishHealthConditions();
            if (!_healthCustomTarget)
            {
                await ReadAreaAsync(PlayerDeskCheckStep.Shader, LoadShaderHealthAsync);
                if (!CanApplyHealth(generation)) return;
                await ReadAreaAsync(PlayerDeskCheckStep.Ace, LoadAceHealthAsync);
            }
            if (!CanApplyHealth(generation)) return;
            if (RuntimeUiEnabled) await ReadAreaAsync(PlayerDeskCheckStep.Runtime, LoadRuntimeHealthAsync);
            if (!CanApplyHealth(generation)) return;
            var finished = DateTimeOffset.Now;
            _healthCheckedAt = finished;
            _healthBefore = null;
            LastHealthCheckText = $"最近检测 {finished:yyyy-MM-dd HH:mm:ss}";
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally
        {
            // Keep the physical slot until the submitted read has really returned, even when the UI is gone.
            try
            {
                if (generation == _healthGeneration)
                {
                    RestoreHealthBefore(); // No-op after a committed result; roll back partial reads otherwise.
                    _healthRequest = null;
                    _healthStep = PlayerDeskCheckStep.None;
                    IsHealthScanning = false;
                    PublishHealthConditions();
                }
            }
            finally
            {
                if (admitted) HealthReadSlot.Release();
                request.Dispose();
            }
        }

        async Task ReadAreaAsync(PlayerDeskCheckStep step, Func<int, Task> read)
        {
            if (!CanApplyHealth(generation)) return;
            SetHealthStep(generation, step);
            if (!CanApplyHealth(generation)) return;
            try { await read(generation); }
            catch (Exception ex)
            {
                if (!CanApplyHealth(generation)) return;
                switch (step)
                {
                    case PlayerDeskCheckStep.Shader:
                        ShaderCacheNeedsAttention = false;
                        ShaderActionAllowed = true;
                        ShaderStatusText = "检测失败：" + ex.Message;
                        ShaderHealthState = DashboardHealthState.Failed;
                        break;
                    case PlayerDeskCheckStep.Ace:
                        AceStatusText = "检测失败：" + ex.Message;
                        AceHealthState = DashboardHealthState.Failed;
                        break;
                    case PlayerDeskCheckStep.Runtime:
                        RuntimeStatusText = "";
                        RuntimeHealthState = DashboardHealthState.Failed; // Not a confirmed <14.44 reminder.
                        Log.Warn("主页运行库版本未能读取：" + ex.Message);
                        break;
                }
            }
        }
    }

}
