using DeltaNFD.Services;
using DeltaNFD.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace DeltaNFD.Views;

public sealed partial class LabPage : Page
{
    public string TargetLabel => "当前主进程：" + DeltaNFD.Services.GameTargetService.Default.Current.DisplayName;
    public LabViewModel ViewModel { get; } = new();

    public LabPage()
    {
        NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Enabled;
        InitializeComponent();
        _gameRuleReadbackTimer.Tick += (_, _) => RefreshGameRuleAffinityReadback();
        Loaded += (_, _) =>
        {
            _detachedFromWindow = false;
            Bindings.Update();
            ViewModel.AttachGameState();
            _gameRuleReadbackTimer.Start();
            _ = InitializeGameRulesAsync();
        };
        Unloaded += (_, _) =>
        {
            _detachedFromWindow = true;
            _gameRuleReadbackTimer.Stop();
            ViewModel.DetachGameState();
        };
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        await ViewModel.LoadAsync();
    }

    private async void PreferIntelPcores_Click(object sender, RoutedEventArgs e) => await ViewModel.SetIntelPcorePreferenceAsync();
    private async void RestoreIntelPcores_Click(object sender, RoutedEventArgs e) => await ViewModel.SetIntelPcorePreferenceAsync(restore: true);


    private async void ImportSchemeButton_Click(object sender, RoutedEventArgs e)
    {
        await ViewModel.ImportSchemeAsync();
    }

    private async void SwitchSchemeButton_Click(object sender, RoutedEventArgs e)
    {
        await ViewModel.SwitchToSchemeAsync();
    }

    private async void HeteroPolicyCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is not ComboBox combo || combo.DataContext is not HeteroPolicyVm item || !item.Ready)
        {
            return;
        }

        // TwoWay 绑定先更新 SelectedIndex，此处直接应用所选值
        await ViewModel.ApplyHeteroPolicyAsync(item);
    }

    private void DualCcdChoice_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded && sender is ComboBox { IsLoaded: true, IsEnabled: true } choice)
            ViewModel.SelectDualCcdChoice(choice.SelectedIndex);
    }

    private void CcdToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || sender is not ToggleSwitch { IsLoaded: true } toggle) return;
        var dual = toggle.Tag is "dual";
        if (toggle.IsEnabled) ViewModel.SetCcdEnabled(dual, toggle.IsOn);

        var saved = dual ? ViewModel.DualCcdEnabled : ViewModel.SingleCcdEnabled;
        if (toggle.IsOn != saved) toggle.IsOn = saved;
    }

}
