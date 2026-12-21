using DeltaNFD.Services;
using DeltaNFD.Services.Backends;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeltaNFD.Views;

internal static class GraphicsDialog
{
    internal static async Task<string?> RunAsync(Page page, Button button, int mode)
    {
        if (ServiceLocator.GameTarget.IsCustom) throw new IOException(GameTargetService.DeltaOnlyMessage);
        var title = button.Content?.ToString() ?? "游戏改动";
        var selection = await GameInstallationPicker.PickAsync(page.XamlRoot, title, singleOnly: true);
        if (selection == null || !page.IsLoaded) return null;
        if (selection.Roots.Length != 1) throw new IOException("请先登记一个三角洲游戏目录。");
        var (file, expected, detail) = await Task.Run(() =>
        {
            using var scope = GameInstallationScope.Enter(selection);
            var path = GameGraphics.Target(selection.Roots[0], false);
            var hash = GameGraphics.Hash(path);
            GameGraphics.Reflex(File.ReadAllBytes(path), mode, out var info);
            return (path, hash, info);
        });
        if (!page.IsLoaded) return null;
        var dialog = new ContentDialog
        {
            XamlRoot = page.XamlRoot, Title = title,
            Content = new TextBlock { Text = file + "\n\n" + detail + "\n\n请确认已退出游戏。", TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = "确认", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close
        };
        if (await dialog.ShowWithBackendRecoveryAsync() != ContentDialogResult.Primary || !page.IsLoaded) return null;
        var result = await Task.Run(() =>
        {
            using var scope = GameInstallationScope.Enter(selection);
            if (GameGraphics.Target(selection.Roots[0], false) != file) throw new IOException("游戏目录已变化。");
            return GameGraphics.Apply(file, expected, mode, null);
        });
        return result;
    }
}
