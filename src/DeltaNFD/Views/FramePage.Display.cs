using Microsoft.UI.Xaml;

namespace DeltaNFD.Views;

public sealed partial class FramePage
{
    private void OpenColorDisplay_Click(object sender, RoutedEventArgs e) => App.MainWindow?.NavigateToDisplayFollowSetting("resolution");
}
