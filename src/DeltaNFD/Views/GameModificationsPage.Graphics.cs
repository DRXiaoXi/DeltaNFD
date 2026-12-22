using DeltaNFD.Services;
using DeltaNFD.Services.Backends;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeltaNFD.Views;

public sealed partial class GameModificationsPage
{
    private async Task RefreshReflexAsync()
    {
        ReflexStatus.Text = "正在读取 Reflex 设置…";
        try
        {
            ReflexStatus.Text = await Task.Run(() => GameGraphics.ReadReflexStatus(
                GameInstallationScope.CurrentSelection?.Roots ?? GameInstallationScope.ReadInventory()));
        }
        catch (Exception ex) { ReflexStatus.Text = "无法读取 Reflex 设置 · " + ex.Message; }
    }

    private async void Graphics_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || sender is not Button { Tag: string tag } button || !int.TryParse(tag, out var mode)) return;
        SetBusy(true);
        try
        {
            var result = await GraphicsDialog.RunAsync(this, button, mode);
            if (result != null) ShowResult(OperationResult.Ok(result));
        }
        catch (Exception ex) { ShowResult(OperationResult.Fail(ex.Message)); }
        finally
        {
            if (_loaded) await RefreshReflexAsync();
            SetBusy(false);
        }
    }
}
