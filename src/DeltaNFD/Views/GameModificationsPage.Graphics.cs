using DeltaNFD.Services;
using DeltaNFD.Services.Backends;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeltaNFD.Views;

public sealed partial class GameModificationsPage
{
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
        finally { SetBusy(false); }
    }
}
