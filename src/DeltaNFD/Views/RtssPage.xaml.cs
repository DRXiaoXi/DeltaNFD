using System.Text.RegularExpressions;
using DeltaNFD.Backends;
using DeltaNFD.Services;
using DeltaNFD.Services.Backends;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeltaNFD.Views;

public sealed partial class RtssPage : Page
{
    private static readonly string[] ModeNames = ["Async", "Front edge sync", "Back edge sync", "NVIDIA Reflex"];
    private string _fingerprint = "";
    private int _pageGeneration;
    private bool _busy;
    private bool _installerCancellable;
    private RtssInstallerStatus _installerStatus = new();
    private bool _updatingManagementToggle;
    private CancellationTokenSource? _installerCts;
    private Action<ProcmanStatusSnapshot>? _backgroundStatusHandler;
    private static RtssManagementSettings Management => AppSettingsStore.Read().RtssManagement ?? new();

    public RtssPage()
    {
        InitializeComponent();
        Loaded += async (_, _) =>
        {
            var generation = _pageGeneration;
            var backend = BackendProcmanService.Instance;
            if (_backgroundStatusHandler is not null) backend.StatusUpdated -= _backgroundStatusHandler;
            _backgroundStatusHandler = snapshot =>
            {
                if (snapshot.RtssBackground is not { } status) return;
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (IsCurrent(generation) && status.Settings == Management)
                        UpdateManagedProfile(status.Profile, status.Message);
                });
            };
            backend.StatusUpdated += _backgroundStatusHandler;
            var management = Management;
            if (management.Enabled && management.IsValid)
            {
                FpsBox.Value = management.Fps;
                ModeCombo.SelectedIndex = (int)management.Mode;
            }
            SyncManagementToggle();
            await RefreshAsync();
        };
        Unloaded += (_, _) =>
        {
            _pageGeneration++;
            if (_backgroundStatusHandler is not null)
            {
                BackendProcmanService.Instance.StatusUpdated -= _backgroundStatusHandler;
                _backgroundStatusHandler = null;
            }
            _busy = false;
            _fingerprint = "";
            var download = _installerCancellable ? _installerCts : null;
            _installerCts = null;
            _installerCancellable = false;
            try { download?.Cancel(); } catch (ObjectDisposedException) { }
            CancelInstallerButton.Visibility = Visibility.Collapsed;
            InstallerProgress.Visibility = Visibility.Collapsed;
        };
    }

    private bool CanInteract => IsLoaded && !_busy && !OfflineModeGuard.BlocksNormalAutomation;
    private bool CanUseInstaller => CanInteract && _installerStatus.DetectionComplete && !_installerStatus.InstallationDetected;
    private bool IsCurrent(int generation) => IsLoaded && generation == _pageGeneration;

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshAsync();
    private async void Apply_Click(object sender, RoutedEventArgs e) => await SaveAsync(disable: false);
    private async void Off_Click(object sender, RoutedEventArgs e) => await SaveAsync(disable: true);
    private async void DownloadInstaller_Click(object sender, RoutedEventArgs e) => await RunInstallerAsync(install: false);
    private async void InstallInstaller_Click(object sender, RoutedEventArgs e) => await RunInstallerAsync(install: true);
    private void CancelInstaller_Click(object sender, RoutedEventArgs e)
    {
    	if (!_installerCancellable || _installerCts == null)
    	{
    		return;
    	}
    	_installerCancellable = false;
    	CancelInstallerButton.IsEnabled = false;
    	InstallerStatusText.Text = "正在取消 RTSS 下载；不会启动安装器…";
    	try
    	{
    		_installerCts.Cancel();
    	}
    	catch (ObjectDisposedException)
    	{
    	}
    }

    private void Management_Toggled(object sender, RoutedEventArgs e)
    {
        if (_updatingManagementToggle || !IsLoaded) return;
        var enable = ManagementToggle.IsOn;
        var saved = Management;
        if (enable == saved.Enabled) return;
        try
        {
            if (!CanInteract || enable && _fingerprint.Length != 64) return;
            if (enable && !TryReadRequestedSettings(out saved))
            {
                ShowResult("请检查帧率与模式", "请输入 1～1000 FPS 并选择锁帧模式。", InfoBarSeverity.Warning);
                return;
            }
            OperationBar.IsOpen = false;
            SaveManagement(saved with { Enabled = enable });
        }
        catch (Exception ex) { ShowResult("RTSS 托管设置未能保存", ex.Message, InfoBarSeverity.Error); }
        finally { SyncManagementToggle(); UpdateControls(); }
    }

    private void SaveManagement(RtssManagementSettings settings)
    {
        AppSettingsStore.UpdateRequired(current => current.RtssManagement = settings);
        ShowManagementStatus(settings.Enabled ? "正在核对 RTSS 后台和已保存配置…" : "后台托管已关闭。");
        SyncManagementToggle();
        RtssBackendSession.StartIfEnabled();
    }

    private bool TryReadRequestedSettings(out RtssManagementSettings settings)
    {
        settings = new();
        var fps = Math.Round(FpsBox.Value);
        var mode = ModeCombo.SelectedIndex;
        if (!(fps is >= 1 and <= RtssFrameLimiterStatus.MaxFps) || (uint)mode >= ModeNames.Length) return false;
        settings = new(false, (int)fps, (RtssLimiterMode)mode);
        return true;
    }

    private void SyncManagementToggle()
    {
        _updatingManagementToggle = true;
        try { ManagementToggle.IsOn = Management.Enabled; }
        finally { _updatingManagementToggle = false; }
    }

    private void UpdateManagedProfile(RtssFrameLimiterStatus? profile, string message)
    {
        if (!IsLoaded || !Management.Enabled) return;
        if (!_busy && profile is not null)
        {
            ShowProfile(profile);
            UpdateControls();
        }
        if (message.Length > 0) ShowManagementStatus(message);
    }

    private void ShowManagementStatus(string message)
    {
        if (IsLoaded) ManagementStatusText.Text = message;
    }

    private async Task RefreshAsync()
    {
        if (!IsLoaded || _busy) return;
        if (OfflineModeGuard.BlocksNormalAutomation)
        {
            _fingerprint = "";
            ProfileStatusText.Text = "脱机模式或恢复期间，RTSS 配置操作已暂停。";
            ShowInstallerStatus(new() { Message = "安装检测已暂停。恢复正常模式后，可刷新状态。" });
            return;
        }

        var generation = _pageGeneration;
        _busy = true;
        UpdateControls();
        OperationBar.IsOpen = false;
        ProfileStatusText.Text = "正在核对 RTSS 专用配置…";
        try { await ReadProfileAsync(generation); }
        finally { Complete(generation); }
    }

    private async Task ReadProfileAsync(int generation)
    {
        try
        {
            var status = await BackendProcmanService.Instance.ReadRtssFrameLimiterAsync();
            if (IsCurrent(generation)) { ShowProfile(status); ShowInstallerStatus(status.Installer); }
        }
        catch (Exception ex)
        {
            if (!IsCurrent(generation)) return;
            _fingerprint = "";
            ProfileStatusText.Text = "RTSS 状态读取失败：" + ex.Message;
            ShowInstallerStatus(new() { Message = "RTSS 安装状态未能安全核对，请刷新重试。" });
        }
    }

    private async Task RunInstallerAsync(bool install)
    {
        if (!CanUseInstaller || install && _installerStatus.RestartRequired) return;
        var generation = _pageGeneration;
        var progressActive = false;
        using var downloadCancellation = install ? null : new CancellationTokenSource();
        _busy = true;
        UpdateControls();

        try
        {
            if (!install)
            {
                var confirmation = new ContentDialog
                {
                    XamlRoot = XamlRoot,
                    Title = "下载 RTSS 7.3.7 安装包？",
                    Content = new TextBlock
                    {
                        Text = "将从 NLUUG 托管的 Guru3D 镜像下载约 17.16 MiB，并校验 SHA-256。此操作只下载安装包。",
                        TextWrapping = TextWrapping.Wrap,
                    },
                    PrimaryButtonText = "开始下载",
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Close,
                };
                if (await confirmation.ShowWithBackendRecoveryAsync() != ContentDialogResult.Primary
                    || !IsCurrent(generation) || OfflineModeGuard.BlocksNormalAutomation) return;
            }

            _installerCts = downloadCancellation;
            _installerCancellable = !install;
            OperationBar.IsOpen = false;
            InstallerStatusText.Text = install ? "正在准备 RTSS 静默安装…" : "正在连接 RTSS 下载镜像…";
            InstallerProgress.Value = 0;
            InstallerProgress.IsIndeterminate = true;
            InstallerProgress.Visibility = Visibility.Visible;
            CancelInstallerButton.Visibility = install ? Visibility.Collapsed : Visibility.Visible;
            UpdateControls();

            progressActive = true;
            var progress = new Progress<string>(message =>
            {
                if (!progressActive || !IsCurrent(generation) || downloadCancellation?.IsCancellationRequested == true) return;
                InstallerStatusText.Text = message;
                var match = Regex.Match(message, @"(?:下载 RTSS 7\.3\.7：|RTSS 7\.3\.7：)(\d{1,3})%");
                InstallerProgress.IsIndeterminate = true;
                if (match.Success && int.TryParse(match.Groups[1].Value, out var percent))
                {
                    InstallerProgress.IsIndeterminate = false;
                    InstallerProgress.Value = Math.Clamp(percent, 0, 100);
                }
            });
            var backend = BackendProcmanService.Instance;
            var result = install
                ? await backend.InstallRtssAsync(CancellationToken.None, progress)
                : await backend.DownloadRtssInstallerAsync(downloadCancellation!.Token, progress);
            progressActive = false;
            if (!IsCurrent(generation)) return;

            if (install)
                await ReadProfileAsync(generation);
            else if (result.Data is { } data)
                ShowInstallerStatus(BackendJson.Deserialize<RtssInstallerStatus>(data));
            if (!IsCurrent(generation)) return;

            InstallerStatusText.Text = result.Message;
            var severity = result.Status switch
            {
                BackendResultStatuses.Ok => InfoBarSeverity.Success,
                BackendResultStatuses.Cancelled => InfoBarSeverity.Informational,
                _ => InfoBarSeverity.Error,
            };
            var title = install
                ? severity == InfoBarSeverity.Success ? "RTSS 安装完成" : "RTSS 安装未确认"
                : severity == InfoBarSeverity.Success ? "RTSS 安装包已验证" : "RTSS 下载未完成";
            ShowResult(title, result.Message, severity);
        }
        catch (OperationCanceledException) when (!install)
        {
            if (IsCurrent(generation)) InstallerStatusText.Text = "RTSS 下载已取消。";
        }
        catch (Exception ex)
        {
            if (!IsCurrent(generation)) return;
            var message = install ? "RTSS 安装结果读取失败，请刷新状态。 " + ex.Message : ex.Message;
            InstallerStatusText.Text = message;
            ShowResult(install ? "RTSS 安装未确认" : "RTSS 下载失败", message, InfoBarSeverity.Error);
        }
        finally
        {
            progressActive = false;
            if (IsCurrent(generation))
            {
                _installerCts = null;
                _installerCancellable = false;
                CancelInstallerButton.Visibility = Visibility.Collapsed;
                InstallerProgress.Visibility = Visibility.Collapsed;
                Complete(generation);
            }
        }
    }

    private void ShowInstallerStatus(RtssInstallerStatus status)
    {
        _installerStatus = status;
        InstallerStatusText.Text = status.Message.Length > 0 ? status.Message : "RTSS 安装状态未能核对。";
        UpdateControls();
    }

    private async Task SaveAsync(bool disable)
    {
        if (!CanInteract || _fingerprint.Length != 64) return;
        var requested = new RtssManagementSettings();
        if (!disable && !TryReadRequestedSettings(out requested))
        {
            ShowResult("请检查帧率与模式", "请输入 1～1000 FPS 并选择锁帧模式。", InfoBarSeverity.Warning);
            return;
        }

        var generation = _pageGeneration;
        var expectedFingerprint = _fingerprint;
        var management = Management;
        _busy = true;
        UpdateControls();
        OperationBar.IsOpen = false;
        try
        {
            var backend = BackendProcmanService.Instance;
            if (!management.Enabled || disable)
            {
                var current = await backend.ReadRtssFrameLimiterAsync();
                if (!IsCurrent(generation)) return;
                if (!string.Equals(current.Fingerprint, expectedFingerprint, StringComparison.Ordinal))
                {
                    ShowProfile(current);
                    ShowResult("RTSS 配置已变化", "请核对当前配置，再选择要保存的设置。", InfoBarSeverity.Warning);
                    return;
                }
            }

            var prompt = disable
                ? (management.Enabled ? "关闭后台托管和三角洲 FPS 上限，并保留当前锁帧模式。" : "关闭三角洲 FPS 上限，并保留当前锁帧模式。")
                : $"将三角洲专用配置的帧率上限设为 {requested.Fps} FPS，使用 {ModeNames[(int)requested.Mode]} 模式。";
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = disable ? "关闭 RTSS 帧率上限？" : "应用 RTSS 锁帧配置？",
                Content = new TextBlock { Text = prompt, TextWrapping = TextWrapping.Wrap },
                PrimaryButtonText = disable ? "关闭锁帧" : "应用",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
            };
            if (await dialog.ShowWithBackendRecoveryAsync() != ContentDialogResult.Primary || !IsCurrent(generation)) return;
            if (OfflineModeGuard.BlocksNormalAutomation)
            {
                ShowResult("RTSS 操作已暂停", "请在恢复完成后重新核对配置。", InfoBarSeverity.Warning);
                return;
            }

            if (management.Enabled)
            {
                SaveManagement(disable ? management with { Enabled = false } : requested with { Enabled = true });
                if (!disable)
                {
                    ShowResult("已保存托管设置", "后台核对进度会显示在总开关下方。", InfoBarSeverity.Informational);
                    return;
                }
            }

            ShowResult("正在保存 RTSS 配置", "", InfoBarSeverity.Informational);
            var result = await backend.ChangeRtssFrameLimiterAsync(new(disable ? 0 : requested.Fps, disable ? null : requested.Mode, expectedFingerprint));
            if (!IsCurrent(generation)) return;
            var ok = result.Status == BackendResultStatuses.Ok;
            var severity = ok ? InfoBarSeverity.Success : result.Status == BackendResultStatuses.Partial ? InfoBarSeverity.Warning : InfoBarSeverity.Error;
            ShowResult(ok ? "RTSS 配置已保存" : "RTSS 操作未完整完成", result.Message, severity);
            if (result.PendingRestore || result.RequiresReview) _fingerprint = "";
            else await ReadProfileAsync(generation);
        }
        catch (Exception ex)
        {
            if (!IsCurrent(generation)) return;
            _fingerprint = "";
            ShowResult("RTSS 修改未确认", ex.Message, InfoBarSeverity.Error);
        }
        finally { Complete(generation); }
    }

    private void ShowProfile(RtssFrameLimiterStatus status)
    {
        _fingerprint = status.Version.Length > 0 && status.Fingerprint.Length == 64 ? status.Fingerprint : "";
        ProfileStatusText.Text = status.Message + (status.Version.Length > 0 ? $" RTSS {status.Version}。" : "");
        if (Management.Enabled)
        {
            if (status.ManagementMessage.Length > 0) ShowManagementStatus(status.ManagementMessage);
            return;
        }
        if (status.Fps is >= 1 and <= RtssFrameLimiterStatus.MaxFps && status.HasLimit) FpsBox.Value = status.Fps.Value;
        if (status.Mode is { } mode && Enum.IsDefined(mode)) ModeCombo.SelectedIndex = (int)mode;
    }

    private void ShowResult(string title, string message, InfoBarSeverity severity)
    {
        OperationBar.Title = title;
        OperationBar.Message = message;
        OperationBar.Severity = severity;
        OperationBar.IsOpen = true;
    }

    private void Complete(int generation)
    {
        if (!IsCurrent(generation)) return;
        _busy = false;
        UpdateControls();
    }

    private void UpdateControls()
    {
        RefreshButton.IsEnabled = CanInteract;
        DownloadInstallerButton.IsEnabled = CanUseInstaller;
        InstallInstallerButton.IsEnabled = CanUseInstaller && !_installerStatus.RestartRequired;
        CancelInstallerButton.IsEnabled = IsLoaded && _busy && _installerCancellable && _installerCts is not null;
        ManagementToggle.IsEnabled = CanInteract && (Management.Enabled || _fingerprint.Length == 64);
        var canEdit = CanInteract && _fingerprint.Length == 64;
        FpsBox.IsEnabled = canEdit;
        ModeCombo.IsEnabled = canEdit;
        ApplyButton.IsEnabled = canEdit;
        OffButton.IsEnabled = canEdit;
    }
}
