using System.Collections.ObjectModel;
using System.ComponentModel;
using DeltaNFD.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace DeltaNFD.Views;

/// <summary>电源锁定目标下拉的一行：显示名 + GUID（空 GUID = 当前计划模式）。</summary>
public sealed class PowerLockTargetItem
{
    public string Label { get; set; } = "";
    public string Guid { get; set; } = "";

    public override string ToString() => Label;
}

public sealed partial class FramePage : Page, INotifyPropertyChanged
{
    private async void ReviewPowerBackup_Click(object sender, RoutedEventArgs e) => await ReviewPowerBackupAsync(XamlRoot, FrameSrv);

    internal static async Task ReviewPowerBackupAsync(XamlRoot root, IFrameService service)
    {
        try
        {
            if (service.FrameModeActive)
            {
                await new ContentDialog { XamlRoot = root, Title = "先停用帧格", Content = "请先关闭一键帧格模式，再核对恢复记录，避免守护继续写入。", CloseButtonText = "知道了" }.ShowWithBackendRecoveryAsync();
                return;
            }
            var unresolved = await service.GetIncompletePowerBackupsAsync();
            if (unresolved.Count == 0)
            {
                if (!AppSettingsStore.Read().FrameStartupRecoveryPending)
                {
                    var restoreResult = await service.DeactivateFrameModeAsync();
                    await new ContentDialog { XamlRoot = root, Title = restoreResult.Success ? "电源记录已核对" : "仍需核对",
                        Content = restoreResult.Message, CloseButtonText = "知道了" }.ShowWithBackendRecoveryAsync();
                    return;
                }
                var recovered = await Services.Backends.BackendRecovery.TryRecoverStartupFrameAsync();
                if (recovered) FinishPreviousFrameReview();
                await new ContentDialog { XamlRoot = root, Title = recovered ? "帧格记录已核对" : "仍需核对", Content = recovered ? "已按备份检查并还原。可手动重新开启帧格。" : "仍有未处理的记录，已保留原备份。", CloseButtonText = "知道了" }.ShowWithBackendRecoveryAsync();
                return;
            }
            var dialog = new ContentDialog { XamlRoot = root, Title = "无法精确恢复的电源记录",
                Content = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = string.Join("\n", unresolved.Select(r => r.Path + "\n" + r.Reason))
                    + "\n\n若确认当前电源设置可以保留，可将列出的原记录归档并关闭“降低省电延迟”；若涉及电源锁定记录，也会关闭电源计划锁定。这不是恢复成功或恢复默认，不会在此步骤写入电源值或重建已删除的计划、原值；归档后原文件仍可用于排查。" },
                PrimaryButtonText = "保留当前值并归档", CloseButtonText = "继续保留待恢复", DefaultButton = ContentDialogButton.Close };
            if (await dialog.ShowWithBackendRecoveryAsync() != ContentDialogResult.Primary) return;
            var result = await service.PreserveCurrentPowerValuesAsync(unresolved);
            if (result.Success && await Services.Backends.BackendRecovery.TryRecoverStartupFrameAsync())
                FinishPreviousFrameReview();
            await new ContentDialog { XamlRoot = root, Title = result.Success ? "已归档证据" : "未完成", Content = result.Message, CloseButtonText = "知道了" }.ShowWithBackendRecoveryAsync();
        }
        catch (Exception ex)
        {
            Log.Error("电源记录核对失败，证据保留", ex);
            if (await new ContentDialog { XamlRoot = root, Title = "电源记录尚未处理",
                Content = ex.Message + "\n\n若已有 CPU/帧格待核对记录，请先进入核对流程。无法恢复的旧电源备份可在其中选择保留当前值并归档，再完整复核其他状态。",
                PrimaryButtonText = "核对未确认操作", CloseButtonText = "暂不处理", DefaultButton = ContentDialogButton.Close,
            }.ShowWithBackendRecoveryAsync() == ContentDialogResult.Primary)
                await BackendReviewFlow.RunAsync(root, [DeltaNFD.Backends.BackendModules.CpuFrame]);
        }
        finally
        {
            if (service is FrameService frame) frame.RefreshPowerPreferences();
            App.MainWindow?.RefreshFrameRecoveryNotice();
        }
    }
    private static void FinishPreviousFrameReview()
    {
        AppSettingsStore.UpdateRequired(s => s.FrameStartupRecoveryPending = false);
        GameTargetService.Default.SetRestoreFailure("帧格电源计划", false);
        _ = ServiceLocator.GameMonitor.ReconnectAsync();
    }

    public string TargetLabel => "当前主进程：" + DeltaNFD.Services.GameTargetService.Default.Current.DisplayName;
    public bool NormalModeControlsEnabled => !OfflineModeGuard.BlocksNormalAutomation;
    private static readonly SolidColorBrush GameRunningBrush =
        MakeBrush(0x22, 0xC5, 0x5E);

    private static readonly SolidColorBrush GameStoppedBrush =
        MakeBrush(0x9C, 0xA3, 0xAF);

    /// <summary>帧格服务（命名为 FrameSrv 以避免与 Page.Frame 冲突）。</summary>
    public IFrameService FrameSrv { get; } = ServiceLocator.Frame;

    /// <summary>电源锁定目标计划下拉选项。</summary>
    public ObservableCollection<PowerLockTargetItem> PowerLockTargets { get; } = new();

    private Brush gameDotBrush = GameStoppedBrush;

    /// <summary>游戏运行状态指示点颜色（三角洲运行 = 绿色）。</summary>
    public Brush GameDotBrush
    {
        get => gameDotBrush;
        private set
        {
            gameDotBrush = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(GameDotBrush)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private bool _memoryGuidanceRequested;

    public void ShowAutomaticMemorySettings()
    {
        _memoryGuidanceRequested = true;
        ShowMemoryGuidanceIfReady();
    }

    private void ShowMemoryGuidanceIfReady()
    {
        if (!_memoryGuidanceRequested || !IsLoaded) return;
        _memoryGuidanceRequested = false;
        MemoryRecoveryGuidanceInfo.IsOpen = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (IsLoaded) MemoryRecoveryGuidanceInfo.StartBringIntoView(new BringIntoViewOptions
            { AnimationDesired = false, VerticalAlignmentRatio = 0 });
        });
    }

    /// <summary>下拉选项填充期间的程序化 SelectionChanged 不写回服务。</summary>
    private bool _suppressPowerTargetSelection;

    /// <summary>前台加速响应子开关可用性：帧格未激活 && 总开关已开。</summary>
    public bool ForegroundSubTogglesEditable => FrameSrv.FeaturesEditable && FrameSrv.ForegroundBoostEnabled;

    /// <summary>降低省电延迟子开关可用性：帧格未激活 && 总开关已开。</summary>
    public bool PowerSaveSubTogglesEditable => FrameSrv.FeaturesEditable && FrameSrv.PowerSaveLatencyEnabled;

    /// <summary>
    /// 「笔记本不适用」的两个子开关（网卡省电全禁 / 关闭 PCIe 省电）是否可编辑：
    /// 在原有可用性基础上，笔记本形态一律置灰（只贴角标不置灰等于骗人）。
    /// </summary>
    public bool LaptopExcludedSubTogglesEditable => PowerSaveSubTogglesEditable && !FrameSrv.IsLaptopChassis;

    /// <summary>「笔记本不适用」角标可见性（仅机箱形态确认为笔记本时为 true；无法确定不显示）。</summary>
    public bool LaptopExcludedBadgeVisible => FrameSrv.IsLaptopChassis;

    public string DwmStatusText => FrameSrv.DwmStatusText;
    public string PowerLockHelpText => FrameSrv.PowerPlanLockText
        + "\n\n亮度相关设置保留用户调整；其他受保护计划内容被改动时会按快照还原。需要保留其他修改时，请先关闭锁定或停用帧格。";
    public string GamePriorityStatusText => FrameSrv.GamePriorityStatusText;
    public string GamePriorityTitle => "提升" + GameTargetService.Default.Current.DisplayName + "进程优先级";
    public bool GamePriorityOptionsEditable => FrameSrv.FeaturesEditable && FrameSrv.GameProcessPriorityEnabled;
    private static readonly FrameCpuPriority[] CpuPriorityChoices = [FrameCpuPriority.High, FrameCpuPriority.AboveNormal, FrameCpuPriority.Normal, FrameCpuPriority.BelowNormal, FrameCpuPriority.Idle];
    private static readonly FrameIoPriority[] IoPriorityChoices = [FrameIoPriority.High, FrameIoPriority.Normal, FrameIoPriority.Low, FrameIoPriority.VeryLow];
    private static readonly FrameMemoryPriority[] MemoryPriorityChoices = [FrameMemoryPriority.Normal, FrameMemoryPriority.BelowNormal, FrameMemoryPriority.Medium, FrameMemoryPriority.Low, FrameMemoryPriority.VeryLow];
    public int GameCpuPriorityIndex => Math.Max(0, Array.IndexOf(CpuPriorityChoices, FrameSrv.GameCpuPriority == FrameCpuPriority.RealTime ? FrameCpuPriority.High : FrameSrv.GameCpuPriority));
    public int GameIoPriorityIndex => Array.IndexOf(IoPriorityChoices, FrameSrv.GameIoPriority);
    public int GameMemoryPriorityIndex => Array.IndexOf(MemoryPriorityChoices, FrameSrv.GameMemoryPriority);
    private void GamePrioritySelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || !GamePriorityOptionsEditable || sender is not ComboBox { IsLoaded: true } box) return;
        var index = box.SelectedIndex;
        if (box.Tag as string == "cpu" && index >= 0 && index < CpuPriorityChoices.Length && index != GameCpuPriorityIndex) FrameSrv.GameCpuPriority = CpuPriorityChoices[index];
        else if (box.Tag as string == "io" && index >= 0 && index < IoPriorityChoices.Length && index != GameIoPriorityIndex) FrameSrv.GameIoPriority = IoPriorityChoices[index];
        else if (box.Tag as string == "memory" && index >= 0 && index < MemoryPriorityChoices.Length && index != GameMemoryPriorityIndex) FrameSrv.GameMemoryPriority = MemoryPriorityChoices[index];
    }
    public string GamePowerStatusText => FrameSrv.GamePowerHasError ? FrameSrv.GamePowerStatusText
        : FrameSrv.FrameModeActive && FrameSrv.GamePowerThrottlingDisabled
            ? (string.IsNullOrWhiteSpace(FrameSrv.GamePowerStatusText) ? "正在等待后端核对" : FrameSrv.GamePowerStatusText)
            : FrameSrv.GamePowerThrottlingDisabled ? "已选择 · 开启一键帧格模式后生效" : "未启用";
    public bool GamePowerSelected
    {
        get => FrameSrv.GamePowerThrottlingDisabled;
        set { if (FrameSrv.FeaturesEditable) FrameSrv.GamePowerThrottlingDisabled = value; }
    }
    public string GameTimerIgnoreStatusText => FrameSrv.PendulumStatusText;
    public string GameTimerIgnorePlatformText => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) ? "Windows 11" : "Windows 10";
    public string ForegroundStatusText => FrameFeatureState.Describe(FrameSrv.ForegroundBoostEnabled,
        FrameSrv.ForegroundResponsivenessEnabled || FrameSrv.ForegroundPriorityEnabled, FrameSrv.FrameModeEnabled);
    public string PowerSaveStatusText => FrameFeatureState.Describe(FrameSrv.PowerSaveLatencyEnabled,
        FrameSrv.NicPowerSavingOffEnabled || FrameSrv.UsbSuspendOffEnabled || FrameSrv.PcieAspmOffEnabled,
        FrameSrv.FrameModeEnabled);

    // 绑定回写可能由界面刷新触发；父功能关闭或帧格激活时不覆盖保存的子选项。
    public bool ResponsivenessSelected
    {
        get => FrameFeatureState.IsSelected(FrameSrv.ForegroundBoostEnabled, FrameSrv.ForegroundResponsivenessEnabled);
        set { if (ForegroundSubTogglesEditable) FrameSrv.ForegroundResponsivenessEnabled = value; }
    }
    public bool PrioritySelected
    {
        get => FrameFeatureState.IsSelected(FrameSrv.ForegroundBoostEnabled, FrameSrv.ForegroundPriorityEnabled);
        set { if (ForegroundSubTogglesEditable) FrameSrv.ForegroundPriorityEnabled = value; }
    }
    public bool NicSelected
    {
        get => FrameFeatureState.IsSelected(FrameSrv.PowerSaveLatencyEnabled, FrameSrv.NicPowerSavingOffEnabled);
        set { if (LaptopExcludedSubTogglesEditable) FrameSrv.NicPowerSavingOffEnabled = value; }
    }
    public bool UsbSelected
    {
        get => FrameFeatureState.IsSelected(FrameSrv.PowerSaveLatencyEnabled, FrameSrv.UsbSuspendOffEnabled);
        set { if (PowerSaveSubTogglesEditable) FrameSrv.UsbSuspendOffEnabled = value; }
    }
    public bool PcieSelected
    {
        get => FrameFeatureState.IsSelected(FrameSrv.PowerSaveLatencyEnabled, FrameSrv.PcieAspmOffEnabled);
        set { if (LaptopExcludedSubTogglesEditable) FrameSrv.PcieAspmOffEnabled = value; }
    }

    private static readonly string[] FeaturePresentationProperties =
    {
        nameof(DwmStatusText), nameof(PowerLockHelpText), nameof(ForegroundStatusText), nameof(PowerSaveStatusText),
        nameof(GamePowerSelected), nameof(GamePowerStatusText),
        nameof(GameTimerIgnoreStatusText),
        nameof(GamePriorityStatusText), nameof(GamePriorityOptionsEditable), nameof(GameCpuPriorityIndex), nameof(GameIoPriorityIndex), nameof(GameMemoryPriorityIndex),
        nameof(GamePriorityTitle), nameof(TargetLabel),
        nameof(GameGpuPriorityIndex), nameof(GameGpuPriorityOptionsEditable), nameof(GameGpuPriorityTitle), nameof(GameGpuPriorityStatusText),
        nameof(ResponsivenessSelected), nameof(PrioritySelected), nameof(NicSelected), nameof(UsbSelected),
        nameof(PcieSelected),
        nameof(ForegroundSubTogglesEditable), nameof(PowerSaveSubTogglesEditable),
        nameof(LaptopExcludedSubTogglesEditable), nameof(LaptopExcludedBadgeVisible),
    };

    private void RefreshFeaturePresentation()
    {
        foreach (var property in FeaturePresentationProperties)
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
    }

    public FramePage()
    {
        NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Enabled;
        InitializeComponent();
        Loaded += (_, _) =>
        {
            FrameSrv.PropertyChanged -= OnFramePropertyChanged;
            FrameSrv.PropertyChanged += OnFramePropertyChanged;
            AttachLowFramePreference();
            GameTargetService.Default.Changed -= OnFrameTargetChanged;
            GameTargetService.Default.Changed += OnFrameTargetChanged;
            FrameSrv.RefreshDualCcdArmState();
            UpdateGameDot();
            RefreshFeaturePresentation();
            _ = LoadFrameBackgroundAsync();
            _ = LoadPowerLockTargetsAsync();
            ShowMemoryGuidanceIfReady();
        };
        Unloaded += (_, _) =>
        {
            if (IsLoaded) return;
            FrameSrv.PropertyChanged -= OnFramePropertyChanged;
            DetachLowFramePreference();
            GameTargetService.Default.Changed -= OnFrameTargetChanged;
        };
        UpdateGameDot();
    }

    private void OnFrameTargetChanged(GameTarget target) => DispatcherQueue.TryEnqueue(RefreshFeaturePresentation);

    private void OnFramePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is null or "" or nameof(IFrameService.FrameModeEnabled) or nameof(IFrameService.FeaturesEditable))
            OnLowFrameStateChanged();
        if (e.PropertyName == nameof(IFrameService.IsGameRunning))
        {
            UpdateGameDot();
        }

        if (e.PropertyName is null or "" or nameof(IFrameService.FeaturesEditable) or nameof(IFrameService.FrameModeEnabled)
            or nameof(IFrameService.IsGameRunning) or nameof(IFrameService.DwmRestartOnGameStart) or nameof(IFrameService.DwmStatusText)
            or nameof(IFrameService.GamePowerThrottlingDisabled) or nameof(IFrameService.GamePowerStatusText) or nameof(IFrameService.GamePowerHasError)
            or nameof(IFrameService.GameTimerIgnoreEnabled) or nameof(IFrameService.GameTimerIgnoreStatusText) or nameof(IFrameService.GameTimerIgnoreSupported) or nameof(IFrameService.GameTimerIgnoreHasError)
            or nameof(IFrameService.PendulumPrepared) or nameof(IFrameService.PendulumEnabled) or nameof(IFrameService.PendulumStatusText)
            or nameof(IFrameService.GameProcessPriorityEnabled) or nameof(IFrameService.GameCpuPriority) or nameof(IFrameService.GameIoPriority) or nameof(IFrameService.GameMemoryPriority) or nameof(IFrameService.GamePriorityStatusText)
            or nameof(IFrameService.GameGpuPriority) or nameof(IFrameService.GameGpuPriorityEnabled) or nameof(IFrameService.GameGpuPriorityStatusText)
            or nameof(IFrameService.ForegroundBoostEnabled) or nameof(IFrameService.ForegroundResponsivenessEnabled)
            or nameof(IFrameService.PowerPlanLockText) or nameof(IFrameService.PowerPlanLockEnabled) or nameof(IFrameService.FramePowerLockTargetGuid)
            or nameof(IFrameService.ForegroundPriorityEnabled) or nameof(IFrameService.PowerSaveLatencyEnabled)
            or nameof(IFrameService.NicPowerSavingOffEnabled) or nameof(IFrameService.UsbSuspendOffEnabled)
            or nameof(IFrameService.PcieAspmOffEnabled) or nameof(IFrameService.IsLaptopChassis))
        {
            RefreshFeaturePresentation();
        }
    }

    /// <summary>加载电源计划列表填充「锁定计划」下拉（首项 = 当前计划模式）。</summary>
    private async Task LoadPowerLockTargetsAsync()
    {
        try
        {
            var schemes = await ServiceLocator.Power.GetSchemesAsync();

            _suppressPowerTargetSelection = true;
            PowerLockTargets.Clear();
            PowerLockTargets.Add(new PowerLockTargetItem
            {
                Label = "当前计划（锁定时不切换）",
                Guid = "",
            });

            // 旧设置可能保存的是卓越性能“模板 GUID”，而实际导入的是随机副本 GUID。
            // 这里先归一化到副本/缓存 GUID，避免列表匹配不到后静默回落到“当前计划”。
            var saved = FrameSrv.FramePowerLockTargetGuid;
            if (!string.IsNullOrWhiteSpace(saved) &&
                saved.Equals(PowerSchemes.UltimateSchemeTemplateGuid, StringComparison.OrdinalIgnoreCase))
            {
                var cachedUltimate = AppSettingsStore.Read().UltimatePowerSchemeGuid;
                if (!string.IsNullOrWhiteSpace(cachedUltimate) &&
                    schemes.Any(s => s.Guid.Equals(cachedUltimate, StringComparison.OrdinalIgnoreCase)))
                {
                    saved = cachedUltimate;
                }
                else
                {
                    var byName = schemes.FirstOrDefault(s => s.Name == "卓越性能");
                    if (byName is not null) saved = byName.Guid;
                }
                if (!saved.Equals(FrameSrv.FramePowerLockTargetGuid, StringComparison.OrdinalIgnoreCase))
                    FrameSrv.FramePowerLockTargetGuid = saved;
            }

            var selected = 0;
            var matched = false;
            foreach (var scheme in schemes)
            {
                var label = scheme.Name + (scheme.IsActive ? "（当前激活）" : "");
                PowerLockTargets.Add(new PowerLockTargetItem { Label = label, Guid = scheme.Guid });
                if (!string.IsNullOrEmpty(saved) && scheme.Guid.Equals(saved, StringComparison.OrdinalIgnoreCase))
                {
                    selected = PowerLockTargets.Count - 1;
                    matched = true;
                }
            }

            if (!matched && !string.IsNullOrWhiteSpace(saved))
            {
                // 不静默把用户选择改成“当前计划”：保留原 GUID 并明确提示重新选择。
                PowerLockTargets.Add(new PowerLockTargetItem
                {
                    Label = "已保存的计划（当前列表中未找到，请重新选择）",
                    Guid = saved,
                });
                selected = PowerLockTargets.Count - 1;
            }

            PowerLockTargetCombo.ItemsSource = PowerLockTargets;
            PowerLockTargetCombo.SelectedIndex = selected;
        }
        catch
        {
            // 计划列表读取失败时保留「当前计划」单项，不阻断页面
        }
        finally
        {
            _suppressPowerTargetSelection = false;
        }
    }

    private void PowerLockTargetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressPowerTargetSelection || PowerLockTargetCombo.SelectedItem is not PowerLockTargetItem item)
        {
            return;
        }

        FrameSrv.FramePowerLockTargetGuid = item.Guid;
    }

    private LowFramePreference.Snapshot? _lowReviewed;
    private CancellationTokenSource? _lowVisit;
    private MainWindow? _lowWindow;
    private long _lowRead;
    private bool _lowPainting, _lowSaving, _lowOffline;
    private string _lowIssue = "";

    private void AttachLowFramePreference()
    {
        if (_lowVisit is not null) return;
        _lowVisit = new();
        _lowWindow = App.MainWindow;
        if (_lowWindow is not null) _lowWindow.PlayerDeskAvailabilityChanged += OnLowFrameStateChanged;
        FrameModeFlow.SwitchChanged += OnLowFrameStateChanged;
        _ = ReadLowFramePreferenceAsync();
    }

    private void DetachLowFramePreference()
    {
        if (_lowWindow is not null) _lowWindow.PlayerDeskAvailabilityChanged -= OnLowFrameStateChanged;
        FrameModeFlow.SwitchChanged -= OnLowFrameStateChanged;
        _lowWindow = null;
        _lowVisit?.Cancel(); _lowVisit?.Dispose(); _lowVisit = null;
        ++_lowRead; _lowReviewed = null; _lowSaving = false;
        LowFrameToggle.IsEnabled = false;
    }

    private async Task ReadLowFramePreferenceAsync(string feedback = "")
    {
        if (_lowVisit is null) return;
        var revision = ++_lowRead;
        _lowReviewed = null; _lowIssue = feedback; PaintLowFramePreference();
        if (FrameSrv is not FrameService) return; // No real preferences are read for a service adapter.
        try
        {
            var value = await Task.Run(() => (Preference: LowFramePreference.Read(), Offline: OfflineModeGuard.BlocksNormalAutomation));
            if (revision != _lowRead) return;
            _lowReviewed = value.Preference; _lowOffline = value.Offline;
        }
        catch (Exception ex)
        {
            if (revision != _lowRead) return;
            _lowIssue = "低占用模式选项未能读取：" + ex.Message;
        }
        PaintLowFramePreference();
    }

    private void OnLowFrameStateChanged()
    {
        if (!DispatcherQueue.HasThreadAccess) { DispatcherQueue.TryEnqueue(OnLowFrameStateChanged); return; }
        if (_lowVisit is not null) PaintLowFramePreference();
    }

    private void PaintLowFramePreference()
    {
        _lowPainting = true;
        try
        {
            var route = _lowWindow?.GetPlayerDeskAvailability("frame") ?? (Enabled: false, Reason: "窗口尚未准备好。");
            var busy = FrameModeFlow.BusyText;
            var supported = DeltaNFD.Native.FrameMiniWindow.IsSupported;
            const string unsupported = "此版本的低占用小窗仅支持 Windows x64。";
            var reason = FrameSrv is not FrameService ? "当前服务不支持低占用模式。" : busy.Length > 0 ? busy
                : FrameSrv.FrameModeEnabled ? "帧格已开启。关闭帧格后可更改此选项。" : !route.Enabled ? route.Reason
                : _lowReviewed is null ? (_lowIssue.Length == 0 ? "正在读取低占用模式选项…" : "")
                : _lowOffline ? FrameModeFlow.OfflineMessage : !supported && !_lowReviewed.Value.Enabled ? unsupported : "";
            LowFrameToggle.IsEnabled = _lowReviewed.HasValue && !_lowSaving && reason.Length == 0;
            LowFrameToggle.OffContent = _lowReviewed.HasValue ? "未选择" : "待核对";
            LowFrameToggle.IsOn = _lowReviewed?.Enabled == true;
            var platformNote = !supported && _lowReviewed?.Enabled == true && reason.Length == 0
                ? unsupported + "关闭此选项后可使用完整界面。" : "";
            var status = string.Join("\n", new[] { reason, platformNote, _lowIssue }.Where(s => s.Length > 0));
            LowFrameStatus.Text = status;
            LowFrameStatus.Visibility = status.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            LowFrameRetry.Visibility = _lowIssue.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            LowFrameRetry.IsEnabled = !_lowSaving && busy.Length == 0;
            AutomationProperties.SetHelpText(LowFrameToggle, status.Length > 0 ? status : LowFrameDescription.Text);
        }
        finally { _lowPainting = false; }
    }

    private async void LowFrame_Toggled(object sender, RoutedEventArgs e)
    {
        if (_lowPainting || _lowVisit is not { } visit || sender is not ToggleSwitch toggle) return;
        var requested = toggle.IsOn; var admitted = toggle.IsEnabled;
        PaintLowFramePreference(); // A native click changes IsOn first. Show the verified state until the save succeeds.
        if (!admitted || !toggle.IsEnabled || _lowSaving || !IsLoaded || FrameSrv is not FrameService frame ||
            _lowReviewed is not { } reviewed || requested == reviewed.Enabled) return;
        var token = visit.Token;
        _lowSaving = true; _lowIssue = ""; PaintLowFramePreference();
        try
        {
            var actual = await FrameModeFlow.SaveLowFramePreferenceAsync(frame, requested, reviewed, token);
            if (ReferenceEquals(visit, _lowVisit)) _lowReviewed = actual;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (ReferenceEquals(visit, _lowVisit)) await ReadLowFramePreferenceAsync("选项未确认保存：" + ex.Message);
        }
        finally
        {
            if (ReferenceEquals(visit, _lowVisit)) { _lowSaving = false; PaintLowFramePreference(); }
            else if (_lowVisit is not null && !_lowSaving) _ = ReadLowFramePreferenceAsync();
        }
    }

    private async void LowFrameRetry_Click(object sender, RoutedEventArgs e)
    {
        if (IsLoaded && !_lowSaving && FrameModeFlow.BusyText.Length == 0) await ReadLowFramePreferenceAsync();
    }

    private async void FrameRequest_Finished(object? sender, EventArgs e)
    {
        if (IsLoaded && !FrameModeFlow.LowFrameSubmitted) await LoadFrameBackgroundAsync();
    }

    private void UpdateGameDot() => GameDotBrush = FrameSrv.IsGameRunning ? GameRunningBrush : GameStoppedBrush;

    private static SolidColorBrush MakeBrush(byte r, byte g, byte b) =>
        new(Windows.UI.Color.FromArgb(255, r, g, b));

    private async void ApplyBeginnerPreset_Click(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || !FrameSrv.FeaturesEditable || FrameSrv.FrameModeActive || sender is not Button { Tag: string preset })
            return;

        try
        {
            switch (preset)
            {
                case "recommended":
                    AppSettingsStore.Update(s => s.FrameAutomaticMemoryEnabled = true);
                    FrameSrv.GamePowerThrottlingDisabled = true;
                    FrameSrv.GameProcessPriorityEnabled = true;
                    FrameSrv.GameCpuPriority = FrameCpuPriority.AboveNormal;
                    FrameSrv.GameIoPriority = FrameIoPriority.Normal;
                    FrameSrv.GameMemoryPriority = FrameMemoryPriority.Normal;
                    FrameSrv.ForegroundBoostEnabled = false;
                    FrameSrv.DwmRestartOnGameStart = false;
                    FrameSrv.PowerPlanLockEnabled = false;
                    FrameSrv.PowerSaveLatencyEnabled = false;
                    BeginnerPresetFeedback.Text = "已勾选「小白稳帧推荐」（自动内存回收 + 防省电 + CPU 高于正常）。打开上方总开关并确认后生效。";
                    break;
                case "lowspec":
                    AppSettingsStore.Update(s => s.FrameAutomaticMemoryEnabled = true);
                    FrameSrv.GamePowerThrottlingDisabled = true;
                    FrameSrv.GameProcessPriorityEnabled = true;
                    FrameSrv.GameCpuPriority = FrameCpuPriority.AboveNormal;
                    FrameSrv.GameIoPriority = FrameIoPriority.Normal;
                    FrameSrv.GameMemoryPriority = FrameMemoryPriority.Normal;
                    FrameSrv.ForegroundBoostEnabled = true;
                    FrameSrv.ForegroundResponsivenessEnabled = true;
                    FrameSrv.ForegroundPriorityEnabled = false;
                    FrameSrv.DwmRestartOnGameStart = false;
                    FrameSrv.PowerPlanLockEnabled = false;
                    FrameSrv.PowerSaveLatencyEnabled = false;
                    BeginnerPresetFeedback.Text = "已勾选「低配省资源」（稳帧推荐 + 降低后台 CPU 预留）。需要进一步省内存可打开上方「低占用模式」。";
                    break;
                case "clear":
                    AppSettingsStore.Update(s => s.FrameAutomaticMemoryEnabled = false);
                    FrameSrv.GamePowerThrottlingDisabled = false;
                    FrameSrv.GameProcessPriorityEnabled = false;
                    FrameSrv.ForegroundBoostEnabled = false;
                    FrameSrv.DwmRestartOnGameStart = false;
                    FrameSrv.PowerPlanLockEnabled = false;
                    FrameSrv.PowerSaveLatencyEnabled = false;
                    if (FrameSrv.CanTogglePendulum) FrameSrv.PendulumEnabled = false;
                    if (FrameSrv.IsDualCcdArmed && FrameSrv.DualCcdSchedulingEnabled) FrameSrv.DualCcdSchedulingEnabled = false;
                    BeginnerPresetFeedback.Text = "已清空全部随局功能勾选。";
                    break;
                default:
                    return;
            }
            SyncFrameBackgroundChoices(AppSettingsStore.Read());
            BeginnerPresetFeedback.Visibility = Visibility.Visible;
            RefreshFeaturePresentation();
            await LoadFrameBackgroundAsync();
        }
        catch (Exception ex)
        {
            BeginnerPresetFeedback.Text = "快捷方案保存未完成：" + ex.Message;
            BeginnerPresetFeedback.Visibility = Visibility.Visible;
        }
    }

    private async void RestartDwmButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (XamlRoot is null) return;
            var confirm = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "立即重启 DWM？",
                Content = "DWM 会被结束并由系统立即自动重启，屏幕会闪烁一下（全屏应用会短暂切回桌面），属正常现象。",
                PrimaryButtonText = "重启",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary,
            };

            if (await confirm.ShowWithBackendRecoveryAsync() != ContentDialogResult.Primary)
            {
                return;
            }

            var result = await FrameSrv.RestartDwmNowAsync();
            if (XamlRoot is null) return;
            await new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = result.Success ? "完成" : "操作失败",
                Content = result.Message,
                CloseButtonText = "知道了",
                DefaultButton = ContentDialogButton.Close,
            }.ShowWithBackendRecoveryAsync();
        }
        catch (Exception ex)
        {
            Log.Error("立即重启 DWM 异常", ex);
        }
    }
}
