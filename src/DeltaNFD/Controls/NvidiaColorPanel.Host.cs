using System.Globalization;
using System.Text;
using DeltaNFD.ColorStudio;
using DeltaNFD.NvidiaColor;
using DeltaNFD.Services;
using DeltaNFD.Services.Backends;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using Windows.ApplicationModel.DataTransfer;

namespace DeltaNFD.Controls;

// Keeps OS integration out of draft editing and lets the original WinUI control be exercised with
// file pickers, display enumeration, hardware writes, external apps and clipboard all substituted.
internal class NvPanelHost
{
    private readonly Lazy<NvDesktopColorBridge> _bridge = new(() => new(Path.Combine(AppDataPaths.Root, "NvidiaColor")));
    internal virtual NvColorScan Scan() => _bridge.Value.Scan();
    internal virtual NvColorInspection Inspect(string id) => _bridge.Value.Inspect(id);
    internal virtual bool BlocksApply => OfflineModeGuard.BlocksNormalAutomation;
    internal virtual NvColorResult Apply(NvColorInspection inspection, NvidiaColorPreset preset, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var op = BackendOperationGate.EnterStart();
        using var output = DisplayOutputGate.TryEnter() ?? throw new InvalidOperationException("另一显示模式或校准操作正在进行，请完成后再试。");
        if (BlocksApply) throw new InvalidOperationException("脱机或恢复状态下暂不应用新的显示设置。");
        return _bridge.Value.Apply(inspection, preset, token);
    }
    internal virtual NvColorResult Restore(NvColorInspection inspection, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); using var op = BackendOperationGate.EnterStart();
        using var output = DisplayOutputGate.TryEnter() ?? throw new InvalidOperationException("另一显示模式或校准操作正在进行，请完成后再试。");
        return _bridge.Value.Restore(inspection, token);
    }
    internal virtual NvColorResult OpenControlPanel() => _bridge.Value.OpenControlPanel();
    internal virtual void Copy(string text)
    {
        var data = new DataPackage(); data.SetText(text); Clipboard.SetContent(data);
    }
    private static Microsoft.UI.WindowId Owner => App.MainWindow?.AppWindow.Id ?? throw new InvalidOperationException("请在主窗口内操作。");
    internal virtual async Task<string?> PickJsonAsync(CancellationToken token)
    {
        var picker = new FileOpenPicker(Owner); picker.FileTypeFilter.Add(".json");
        return (await picker.PickSingleFileAsync().AsTask(token))?.Path;
    }
    internal virtual async Task<string?> PickFolderAsync(CancellationToken token) => (await new FolderPicker(Owner).PickSingleFolderAsync().AsTask(token))?.Path;
    internal virtual ContentDialog CreateDialog(FrameworkElement owner, string title, string detail, string verb) => new()
    {
        XamlRoot = owner.XamlRoot, RequestedTheme = owner.ActualTheme, Title = title,
        Content = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = new TextBlock { Text = detail, TextWrapping = TextWrapping.Wrap } },
        PrimaryButtonText = verb, CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close
    };
    internal virtual async Task<bool> ConfirmAsync(FrameworkElement owner, string title, string detail, string verb, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); if (owner.XamlRoot is null) return false;
        var dialog = CreateDialog(owner, title, detail, verb);
        using var reg = token.Register(() => owner.DispatcherQueue.TryEnqueue(() => dialog.Hide()));
        return await dialog.ShowAsync() == ContentDialogResult.Primary && !token.IsCancellationRequested;
    }
}

internal static class NvPanelFiles
{
    internal static async Task<byte[]> ReadAsync(string path, CancellationToken token)
    {
        if (!Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("请选择 NVIDIA 方案 JSON。");
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 16 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (f.Length is <= 0 or > NvidiaColorPreset.MaxBytes) throw new InvalidDataException("方案文件上限为 16 KiB。");
        var b = new byte[checked((int)f.Length)]; await f.ReadExactlyAsync(b, token).ConfigureAwait(false);
        if (f.Length != b.Length) throw new InvalidDataException("读取时方案文件已改变。");
        return b;
    }
    internal static async Task<string> ExportAsync(string folder, NvidiaColorPreset preset, CancellationToken token)
    {
        var bytes = preset.ToUtf8(); token.ThrowIfCancellationRequested();
        string dir = Path.GetFullPath(folder); var invalid = Path.GetInvalidFileNameChars();
        string stem = string.Concat(preset.Name.Trim().EnumerateRunes().Select(r => r.IsBmp && invalid.Contains((char)r.Value) || Rune.GetUnicodeCategory(r) == UnicodeCategory.Format ? "-" : r.ToString())).Trim(' ', '.');
        // Fixed prefix rules out Windows reserved device names. Name never supplies a directory.
        stem = "NVIDIA-" + (stem.Length == 0 ? "草稿" : stem);
        string temp = Path.Combine(dir, $".nvcolor-{Guid.NewGuid():N}.tmp"); bool owned = false;
        try
        {
            using (var f = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 16 * 1024, FileOptions.Asynchronous))
            { owned = true; await f.WriteAsync(bytes, token).ConfigureAwait(false); await f.FlushAsync(token).ConfigureAwait(false); }
            for (int i = 1; i <= 1000; i++)
            {
                token.ThrowIfCancellationRequested(); var suffix = i == 1 ? "" : $" ({i})"; var path = Path.Combine(dir, stem + suffix + ".nvcolor.json");
                try { File.Move(temp, path, overwrite: false); owned = false; return path; }
                catch (IOException) when (File.Exists(path) || Directory.Exists(path)) { }
            }
            throw new IOException("同名文件较多，请更改方案名称。");
        }
        finally { if (owned) File.Delete(temp); }
    }
}
