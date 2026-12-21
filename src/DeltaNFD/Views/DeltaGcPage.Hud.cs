using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Graphics;

namespace DeltaNFD.Views;

public sealed partial class DeltaGcPage
{
    private Window? _hud;
    private TextBlock? _hudStats;
    private static bool _hudVisible;
    internal static bool RequiresResident => Monitoring || _hudVisible;

    private void Hud_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (PlayActive || _closed) return;
            if (_hud != null) { _hud.Close(); return; }
            var hud = new Window { Title = "卡顿检测" };
            _hudStats = new TextBlock { FontSize = 15, TextWrapping = TextWrapping.Wrap, LineHeight = 25 };
            var panel = new StackPanel { Padding = new Thickness(14, 8, 14, 8), Spacing = 4 };
            panel.Children.Add(_hudStats);
            hud.Content = panel;
            if (hud.AppWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.IsAlwaysOnTop = true;
                presenter.IsMaximizable = false;
            }
            double scale = XamlRoot.RasterizationScale;
            hud.AppWindow.Resize(new SizeInt32((int)(390 * scale), (int)(180 * scale)));
            hud.Closed += (_, _) =>
            {
                _hud = null;
                _hudStats = null;
                _hudVisible = false;
                HudButton.Content = "置顶浮窗";
            };
            _hud = hud;
            _hudVisible = true;
            HudButton.Content = "关闭浮窗";
            UpdateHud();
            hud.Activate();
            if (!_live && Current == null && _operation == null) Load_Click(LiveButton, e);
        }
        catch (Exception ex) { Error(ex); }
    }

    private void UpdateHud()
    {
        if (_hudStats == null) return;
        var s = Current;
        if (s == null) { _hudStats.Text = "等待游戏日志…"; return; }
        _hudStats.Text = (_live ? "实时监测    " : "对局回看    ") + s.Hud;
    }
}
