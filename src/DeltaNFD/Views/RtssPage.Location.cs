using System.IO;
using DeltaNFD.Services;
using DeltaNFD.Services.Backends;
using Microsoft.UI.Xaml;
using Microsoft.Windows.Storage.Pickers;

namespace DeltaNFD.Views;

public sealed partial class RtssPage
{
    private const string CloseManagementHint = "请先在「后台托管」关闭托管，再更换 RTSS 位置。";
    private const string LocationChangedHint = "RTSS 位置已在别处更改。请刷新状态，核对当前目录后再操作。";
    private const string LocationProtocolHint = "后端未确认支持手动定位。请刷新重试；若仍如此，请更新完整程序。";
    private readonly Func<bool, CancellationToken, Task<string?>> _pickLocation;
    private CancellationTokenSource? _locationCts;
    // null means the saved preference itself has not been read; it does NOT mean automatic.
    private string? _displayedOverride;
    private string _resolvedDirectory = "";

    private static async Task<string?> PickRtssPathAsync(bool executable, CancellationToken token)
    {
        var owner = App.MainWindow?.AppWindow.Id ?? throw new InvalidOperationException("请从主窗口选择 RTSS 位置。");
        if (!executable) return (await new FolderPicker(owner).PickSingleFolderAsync().AsTask(token))?.Path;
        var picker = new FileOpenPicker(owner);
        picker.FileTypeFilter.Add(".exe");
        return (await picker.PickSingleFileAsync().AsTask(token))?.Path;
    }

    private static string NormalizeDirectory(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw new IOException("请选择完整的本机 RTSS 安装目录。");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    private static bool SameDirectory(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
        try { return string.Equals(NormalizeDirectory(a), NormalizeDirectory(b), StringComparison.OrdinalIgnoreCase); }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { return false; }
    }

    private static string DirectoryFromPicker(string path, bool executable)
    {
        if (!executable) return NormalizeDirectory(path);
        if (!Path.IsPathFullyQualified(path) || !string.Equals(Path.GetFileName(path), "RTSS.exe", StringComparison.OrdinalIgnoreCase))
            throw new IOException("请选择 RTSS 安装目录中的 RTSS.exe，不是安装包或其他程序。");
        return NormalizeDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
    }

    private static string SavedOverride() => RtssLocationPreference.ReadSettings().RtssDirectoryOverride ?? "";
    private static void RequireSameOverride(string? expected, string? actual)
    {
        if (expected is null || !string.Equals(expected, actual ?? "", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(LocationChangedHint);
    }

    private static bool ProfileMatchesLocation(RtssFrameLimiterStatus status, string? expected) => expected is not null &&
        (status.LocationProtocolVersion == 1 ? SameDirectory(expected.Length > 0 ? expected : status.ResolvedDirectory, status.ResolvedDirectory)
            : status.LocationProtocolVersion == 0 && expected.Length == 0); // Legacy automatic only; never a manual directory.

    private void PresentLocation(string? expected, RtssFrameLimiterStatus? status)
    {
        _displayedOverride = expected;
        _resolvedDirectory = status?.LocationProtocolVersion == 1 && ProfileMatchesLocation(status, expected) ? status.ResolvedDirectory : "";
        bool manual = expected is { Length: > 0 };
        LocationSourceText.Text = expected is null ? "位置来源：尚未确认" : manual ? "位置来源：手动选择" : "位置来源：自动检测";
        LocationDirectoryText.Text = manual ? "已选目录：" + expected : _resolvedDirectory.Length > 0 ? "检测目录：" + _resolvedDirectory : "检测目录：尚未定位";
        LocationHintText.Text = Management.Enabled ? CloseManagementHint
            : status is { LocationProtocolVersion: not 1 } ? LocationProtocolHint
            : manual && status is not null && _resolvedDirectory.Length == 0 ? "未核实已选位置。请检查安装目录、重新选择，或恢复自动检测。"
            : _resolvedDirectory.Length > 0 ? "如需使用另一套 RTSS，可重新选择位置。"
            : "请选择包含 RTSS.exe 的安装目录，或直接选择主程序。";
    }

    private void InvalidateReadback(string reason)
    {
        _fingerprint = "";
        string? saved = null;
        try { saved = SavedOverride(); } catch { /* unreadable is not automatic */ }
        PresentLocation(saved, null);
        ProfileStatusText.Text = reason;
        ShowInstallerStatus(new() { Message = "请刷新状态，重新核对 RTSS 安装。" });
    }

    private async void PickDirectory_Click(object sender, RoutedEventArgs e) => await ChangeLocationAsync(false);
    private async void PickExecutable_Click(object sender, RoutedEventArgs e) => await ChangeLocationAsync(true);
    private async void UseAutomatic_Click(object sender, RoutedEventArgs e) => await ChangeLocationAsync(null);

    // null explicitly clears the saved preference. This local recovery path works even if the
    // selected installation no longer exists or only a legacy backend is currently reachable.
    private async Task ChangeLocationAsync(bool? executable)
    {
        if (!CanInteract) return;
        var generation = _pageGeneration;
        var expected = _displayedOverride;
        using var request = new CancellationTokenSource();
        _locationCts = request;
        _busy = true;
        UpdateControls();
        try
        {
            var settings = RtssLocationPreference.ReadSettings();
            RequireSameOverride(expected, settings.RtssDirectoryOverride);
            if (settings.EffectiveRtssManagement.Enabled) { LocationHintText.Text = CloseManagementHint; return; }
            string? directory = null;
            if (executable is bool file)
            {
                var path = await _pickLocation(file, request.Token);
                if (!IsCurrent(generation) || path is null) return;
                if (OfflineModeGuard.BlocksNormalAutomation) throw new InvalidOperationException("恢复期间已暂停位置选择。");
                directory = DirectoryFromPicker(path, file);
                LocationHintText.Text = "正在核验所选位置，不会启动 RTSS…";
                var probe = await BackendProcmanService.Instance.ProbeRtssLocationAsync(path, file, request.Token);
                if (!IsCurrent(generation)) return;
                if (probe is not { ProtocolVersion: 1 }) throw new IOException(LocationProtocolHint);
                if (!probe.Verified) throw new IOException(string.IsNullOrWhiteSpace(probe.Message) ? "所选位置未通过核验，请确认安装目录。" : probe.Message);
                if (!SameDirectory(directory, probe.Directory)) throw new IOException("核验返回的目录与所选位置不一致，请重新选择。");
            }
            else if (string.IsNullOrEmpty(expected)) return;

            if (!IsCurrent(generation) || request.IsCancellationRequested) return;
            if (OfflineModeGuard.BlocksNormalAutomation) throw new InvalidOperationException("恢复期间已暂停位置选择。");
            // This is a settings-only transaction. It compares expected + management under the
            // store lock; neither a status fingerprint nor the mere return of a path can commit it.
            RtssLocationPreference.Change(expected!, directory);
            _fingerprint = "";
            _installerStatus = new();
            await ReadProfileAsync(generation);
        }
        catch (OperationCanceledException)
        {
            if (IsCurrent(generation)) LocationHintText.Text = "位置选择已取消，保留原选择。";
        }
        catch (Exception ex)
        {
            if (!IsCurrent(generation)) return;
            InvalidateReadback("位置操作未确认，请刷新配置状态。");
            LocationHintText.Text = "位置操作未完成：" + ex.Message;
        }
        finally
        {
            if (ReferenceEquals(_locationCts, request)) _locationCts = null;
            Complete(generation);
        }
    }
}
