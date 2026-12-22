using DeltaNFD.Backends;

namespace DeltaNFD.Services.Backends;

/// <summary>
/// 官方后端生命周期协调（C5）：退出、更新、卸载、目标切换前统一排空后端，
/// 只有确认退出后才允许交接；排空失败必须阻止交接，不得当作已完成。
/// </summary>
internal static class BackendLifecycle
{
    private const string DisplayRestore = "帧格分辨率恢复";
    private const string ColorRestore = "屏幕校准恢复";
    private const string ReticleClose = "桌面准星关闭";
    internal const string DefenderRecoveryBlocker = "Defender 会话恢复";
    internal const string DefenderRecoveryMessage = "Defender 临时排除项或会话防护仍待恢复。请在 Windows 安全中心核对排除项和实时保护后重试。详细原因见程序日志。";

    public static async Task<string> AcknowledgeCurrentStateAsync(BackendUnconfirmedStore.Review confirmed, ReconcileSnapshot? reviewedState = null)
    {
        if (BackendRecovery.NvServiceReviewScope(confirmed) is { } scope)
        {
            var current = await BackendRecovery.ReconcileAsync(confirmed.Module, scope: scope);
            if (!BackendRecovery.CanKeepCurrentState(confirmed, reviewedState)
                || !BackendRecovery.CanKeepCurrentState(confirmed, current)
                || current?.Summary != reviewedState?.Summary)
                throw new InvalidOperationException("NVIDIA 服务状态发生变化或暂时不可核验。请刷新核对后再归档。");
        }
        // 只检查「结果未知且未确认退出」的会话；正常只读会话不阻止人工核对。
        var attention = BackendSessions.Snapshot().Where(c => c.ModuleId == confirmed.Module && c.RequiresAttention).ToArray();
        if (attention.Any(c => !c.ExitConfirmed)) throw new InvalidOperationException("该模块仍有结果未知的活动会话，禁止解除阻塞。");
        var archive = BackendUnconfirmedStore.AcknowledgeCurrentState(confirmed);
        foreach (var client in attention) await client.ReleaseAcknowledgedSessionAsync();
        Log.Warn("玩家已核对并选择保留当前状态；不是自动恢复：module=" + confirmed.Module + "；证据=" + archive);
        return archive;
    }
    /// <summary>排空全部后端并返回未确认退出者（空 = 全部排空）。异步版本供 UI 调用。</summary>
    public static async Task<IReadOnlyList<string>> PrepareHandoverAsync(string reason, TimeSpan? perBackendTimeout = null,
        IProgress<string>? progress = null, bool windowsSessionEnd = false, bool idleTrayOnly = false)
    {
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        void Report(string message)
        {
            Log.Info($"后端交接：{message}；累计 {elapsed.Elapsed.TotalSeconds:F1} 秒");
            try { progress?.Report(message); }
            catch (Exception ex) { Log.Warn("后端交接进度显示失败：" + ex.Message); }
        }
        Report("正在等待已开始的操作收尾…");
        using var blocked = BackendOperationGate.BlockNewOperations();
        if ((FsrMonitor.Active || FsrMonitor.NeedsRestore) && (idleTrayOnly || !await FsrMonitor.DrainAsync()))
            return ["FSR4 正在等待游戏退出或还原，请稍后重试。"];
        using var control = BackendOperationGate.AllowControlOperations();
        
        // 修复：为交接锁添加超时保护，避免永久阻塞
        using var handoverTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await BackendOperationGate.Handover.WaitAsync(handoverTimeout.Token);
        }
        catch (OperationCanceledException)
        {
            Log.Error("获取交接锁超时（30秒），可能存在死锁或资源泄漏，已阻止交接");
            return BackendModules.All.Keys.ToArray();
        }
        
        try
        {
        using var starts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await BackendOperationGate.WaitForStartsAsync(starts.Token); }
        catch (OperationCanceledException) { Log.Warn("官方后端启动尚未收尾，交接暂缓。"); return BackendModules.All.Keys.ToArray(); }
        // Only the Windows session drain suspends live frame intent here. A cancelled shutdown
        // never reactivates it in this process; completion on next launch requires verified recovery.
        var stoppedFrame = windowsSessionEnd && AppSettingsStore.Read().FrameModeActive;
        if (stoppedFrame) AppSettingsStore.UpdateRequired(FrameSessionState.BeginShutdown);
        var displayFailures = new List<string>();
        if (idleTrayOnly)
        {
            // A passive minimize must never withdraw a visible reticle or an explicitly kept color/mode.
            if (ColorDisplaySession.RequiresResident) return ["显示工具需要驻留"];
        }
        else
        {
            var effects = await ColorDisplaySession.StopAsync(all: true);
            CheckDisplay(effects.Color, ColorRestore);
            CheckDisplay(effects.Reticle, ReticleClose);
            CheckDisplay((effects.Mode.Success, effects.Mode.Message), DisplayRestore);
        }
        void CheckDisplay((bool Success, string Message) result, string scope)
        {
            if (!result.Success) { displayFailures.Add(scope); Log.Warn($"{scope}未完成：{result.Message}"); }
        }
        IReadOnlyList<string> Finish(string[] remaining)
        {
            if (displayFailures.Count > 0) return remaining.Concat(displayFailures).ToArray();
            if (!stoppedFrame || remaining.Length != 0) return remaining;
            if (AppSettingsStore.ReadRequired().FramePowerRestorePending ||
                File.Exists(Path.Combine(AppDataPaths.Root, "frame_power_scheme_snapshot.json"))) return [BackendModules.CpuFrame];
            AppSettingsStore.UpdateRequired(s => s.FrameStartupRecoveryPending = false);
            return remaining;
        }
        if (idleTrayOnly)
        {
            // Tray handoff may release established idle sessions, not initiate pending recovery.
            var pending = BackendUnconfirmedStore.PendingModules();
            if (AppDataPaths.HasDefenderSessionJournal)
                return Finish(pending.Append(BackendModules.System).Distinct().ToArray());
            if (pending.Count != 0) return Finish(pending.ToArray());
        }
        else
        {
            foreach (var module in BackendUnconfirmedStore.PendingModules())
                BackendUnconfirmedStore.ArchiveCompletedStaticBackup(module);
        }
        if (!BackendSessions.AnyActive && !AppDataPaths.HasDefenderSessionJournal)
        {
            return Finish(BackendUnconfirmedStore.PendingModules().ToArray());
        }

        Log.Info($"前后端分离：{reason}前开始排空官方后端。");
        foreach (var client in BackendSessions.Snapshot().Where(c => c.ModuleId == BackendModules.Procman && c.IsUsable && !c.RequiresAttention))
        {
            try
            {
                Report("正在还原进程管理设置…");
                var result = await client.InvokeAsync(BackendCommands.ProcmanRestoreAll, DeltaNFD.Backends.BackendJson.EmptyArgs, null, CancellationToken.None);
                if (result.Status != BackendResultStatuses.Ok) Log.Warn("进程管理还原未完成，后续停止保留证据：" + result.Message);
                else
                {
                    // 全部还原在 CCD 调度未撤销时会失败；成功即代表单/双 CCD 已不在生效。
                    CpuFrameStatusState.DualCcdSchedulingActive = false;
                    CpuFrameStatusState.SingleCcdExcludeActive = false;
                }
            }
            catch (Exception ex) { Log.Warn("进程管理交接还原失败：" + ex.Message); }
        }
        foreach (var client in BackendSessions.Snapshot().Where(c => c.ModuleId == BackendModules.CpuFrame && c.IsUsable && !c.RequiresAttention))
        {
            try
            {
                Report("正在还原 CPU / 帧格设置…");
                using var restoreTimeout = new CancellationTokenSource(perBackendTimeout ?? BackendModules.TimeoutFor(BackendModules.CpuFrame, BackendCommands.CpuFrameRestore));
                var restored = await client.InvokeAsync(BackendCommands.CpuFrameRestore, DeltaNFD.Backends.BackendJson.EmptyArgs, progress, restoreTimeout.Token);
                if (restored.Status != BackendResultStatuses.Ok || restored.PendingRestore || !client.CpuRestoreConfirmed)
                {
                    Log.Warn("CPU/帧格还原未确认，阻止交接：" + restored.Message);
                    client.RetainCpuRestoreFailure();
                }
            }
            catch (Exception ex)
            {
                Log.Warn("CPU/帧格还原调用失败，阻止交接：" + ex.Message);
                client.RetainCpuRestoreFailure();
            }
        }
        // Evidence blocks handing off, not sending stop. Stop active workers first so review can proceed.
        Report("正在停止后台组件并确认退出…");
        var drainFailures = (await BackendSessions.DrainAllAsync(perBackendTimeout)).ToHashSet(StringComparer.Ordinal);
        if (!idleTrayOnly && AppDataPaths.HasDefenderSessionJournal)
        {
            Report("正在恢复 Defender 临时排除项和会话防护…");
            try
            {
                if (await RecoverPendingDefenderAsync(perBackendTimeout, progress)
                    && !BackendSessions.Snapshot().Any(c => c.ModuleId == BackendModules.System && (!c.ExitConfirmed || c.RequiresAttention)))
                    drainFailures.Remove(BackendModules.System);
            }
            catch (Exception ex)
            {
                Log.Warn("Defender 会话恢复未完成：" + ex.Message);
                drainFailures.Add(DefenderRecoveryBlocker);
            }
        }
        var failed = drainFailures.Concat(BackendUnconfirmedStore.PendingModules()).Distinct().ToArray();
        if (failed.Length > 0)
        {
            Log.Warn($"前后端分离：{reason}前后端未确认退出：{string.Join("、", failed)}");
        }
        else
        {
            Log.Info($"前后端分离：{reason}前排空完成。");
        }
        Report(failed.Length == 0 ? "后台组件已安全退出。" : "收尾尚未确认，需要核对操作记录。");
        return Finish(failed);
        }
        finally { BackendOperationGate.Handover.Release(); }
    }

    private static async Task<bool> RecoverPendingDefenderAsync(TimeSpan? stopTimeout, IProgress<string>? progress)
    {
        const string module = BackendModules.System;
        if (BackendSessions.Snapshot().Any(c => c.ModuleId == module && !c.ExitConfirmed))
            throw new InvalidOperationException("原系统维护后端尚未确认退出。");
        if (BackendUnconfirmedStore.PendingModules().Contains(module))
            BackendUnconfirmedStore.RefreshChildren(module);
        var previous = BackendUnconfirmedStore.ReviewAll().SingleOrDefault(r => r.Module == module);
        if (previous is { CanAcknowledge: false })
            throw new InvalidOperationException("原系统维护后端或其子进程的身份尚未核实。");

        var worker = await BackendClient.StartAsync(module, CancellationToken.None);
        RecoverOutcome outcome;
        try
        {
            var result = await worker.InvokeAsync(BackendCommands.SystemRecover, new RecoverArgs { Scope = "defender" },
                progress, CancellationToken.None);
            outcome = BackendResults.RequireData<RecoverOutcome>(result, "Defender 会话恢复");
        }
        finally
        {
            await worker.QuiesceAsync(stopTimeout ?? BackendSessions.StopTimeoutFor(module));
        }
        if (outcome is not { Scope: "defender", Success: true, Verified: true,
                VerifiedSnapshot: { Complete: true, Module: module } snapshot }
            || !snapshot.RecoveryScopes.Any(s => s is { Id: "defender", Available: false, AffectedCount: 0 })
            || AppDataPaths.HasDefenderSessionJournal || !worker.ExitConfirmed || worker.RequiresAttention)
            throw new InvalidOperationException("Defender 临时状态清理未通过复核。" + outcome.Message);

        if (previous is null || !BackendUnconfirmedStore.IsDefenderCleanupCommand(previous.Command)
            || !Guid.TryParse(previous.SessionId, out var sessionId)) return false;
        if (!BackendUnconfirmedStore.ArchiveDefenderCleanup(sessionId, previous.Fingerprint))
            throw new InvalidOperationException("Defender 恢复证据已变化，原记录保留。");
        foreach (var client in BackendSessions.Snapshot().Where(c => c.ModuleId == module && c.SessionId == sessionId && c.ExitConfirmed))
            await client.ReleaseAcknowledgedSessionAsync();
        return true;
    }

    internal static async Task<IReadOnlyList<BackendUnconfirmedStore.Review>> PrepareReviewAsync(IReadOnlyCollection<string>? modules = null)
    {
        // The review entry point can itself stop workers; it never depends on a prior exit attempt.
        if (modules is null) await PrepareHandoverAsync("核对操作");
        else
        {
            using var blocked = BackendOperationGate.BlockNewOperations();
            using var control = BackendOperationGate.AllowControlOperations();
            await BackendOperationGate.Handover.WaitAsync();
            try
            {
                using var starts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await BackendOperationGate.WaitForStartsAsync(starts.Token);
                foreach (var client in BackendSessions.Snapshot().Where(c => modules.Contains(c.ModuleId)))
                {
                    try { await client.QuiesceAsync(BackendSessions.StopTimeoutFor(client.ModuleId)); }
                    catch (Exception ex) { Log.Warn("核对前停止模块失败，保留证据：" + client.ModuleId + "；" + ex.Message); }
                }
            }
            finally { BackendOperationGate.Handover.Release(); }
        }
        foreach (var module in BackendUnconfirmedStore.PendingModules().Where(m => modules is null || modules.Contains(m)))
        {
            try { BackendUnconfirmedStore.RefreshChildren(module); }
            catch (Exception ex) { Log.Warn("重新核对子进程失败，保留证据：" + ex.Message); }
        }
        return BackendUnconfirmedStore.ReviewAll().Where(r => modules is null || modules.Contains(r.Module)).ToArray();
    }

    internal static async Task ReleaseRecoveredSessionsAsync(string module)
    {
        foreach (var client in BackendSessions.Snapshot().Where(c => c.ModuleId == module && c.RequiresAttention && c.ExitConfirmed))
            await client.ReleaseAcknowledgedSessionAsync();
    }

    /// <summary>进程退出时的同步兜底排空（有界等待，失败只记录）。</summary>
    public static void DrainOnExit(TimeSpan timeout)
    {
        try
        {
            var task = Task.Run(() => PrepareHandoverAsync("退出", timeout));
            if (!task.Wait(timeout + TimeSpan.FromSeconds(2)))
            {
                Log.Warn("前后端分离：退出排空超时，不能确认剩余后端已退出；保留证据，禁止宣称交接完成。");
            }
        }
        catch (Exception ex)
        {
            Log.Warn("前后端分离：退出排空异常：" + ex.Message);
        }
    }

    /// <summary>把排空结果转成交接阻塞说明；空字符串表示可以继续。</summary>
    public static string DescribeBlocker(IReadOnlyList<string> failed, string action)
    {
        if (failed.Count == 0) return "";
        if (failed.Contains("显示工具需要驻留")) return "活动的显示设置需要保留当前窗口进程，未转入轻量托盘。";
        if (failed.Contains(DefenderRecoveryBlocker))
        {
            var other = failed.Where(item => item != DefenderRecoveryBlocker).ToArray();
            return DefenderRecoveryMessage + (other.Length == 0 ? "" : "\n" + DescribeBlocker(other, action));
        }
        if (failed.Contains(ColorRestore) || failed.Contains(ReticleClose))
        {
            var other = failed.Where(item => item != ColorRestore && item != ReticleClose).ToArray();
            return $"显示工具仍有待核对状态，已阻止{action}。请在「颜色与显示」核对并还原对应项目。"
                + (other.Length == 0 ? "" : "\n" + DescribeBlocker(other, action));
        }
        if (failed.Contains(DisplayRestore))
        {
            var other = failed.Where(module => module != DisplayRestore).ToArray();
            return $"未能确认原分辨率已恢复，已阻止{action}。请重新连接原显示器后重试，或在 Windows 显示设置中恢复。"
                + (other.Length == 0 ? "" : "\n" + DescribeBlocker(other, action));
        }
        var pending = BackendUnconfirmedStore.PendingModules();
        if (failed.Any(pending.Contains))
            return $"以下模块有待核对的操作记录（{string.Join("、", failed.Select(ModuleDisplayName))}），已阻止{action}。"
                + "这不等于后端仍在运行。请在设置中点击「核对未确认操作」查看操作、原因及恢复证据；单纯等待不会清除记录。";
        return $"以下官方后端未确认退出（{string.Join("、", failed.Select(ModuleDisplayName))}），已阻止{action}。请稍后重试。";
    }

    public static string ModuleDisplayName(string moduleId) =>
        BackendModules.All.TryGetValue(moduleId, out var spec) ? spec.DisplayName : BackendModules.Retired.TryGetValue(moduleId, out var old) ? old.DisplayName : moduleId;
}
