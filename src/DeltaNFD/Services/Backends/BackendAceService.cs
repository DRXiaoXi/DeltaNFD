using DeltaNFD.Backends;

namespace DeltaNFD.Services.Backends;
/// <summary>
 
/// 前端侧 ACE 服务的合同实现：所有扫描/诊断/清理都通过 ACE 后端 EXE 完成，
 
/// 前端不再持有任何清理实现。确认弹窗与结果展示仍在前端（AcePage/AceViewModel）。
 
/// </summary>
internal sealed class BackendAceService : IAceService
{
    private readonly PageBackendLease? _owner = PageBackendSessions.ConstructionOwner;
    private readonly SemaphoreSlim _gate = PageBackendSessions.ModuleGate(BackendModules.Ace);
    private readonly BackendCaller _caller = new(BackendModules.Ace);
    private BackendClient? _client { get => _caller.SharedClient; set => _caller.SharedClient = value; }

    /// <summary>
     
    /// 离开 ACE 页时调用：后端空闲（无在途命令、无未确认操作）则彻底关闭进程，
     
    /// 下次进页再由 <see cref = "EnsureClientAsync"/> 按需拉起。
     
    /// 清理结果未知（RequiresAttention）或后端仍在跑时拒绝强杀，保持安全语义。
     
    /// </summary>
    public async Task StopBackendIfIdleAsync()
    {
        // 不阻塞在途命令：拿不到锁说明正在清理/检测，直接放弃关闭。
        if (!await _gate.WaitAsync(0))
        {
            return;
        }

        try
        {
            if (_client is null)
            {
                return;
            }

            // 结果未知（清理可能写了一半）→ 绝不强杀，留给用户核对。
            if (_client.RequiresAttention)
            {
                return;
            }

            var client = _client;
            _client = null;
            await client.QuiesceAsync(BackendSessions.StopTimeoutFor(BackendModules.Ace));
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<BackendClient> EnsureClientAsync(CancellationToken cancellationToken)
    {
        BackendOperationGate.Check();
        if (_client is { IsUsable: true })
        {
            return _client;
        }

        if (_client is not null)
        {
            if (_client.RequiresAttention)
            {
                if (!_client.ExitConfirmed || !BackendUnconfirmedStore.PendingModules().Contains(BackendModules.Ace))
                    throw new BackendContractException("旧 ACE 清理尚未确认结束，请先核对；未启动第二份清理后端。");
                // Release only the exited executor. Disk evidence remains and still blocks CleanAsync.
                await _client.ReleaseExitedSessionAsync();
            }
            else
                await _client.QuiesceAsync(BackendSessions.StopTimeoutFor(BackendModules.Ace));
            _client = null;
        }

        _client = await BackendClient.StartAsync(BackendModules.Ace, cancellationToken, _owner);
        return _client;
    }

    public Task<AceScanResult> ScanAsync() => new DeltaNFD.Inspection.AceInspection().ScanAsync();
    public Task<OperationResult> CleanAsync(IProgress<string>? progress = null) => CleanAsync(BackendCommands.AceClean, progress);
    public Task<OperationResult> CleanCoreFilesAsync(IProgress<string>? progress = null) => CleanAsync(BackendCommands.AceCoreClean, progress);
    private async Task<OperationResult> CleanAsync(string command, IProgress<string>? progress)
    {
        await PageBackendSessions.WaitGateAsync(_gate, _owner, CancellationToken.None, BackendModules.Ace);
        OperationResult? outcome = null;
        try
        {
            BackendOperationGate.Check();
            var blocker = AceCleanupReadiness.DescribeBlocker();
            if (blocker.Length > 0)
                return OperationResult.Fail(blocker);
            var client = await EnsureClientAsync(CancellationToken.None);
            var result = await client.InvokeAsync(command,
                new GameInstallationArgs { Selection = GameInstallationScope.CurrentSelection }, progress, CancellationToken.None);
            var mapped = AceCleanupResults.ToOperationResult(result);
            outcome = mapped;
            await client.QuiesceAsync(BackendSessions.StopTimeoutFor(BackendModules.Ace));
            if (mapped.Success && AceCleanupReadiness.RequiresReview)
                return new OperationResult
                {
                    Success = false,
                    OutcomeUnknown = true,
                    RequiresReboot = mapped.RequiresReboot,
                    Message = mapped.Message + "\n清理收尾尚未确认，请先核对旧记录。"
                };
            return mapped;
        }
        catch (Exception ex)
        {
            Log.Error("ACE 清理未完成，未重放清理请求", ex);
            var blocker = AceCleanupReadiness.DescribeBlocker();
            return new OperationResult
            {
                Success = false,
                OutcomeUnknown = AceCleanupReadiness.RequiresReview,
                IsPartial = outcome?.IsPartial == true,
                RequiresReboot = outcome?.RequiresReboot == true,
                Message = (outcome is null ? "" : outcome.Message + "\n") + (blocker.Length > 0 ? blocker : "ACE 清理未完成：" + ex.Message)
            };
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task<AceCoreCheckResult> CheckCoreFilesAsync() => new DeltaNFD.Inspection.AceInspection().CheckCoreFilesAsync();
    public Task<AceCoreCheckResult> CheckAllDisksAsync(IProgress<string>? progress, CancellationToken cancellationToken)
        => new DeltaNFD.Inspection.AceInspection().CheckAllDisksAsync(progress, cancellationToken);
    public async Task<AceVirtualizationCheckResult> CheckVirtualizationAsync()
    {
        // 虚拟化检测为纯只读诊断，不触碰 ACE 组件，游戏运行期间也可安全执行。
        await PageBackendSessions.WaitGateAsync(_gate, owner: null, CancellationToken.None, BackendModules.Ace);
        BackendClient? transientClient = null;
        try
        {
            BackendOperationGate.Check();
            BackendClient client;
            if (_client is { IsUsable: true } existing && (_owner is null || _owner.IsAvailable))
            {
                client = existing;
            }
            else
            {
                if (_client is { RequiresAttention: true, ExitConfirmed: false })
                    throw new BackendContractException("旧 ACE 清理尚未确认结束，请先核对；未启动第二份后端。");
                transientClient = await BackendClient.StartAsync(BackendModules.Ace, CancellationToken.None, null);
                client = transientClient;
            }

            var result = await client.InvokeAsync(BackendCommands.AceVirtCheck, DeltaNFD.Backends.BackendJson.EmptyArgs, null, CancellationToken.None);
            if (result.Status != BackendResultStatuses.Ok || result.Data is null)
            {
                throw new InvalidOperationException("虚拟化环境检测失败：" + result.Message);
            }

            return BackendJson.Deserialize<AceVirtualizationCheckResult>(result.Data.Value);
        }
        finally
        {
            try
            {
                if (transientClient is not null)
                {
                    await PageBackendSessions.FinishUnownedAsync(transientClient, owner: null);
                }
                else if (_owner is null && _client is { RequiresAttention: false } unowned)
                {
                    _client = null;
                    await PageBackendSessions.FinishUnownedAsync(unowned, owner: null);
                }
            }
            catch (Exception ex)
            {
                Log.Warn("ACE 虚拟化检测后停止后端失败：" + ex.Message);
            }
            _gate.Release();
        }
    }
}
