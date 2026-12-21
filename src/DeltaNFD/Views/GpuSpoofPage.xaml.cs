using DeltaNFD.Services;
using DeltaNFD.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeltaNFD.Views;

public sealed partial class GpuSpoofPage : Page
{
    private readonly DeltaNFD.Services.Backends.PageBackendLease? _pageOwner = DeltaNFD.Services.Backends.PageBackendSessions.Manager.Current;
    public GpuSpoofViewModel ViewModel { get; } = new();

    public GpuSpoofPage()
    {
        InitializeComponent();
    }

    private async void SpoofButton_Click(object sender, RoutedEventArgs e)
    {
        using var busy = ViewModel.TryBeginBusyScope();
        if (busy is null) return;
        try
        {
            if (ViewModel.SelectedAdapter is null)
            {
                ViewModel.ShowResult(OperationResult.Fail("请先在列表中选择要伪装的显卡。"));
                return;
            }

            var name = ViewModel.EffectiveName;
            if (string.IsNullOrWhiteSpace(name))
            {
                ViewModel.ShowResult(OperationResult.Fail("请选择预置型号，或输入自定义型号。"));
                return;
            }

            var adapterName = ViewModel.SelectedAdapter.DisplayName;
            var registryPath = ViewModel.SelectedAdapter.RegistryPath;

            if (AppSettingsStore.Read().TempSpoofRestorePending)
            {
                ViewModel.ShowResult(OperationResult.Fail(
                    "已有临时显卡伪装待还原。若型号已恢复，请点击“核对并完成临时还原收尾”；仍在伪装时先恢复原始型号。"));
                return;
            }

            if (XamlRoot is null) return;

            // ---------- 临时模式：立即重载 或 重启后自动还原 ----------
            if (ViewModel.IsTemporaryMode)
            {
                if (ViewModel.IsDirectApplyRestart)
                {
                    if (ViewModel.Frame.FrameModeEnabled)
                    {
                        ViewModel.ShowResult(OperationResult.Fail(
                            "请先退出一键帧格模式，再使用临时重启伪装。帧格模式正在使用同一个登录自启动任务，无法同时安排自动还原。"));
                        return;
                    }

                    var restartConfirm = new ContentDialog
                    {
                        XamlRoot = XamlRoot,
                        Title = "临时伪装并立即重启？",
                        Content = $"把「{adapterName}」伪装为「{name}」：\n\n"
                                  + "· 写入伪装型号并创建登录自启动任务\n"
                                  + "· 随后立即重启电脑，重启后本工具自动启动并把注册表改回原始型号\n"
                                  + "· Windows 可能要在下一次重启后才刷新已加载设备的显示名称\n\n"
                                  + "型号生效后，请手动到「着色器维护」清除旧缓存并完成完整预热。\n\n"
                                  + "重启将在 5 秒后强制关闭正在运行的程序，请先保存文件。",
                        PrimaryButtonText = "写入并立即重启",
                        CloseButtonText = "取消",
                        DefaultButton = ContentDialogButton.Primary,
                    };

                    if (await restartConfirm.ShowWithBackendRecoveryAsync(pageOwner: _pageOwner) != ContentDialogResult.Primary)
                    {
                        return;
                    }

                    var spoofResult = await ViewModel.SpoofSelectedAsync(allowReenter: true);
                    if (spoofResult is { Success: false })
                    {
                        ViewModel.ShowResult(spoofResult);
                        return;
                    }

                    // 非帧格伪装：从帧格选项中移除显卡伪装
                    ViewModel.ClearFrameSpoof();

                    try { GpuSpoofRestoreState.Schedule(registryPath); }
                    catch (Exception ex)
                    {
                        var rollback = await ViewModel.RestoreByPathAsync(registryPath, allowReenter: true);
                        ViewModel.ShowResult(OperationResult.Fail(rollback.Success
                            ? "无法保存重启后的自动还原登记，已取消重启并撤销伪装：" + ex.Message
                            : $"无法保存重启后的自动还原登记，未重启；伪装回滚失败：{rollback.Message}。请手动恢复型号。"));
                        return;
                    }

                    var autostart = await ViewModel.Frame.EnableLogonAutostartAsync();
                    if (!autostart.Success)
                    {
                        var rollback = await ViewModel.RestoreByPathAsync(registryPath, allowReenter: true);
                        if (rollback.Success)
                        {
                            ViewModel.ShowResult(OperationResult.Fail(
                                $"登录自启动任务创建失败，已取消重启并撤销伪装。{autostart.Message}"));
                        }
                        else
                        {
                            ViewModel.ShowResult(OperationResult.Fail(
                                $"登录自启动任务创建失败，未重启。自动还原登记已保留，但伪装回滚也失败：{rollback.Message}。请手动恢复型号或重新启动工具。"));
                        }

                        return;
                    }

                    var reboot = ViewModel.Frame.RebootNow();
                    if (!reboot.Success)
                    {
                        ViewModel.ShowResult(OperationResult.Fail(
                            $"伪装和登录自动还原任务已准备好，但自动重启失败：{reboot.Message} 请手动重启电脑。"));
                    }

                    return;
                }

                // 立即重载显卡（不重启）
                var directConfirm = new ContentDialog
                {
                    XamlRoot = XamlRoot,
                    Title = "临时伪装并立即重载？",
                    Content = $"把「{adapterName}」伪装为「{name}」并立即重载显卡生效。\n\n"
                              + "· 还原请用本页「恢复原始型号」\n"
                              + "· 重载瞬间屏幕会黑屏数秒；系统会自动恢复\n"
                              + "· 笔记本（显示器由该显卡驱动时）会拒绝重载以避免黑屏风险",
                    PrimaryButtonText = "伪装并重载",
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Primary,
                };

                if (await directConfirm.ShowWithBackendRecoveryAsync(pageOwner: _pageOwner) != ContentDialogResult.Primary)
                {
                    return;
                }

                var spoofResult2 = await ViewModel.SpoofSelectedAsync(allowReenter: true);
                if (spoofResult2 is { Success: false })
                {
                    ViewModel.ShowResult(spoofResult2);
                    return;
                }

                // 非帧格伪装：从帧格选项中移除显卡伪装
                ViewModel.ClearFrameSpoof();

                // 立即重载显卡（复用帧格的黑屏保护闸门；全程保持 IsBusy 直到重载倒计时结束）
                var reload = await ViewModel.Frame.ReloadGpuNowAsync(registryPath);
                ViewModel.ShowResult(reload.Success
                    ? OperationResult.Ok($"已伪装为「{name}」并立即生效。还原请点「恢复原始型号」。")
                    : OperationResult.Fail($"已写入伪装（重启电脑后生效），但立即重载失败：{reload.Message}"));
                return;
            }

            // ---------- 永久模式：直接伪装 ----------
            var confirm = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "确认伪装",
                Content = $"把「{adapterName}」伪装为「{name}」？\n\n"
                          + "重启电脑后生效，随时可在本页恢复。",
                PrimaryButtonText = "伪装",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary,
            };

            if (await confirm.ShowWithBackendRecoveryAsync(pageOwner: _pageOwner) != ContentDialogResult.Primary)
            {
                return;
            }

            var permanentResult = await ViewModel.SpoofSelectedAsync(allowReenter: true);
            if (permanentResult is { Success: true })
            {
                // 永久伪装：从帧格选项中移除显卡伪装
                ViewModel.ClearFrameSpoof();
            }

            ViewModel.ShowResult(permanentResult);
        }
        catch (Exception ex)
        {
            Log.Error("显卡伪装流程异常", ex);
            ViewModel.ShowResult(OperationResult.Fail("显卡伪装操作未完成：" + ex.Message));
        }
    }

    private async void RestoreButton_Click(object sender, RoutedEventArgs e)
    {
        using var busy = ViewModel.TryBeginBusyScope();
        if (busy is null) return;
        try
        {
            if (ViewModel.SelectedAdapter is null)
            {
                ViewModel.ShowResult(OperationResult.Fail("请先在列表中选择要恢复的显卡。"));
                return;
            }

            if (!ViewModel.SelectedAdapter.HasBackup)
            {
                await RestoreFromDriverAsync();
                return;
            }

            if (XamlRoot is null) return;
            var confirm = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "确认恢复",
                Content = $"把「{ViewModel.SelectedAdapter.DisplayName}」恢复为伪装前的原始型号？\n\n"
                          + "重启电脑后生效。",
                PrimaryButtonText = "恢复",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary,
            };

            if (await confirm.ShowWithBackendRecoveryAsync(pageOwner: _pageOwner) != ContentDialogResult.Primary)
            {
                return;
            }

            var registryPath = ViewModel.SelectedAdapter.RegistryPath;
            var wasPending = AppSettingsStore.Read();
            var restore = await ViewModel.RestoreSelectedAsync(allowReenter: true);
            if (restore.Success)
            {
                if (wasPending.TempSpoofRestorePending &&
                    string.Equals(wasPending.TempSpoofRestorePath, registryPath, StringComparison.OrdinalIgnoreCase))
                {
                    if (!ViewModel.Frame.FrameModeEnabled && !AppSettingsStore.Read().TempSpoofRestorePending)
                    {
                        await ViewModel.Frame.DisableLogonAutostartAsync();
                    }
                }
            }

            ViewModel.ShowResult(restore);
        }
        catch (Exception ex)
        {
            Log.Error("显卡恢复流程异常", ex);
            ViewModel.ShowResult(OperationResult.Fail("显卡恢复操作未完成：" + ex.Message));
        }
    }

    private async Task RestoreFromDriverAsync()
    {
        var adapter = ViewModel.SelectedAdapter;
        if (adapter is null) return;
        if (!adapter.IsMasked)
        {
            ViewModel.ShowResult(OperationResult.Fail("当前未检测到纯文本伪装，无原始备份；若此前已还原，请点击“核对并完成临时还原收尾”。"));
            return;
        }
        using var busy = ViewModel.EnterBusyScope();
        var attempted = false;
        try
        {
            var service = _pageSpoofRecovery;
            var preview = await service.PreviewDriverNameAsync(adapter.RegistryPath);
            if (XamlRoot is null) return;
            var confirm = new ContentDialog
            {
                XamlRoot = XamlRoot, Title = "备份缺失：按当前驱动恢复型号？",
                Content = new ScrollViewer { MaxHeight = 420, Content = new TextBlock { TextWrapping = TextWrapping.Wrap,
                    Text = $"当前描述：{preview.CurrentDescription}\n驱动提供的型号：{preview.DriverName}\n来源：{preview.InfName}\n硬件 ID：{preview.HardwareId}\n\n原始备份已缺失。这是按已核验的当前驱动重建名称，不能保证与旧驱动时期的字符串完全相同。\n写入前保存当前描述，完成后需重启生效；不会在此重载显卡或自动重启。" } },
                PrimaryButtonText = "按驱动恢复", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close,
            };
            if (await confirm.ShowWithBackendRecoveryAsync(pageOwner: _pageOwner) != ContentDialogResult.Primary) return;
            if (ViewModel.SelectedAdapter?.RegistryPath != adapter.RegistryPath)
                throw new IOException("所选显卡已变化，请重新核验。");
            attempted = true;
            var result = await service.RestoreDriverNameAsync(preview.RegistryPath, preview.Fingerprint);
            if (result.Success)
            {
                try
                {
                    if (!ViewModel.Frame.FrameModeEnabled && !AppSettingsStore.ReadRequired().TempSpoofRestorePending)
                    {
                        var cleanup = await ViewModel.Frame.DisableLogonAutostartAsync();
                        if (!cleanup.Success)
                        {
                            Log.Warn("显卡名称已恢复，登录任务清理未完成：" + cleanup.Message);
                            result = OperationResult.Ok(result.Message + " 登录任务清理未完成，请核对：" + cleanup.Message, requiresReboot: true);
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn("显卡名称已恢复，登录收尾待核对：" + ex.Message);
                    result = OperationResult.Ok(result.Message + " 登录收尾尚未确认：" + ex.Message, requiresReboot: true);
                }
            }
            ViewModel.ShowResult(result);
        }
        catch (Exception ex) { Log.Error("按当前驱动恢复型号未完成", ex); ViewModel.ShowResult(OperationResult.Fail(ex.Message)); }
        finally
        {
            if (attempted) await ViewModel.RefreshWithinScopeAsync();
        }
    }

    private void ResultInfoBar_CloseButtonClick(InfoBar sender, object args)
    {
        ViewModel.IsResultVisible = false;
    }
}
