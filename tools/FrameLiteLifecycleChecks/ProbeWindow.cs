using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Runtime.InteropServices;
using DeltaNFD.Views;
namespace DeltaNFD;
public sealed partial class MainWindow
{
    internal async Task FrameLifeProbeAsync()
    {
        // Mount the actual previous product shell and Frame page. No raster capture (it perturbs process memory).
        await Size(1100,770); await Theme(false);
#if LINKED_FRAME_LIFE
        QaProductionInitialRoute();await Tick(180);
        if(Program.Returned){var state=DeltaNFD.Native.LowFrameHost.ReturnToShell;Need(ContentFrame.Content is FramePage&&PageOperationResult.IsOpen&&PageOperationResult.ActualWidth>0&&PageOperationResult.Visibility==Visibility.Visible&&PageOperationResult.Message==state.Message,"actual product return route selected FramePage and rendered the same InfoBar message");Program.Record("visible-return-notice",new{PageOperationResult.Title,PageOperationResult.Message,visible=PageOperationResult.Visibility==Visibility.Visible,width=PageOperationResult.ActualWidth,state.NeedsReview});}
        else await Invoke(TagItem("frame"));
#else
        await Invoke(TagItem("frame"));
#endif
        await Tick(250);
        Need(RootGrid.IsLoaded && NavView.IsLoaded && ContentFrame.Content is FramePage && Panel.IsLoaded && IsWindowVisible(hwnd),"reference shell and actual FramePage rendered on never-switched desktop");
        Need(Fake.Ops.Count==0 && Fake.ForbiddenWarm==0,"no real backend or system action");
        string stage="full";
#if LINKED_FRAME_LIFE
        if(Program.Returned)stage=Program.Mode=="repeat"&&File.Exists(Path.Combine(Program.Dir,"second-round"))?"restored2":"restored"; else if(Program.Mode=="crash"&&File.Exists(Program.Marker))stage="reopened";
#endif
        Program.Announce(stage+"-ready",new{page=ContentFrame.CurrentSourcePageType?.Name,hwnd=hwnd.ToInt64(),client=new[]{RootGrid.ActualWidth,RootGrid.ActualHeight},framePanelLoaded=Panel.IsLoaded,nativeVisible=IsWindowVisible(hwnd)});
        await Task.Run(()=>Program.Wait(stage+"-go"));
#if LINKED_FRAME_LIFE
        if(stage=="reopened"){await FrameModeFlow.RunToggleAsync(RootGrid.XamlRoot,ServiceLocator.Frame,true);Need(FrameModeFlow.LastIssue.Contains("核对"),"owned pending marker shown as review, not resumed");}else if(Program.Mode=="repeat"&&stage=="restored"){Need(!FrameModeFlow.LowFrameSubmitted&&!ServiceLocator.Frame.FrameModeEnabled&&DeltaNFD.Services.LowFramePreference.Enabled,"restored same process retained opt-in but did not automatically reactivate");File.WriteAllText(Path.Combine(Program.Dir,"second-round"),"explicit second user action");await Program.FullDecisionAsync();}else if(!Program.Returned && Program.Mode!="baseline")await Program.FullDecisionAsync();
#endif
    }
}
