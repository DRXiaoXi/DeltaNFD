using CommunityToolkit.Mvvm.ComponentModel;
using DeltaNFD.Services;

namespace DeltaNFD.ViewModels;

public partial class SettingsViewModel : ObservableObject
{
    private readonly IAppControlService _appControl = ServiceLocator.AppControl;

    private int selectedThemeIndex;
    private int selectedMaterialIndex;
    private bool backgroundImageEnabled;

    // Only the explicit editor-intent handlers use these setters. A snapshot is presented read-only below.
    public int SelectedThemeIndex
    {
        get => selectedThemeIndex;
        set
        {
            if (value is < 0 or > 2 || value == selectedThemeIndex) return;
            AppSettingsStore.UpdateRequired(s => s.AppThemeIndex = value);
            SetProperty(ref selectedThemeIndex, value);
            App.RefreshDeskAppearance();
        }
    }

    public int SelectedMaterialIndex
    {
        get => selectedMaterialIndex;
        set
        {
            if (value is < 0 or > 2 || value == selectedMaterialIndex) return;
            AppSettingsStore.UpdateRequired(s => s.DeskMaterialIndex = value);
            SetProperty(ref selectedMaterialIndex, value);
            App.RefreshDeskAppearance();
        }
    }

    public bool BackgroundImageEnabled
    {
        get => backgroundImageEnabled;
        set
        {
            if (value == backgroundImageEnabled) return;
            BackgroundManager.SetBackgroundImageEnabled(value);
            SetProperty(ref backgroundImageEnabled, value);
        }
    }

    // Restore only the presentation fields: opening or revisiting settings must not write the file,
    // especially for an older profile with an image and a saved light/system preference.
    internal void ReadAppearancePreferences(AppSettings settings)
    {
        SetProperty(ref selectedThemeIndex, settings.AppThemeIndex is >= 0 and <= 2 ? settings.AppThemeIndex : 2, nameof(SelectedThemeIndex));
        SetProperty(ref selectedMaterialIndex, settings.DeskMaterialIndex is >= 0 and <= 2 ? settings.DeskMaterialIndex : 0, nameof(SelectedMaterialIndex));
        SetProperty(ref backgroundImageEnabled, settings.BackgroundImageEnabled, nameof(BackgroundImageEnabled));
    }

    private bool autoStart;
    public bool AutoStart
    {
        get => autoStart;
        set
        {
            if (EqualityComparer<bool>.Default.Equals(autoStart, value)) return;
            OnPropertyChanging(nameof(AutoStart));
            autoStart = value;
            OnAutoStartChanged(value);
            OnPropertyChanged(nameof(AutoStart));
        }
    }
    partial void OnAutoStartChanged(bool value);

    private bool silentStartup;
    public bool SilentStartup
    {
        get => silentStartup;
        set
        {
            if (EqualityComparer<bool>.Default.Equals(silentStartup, value)) return;
            OnPropertyChanging(nameof(SilentStartup));
            silentStartup = value;
            OnSilentStartupChanged(value);
            OnPropertyChanged(nameof(SilentStartup));
        }
    }
    partial void OnSilentStartupChanged(bool value);

    private bool autoStartBusy = true;
    public bool AutoStartBusy
    {
        get => autoStartBusy;
        set
        {
            if (EqualityComparer<bool>.Default.Equals(autoStartBusy, value)) return;
            OnPropertyChanging(nameof(AutoStartBusy));
            OnPropertyChanging(nameof(CanChangeAutoStart));
            OnPropertyChanging(nameof(CanChangeSilentStartup));
            autoStartBusy = value;
            OnPropertyChanged(nameof(AutoStartBusy));
            OnPropertyChanged(nameof(CanChangeAutoStart));
            OnPropertyChanged(nameof(CanChangeSilentStartup));
        }
    }

    public bool CanChangeAutoStart => NormalAutomationSettingsEnabled && !AutoStartBusy;
    public bool CanChangeSilentStartup => CanChangeAutoStart && AutoStart;

    private bool minimizeToTray;
    public bool MinimizeToTray
    {
        get => minimizeToTray;
        set
        {
            if (EqualityComparer<bool>.Default.Equals(minimizeToTray, value)) return;
            OnPropertyChanging(nameof(MinimizeToTray));
            minimizeToTray = value;
            OnMinimizeToTrayChanged(value);
            OnPropertyChanged(nameof(MinimizeToTray));
        }
    }
    partial void OnMinimizeToTrayChanged(bool value);

    private string generalStatusText = "";
    public string GeneralStatusText { get => generalStatusText; set => SetProperty(ref generalStatusText, value); }

    public bool NormalAutomationSettingsEnabled => !OfflineModeGuard.BlocksNormalAutomation;

    public void RefreshAutomationControls()
    {
        OnPropertyChanged(nameof(NormalAutomationSettingsEnabled));
        OnPropertyChanged(nameof(CanChangeAutoStart));
        OnPropertyChanged(nameof(CanChangeSilentStartup));
    }

    /// <summary>显示版本（唯一来源：csproj 的 InformationalVersion，已去掉 SourceLink 提交哈希后缀）。</summary>
    public string VersionText => AppVersion.Text;

    private bool _suppressAutoStartChanged;
    private bool _suppressTrayChanged;
    private bool _suppressSilentStartupChanged;

    public SettingsViewModel()
    {
        var settings = AppSettingsStore.Read();
        ReadAppearancePreferences(settings);
        _suppressSilentStartupChanged = true;
        SilentStartup = settings.SilentStartupEnabled;
        _suppressSilentStartupChanged = false;

        // 异步读取真实状态（自启任务 / 设置文件）
        _ = InitializeAsync();
    }

    private async Task InitializeAsync()
    {
        try
        {
            // Initial query completes before the two startup controls become interactive.
            var autoStartValue = await _appControl.IsAutoStartEnabledAsync();
            _suppressAutoStartChanged = true;
            AutoStart = autoStartValue;
            _suppressAutoStartChanged = false;

            _suppressTrayChanged = true;
            MinimizeToTray = _appControl.CloseToTrayEnabled;
            _suppressTrayChanged = false;
        }
        catch (Exception ex) { GeneralStatusText = "读取自启动状态失败：" + ex.Message; }
        finally { AutoStartBusy = false; }
    }

    partial void OnAutoStartChanged(bool value)
    {
        OnPropertyChanged(nameof(CanChangeSilentStartup));
        if (_suppressAutoStartChanged)
        {
            return;
        }

        if (value && OfflineModeGuard.BlocksNormalAutomation)
        {
            _suppressAutoStartChanged = true;
            AutoStart = false;
            _suppressAutoStartChanged = false;
            GeneralStatusText = "旧版设置尚待恢复，暂不能开启自启动。";
            return;
        }

        // 真实创建/删除登录自启动计划任务（管理员权限，登录自启不弹 UAC）
        _ = ApplyAutoStartAsync(value);
    }

    private async Task ApplyAutoStartAsync(bool enable)
    {
        AutoStartBusy = true;
        try
        {
            var result = await _appControl.SetAutoStartAsync(enable);
            if (!result.Success)
            {
                GeneralStatusText = result.Message;
                // 失败回拨开关
                _suppressAutoStartChanged = true;
                AutoStart = !enable;
                _suppressAutoStartChanged = false;
                return;
            }

            GeneralStatusText = enable ? "开机自动启动：已开启" : "开机自动启动：已关闭";
        }
        catch (Exception ex)
        {
            _suppressAutoStartChanged = true;
            AutoStart = !enable;
            _suppressAutoStartChanged = false;
            GeneralStatusText = "更改自启动失败：" + ex.Message;
        }
        finally { AutoStartBusy = false; }
    }

    partial void OnSilentStartupChanged(bool value)
    {
        if (_suppressSilentStartupChanged) return;
        _ = ApplySilentStartupAsync(value);
    }

    private async Task ApplySilentStartupAsync(bool enable)
    {
        AutoStartBusy = true;
        try
        {
            if (!NormalAutomationSettingsEnabled || !AutoStart)
                throw new InvalidOperationException("请先开启开机自动启动，并完成旧版设置恢复。");
            // Also upgrades an owned pre-feature task: a preference alone cannot distinguish manual launches.
            var result = await _appControl.SetAutoStartAsync(true);
            if (!result.Success) throw new InvalidOperationException(result.Message);
            AppSettingsStore.UpdateRequired(s => s.SilentStartupEnabled = enable);
            GeneralStatusText = enable ? "静默启动已开启：登录后仅显示托盘图标；手动打开仍显示窗口。" : "静默启动已关闭：登录后显示主窗口。";
        }
        catch (Exception ex)
        {
            _suppressSilentStartupChanged = true;
            SilentStartup = AppSettingsStore.Read().SilentStartupEnabled;
            _suppressSilentStartupChanged = false;
            GeneralStatusText = "更改静默启动失败：" + ex.Message;
        }
        finally { AutoStartBusy = false; }
    }

    partial void OnMinimizeToTrayChanged(bool value)
    {
        if (_suppressTrayChanged)
        {
            return;
        }

        if (value && OfflineModeGuard.BlocksNormalAutomation)
        {
            _appControl.SetCloseToTray(false);
            _suppressTrayChanged = true;
            MinimizeToTray = false;
            _suppressTrayChanged = false;
            GeneralStatusText = "旧版设置尚待恢复，暂不能开启托盘驻留。";
            return;
        }

        // 持久化；MainWindow 订阅服务的 PropertyChanged 即时应用
        _appControl.SetCloseToTray(value);
        GeneralStatusText = value ? "已开启关闭后最小化到托盘" : "已关闭最小化到托盘";
    }
}
