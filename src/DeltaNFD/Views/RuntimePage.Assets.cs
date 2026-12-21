using DeltaNFD.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;

namespace DeltaNFD.Views;

public sealed partial class RuntimePage
{
    private void RefreshRuntimePayloadSummary()
    {
        if (RuntimePayloadSummaryText is not null)
            RuntimePayloadSummaryText.Text = RuntimeAssetDownloader.BuildSummaryText();
    }

    private async Task<bool> EnsureRuntimePacksReadyAsync(IReadOnlyList<RuntimeAssetPackKind> requiredPacks, CancellationToken ct)
    {
        var missing = requiredPacks
            .Select(k => RuntimeAssetDownloader.InspectPack(k))
            .Where(s => s.Availability == RuntimeAssetAvailability.Missing)
            .ToArray();
        if (missing.Length == 0) return true;

        var names = string.Join("、", missing.Select(m => m.DisplayName));
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "需要按需下载运行库安装载荷",
            Content = $"本地尚未就绪：{names}。\n\n瘦身版未内置这些大型安装包以节省约 488 MB 磁盘空间。是否现在从官方/白名单校验源下载并验证 SHA-256 后继续？（不会安装任何未通过哈希校验的文件。）",
            PrimaryButtonText = "立即按需下载",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
        };
        if (await dialog.ShowWithBackendRecoveryAsync(pageOwner: _pageOwner) != ContentDialogResult.Primary || ct.IsCancellationRequested)
        {
            ViewModel.RepairStatusText = "已取消按需下载；可在「更多维护 → 运行库按需下载与离线包」中手动下载或导入本地离线包。";
            return false;
        }

        var progress = new Progress<(string Status, double? Percent)>(p =>
            ViewModel.RepairStatusText = p.Percent is { } pct ? $"{p.Status} ({pct:0}%)" : p.Status);
        foreach (var item in missing)
        {
            (bool ok, string msg) downloadResult;
            try
            {
                downloadResult = await RuntimeAssetDownloader.DownloadPackAsync(item.Kind, progress, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                RefreshRuntimePayloadSummary();
                ViewModel.RepairStatusText = "已取消按需下载，未执行运行库修改。";
                return false;
            }
            var (ok, msg) = downloadResult;
            RefreshRuntimePayloadSummary();
            if (!ok)
            {
                ViewModel.RepairStatusText = msg;
                if (XamlRoot is not null)
                {
                    await new ContentDialog
                    {
                        XamlRoot = XamlRoot,
                        Title = "运行库载荷下载未完成",
                        Content = msg,
                        CloseButtonText = "知道了",
                    }.ShowWithBackendRecoveryAsync(pageOwner: _pageOwner);
                }
                return false;
            }
        }
        return true;
    }

    private async void DownloadSelectedBaseline_Click(object sender, RoutedEventArgs e)
        => await DownloadSinglePackAsync(RuntimeAssetDownloader.BaselinePackFor(ViewModel.SelectedBaseline));

    private async void DownloadOfficialCpp_Click(object sender, RoutedEventArgs e)
        => await DownloadSinglePackAsync(RuntimeAssetPackKind.RuntimeCppOfficial);

    private async void DownloadDirectX_Click(object sender, RoutedEventArgs e)
        => await DownloadSinglePackAsync(RuntimeAssetPackKind.DirectXRepair);

    private async Task DownloadSinglePackAsync(RuntimeAssetPackKind kind)
    {
        if (ViewModel.RepairIsBusy || ViewModel.GuardIsBusy) return;
        ViewModel.RepairIsBusy = true;
        using var cts = new CancellationTokenSource();
        _repairCancellation = cts;
        try
        {
            var progress = new Progress<(string Status, double? Percent)>(p =>
                ViewModel.RepairStatusText = p.Percent is { } pct ? $"{p.Status} ({pct:0}%)" : p.Status);
            var (ok, msg) = await RuntimeAssetDownloader.DownloadPackAsync(kind, progress, cts.Token);
            ViewModel.RepairStatusText = msg;
            RefreshRuntimePayloadSummary();
            if (!ok)
            {
                await new ContentDialog
                {
                    XamlRoot = XamlRoot,
                    Title = "按需下载未完成",
                    Content = msg,
                    CloseButtonText = "知道了",
                }.ShowWithBackendRecoveryAsync(pageOwner: _pageOwner);
            }
        }
        catch (OperationCanceledException)
        {
            ViewModel.RepairStatusText = "已取消运行库载荷下载。";
        }
        catch (Exception ex)
        {
            ViewModel.RepairStatusText = "下载失败：" + ex.Message;
            await ShowRuntimeExceptionAsync(ex);
        }
        finally
        {
            _repairCancellation = null;
            ViewModel.RepairIsBusy = false;
            RefreshRuntimePayloadSummary();
        }
    }

    private async void ImportRuntimeArchive_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.RepairIsBusy || ViewModel.GuardIsBusy) return;
        var window = App.MainWindow;
        if (window is null) return;
        ViewModel.RepairIsBusy = true;
        try
        {
            // Windows App SDK 1.8's picker accepts the owning WindowId, including elevated desktops.
            var picker = new FileOpenPicker(window.AppWindow.Id)
            {
                SuggestedStartLocation = PickerLocationId.Downloads,
            };
            picker.FileTypeFilter.Add(".zip");
            var file = await picker.PickSingleFileAsync();
            if (file is null || string.IsNullOrWhiteSpace(file.Path)) return;

            ViewModel.RepairStatusText = "正在校验并导入本地运行库离线包…";
            var (ok, msg, _) = await Task.Run(() => RuntimeAssetDownloader.ImportOfflineArchive(file.Path));
            ViewModel.RepairStatusText = msg;
            RefreshRuntimePayloadSummary();
            if (XamlRoot is not null)
            {
                await new ContentDialog
                {
                    XamlRoot = XamlRoot,
                    Title = ok ? "离线包导入完成" : "离线包导入未通过",
                    Content = msg,
                    CloseButtonText = "知道了",
                }.ShowWithBackendRecoveryAsync(pageOwner: _pageOwner);
            }
        }
        catch (Exception ex)
        {
            ViewModel.RepairStatusText = "导入失败：" + ex.Message;
            await ShowRuntimeExceptionAsync(ex);
        }
        finally
        {
            ViewModel.RepairIsBusy = false;
            RefreshRuntimePayloadSummary();
        }
    }

    private async void ClearRuntimeCache_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.RepairIsBusy || ViewModel.GuardIsBusy) return;
        try
        {
            var (_, msg) = RuntimeAssetDownloader.ClearCache();
            ViewModel.RepairStatusText = msg;
            RefreshRuntimePayloadSummary();
        }
        catch (Exception ex)
        {
            ViewModel.RepairStatusText = "清理缓存失败：" + ex.Message;
            await ShowRuntimeExceptionAsync(ex);
        }
    }
}
