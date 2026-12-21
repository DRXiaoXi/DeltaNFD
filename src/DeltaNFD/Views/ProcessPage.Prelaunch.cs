using DeltaNFD.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeltaNFD.Views;

public sealed partial class ProcessPage
{
    private bool _memoryPrelaunchBusy, _syncMemoryPrelaunch, _memoryPrelaunchShown;
    private bool? _memoryPrelaunchDisabled;

    private void AttachMemoryPrelaunchGate()
    {
        Services.Backends.PageBackendSessions.Manager.Changed -= OnMemoryPrelaunchGateChanged;
        Services.Backends.PageBackendSessions.Manager.Changed += OnMemoryPrelaunchGateChanged;
        UpdateMemoryPrelaunchAvailability();
    }

    private void DetachMemoryPrelaunchGate()
    {
        Services.Backends.PageBackendSessions.Manager.Changed -= OnMemoryPrelaunchGateChanged;
    }

    private void OnMemoryPrelaunchGateChanged() =>
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_detachedFromWindow) UpdateMemoryPrelaunchAvailability();
        });

    private void UpdateMemoryPrelaunchAvailability()
    {
        if (MemoryPrelaunchToggle is null || _memoryPrelaunchBusy) return;
        MemoryPrelaunchToggle.IsEnabled = _memoryPrelaunchDisabled is not null
            && Services.Backends.PageBackendSessions.SystemWriteBlocker is null;
    }

    // 此辅助面板只需要预启动这一项，不枚举系统优化目录、HAGS 或虚拟化状态。
    private static Task<(bool? Disabled, string Detail)> ReadMemoryPrelaunchAsync() =>
        Inspection.InspectionScheduler.Run(async () =>
            Inspection.PrefetchInspection.Read((await Inspection.SystemTweakInspection.QueryMmAgentAsync()).ApplicationPreLaunchOn));

    private void DisplayMemoryPrelaunch((bool? Disabled, string Detail) status)
    {
        if (status.Disabled is not bool disabled) { MemoryPrelaunchUnknown(status.Detail); return; }
        _memoryPrelaunchDisabled = disabled;
        // Keep the control available after a change so the user can restore the same backup.
        _memoryPrelaunchShown |= !disabled;
        MemoryPrelaunchPanel.Visibility = _memoryPrelaunchShown ? Visibility.Visible : Visibility.Collapsed;
        _syncMemoryPrelaunch = true;
        try
        {
            MemoryPrelaunchToggle.OnContent = "已关闭";
            MemoryPrelaunchToggle.OffContent = "尚未全部关闭";
            MemoryPrelaunchToggle.IsOn = disabled;
        }
        finally { _syncMemoryPrelaunch = false; }
        MemoryPrelaunchStatusText.Text = Services.Backends.PageBackendSessions.SystemWriteBlocker is { } blocker
            ? status.Detail + "\n" + blocker
            : status.Detail;
    }

    private void MemoryPrelaunchUnknown(string message)
    {
        _memoryPrelaunchDisabled = null;
        _memoryPrelaunchShown = true;
        MemoryPrelaunchPanel.Visibility = Visibility.Visible;
        MemoryPrelaunchToggle.OnContent = MemoryPrelaunchToggle.OffContent = "状态待确认";
        MemoryPrelaunchStatusText.Text = message + "\n请重新检测；未将未知状态视为已关闭。";
    }

    private async Task LoadMemoryPrelaunchAsync()
    {
        if (_memoryPrelaunchBusy || _detachedFromWindow) return;
        _memoryPrelaunchBusy = true;
        MemoryPrelaunchToggle.IsEnabled = MemoryPrelaunchRefreshButton.IsEnabled = false;
        MemoryPrelaunchStatusText.Text = "正在检测预启动…";
        try { DisplayMemoryPrelaunch(await ReadMemoryPrelaunchAsync()); }
        catch (Exception ex)
        {
            Log.Error("内存回收页预启动检测失败", ex);
            MemoryPrelaunchUnknown("预启动检测失败：" + ex.Message);
        }
        finally
        {
            _memoryPrelaunchBusy = false;
            MemoryPrelaunchRefreshButton.IsEnabled = true;
            UpdateMemoryPrelaunchAvailability();
        }
    }

    private async void MemoryPrelaunchRefresh_Click(object sender, RoutedEventArgs e) => await LoadMemoryPrelaunchAsync();

    private async void MemoryPrelaunchToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncMemoryPrelaunch || _memoryPrelaunchBusy || _detachedFromWindow || _memoryPrelaunchDisabled is null) return;
        var blocker = Services.Backends.PageBackendSessions.SystemWriteBlocker;
        if (blocker is null)
        {
            try
            {
                if (DeltaForceLocator.IsGameRunning())
                    blocker = "请完全退出三角洲后再修改预启动设置。";
            }
            catch (Exception ex)
            {
                Log.Warn("内存回收页预启动游戏状态复核失败：" + ex.Message);
                blocker = "无法确认三角洲运行状态，预启动设置暂不可修改。";
            }
        }
        if (blocker is not null)
        {
            _syncMemoryPrelaunch = true;
            try { MemoryPrelaunchToggle.IsOn = _memoryPrelaunchDisabled.Value; }
            finally { _syncMemoryPrelaunch = false; }
            MemoryPrelaunchStatusText.Text = blocker;
            UpdateMemoryPrelaunchAvailability();
            return;
        }
        var disable = MemoryPrelaunchToggle.IsOn;
        _memoryPrelaunchBusy = true;
        MemoryPrelaunchToggle.IsEnabled = MemoryPrelaunchRefreshButton.IsEnabled = false;
        MemoryPrelaunchStatusText.Text = disable ? "正在备份并关闭预启动…" : "正在按备份还原预启动…";
        try
        {
            var result = disable
                ? await ServiceLocator.SystemTweaks.DisableAsync(SystemTweak.Prefetch)
                : await ServiceLocator.SystemTweaks.RestoreAsync(SystemTweak.Prefetch);
            OptimizationScan.Invalidate();
            DisplayMemoryPrelaunch(await ReadMemoryPrelaunchAsync());
            MemoryPrelaunchStatusText.Text = result.Message + "\n" + MemoryPrelaunchStatusText.Text
                + (result.RequiresReboot ? "\n部分配置需重启后生效。" : "");
            if (!result.Success && !_detachedFromWindow && XamlRoot is not null)
                await new ContentDialog { XamlRoot = XamlRoot, Title = "预启动设置未完成",
                    Content = MemoryPrelaunchStatusText.Text, CloseButtonText = "知道了" }.ShowWithBackendRecoveryAsync();
        }
        catch (Exception ex)
        {
            OptimizationScan.Invalidate();
            Log.Error("内存回收页预启动设置未完成", ex);
            MemoryPrelaunchUnknown("预启动设置未完成：" + ex.Message);
            if (!_detachedFromWindow && XamlRoot is not null)
                try { await new ContentDialog { XamlRoot = XamlRoot, Title = "预启动设置未完成",
                    Content = MemoryPrelaunchStatusText.Text, CloseButtonText = "知道了" }.ShowWithBackendRecoveryAsync(); }
                catch (Exception dialogError) { Log.Error("预启动设置错误提示未能显示", dialogError); }
        }
        finally
        {
            _memoryPrelaunchBusy = false;
            MemoryPrelaunchRefreshButton.IsEnabled = true;
            UpdateMemoryPrelaunchAvailability();
        }
    }
}
