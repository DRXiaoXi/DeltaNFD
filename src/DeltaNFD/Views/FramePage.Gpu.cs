using DeltaNFD.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeltaNFD.Views;

public sealed partial class FramePage
{
    private static readonly FrameGpuPriority[] GpuPriorityChoices = [FrameGpuPriority.High, FrameGpuPriority.AboveNormal,
        FrameGpuPriority.Normal, FrameGpuPriority.BelowNormal, FrameGpuPriority.Idle];
    public string GameGpuPriorityTitle => GameTargetService.Default.Current.DisplayName + " GPU 调度优先级";
    public bool GameGpuPriorityOptionsEditable => FrameSrv.FeaturesEditable && FrameSrv.GameGpuPriorityEnabled;
    public int GameGpuPriorityIndex => Array.IndexOf(GpuPriorityChoices, FrameSrv.GameGpuPriority);
    public string GameGpuPriorityStatusText => FrameSrv.GameGpuPriorityStatusText;
    private void GameGpuPriority_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || !GameGpuPriorityOptionsEditable || sender is not ComboBox { IsLoaded: true } box) return;
        if (box.SelectedIndex >= 0 && box.SelectedIndex < GpuPriorityChoices.Length) FrameSrv.GameGpuPriority = GpuPriorityChoices[box.SelectedIndex];
    }
}
