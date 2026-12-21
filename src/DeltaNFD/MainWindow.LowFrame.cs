using DeltaNFD.Backends;
using DeltaNFD.Native;
using DeltaNFD.Services;
using DeltaNFD.Services.Backends;
using DeltaNFD.ViewModels;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace DeltaNFD;

public sealed partial class MainWindow
{
    private bool LowFrameHasModal() => ContentFrame.XamlRoot is not { } root ||
        VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Any(p => p.IsOpen && p.Child is not ToolTip
        { IsHitTestVisible: false, IsTabStop: false, Content: string or TextBlock { IsHitTestVisible: false } });

    // Distinct from CanReleaseWinUi: this is an explicitly confirmed activation, never a passive
    // minimize. It does not require CloseToTray, and a partial/unknown stop never counts as idle.
    private async Task<string> LowFrameAdmissionAsync(FrameDisplayFollowSummary approved, string stamp)
    {
        if (!_startupChecksCompletedForTray) return "启动检查尚未结束，请完成当前提示后再开启帧格。";
        if (App.WindowsSessionEnding || _exitRequested || _deploymentInProgress || _factoryResetInProgress || _closePromptInProgress
            || App.PendingFileFallback is not null || SingleInstanceGuard.DeploymentInProgress())
            return "窗口正在退出、恢复或部署，未切换到低占用模式。";
        if (FsrMonitor.Active) return "请先停止 FSR4 监视，再切换到低占用模式。";
        if (_gpuWatchInFlight || _gameVersionChecking || UpdateViewModel.HasCurrentWork)
            return "版本、显卡状态检查或更新正在进行，请等它结束后再试。";
        if (_mcpOperations?.HasActive == true) return "外部接入任务尚未结束。请待其结束后，在帧格页手动开启低占用模式。";
        if (LowFrameHasModal()) return "请先关闭其他对话框或菜单，再开启帧格。";
        if (ServiceLocator.Frame.FrameModeActive) return "帧格已经在完整界面中运行。请先关闭帧格，然后重新开启。";
        if (ServiceLocator.PluginRuntime.HasInFlightOperations || ServiceLocator.PluginRuntime.RunningPluginIds.Count != 0)
            return "插件仍在运行或收尾；请先完成插件任务，完整界面会保留。";
        return await Task.Run(() =>
        {
            if (AppDataPaths.MigrationWarning is not null || OfflineModeGuard.BlocksNormalAutomation)
                return "请先在完整界面处理数据迁移或脱机恢复提示。";
            if (!LowFramePreference.Enabled || FrameDisplayFollowSummary.Read() != approved
                || !string.Equals(stamp, LowFrameEngine.GetConfigurationStamp(), StringComparison.Ordinal))
                return "确认后帧格配置已变化，未执行旧选择。请核对后重新开启。";
            var engineBlock = LowFrameEngine.GetBlocker();
            if (engineBlock.Length != 0) return engineBlock;
            if (ColorDisplaySession.RequiresResident) return "已有手动显示、准星或校准正在使用；请先还原或处理后再切换。";
            var sessions = BackendSessions.Snapshot();
            if (BackendOperationGate.HasStartingBackends || sessions.Any(c => c.HasInvocationInFlight || c.RequiresAttention)
                || BackendUnconfirmedStore.PendingModules().Count != 0)
                return "有任务尚在执行或有未核对的记录。请先完成任务或核对，原状态保留。";
            var running = sessions.Where(c => !c.ExitConfirmed).ToArray();
            if (running.Any(c => c.ModuleId == BackendModules.CpuFrame))
            {
                var cpu = BackendCpuFrameService.Instance.Latest;
                if (!GameObservationState.Fresh(cpu, DateTimeOffset.UtcNow) || cpu is null)
                    return "CPU / 帧格后台的状态尚未确认，请重新确认游戏状态后再试。";
                if (cpu.PowerLockActive || cpu.TempOptimizationApplied || cpu.GamePowerRestorePending != 0
                    || cpu.PriorityAppliedCount != 0 || cpu.GamePowerAppliedCount != 0 || cpu.Dwm.CheckingAfterRestart)
                    return "CPU / 帧格后台仍有已应用的独立设置或复查任务；请先完成后再切换。";
            }
            if (File.Exists(Path.Combine(AppDataPaths.Root, "defender-session.json")))
                return "仍有需要完整界面处理的系统恢复记录，本次未切换。";
            return "";
        });
    }

    internal async Task<string> TryEnterLowFrameAsync(FrameDisplayFollowSummary approved, string consentStamp)
    {
        if (_lightweightTrayTransition || _pluginExitInProgress || _deploymentInProgress || _factoryResetInProgress || _exitRequested)
            return "界面已有交接正在执行，请稍后重试。";
        if (!FrameMiniWindow.IsSupported) return "此版本的原生帧格小窗需要 Windows x64；请使用完整的 x64 程序目录。";
        var nav = NavView.IsEnabled;
        var frame = ContentFrame.IsEnabled;
        var drainAttempted = false;
        var permits = new ExitOperationScope();
        _lightweightTrayTransition = _pluginExitInProgress = true;
        try
        {
            NavView.IsEnabled = ContentFrame.IsEnabled = false;
            permits.Hold(ServiceLocator.PluginRuntime.BlockNewOperations());
            permits.Hold(BackendOperationGate.BlockNewOperations());
            permits.Hold(ServiceLocator.PauseGameMonitorConnections());
            // ShowAsync may complete just before WinUI removes the confirmation's closing popup.
            // Wait briefly for its actual removal; never dismiss a different dialog on the user's behalf.
            for (var i = 0; i < 6 && LowFrameHasModal(); i++) await Task.Delay(50);
            return await LowFrameEntry.RunAsync(consentStamp,
                () => LowFrameAdmissionAsync(approved, consentStamp), async () =>
                {
                    var ownership = await LowFrameEngine.CheckIdleWorkersBeforeHandoffAsync();
                    if (ownership.Length != 0) return ownership;
                    if (!await Views.DeltaGcPage.PauseForLowFrameAsync())
                        return "卡顿分析专业窗口仍在运行，请关闭后重试。";
                    drainAttempted = true;
                    await RtssBackendSession.StopAsync();
                    var pending = await BackendLifecycle.PrepareHandoverAsync("转入帧格低占用模式", idleTrayOnly: true);
                    return pending.Count == 0 ? "" : BackendLifecycle.DescribeBlocker(pending, "转入帧格低占用模式");
                }, LowFrameHandoff.PrepareAsync, () =>
                {
                    Log.Info("帧格低占用：小窗已就绪，旧后台已确认退出，正在释放完整界面。");
                    permits.Commit();
                    _committedExitOperations = permits;
                    try { RequestLowFrameExit(); }
                    catch { _committedExitOperations = null; permits.Release(); throw; }
                });
        }
        catch (Exception ex) { Log.Error("帧格低占用交接未完成", ex); return "帧格低占用交接未完成：" + ex.Message; }
        finally
        {
            permits.Dispose();
            if (!_exitRequested)
            {
                _lightweightTrayTransition = _pluginExitInProgress = false;
                NavView.IsEnabled = nav;
                ContentFrame.IsEnabled = frame;
                // Restore read-only observation after an aborted drain. Never replay a mutation or
                // replace a live/unknown worker. An explicit retry still requires a fresh confirmation.
                if (drainAttempted && !App.WindowsSessionEnding && !SingleInstanceGuard.DeploymentInProgress()
                    && !BackendSessions.Snapshot().Any(c => c.RequiresAttention) && BackendUnconfirmedStore.PendingModules().Count == 0)
                { _ = ServiceLocator.GameMonitor.ReconnectAsync(); RtssBackendSession.StartIfEnabled(); }
            }
        }
    }
}
