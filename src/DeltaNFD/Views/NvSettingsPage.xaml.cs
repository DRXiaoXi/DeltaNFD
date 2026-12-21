using System.ComponentModel;
using DeltaNFD.Services;
using DeltaNFD.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeltaNFD.Views;

public sealed partial class NvSettingsPage : Page, INotifyPropertyChanged
{
    public string TargetLabel => "当前主进程：" + DeltaNFD.Services.GameTargetService.Default.Current.DisplayName;
    public NvSettingsViewModel ViewModel { get; } = new();
    private bool _active;
    private int _pageEpoch;

    /// <summary>非 N 卡（或 NVAPI 不可用）且检测已完成时显示提示（加载中不闪红）。</summary>
    public bool ShowNoNvidia => !ViewModel.IsLoading && !ViewModel.EnvironmentReady;

    /// <summary>锁定按钮可用：环境就绪、未锁定、不忙。</summary>
    public bool CanLock => ViewModel.EnvironmentReady && ViewModel.CanRefresh && !ViewModel.DrsFilesLocked;

    /// <summary>解锁按钮可用：已锁定、不忙。</summary>
    public bool CanUnlock => ViewModel.DrsFilesLocked && ViewModel.CanRefresh;

    public bool CanReset => ViewModel.CanEditOptions && !ViewModel.DrsFilesLocked;

    public event PropertyChangedEventHandler? PropertyChanged;

    public NvSettingsPage()
    {
        NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Disabled;
        InitializeComponent();
        Loaded += (_, _) =>
        {
            _active = true;
            _pageEpoch++;
            ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
            ViewModel.PropertyChanged += OnViewModelPropertyChanged;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TargetLabel)));
            NotifyDerivedProperties();
        };
        Unloaded += (_, _) =>
        {
            if (IsLoaded) return;
            _active = false;
            _pageEpoch++;
            ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        };

        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(NvSettingsViewModel.EnvironmentReady)
            or nameof(NvSettingsViewModel.DrsFilesLocked)
            or nameof(NvSettingsViewModel.LockBusy)
            or nameof(NvSettingsViewModel.IsLoading)
            or nameof(NvSettingsViewModel.IsSelectingOption)
            or nameof(NvSettingsViewModel.IsApplying))
        {
            NotifyDerivedProperties();
        }
    }

    private void NotifyDerivedProperties()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowNoNvidia)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanLock)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanUnlock)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanReset)));
    }

    private async void RowCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        try
        {
            if (sender is not ComboBox combo || combo.Tag is not uint id) return;
            var row = ViewModel.Rows.FirstOrDefault(r => r.Id == id);
            if (row is null || ViewModel.IsLoading || row.SelectedIndex == combo.SelectedIndex) return;
            // OneWay 回填避免未确认的「开启」先进入待写入状态；取消后立即复原显示。
            await ViewModel.SelectOptionAsync(row, combo.SelectedIndex, ConfirmRebarAsync);
            combo.SelectedIndex = row.SelectedIndex;
            ViewModel.OnRowSelectionChanged();
        }
        catch (Exception ex)
        {
            Log.Error("显卡设置选项切换异常", ex);
            ViewModel.StatusText = "选项切换失败：" + ex.Message;
        }
    }

    private void OpenShaderRecovery_Click(object sender, RoutedEventArgs e)
        => Frame.Navigate(typeof(ShaderRecoveryPage), "nvsettings");

    private void ScaleToggle_Toggled(object sender, RoutedEventArgs e)
    {
        // 缩放行覆盖开关变化 → 刷新待应用计数
        ViewModel.OnRowSelectionChanged();
    }

    private void ScaleSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        // 滑条拖动（含程序化回填触发的初值）→ 刷新待应用计数；TwoWay 绑定先更新 SelectedScale
        ViewModel.OnRowSelectionChanged();
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await ViewModel.LoadAsync();
        }
        catch (Exception ex)
        {
            Log.Error("显卡设置刷新异常", ex);
            ViewModel.StatusText = "刷新失败：" + ex.Message;
        }
    }

    private async void ApplyButton_Click(object sender, RoutedEventArgs e)
    {
        var epoch = _pageEpoch;
        try
        {
            var result = await ViewModel.ApplyChangesAsync(ConfirmRebarAsync);
            if (_active && epoch == _pageEpoch && result is { Success: false, IsPartial: false, OutcomeUnknown: false })
            {
                await ShowErrorAsync(result.Message);
            }
        }
        catch (Exception ex)
        {
            Log.Error("显卡设置应用异常", ex);
            ViewModel.StatusText = "应用更改失败：" + ex.Message;
            if (_active && epoch == _pageEpoch) await ShowErrorAsync(ex.Message);
        }
    }

    private async void SaveDlssIndicator_Click(object sender, RoutedEventArgs e)
    {
        var epoch = _pageEpoch;
        try
        {
            var result = await ViewModel.SaveDlssIndicatorAsync();
            if (_active && epoch == _pageEpoch && result is { Success: false }) await ShowErrorAsync(result.Message);
        }
        catch (Exception ex)
        {
            Log.Error("DLSS 指示器保存异常", ex);
            ViewModel.StatusText = "指示器保存失败：" + ex.Message;
            if (_active && epoch == _pageEpoch) await ShowErrorAsync(ex.Message);
        }
    }

    private async void DisplayContainer_Click(object sender, RoutedEventArgs e) =>
        await SafeChangeNvContainerAsync(NvContainerTarget.Display);

    private async void Telemetry_Click(object sender, RoutedEventArgs e) =>
        await SafeChangeNvContainerAsync(NvContainerTarget.LegacyTelemetry);

    private async void LocalSystemContainer_Click(object sender, RoutedEventArgs e) =>
        await SafeChangeNvContainerAsync(NvContainerTarget.LocalSystem);

    private async Task SafeChangeNvContainerAsync(NvContainerTarget target)
    {
        try
        {
            await ChangeNvContainerAsync(target);
        }
        catch (Exception ex)
        {
            Log.Error($"NVIDIA 服务调整异常（{target}）", ex);
            ViewModel.StatusText = "服务调整失败：" + ex.Message;
        }
    }

    private async Task ChangeNvContainerAsync(NvContainerTarget target)
    {
        var epoch = _pageEpoch;
        var (label, disableMessage) = target switch
        {
            NvContainerTarget.LegacyTelemetry => ("NVIDIA 遥测服务", "请先退出游戏。三角帧会备份原设置，再禁用并停止独立遥测服务。"),
            NvContainerTarget.LocalSystem => (" NVIDIA LocalSystem Container", "请先退出游戏。三角帧会备份原设置，再禁用并停止整个共用容器。NVIDIA App 的更新检查或其他功能可能受到影响。重启后仍禁用，可在本页恢复。"),
            _ => ("NVIDIA 显示容器", "将先备份当前设置，再禁用并正常停止显示容器。若存在冲突的旧备份，会先归档。重启后仍禁用，期间 NVIDIA 控制面板可能打不开。"),
        };
        async Task<bool> Confirm(bool restore)
        {
            if (!_active || epoch != _pageEpoch || XamlRoot is null) return false;
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = restore ? $"恢复{label}？" : $"停用{label}？",
                Content = restore ? "将还原备份中的启动方式。若原来在运行，将尝试重新启动服务。" : disableMessage,
                PrimaryButtonText = restore ? "恢复原设置" : "禁用并停止",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
            };
            return await dialog.ShowWithBackendRecoveryAsync() == ContentDialogResult.Primary && _active && epoch == _pageEpoch;
        }
        await (target switch
        {
            NvContainerTarget.LegacyTelemetry => ViewModel.ChangeTelemetryAsync(Confirm),
            NvContainerTarget.LocalSystem => ViewModel.ChangeLocalSystemAsync(Confirm),
            _ => ViewModel.ChangeDisplayContainerAsync(Confirm),
        });
    }

    private async Task<bool> ConfirmRebarAsync(string warning)
    {
        var epoch = _pageEpoch;
        if (!_active || XamlRoot is null) return false;
        var confirm = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "开启 Resizable BAR 前请确认",
            Content = warning,
            PrimaryButtonText = "仍然开启",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
        };
        return await confirm.ShowWithBackendRecoveryAsync() == ContentDialogResult.Primary && _active && epoch == _pageEpoch;
    }

    private async void ResetButton_Click(object sender, RoutedEventArgs e)
    {
        var epoch = _pageEpoch;
        try
        {
            if (!_active || XamlRoot is null) return;
            var confirm = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "恢复游戏设置默认值？",
                Content = "将删除此游戏驱动配置中本页管理的全部覆盖项（含 DLSS 总开关、各向异性过滤模式、监视器技术与 ReBAR），交还给游戏内选项与驱动默认值。整机 DLSS 指示器不变。确定继续？",
                PrimaryButtonText = "恢复默认",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
            };

            if (await confirm.ShowWithBackendRecoveryAsync() != ContentDialogResult.Primary || !_active || epoch != _pageEpoch)
                return;

            var result = await ViewModel.ResetAllAsync();
            if (_active && epoch == _pageEpoch && result is { Success: false, IsPartial: false, OutcomeUnknown: false })
            {
                await ShowErrorAsync(result.Message);
            }
        }
        catch (Exception ex)
        {
            Log.Error("显卡设置恢复默认异常", ex);
            ViewModel.StatusText = "恢复默认失败：" + ex.Message;
            if (_active && epoch == _pageEpoch) await ShowErrorAsync(ex.Message);
        }
    }

    private async void ProfileResetButton_Click(object sender, RoutedEventArgs e)
    {
        var epoch = _pageEpoch;
        bool IsCurrent() => _active && epoch == _pageEpoch;
        try
        {
            var result = await ViewModel.ResetProfileForFlickerAsync(async () =>
            {
                if (!IsCurrent() || XamlRoot is null) return false;
                var confirm = new ContentDialog
                {
                    XamlRoot = XamlRoot,
                    Title = "防闪屏性重置？",
                    Content = "请先退出三角洲，并关闭 NVIDIA App、控制面板及其他驱动设置工具。\n\n"
                        + "将先备份原值，再完整恢复三角洲专用驱动配置，清除全部用户修改，包括本页未列出的项目、DLSS、ReBAR 等覆盖，以及用户添加的程序关联；用户自行建立的配置可能被移除。\n\n"
                        + "全局设置仍会被继承，其他游戏配置和整机 DLSS 指示器不变。本页尚未应用的选择将丢弃。完成后请重新启动游戏，在原问题位置确认效果；不保证修复所有闪屏。",
                    PrimaryButtonText = "备份并重置",
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Close,
                };
                return await confirm.ShowWithBackendRecoveryAsync() == ContentDialogResult.Primary;
            }, IsCurrent);
            if (IsCurrent() && result is { Success: false, OutcomeUnknown: false }) await ShowErrorAsync(result.Message);
        }
        catch (Exception ex)
        {
            Log.Error("防闪屏性重置异常", ex);
            ViewModel.StatusText = "防闪屏性重置失败：" + ex.Message;
            if (IsCurrent()) await ShowErrorAsync(ex.Message);
        }
    }

    private async void LockButton_Click(object sender, RoutedEventArgs e)
    {
        var epoch = _pageEpoch;
        try
        {
            if (!_active || XamlRoot is null) return;
            var confirm = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "锁定驱动配置数据库为只读？",
                Content = "将把 nvdrsdb0.bin / nvdrsdb1.bin 设为只读：\n\n" +
                          "· 驱动更新、NVIDIA App、其他工具都无法再改写驱动配置（你的优化不会被重置）\n" +
                          "· 本工具之后也无法写入设置——需要修改时先回来解锁\n" +
                          "· 个别驱动在长期无法写库时可能重建数据库，解锁后重新应用即可\n\n确定锁定？",
                PrimaryButtonText = "锁定",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
            };

            if (await confirm.ShowWithBackendRecoveryAsync() != ContentDialogResult.Primary || !_active || epoch != _pageEpoch)
            {
                return;
            }

            var result = await ViewModel.SetLockAsync(true);
            if (_active && epoch == _pageEpoch && result is { Success: false })
            {
                await ShowErrorAsync(result.Message);
            }
        }
        catch (Exception ex)
        {
            Log.Error("锁定驱动配置数据库异常", ex);
            ViewModel.LockStatusText = "锁定失败：" + ex.Message;
            if (_active && epoch == _pageEpoch) await ShowErrorAsync(ex.Message);
        }
    }

    private async void UnlockButton_Click(object sender, RoutedEventArgs e)
    {
        var epoch = _pageEpoch;
        try
        {
            if (!_active) return;
            var result = await ViewModel.SetLockAsync(false);
            if (_active && epoch == _pageEpoch && result is { Success: false })
            {
                await ShowErrorAsync(result.Message);
            }
        }
        catch (Exception ex)
        {
            Log.Error("解除驱动配置数据库锁定异常", ex);
            ViewModel.LockStatusText = "解锁失败：" + ex.Message;
            if (_active && epoch == _pageEpoch) await ShowErrorAsync(ex.Message);
        }
    }

    private async Task ShowErrorAsync(string message)
    {
        if (!_active || XamlRoot is null) return;
        try
        {
            await new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "操作失败",
                Content = message,
                CloseButtonText = "知道了",
                DefaultButton = ContentDialogButton.Close,
            }.ShowWithBackendRecoveryAsync();
        }
        catch (Exception ex)
        {
            Log.Warn("显示显卡设置错误提示失败：" + ex.Message);
        }
    }
}
