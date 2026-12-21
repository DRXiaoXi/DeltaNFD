using System.Diagnostics;
using DeltaNFD.Services;
using DeltaNFD.Services.Backends;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeltaNFD.Views;

/// <summary>
/// 一键帧格模式「开启 / 退出」的共享 UI 流程：
/// 确认对话框（含"不重启生效"的风险警告）→ 调用服务激活/退出 → 询问是否立即重启 → 展示结果。
/// 开关的回拨由调用方负责（调用方持有 suppress 标志）。
/// </summary>
internal static class FrameModeFlow
{
    /// <summary>生成开启确认文案（按当前帧格配置区分；不安全的目标已在预检阶段被拦截）。</summary>
    public static string BuildActivateConfirmText(IFrameService frame)
    {
        if (frame.GpuSpoofEnabled && frame.IsGpuSpoofInFrame)
        {
            if (frame.GpuSpoofApplyMode == GpuSpoofApplyMode.Reboot)
            {
                return "开启后立即执行：\n" +
                       $"· 显卡伪装为「{frame.GpuSpoofFakeName}」，重启电脑后生效\n" +
                       "· 创建登录自启动任务，重启后本程序自动运行并保持帧格模式开启\n" +
                       "· 已打开功能开关的自动内存回收随帧格启停\n" +
                       "· 其余功能（电源锁定 / 游戏节能 / 忽略定时器请求 / DWM 监控）按帧格页各自开关执行";
            }

            var text = "开启后立即执行：\n" +
                       "· 已打开功能开关的自动内存回收随帧格启停\n" +
                       $"· 显卡伪装为「{frame.GpuSpoofFakeName}」\n" +
                       "· 禁用并重新启用目标显卡，使伪装立即生效\n\n" +
                       "⚠ 重载显卡时屏幕会闪烁或短暂黑屏，正在运行的游戏和 3D 应用可能崩溃；" +
                       "已加保险：45 秒后系统自动重新启用显卡。";

            return text;
        }

        return "开启后执行已选择的帧格功能；自动内存回收只有其功能开关已开启时才会执行，不强制开启未选择的功能。";
    }

    /// <summary>生成退出确认文案（按当前帧格配置区分）。</summary>
    public static async Task<string> BuildDeactivateConfirmTextAsync(IFrameService frame)
    {
        if (frame.IsGpuSpoofInFrame && frame.GpuSpoofApplyMode == GpuSpoofApplyMode.DeviceRestart)
        {
            var safe = await frame.IsPathDrivingDisplayAsync(frame.GpuSpoofRegistryPath) == false;
            return safe
                ? "退出后将还原显卡原始型号并重载显卡立即生效（屏幕会闪烁/短暂黑屏，45 秒后系统自动重新启用显卡兜底）。"
                : "退出后将还原显卡原始型号并重载显卡立即生效（台式机放宽限制）。" +
                  "45 秒后系统自动重新启用显卡兜底；重载后需在 1 分钟内确认显示器亮屏，超时未确认自动重启。";
        }

        if (frame.IsGpuSpoofInFrame)
        {
            return "退出后将还原显卡原始型号、移除登录自启动任务，并需要重启电脑完成还原。";
        }

        return "退出后停止帧格专属功能（电源锁定、游戏节能与忽略定时器请求停止，开关设置保留）；「DWM 监控」为独立开关，保持你的设置不变。";
    }

    // The UI and MCP share one in-flight confirmation, not a queue of clicks. The service's
    // existing operation lock and backend readiness checks still guard the actual work.
    private static int _direction; // 0 idle, 1 activate, 2 deactivate, 3 save preference, 4 committed to child
    internal static bool LowFrameSubmitted => Volatile.Read(ref _direction) == 4;
    internal static string BusyText => Volatile.Read(ref _direction) switch
    {
        1 => "正在处理开启请求…", 2 => "正在处理关闭请求…", 3 => "正在保存低占用模式选项…",
        4 => "已提交低占用模式交接，正在退出完整界面…", _ => ""
    };
    internal static string LastIssue { get; private set; } = "";
    internal static event Action? SwitchChanged;
    internal const string OfflineMessage = "脱机模式或恢复流程中，普通帧格已锁定。";

    // An IFrameService adapter has no display-preference contract. Never consult the player's files for it.
    private static async Task<FrameDisplayFollowSummary?> ReadDisplayFollowAsync(IFrameService frame) =>
        frame is FrameService ? await Task.Run(FrameDisplayFollowSummary.Read) : null;

    private static string DisplayFollowNote(FrameDisplayFollowSummary? saved, bool starting)
    {
        if (saved is null) return "";
        var text = "\n\n颜色与显示 · 帧格联动偏好（不是屏幕当前状态）\n" + saved.SelectionText;
        if (!starting) return text + "\n退出只关闭或还原帧格持有的显示项，手动应用项保留。";
        if (saved.ResolutionOptions.Enabled)
            text += "\n主显示器试切使用全屏拉伸；超时未确认会尝试还原。";
        return text + "\n手动应用项保留。";
    }

    internal static async Task<LowFramePreference.Snapshot> SaveLowFramePreferenceAsync(FrameService frame, bool enabled,
        LowFramePreference.Snapshot reviewed, CancellationToken cancel)
    {
        if (!ReferenceEquals(frame, ServiceLocator.Frame) || frame.FrameModeEnabled)
            throw new InvalidOperationException("请先关闭帧格，再修改低占用模式。");
        if (enabled && !DeltaNFD.Native.FrameMiniWindow.IsSupported)
            throw new InvalidOperationException("此版本的低占用小窗仅支持 Windows x64。");
        if (Interlocked.CompareExchange(ref _direction, 3, 0) != 0)
            throw new InvalidOperationException("帧格正在处理其他请求，请稍后再修改低占用模式。");
        try
        {
            NotifySwitchChanged();
            return await Task.Run(() => frame.SetLowFramePreference(enabled, reviewed, cancel), cancel);
        }
        finally { Volatile.Write(ref _direction, 0); NotifySwitchChanged(); }
    }

    public static Task RunActivateAsync(XamlRoot root, IFrameService frame) => RunToggleAsync(root, frame, true);
    public static Task RunDeactivateAsync(XamlRoot root, IFrameService frame) => RunToggleAsync(root, frame, false);

    internal static async Task RunToggleAsync(XamlRoot root, IFrameService frame, bool requested, Func<bool>? ownsRequest = null)
    {
        int stateChanged = 0;
        void TrackState(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if ((e.PropertyName is null or "" or nameof(IFrameService.FrameModeEnabled)) && frame.FrameModeEnabled == requested)
                Interlocked.Exchange(ref stateChanged, 1);
        }
        bool IsCurrent() => Volatile.Read(ref stateChanged) == 0 && root.Content is FrameworkElement { IsLoaded: true }
            && (ownsRequest?.Invoke() ?? true) && requested != frame.FrameModeEnabled;
        if (!IsCurrent() || Interlocked.CompareExchange(ref _direction, requested ? 1 : 2, 0) != 0) return;
        frame.PropertyChanged += TrackState;
        try
        {
            LastIssue = "";
            NotifySwitchChanged();
            async Task<bool> CanContinueAsync()
            {
                if (!IsCurrent()) return false;
                // The offline state file may be locked by recovery. Never wait on its mutex on the UI thread.
                if (await Task.Run(static () => OfflineModeGuard.BlocksNormalAutomation))
                {
                    ReportIssue(OfflineMessage);
                    return false;
                }
                return IsCurrent();
            }
            if (!await CanContinueAsync()) return;
            if (requested) await RunActivateCoreAsync(root, frame, CanContinueAsync);
            else await RunDeactivateCoreAsync(root, frame, CanContinueAsync);
        }
        catch (Exception ex)
        {
            var action = requested ? "开启" : "退出";
            ReportIssue("帧格" + action + "未完成：" + ex.Message);
            await ReportFailureAsync(root, action, ex);
        }
        finally
        {
            frame.PropertyChanged -= TrackState;
            // A committed handoff owns this process until exit. Late UI/MCP clicks must not start it again.
            Interlocked.CompareExchange(ref _direction, 0, requested ? 1 : 2);
            NotifySwitchChanged();
        }
    }

    private static void NotifySwitchChanged()
    {
        foreach (Action observer in SwitchChanged?.GetInvocationList() ?? [])
            try { observer(); } catch (Exception ex) { Log.Warn("帧格开关显示刷新失败：" + ex.Message); }
    }

    private static void ReportIssue(string text)
    {
        LastIssue = text;
        NotifySwitchChanged();
    }

    private static void ReportResult(string action, OperationResult result)
    {
        if (!result.Success || result.IsPartial || result.OutcomeUnknown)
            ReportIssue(action + (result.OutcomeUnknown ? "结果待核对：" : result.IsPartial ? "部分完成：" : "未完成：") + result.Message);
    }

    private static async Task RunActivateCoreAsync(XamlRoot root, IFrameService frame, Func<Task<bool>> canContinue)
    {
        if (AppSettingsStore.Read().FrameStartupRecoveryPending)
        {
            ReportIssue("上次帧格设置尚待核对，本次未开启。");
            App.MainWindow?.RefreshFrameRecoveryNotice();
            return;
        }
        var displayFrame = frame as FrameService;
        if (displayFrame is not null && !ReferenceEquals(displayFrame, ServiceLocator.Frame))
        { ReportIssue("帧格服务已变化，请返回帧格页重新确认。"); return; }
        // Adapters never read the player's preference or gain access to the live window. Only a
        // real opt-in freezes the settings whose effects the user is about to review.
        var preference = displayFrame is null ? default : await Task.Run(LowFramePreference.Read);
        var consentStamp = preference.Enabled ? await Task.Run(LowFrameEngine.GetConfigurationStamp) : "";
        // 硬拦截预检：目标显卡正在驱动显示器（或无法确认）时禁止重载——
        // 禁用正在输出画面的显卡会造成无法恢复的黑屏（内屏直连 dGPU 的机型尤其如此）。
        if (frame.GpuSpoofEnabled && frame.IsGpuSpoofInFrame &&
            frame.GpuSpoofApplyMode == GpuSpoofApplyMode.DeviceRestart &&
            await frame.IsPathDrivingDisplayAsync(frame.GpuSpoofRegistryPath) != false)
        {
            ReportIssue("目标显卡正在驱动显示器或归属待核对，已阻止重载。");
            await ShowMessageAsync(root, "无法使用「不重启生效」",
                "目标显卡正在驱动你的显示器（或无法确认显示器归属），重载显卡会造成无法恢复的黑屏。\n\n" +
                "请改用「重启生效」模式：伪装写入后重启电脑即可生效，不会黑屏。");
            return;
        }

        var saved = await ReadDisplayFollowAsync(frame);
        if (!await canContinue()) return;
        var resolution = saved?.ResolutionOptions;
        var confirmation = BuildActivateConfirmText(frame) + DisplayFollowNote(saved, starting: true);
        if (preference.Enabled)
            confirmation += "\n\n低占用模式：完整界面将退出，运行时只保留小窗。关闭帧格后会回到「帧格」页。" +
                "\n若所选功能需要完整界面，本次不会开启。";
        if (!await ConfirmAsync(root, "开启一键帧格模式？", confirmation, preference.Enabled))
        {
            return;
        }

        if (!await canContinue()) return;
        if (!await EnsureReviewedAsync(root, frame.GpuSpoofEnabled && frame.IsGpuSpoofInFrame, canContinue))
        { if (LastIssue.Length == 0) ReportIssue("旧操作尚待核对，本次未开启。"); return; }
        var current = await ReadDisplayFollowAsync(frame);
        if (!await canContinue()) return;
        if (current?.ResolutionOptions != resolution)
        { ReportIssue("分辨率联动设置已变化，请核对尺寸后重新开启。"); return; }
        if (current != saved)
        { ReportIssue("显示联动设置已变化，请核对后重新开启帧格。"); return; }

        if (displayFrame is not null)
        {
            if (await Task.Run(LowFramePreference.Read) != preference)
            { ReportIssue("低占用模式选项已变化，本次未开启。请重新确认。"); return; }
            if (preference.Enabled)
            {
                if (string.IsNullOrWhiteSpace(consentStamp) || consentStamp != await Task.Run(LowFrameEngine.GetConfigurationStamp))
                { ReportIssue("确认期间帧格配置已变化，本次未开启。请核对后重试。"); return; }
                if (!await canContinue()) return;
                var window = App.MainWindow;
                var issue = saved is not null && window is not null && window.Content?.XamlRoot == root && window.GetPlayerDeskAvailability("frame").Enabled
                    ? await window.TryEnterLowFrameAsync(saved!, consentStamp)
                    : "当前窗口或帧格状态已变化，请返回帧格页重试。";
                if (issue == "") Volatile.Write(ref _direction, 4);
                else
                {
                    issue = string.IsNullOrWhiteSpace(issue) ? "交接结果未确认，请在完整界面核对后重试。" : issue;
                    ReportIssue(issue);
                    await ShowMessageAsync(root, "未切换到低占用模式", issue);
                }
                return; // Submitted and denied handoffs alike: never fall through to a second, normal activation.
            }
            if (!await canContinue()) return;
        }

        var result = displayFrame is null ? await frame.ActivateFrameModeAsync()
            : await displayFrame.ActivateFrameModeAsync(automatic: false,
                confirmResolution: (width, height, deadline) => ConfirmResolutionAsync(root, width, height, deadline),
                expectedResolution: resolution, expectedDisplayLinks: saved);
        ReportResult("开启", result);
        if (!result.Success && BackendAttention.Snapshot().Any(n => n.Module == DeltaNFD.Backends.BackendModules.CpuFrame))
        {
            App.MainWindow?.RefreshFrameRecoveryNotice();
            return;
        }
        if (!result.Success)
        {
            try
            {
                var incomplete = await frame.GetIncompletePowerBackupsAsync();
                if (incomplete.Count > 0)
                {
                    AppSettingsStore.UpdateRequired(s => s.FrameStartupRecoveryPending = true);
                    App.MainWindow?.RefreshFrameRecoveryNotice();
                    return;
                }
            }
            catch (Exception ex)
            {
                Log.Error("帧格旧备份预检失败", ex);
                result = OperationResult.Fail(result.Message + "\n旧备份预检失败，未隔离记录：" + ex.Message);
            }
        }
        if (!result.Success)
        {
            await ShowResultAsync(root, "开启失败", result, frame.IsGpuSpoofInFrame);
            return;
        }

        if (result.RequiresDisplayConfirm)
        {
            // 台式机 + 目标显卡正在驱动显示器：45 秒自动恢复进程已启动，要求 1 分钟内确认亮屏
            if (await RunDisplayConfirmCountdownAsync(root, frame) && (result.IsPartial || result.OutcomeUnknown))
                await ShowResultAsync(root, "帧格部分功能仍待处理", result, frame.IsGpuSpoofInFrame);
            return;
        }

        if (result.RequiresReboot)
        {
            await AskRebootAsync(root, frame, "显卡已伪装", result);
        }
        else
        {
            await ShowResultAsync(root, result.IsPartial ? "帧格已部分开启" : "帧格模式已开启", result, frame.IsGpuSpoofInFrame);
        }
    }

    private static async Task RunDeactivateCoreAsync(XamlRoot root, IFrameService frame, Func<Task<bool>> canContinue)
    {
        var confirmation = await BuildDeactivateConfirmTextAsync(frame);
        var saved = await ReadDisplayFollowAsync(frame);
        if (!await canContinue()) return;
        // Stop is governed by live ownership, not by the saved choices. A bad/changed preference must not strand a lease.
        confirmation += DisplayFollowNote(saved, starting: false);
        if (!await ConfirmAsync(root, "退出一键帧格模式？", confirmation))
        {
            return;
        }

        if (!await canContinue()) return;
        if (!await EnsureReviewedAsync(root, frame.IsGpuSpoofInFrame, canContinue))
        { if (LastIssue.Length == 0) ReportIssue("旧操作尚待核对，本次未退出。"); return; }
        if (!await canContinue()) return;

        var result = await frame.DeactivateFrameModeAsync();
        ReportResult("退出", result);
        if (!result.Success)
        {
            await ShowResultAsync(root, "退出失败", result, frame.IsGpuSpoofInFrame);
            return;
        }

        if (result.RequiresDisplayConfirm)
        {
            if (await RunDisplayConfirmCountdownAsync(root, frame) && (result.IsPartial || result.OutcomeUnknown))
                await ShowResultAsync(root, "帧格退出尚未全部完成", result, frame.IsGpuSpoofInFrame);
            return;
        }

        if (result.RequiresReboot)
        {
            await AskRebootAsync(root, frame, "显卡已还原", result);
        }
        else
        {
            await ShowResultAsync(root, result.IsPartial ? "帧格退出尚未全部完成" : "已退出帧格模式", result, frame.IsGpuSpoofInFrame);
        }
    }

    private static async Task<bool> EnsureReviewedAsync(XamlRoot root, bool includesGpu, Func<Task<bool>> canContinue)
    {
        var blocker = FrameBackendReadiness.DescribeBlocker(includesGpu);
        if (blocker.Length == 0) return true;
        if (BackendAttention.Snapshot().Any(n => n.Module == DeltaNFD.Backends.BackendModules.CpuFrame))
        {
            App.MainWindow?.RefreshFrameRecoveryNotice();
            return false;
        }
        var choice = await new ContentDialog
        {
            XamlRoot = root, Title = "帧格需要先处理旧操作",
            Content = new TextBlock { Text = blocker, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = "核对并处理旧记录", CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
        }.ShowWithBackendRecoveryAsync(hasReviewAction: true);
        if (choice != ContentDialogResult.Primary || !await canContinue()) return false;
        await BackendReviewFlow.RunAsync(root, FrameBackendReadiness.RequiredModules(includesGpu));
        blocker = FrameBackendReadiness.DescribeBlocker(includesGpu);
        if (blocker.Length == 0) return true;
        await ShowMessageAsync(root, "旧操作尚未处理完成", blocker);
        return false;
    }

    private static async Task ReportFailureAsync(XamlRoot root, string action, Exception ex)
    {
        Log.Error("帧格" + action + "界面流程失败", ex);
        try { await ShowResultAsync(root, "帧格" + action + "未完成", OperationResult.Fail(ex.Message), includesGpu: false); }
        catch (Exception dialogError) { Log.Error("帧格失败提示无法显示", dialogError); }
    }

    internal static async Task<bool> ConfirmResolutionAsync(XamlRoot root, int width, int height, long deadline, CancellationToken cancellation = default)
    {
        if (cancellation.IsCancellationRequested || root.Content is not FrameworkElement { IsLoaded: true } content || Stopwatch.GetTimestamp() >= deadline)
            return false;

        var countdown = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = $"保留 {width} × {height}？",
            Content = countdown,
            PrimaryButtonText = "保留分辨率",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
        };
        var initialRemaining = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), deadline);
        if (initialRemaining <= TimeSpan.Zero || cancellation.IsCancellationRequested) return false;
        using var dialogCts = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        dialogCts.CancelAfter(initialRemaining);
        var timer = content.DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(150);
        void UpdateCountdown()
        {
            var remaining = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), deadline);
            var seconds = (int)Math.Ceiling(remaining.TotalSeconds);
            countdown.Text = $"GPU 全屏拉伸已应用。剩余 {Math.Max(0, seconds)} 秒，超时自动恢复原分辨率。";
            if (seconds <= 0)
            {
                timer.Stop();
                try { dialogCts.Cancel(); } catch (ObjectDisposedException) { }
            }
        }
        timer.Tick += (_, _) => UpdateCountdown();
        try
        {
            UpdateCountdown();
            timer.Start();
            var result = await dialog.ShowGatedAsync(dialogCts.Token);
            return result == ContentDialogResult.Primary && !cancellation.IsCancellationRequested && Stopwatch.GetTimestamp() < deadline;
        }
        finally { timer.Stop(); }
    }

    /// <summary>
    /// 台式机重载显卡后的 1 分钟亮屏确认倒计时：
    /// 确认亮屏 → 完成（撤销兜底）；倒计时归零未确认 → 自动重启电脑恢复显示。
    /// </summary>
    private static async Task<bool> RunDisplayConfirmCountdownAsync(XamlRoot root, IFrameService frame)
    {
        var remaining = 60;
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = "请确认显示器处于亮屏状态",
            Content = "显卡已重载并生效。\n\n" +
                      "如果显示器亮屏正常，请点击下方按钮完成确认；\n" +
                      "如果屏幕黑屏且倒计时结束仍未亮起，电脑将自动重启以恢复显示。",
            PrimaryButtonText = $"显示器亮屏正常（{remaining} 秒）",
            SecondaryButtonText = "黑屏，立即重启",
            DefaultButton = ContentDialogButton.Primary,
        };

        var dispatcher = ((FrameworkElement?)root.Content)?.DispatcherQueue
            ?? Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        using var timeoutCts = new CancellationTokenSource();
        var timer = dispatcher.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(1);
        timer.Tick += (_, _) =>
        {
            remaining--;
            if (remaining > 0)
            {
                dialog.PrimaryButtonText = $"显示器亮屏正常（{remaining} 秒）";
                return;
            }

            timer.Stop();
            try { timeoutCts.Cancel(); } catch (ObjectDisposedException) { }
        };
        void OnOpened(ContentDialog _, ContentDialogOpenedEventArgs __)
        {
            if (remaining > 0) timer.Start();
            else try { timeoutCts.Cancel(); } catch (ObjectDisposedException) { }
        }
        dialog.Opened += OnOpened;

        ContentDialogResult result;
        try
        {
            result = await dialog.ShowGatedAsync(timeoutCts.Token);
        }
        finally
        {
            dialog.Opened -= OnOpened;
            timer.Stop();
        }

        if (result == ContentDialogResult.Primary)
        {
            // 亮屏确认完成；45 秒兜底进程随后执行 Enable-PnpDevice 时对已启用设备是空操作
            await ShowMessageAsync(root, "确认完成", "显示器状态正常，帧格模式运行中。");
            return true;
        }

        // 倒计时超时或用户选择立即重启
        frame.RebootNow();
        return false;
    }

    private static async Task<bool> ConfirmAsync(XamlRoot root, string title, string content, bool lowFrame = false)
        => await new ContentDialog
        {
            XamlRoot = root,
            Title = title,
            Content = content,
            PrimaryButtonText = lowFrame ? "开启并切换到小窗" : "确认",
            CloseButtonText = "取消",
            DefaultButton = lowFrame ? ContentDialogButton.Close : ContentDialogButton.Primary,
        }.ShowWithBackendRecoveryAsync() == ContentDialogResult.Primary;

    private static async Task AskRebootAsync(XamlRoot root, IFrameService frame, string title, OperationResult result)
    {
        var advice = FrameFailureGuidance.ForResult(result);
        var question = "是否立即重启电脑？（未保存的文件会被强制关闭）";
        var content = BuildResultContent(result, advice);
        content.Children.Add(new TextBlock { Text = question, TextWrapping = TextWrapping.Wrap });
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = title,
            Content = new ScrollViewer { MaxHeight = 420, Content = content },
            PrimaryButtonText = "立即重启",
            CloseButtonText = "稍后自己重启",
            DefaultButton = ContentDialogButton.Primary,
        };

        if (await dialog.ShowWithBackendRecoveryAsync() == ContentDialogResult.Primary)
        {
            frame.RebootNow();
        }
    }

    private static async Task ShowResultAsync(XamlRoot root, string title, OperationResult result, bool includesGpu)
    {
        var advice = FrameFailureGuidance.ForResult(result);
        if (advice.Count == 0) { await ShowMessageAsync(root, title, result.Message); return; }
        Log.Warn(title + "：" + result.Message);
        var content = BuildResultContent(result, advice);
        var canReview = false;
        try { canReview = FrameBackendReadiness.DescribeBlocker(includesGpu).Length > 0; }
        catch (Exception ex) { Log.Warn("帧格处理建议未能核对旧记录入口：" + ex.Message); }
        var choice = await new ContentDialog
        {
            XamlRoot = root, Title = title, Content = new ScrollViewer { MaxHeight = 420, Content = content },
            PrimaryButtonText = canReview ? "核对并处理旧操作" : "", CloseButtonText = "知道了",
            DefaultButton = ContentDialogButton.Close,
        }.ShowWithBackendRecoveryAsync(hasReviewAction: canReview);
        if (canReview && choice == ContentDialogResult.Primary)
            await BackendReviewFlow.RunAsync(root, FrameBackendReadiness.RequiredModules(includesGpu));
    }

    private static StackPanel BuildResultContent(OperationResult result, IReadOnlyList<FrameFailureAdvice> advice)
    {
        var content = new StackPanel { Spacing = 12, MaxWidth = 620 };
        if (advice.Count == 0)
        {
            content.Children.Add(new TextBlock { Text = result.Message, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
            return content;
        }
        content.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap,
            Text = result.OutcomeUnknown ? "本次操作结果尚未确认，请先核对当前状态。"
                : result.IsPartial ? "部分功能已经执行，以下项目仍需处理；当前不能视为全部生效。" : "本次操作未完成，请按对应原因处理后重试。" });
        foreach (var item in advice)
            content.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true,
                Text = item.Title + "\n" + item.Explanation + "\n\n" + item.Steps });
        content.Children.Add(new Expander { Header = "技术详情（可展开复制）", HorizontalAlignment = HorizontalAlignment.Stretch,
            Content = new TextBlock { Text = result.Message + (string.IsNullOrWhiteSpace(result.DiagnosticsDirectory) ? "" : "\n诊断目录：" + result.DiagnosticsDirectory),
                TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true } });
        return content;
    }

    private static Task ShowMessageAsync(XamlRoot root, string title, string message)
        => new ContentDialog
        {
            XamlRoot = root,
            Title = title,
            Content = message,
            CloseButtonText = "知道了",
            DefaultButton = ContentDialogButton.Close,
        }.ShowWithBackendRecoveryAsync();
}
