#if LINKED_FRAME_LIFE
using DeltaNFD.Native;
using DeltaNFD.Services;
using DeltaNFD.Views;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using DeltaNFD.Controls;
namespace DeltaNFD.Views
{
    internal static class BackendReviewFlow{internal static Task RunAsync(XamlRoot root,IReadOnlyList<string> m)=>throw App.Unexpected("actual backend review");}
    internal static class QaNativeDialogs
    {
        // Replaces the unrelated global backend-dialog scheduler with a real ContentDialog.ShowAsync.
        // The test driver activates only a loaded, enabled native Button via its UIA Invoke provider.
        internal static async Task<ContentDialogResult> ShowWithBackendRecoveryAsync(this ContentDialog dlg,bool hasReviewAction=false)
        {
            var ready=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);dlg.Opened+=(_,_)=>ready.TrySetResult();var op=dlg.ShowAsync().AsTask();
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(6));string title=dlg.Title?.ToString()??"";bool confirm=title=="开启一键帧格模式？";bool primary=confirm&&Program.Mode!="cancel";
            if(Program.Mode=="cancel" && dlg.DefaultButton!=ContentDialogButton.Close)throw new InvalidOperationException("low-frame cancel is not default");
            if(confirm&&Program.Mode!="normal"&&(!Convert.ToString(dlg.Content)!.Contains("完整界面将退出")||dlg.PrimaryButtonText!="开启并切换到小窗"))throw new InvalidOperationException("missing explicit handoff consent");
            if(confirm){var before=FrameModeFlow.BusyText;await FrameModeFlow.RunToggleAsync(dlg.XamlRoot,ServiceLocator.Frame,true);if(before.Length==0||FrameModeFlow.BusyText!=before)throw new InvalidOperationException("reentered confirmation");Program.Record("reentrant-request-ignored");}
            if(confirm&&Program.Mode=="changed-options"){var prior=LowFramePreference.Read();LowFramePreference.SetEnabled(false,prior);LowFramePreference.SetEnabled(true,LowFramePreference.Read());}
            string target=primary?"PrimaryButton":"CloseButton";Button? b=null;
            for(int i=0;i<40;i++){b=Find(dlg).OfType<Button>().FirstOrDefault(x=>x.Name==target&&x.IsLoaded&&x.IsEnabled&&x.ActualWidth>0);if(b!=null)break;await Task.Delay(40);}
            if(b==null)throw new IOException("not a rendered native "+target+": "+title);
            ((IInvokeProvider)(FrameworkElementAutomationPeer.CreatePeerForElement(b)??new ButtonAutomationPeer(b)).GetPattern(PatternInterface.Invoke)).Invoke();
            var outcome=await op.WaitAsync(TimeSpan.FromSeconds(6));if(outcome!=(primary?ContentDialogResult.Primary:ContentDialogResult.None))throw new InvalidOperationException("unexpected selected response: "+outcome);
            Program.Record("native-dialog",new{title,content=dlg.Content as string,defaultButton=dlg.DefaultButton.ToString(),clicked=b.Name,result=outcome.ToString()});return outcome;
        }
        static IEnumerable<DependencyObject> Find(DependencyObject e){yield return e;for(int i=0;i<VisualTreeHelper.GetChildrenCount(e);i++)foreach(var c in Find(VisualTreeHelper.GetChild(e,i)))yield return c;}
    }
}
namespace DeltaNFD
{
    public sealed partial class MainWindow
    {
        internal void RefreshFrameRecoveryNotice()=>Program.Record("visible-recovery-notice");
        internal async Task QaDecideAsync()
        {
            var page=(FramePage)ContentFrame.Content;
            using var competingPresence = Program.Mode=="mini-unavailable" ? new EventWaitHandle(false,EventResetMode.AutoReset,Program.EvName("presence")) : null;
            if(Program.Mode!="normal"){
                if(ByName<ToggleSwitch>(page,"LowFrameToggle") is { } pref){
                    for(int i=0;i<65&&!pref.IsEnabled;i++)await Tick(40);
                    if(Program.Mode=="repeat"&&Program.Returned)Need(pref.IsEnabled&&pref.IsOn,"returned primary still displays selected preference");
                    else{
                        Need(pref.IsEnabled&&!pref.IsOn,"fresh preference checkbox is off and editable");
                        var peer=FrameworkElementAutomationPeer.CreatePeerForElement(pref)??new ToggleSwitchAutomationPeer(pref);((IToggleProvider)peer.GetPattern(PatternInterface.Toggle)).Toggle();
                        for(int i=0;i<65&&(!pref.IsEnabled||!pref.IsOn||!LowFramePreference.Enabled);i++)await Tick(40);
                    }
                    Need(pref.IsEnabled&&pref.IsOn&&LowFramePreference.Enabled,"actual preference switch persists without activating frame");
                }else throw new InvalidOperationException("real low-frame option absent");
                Need(!FrameModeFlow.LowFrameSubmitted&&!ServiceLocator.Frame.FrameModeEnabled&&!File.Exists(Program.Marker),"opt-in alone did not start or release full frame");
            }
            if(Program.Mode=="preference-only"){Program.Announce("retained",new{active=false,issue=FrameModeFlow.LastIssue});await Task.Run(()=>Program.Wait("retained-go"));return;}
            var home=Walk(page).OfType<HomeFrameSwitch>().First();var toggle=ByName<ToggleSwitch>(home,"ModeSwitch")??throw new InvalidOperationException("missing real master switch");
            for(int i=0;i<50&&!toggle.IsEnabled;i++)await Tick(50);Need(toggle.IsEnabled&&!toggle.IsOn,"actual off master admits a single click");
            var t=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);home.RequestFinished+=(_,_)=>t.TrySetResult();var act=FrameworkElementAutomationPeer.CreatePeerForElement(toggle)??new ToggleSwitchAutomationPeer(toggle);((IToggleProvider)act.GetPattern(PatternInterface.Toggle)).Toggle();await t.Task.WaitAsync(TimeSpan.FromSeconds(30));
            if(Program.Submitted){Need(FrameModeFlow.LowFrameSubmitted&&Program.NormalStarts==0,"old main window submits exactly one handoff, never standard activate");return;}
            var issue=ByName<TextBlock>(home,"LastIssue"); bool shown=issue!=null&&issue.IsLoaded&&issue.Visibility==Visibility.Visible&&issue.Text.Length>0;
            if(Program.Mode is "deny" or "mini-unavailable" or "changed-options" or "drain-fail" or "idle-owned" or "exit-throw")Need(shown,"refusal remains rendered beside switch with reason");
            Program.Announce("retained",new{active=ServiceLocator.Frame.FrameModeEnabled,issue=FrameModeFlow.LastIssue,issueVisible=shown,issueText=issue?.Text,normalStarts=Program.NormalStarts,fullStillVisible=IsWindowVisible(hwnd)});await Task.Run(()=>Program.Wait("retained-go"));
            if(Program.Mode=="normal")await ServiceLocator.Frame.DeactivateFrameModeAsync();
        }
    }
}
#endif
