using DeltaNFD.Native;
using DeltaNFD.Services;
using DeltaNFD.Views;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace DeltaNFD;

public sealed partial class MainWindow
{
    // Read only the registered/known install locations on startup. Recursive searches require a separate user action.
    internal long PlayerDeskDirectoryRevision { get; private set; }
    private string[]? _deskKnownRoots;
    private bool _deskDirectoryUnknown, _deskDirectoryBusy, _deskDirectoryClosed, _deskDirectoryFromSettings;
    private long _deskDirectoryDismissedFor = -1;
    private int _deskDirectoryRequest;
    private Task _deskDirectoryRead = Task.CompletedTask;

    private Task EnsureGameDirectoryOnStartupAsync()
    {
        _deskDirectoryFromSettings = ContentFrame.Content is SettingsPage;
        ContentFrame.Navigated += DirectoryPageChanged;
        ServiceLocator.GameTarget.Changed += DirectoryTargetChanged;
        Closed += (_, _) =>
        {
            _deskDirectoryClosed = true;
            ContentFrame.Navigated -= DirectoryPageChanged;
            ServiceLocator.GameTarget.Changed -= DirectoryTargetChanged;
        };
        return RequestDirectoryInventory();
    }

    private void DirectoryPageChanged(object sender, NavigationEventArgs e)
    {
        var fromSettings = _deskDirectoryFromSettings;
        _deskDirectoryFromSettings = e.SourcePageType == typeof(SettingsPage);
        ShowDirectoryHint();
        if (fromSettings && !_deskDirectoryFromSettings) _ = RequestDirectoryInventory();
    }

    private void DirectoryTargetChanged(GameTarget target) => DispatcherQueue.TryEnqueue(() =>
    {
        if (_deskDirectoryClosed) return;
        ShowDirectoryHint();
        _ = RequestDirectoryInventory();
    });

    private Task RequestDirectoryInventory()
    {
        _deskDirectoryRequest++;
        if (_deskDirectoryRead.IsCompleted) _deskDirectoryRead = ReadLatestDirectoryInventoryAsync();
        return _deskDirectoryRead;
    }

    private async Task ReadLatestDirectoryInventoryAsync()
    {
        while (!_deskDirectoryClosed)
        {
            var request = _deskDirectoryRequest;
            var target = ServiceLocator.GameTarget.Current;
            if (target.IsCustom) { ShowDirectoryHint(); return; }
            string[]? roots = null;
            try
            {
                roots = await Task.Run(() => DeltaForceLocator.FindAllRoots().Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray());
            }
            catch (Exception ex) { Log.Warn("读取已知游戏目录失败：" + ex.Message); }
            if (_deskDirectoryClosed) return;
            if (request != _deskDirectoryRequest || ServiceLocator.GameTarget.Current.Generation != target.Generation) continue;
            var changed = (_deskKnownRoots is not null || _deskDirectoryUnknown) && (roots is null
                ? !_deskDirectoryUnknown : _deskDirectoryUnknown || !_deskKnownRoots!.SequenceEqual(roots, StringComparer.OrdinalIgnoreCase));
            _deskDirectoryUnknown = roots is null;
            _deskKnownRoots = roots;
            if (changed)
            {
                PlayerDeskDirectoryRevision++;
                _deskDirectoryDismissedFor = -1;
                if (ContentFrame.Content is DashboardPage home) home.ViewModel.OnPlayerDeskDirectoryChanged();
            }
            ShowDirectoryHint();
            return;
        }
    }

    private void ShowDirectoryHint()
    {
        var target = ServiceLocator.GameTarget.Current;
        PlayerDirectoryNotice.IsOpen = !_deskDirectoryClosed && !target.IsCustom && ContentFrame.Content is DashboardPage
            && _deskDirectoryDismissedFor != target.Generation && (_deskDirectoryUnknown || _deskKnownRoots is { Length: 0 });
        PlayerDirectoryNotice.IsEnabled = !_deskDirectoryBusy;
        PlayerDirectoryNotice.Title = _deskDirectoryUnknown ? "暂未读到游戏安装目录" : "尚未找到三角洲安装目录";
    }

    private void PlayerDirectoryLater_Click(object sender, RoutedEventArgs e)
    {
        _deskDirectoryDismissedFor = ServiceLocator.GameTarget.Current.Generation;
        ShowDirectoryHint();
    }

    private async void PlayerDirectoryChoose_Click(object sender, RoutedEventArgs e) => await PlayerPickDirectoryAsync(false);
    private async void PlayerDirectorySearch_Click(object sender, RoutedEventArgs e) => await PlayerPickDirectoryAsync(true);

    private async Task PlayerPickDirectoryAsync(bool search)
    {
        if (_deskDirectoryBusy || _deskDirectoryClosed || ContentFrame.Content is not DashboardPage || ServiceLocator.GameTarget.IsCustom) return;
        if (OfflineModeGuard.BlocksNormalAutomation) { ReportPageOperationResult("目录设置暂缓", "请先在软件设置查看旧版设置恢复状态。"); return; }
        _deskDirectoryBusy = true;
        ShowDirectoryHint();
        using var target = ServiceLocator.GameTarget.BeginOperation();
        try
        {
            if (!search) await RunManualGameDirectoryPickAsync();
            else
            {
                var choice = await new ContentDialog { XamlRoot = ContentFrame.XamlRoot, Title = "在哪里查找游戏？",
                    Content = "优先选择可能安装游戏的文件夹。扫描所有固定磁盘可能需要更长时间；找到后仍由你确认登记。",
                    PrimaryButtonText = "选文件夹查找", SecondaryButtonText = "搜索固定磁盘", CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Close }.ShowWithBackendRecoveryAsync();
                if (_deskDirectoryClosed || ContentFrame.Content is not DashboardPage || OfflineModeGuard.BlocksNormalAutomation) return;
                if (choice == ContentDialogResult.Primary)
                {
                    var path = FolderPickerDialog.Pick(WinRT.Interop.WindowNative.GetWindowHandle(this), null);
                    if (!string.IsNullOrWhiteSpace(path)) await RunGameDirectorySearchAsync(path);
                }
                else if (choice == ContentDialogResult.Secondary) await RunGameDirectorySearchAsync(null);
            }
        }
        catch (Exception ex) { ReportPageOperationResult("目录设置未完成", ex.Message); }
        finally
        {
            _deskDirectoryBusy = false;
            if (!_deskDirectoryClosed) { ShowDirectoryHint(); await RequestDirectoryInventory(); }
        }
    }
}
