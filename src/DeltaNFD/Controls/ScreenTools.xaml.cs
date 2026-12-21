using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices.WindowsRuntime;
using DeltaNFD.DisplayTools;
using DeltaNFD.Native;
using DeltaNFD.Services;
using DeltaNFD.Services.Backends;
using DeltaNFD.Views;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.UI;

namespace DeltaNFD.Controls;

public sealed partial class ScreenTools : UserControl
{
    public static readonly DependencyProperty SectionProperty=DependencyProperty.Register(nameof(Section),typeof(string),typeof(ScreenTools),
        new PropertyMetadata("Crosshair",(s,_)=>((ScreenTools)s).SwitchSection()));
    public string Section { get=>(string)GetValue(SectionProperty); set=>SetValue(SectionProperty,value); }
    private bool IsResolution=>string.Equals(Section,"Resolution",StringComparison.OrdinalIgnoreCase);
    private bool _attached, _loading, _busy, _preferencesKnown;
    private int _generation, _reads;
    private FrameService? _frame;
    private CancellationTokenSource? _lifetime;
    private string _reviewToken="";
    private static readonly ReticleShape[] ShapeOptions = Enum.GetValues<ReticleShape>();
    private const int SampleEdge=65; // largest glyph including its one-pixel outline
    private WriteableBitmap? _scratchSample;
    private ReticleStyle? _sampleStyle;
    private (int Visit,long Owner,ReticleStyle Style)? _pendingMark;
    private bool _markQueued;
    private uint? _pickerRgb;
    public ScreenTools()
    {
        InitializeComponent();
        foreach (var shape in ShapeOptions) MarkShape.Items.Add(ReticleStyle.NameOf(shape));
        MarkShape.SelectedIndex = Array.IndexOf(ShapeOptions, ReticleShape.Dot);
        Loaded+=(_,_)=>
        {
            if (_attached) return;
            _attached=true;
            DesktopReticle.Changed+=OnReticleChanged;
            _frame=ServiceLocator.Frame as FrameService;
            if (_frame is not null) _frame.PropertyChanged+=OnFrameChanged;
            SwitchSection();
        };
        Unloaded+=(_,_)=>
        {
            if (IsLoaded || !_attached) return; // A stale Unloaded must not detach the new visit.
            _attached=false; ++_generation; _pendingMark=null;
            DesktopReticle.Changed-=OnReticleChanged;
            _lifetime?.Cancel(); _lifetime?.Dispose(); _lifetime=null;
            if (_frame is not null) _frame.PropertyChanged-=OnFrameChanged;
            _frame=null;
        };
    }
    private void OnReticleChanged() => DispatcherQueue.TryEnqueue(()=>
    { if (_attached && !IsResolution) { MarkState(); SetAvailability(); } });
    private void OnFrameChanged(object? s,PropertyChangedEventArgs e)
    {
        // Saving dimensions does not change the active display mode. Lifecycle / mode operations still refresh it.
        if (e.PropertyName is nameof(FrameService.DisplayResolutionOptionsEditable) or nameof(FrameService.FrameModeEnabled) or nameof(FrameService.ManualResolutionAvailable))
            _=DispatcherQueue.TryEnqueue(()=>{ if (_attached) { SetAvailability(); if (IsResolution && !_busy) _=ReadModeAsync(); else if (!IsResolution) MarkState(); } });
    }
    private void SwitchSection()
    {
        if (MarkPanel is null || ResolutionPanel is null) return;
        _generation++; _pendingMark=null; _busy=false; _reviewToken="";
        _lifetime?.Cancel(); _lifetime?.Dispose(); _lifetime=null;
        MarkPanel.Visibility=IsResolution ? Visibility.Collapsed : Visibility.Visible;
        ResolutionPanel.Visibility=IsResolution ? Visibility.Visible : Visibility.Collapsed;
        if (!_attached) return;
        _lifetime=new(); _loading=true;
        try
        {
            var saved=ReadSavedFollow();
            if (IsResolution && saved is not null) { ModeWidth.Text=saved.Width; ModeHeight.Text=saved.Height; }
            else if (!IsResolution && (DesktopReticle.DisplayedStyle ?? saved?.Style) is {} style) LoadMark(style);
        }
        finally { _loading=false; }
        SetAvailability();
        if (IsResolution) _=ReadModeAsync(); else { RenderSample(); MarkState(); }
    }
    private void SetAvailability()
    {
        bool idle=!_busy, editable=idle && _preferencesKnown && _frame?.DisplayResolutionOptionsEditable==true;
        FollowReadRetry.IsEnabled=idle;
        ModeFollow.IsEnabled=ModeSave.IsEnabled=editable;
        ModeWidth.IsEnabled=ModeHeight.IsEnabled=idle && _frame?.ManualResolutionAvailable==true;
        ModeApply.IsEnabled=ModeWidth.IsEnabled && !ScreenResolution.HasOutstanding;
        ModeRestore.IsEnabled=idle && ScreenResolution.HasOutstanding;
        ModeRefresh.IsEnabled=ModeAccept.IsEnabled=idle;
        ModeAccept.Visibility=string.IsNullOrEmpty(_reviewToken) ? Visibility.Collapsed : Visibility.Visible;
        MarkFollow.IsEnabled=MarkSave.IsEnabled=editable;
        MarkApply.IsEnabled=idle && !OfflineModeGuard.BlocksNormalAutomation;
        var mark=DesktopReticle.Status;
        MarkRestore.IsEnabled=idle && (mark.Manual || mark.Frame || mark.Active);
    }
    private void MarkState()
    {
        var s=DesktopReticle.Status;
        MarkStatus.Text=s.Error.Length>0 ? s.Error : !s.Active ? "桌面准星已关闭；编辑只更新上方预览。" : s.Manual && s.Frame ? "正在显示手动样式；此时也已启用帧格准星。"
            : s.Manual ? "桌面准星已显示，编辑会实时更新；切换页面或停用帧格不会将它关闭。" : "准星正随帧格显示；编辑不会切换为手动显示。";
    }
    private void LoadMark(ReticleStyle style)
    {
        // Reopening reflects the actual effect, not necessarily the last saved preset.
        MarkShape.SelectedIndex=Array.IndexOf(ShapeOptions,style.Shape);
        MarkSize.Value=style.Size; MarkStroke.Maximum=ReticleStyle.StrokeLimit(style.Shape,style.Size);
        MarkStroke.Value=style.PaintedStroke; MarkColor.Text="#"+style.Rgb.ToString("X6");
    }
    private ReticleStyle? StyleDraft()
    {
        var c=MarkColor.Text.AsSpan().Trim();
        if (!c.IsEmpty && c[0]=='#') c=c[1..];
        if (c.Length!=6) return null;
        foreach (char ch in c) if (!char.IsAsciiHexDigit(ch)) return null;
        int index=MarkShape.SelectedIndex;
        if (!uint.TryParse(c,NumberStyles.AllowHexSpecifier,CultureInfo.InvariantCulture,out var rgb) ||
            (uint)index >= (uint)ShapeOptions.Length || !double.IsFinite(MarkSize.Value) || !double.IsFinite(MarkStroke.Value)) return null;
        static int Odd(double x,int lo,int hi) => lo+2*(int)Math.Round((Math.Clamp(x,lo,hi)-lo)/2,MidpointRounding.AwayFromZero);
        var shape=ShapeOptions[index];
        int size=Odd(MarkSize.Value,3,63), stroke=Odd(MarkStroke.Value,1,ReticleStyle.StrokeLimit(shape,size));
        return new(shape,size,stroke,rgb);
    }
    private void RenderSample(bool edit=false)
    {
        if (!_attached || _loading || IsResolution || MarkSample is null || MarkSizeSummary is null) return;
        _pendingMark=null;
        int index=MarkShape.SelectedIndex;
        MarkStroke.Visibility=(uint)index < (uint)ShapeOptions.Length && ShapeOptions[index]!=ReticleShape.Dot ? Visibility.Visible : Visibility.Collapsed;
        if (StyleDraft() is not {} s)
        { MarkSizeSummary.Text="请输入六位十六进制颜色，例如 #58E7BE。保留上一次有效样式。"; return; }
        try
        {
            _loading=true;
            MarkSize.Value=s.Size; MarkStroke.Maximum=ReticleStyle.StrokeLimit(s.Shape,s.Size); MarkStroke.Value=s.Stroke;
            MarkStroke.IsEnabled=MarkStroke.Maximum>MarkStroke.Minimum;
            if (_pickerRgb!=s.Rgb)
            {
                _pickerRgb=s.Rgb;
                MarkPicker.Color=Color.FromArgb(255,(byte)(s.Rgb>>16),(byte)(s.Rgb>>8),(byte)s.Rgb);
            }
        }
        finally { _loading=false; }
        var state=DesktopReticle.Status;
        if (!edit || !state.Active) { PaintDraft(s,null); return; }
        // Sliders and picker may send many changes in one UI turn. Keep only the last valid edit
        // for this visit and owner. Reading the controls after a late callback could target a new lease.
        _pendingMark=(_generation,state.Version,s);
        if (_markQueued) return;
        _markQueued=DispatcherQueue.TryEnqueue(()=>
        {
            _markQueued=false; var request=_pendingMark; _pendingMark=null;
            if (request is {} r && _attached && !IsResolution && r.Visit==_generation) PaintDraft(r.Style,r.Owner);
        });
        if (!_markQueued) { _pendingMark=null; MarkSizeSummary.Text="编辑未送达，保留上一次样式。"; }
    }
    private bool PaintDraft(ReticleStyle s,long? owner)
    {
        try
        {
            WriteableBitmap? staged=null;
            if (s!=_sampleStyle || MarkSample.Source is null)
            {
                // A full, centered, fixed-size transparent surface avoids natural-size clipping on scale
                // changes. Never clear the visible bitmap while editing or write into it on partial failure.
                var words=ReticleWindow.Raster(s); int n=s.Size+2, pad=(SampleEdge-n)/2;
                var bytes=new byte[SampleEdge*SampleEdge*4];
                for (int y=0;y<n;y++) Buffer.BlockCopy(words,y*n*4,bytes,((y+pad)*SampleEdge+pad)*4,n*4);
                staged=_scratchSample ??= new WriteableBitmap(SampleEdge,SampleEdge);
                using (var stream=staged.PixelBuffer.AsStream()) { stream.Position=0; stream.Write(bytes); }
                staged.Invalidate();
            }
            bool previewOnly=false;
            if (owner is {} expected)
            {
                var live=DesktopReticle.Status;
                if (live.Active && live.Version==expected)
                {
                    using var op=BackendOperationGate.EnterStart();
                    if (OfflineModeGuard.BlocksNormalAutomation) throw new InvalidOperationException("请先完成当前恢复操作。");
                    var r=DesktopReticle.EditVisible(expected,s);
                    if (!r.Success && DesktopReticle.Status is {Active:true} now && now.Version==expected)
                    { MarkSizeSummary.Text=r.Message; MarkState(); return false; }
                    previewOnly=!r.Success;
                }
                else previewOnly=true;
            }
            if (staged is not null)
            {
                var old=MarkSample.Source as WriteableBitmap; MarkSample.Source=staged; _scratchSample=old; _sampleStyle=s;
            }
            MarkSizeSummary.Text=s.Describe()+" · 1 像素对比描边。";
            if (s.Shape!=ReticleShape.Dot && ReticleStyle.StrokeLimit(s.Shape,s.Size)==1)
                MarkSizeSummary.Text+=" 当前尺寸仅支持 1 像素线宽。";
            if (previewOnly) MarkSizeSummary.Text+=" 准星归属已变化，本次仅更新预览。";
            if (owner.HasValue) MarkState();
            return true;
        }
        catch (Exception ex) { MarkSizeSummary.Text="样式未更新，保留上一次画面："+ex.Message; return false; }
    }
    private void MarkShape_Changed(object sender,SelectionChangedEventArgs e)=>RenderSample(true);
    private void MarkColor_Changing(TextBox sender,TextBoxTextChangingEventArgs e)=>RenderSample(true);
    private void MarkSlider_Changed(object sender,RangeBaseValueChangedEventArgs e)=>RenderSample(true);
    private void MarkPicker_Changed(ColorPicker sender,ColorChangedEventArgs e)
    {
        if (!_attached || _loading || IsResolution || e.NewColor!=sender.Color) return;
        uint rgb=((uint)e.NewColor.R<<16)|((uint)e.NewColor.G<<8)|e.NewColor.B;
        if (_pickerRgb==rgb && StyleDraft()?.Rgb==rgb) return;
        _pickerRgb=rgb; MarkColor.Text=$"#{rgb:X6}";
    }
    private void MarkApply_Click(object sender,RoutedEventArgs e)
    {
        if (!_attached || IsResolution) return;
        if (StyleDraft() is not {} style) { Feedback.Text="请先填写六位颜色值。"; return; }
        try
        {
            using var op=BackendOperationGate.EnterStart();
            if (OfflineModeGuard.BlocksNormalAutomation) { Feedback.Text="请先完成当前恢复操作。"; return; }
            var r=DesktopReticle.SetManual(style); Feedback.Text=r.Message.Length==0 ? "此样式已显示。" : r.Message;
            if (r.Success) { _pendingMark=null; PaintDraft(style,null); }
        }
        catch (Exception ex) { Feedback.Text=ex.Message; }
        MarkState(); SetAvailability();
    }
    private async void MarkRestore_Click(object sender,RoutedEventArgs e)
    {
        if (!_attached || IsResolution) return;
        var s=DesktopReticle.Status; int g=_generation;
        try
        {
            if (s.Frame && !await ConfirmEarlyRestoreAsync("立即隐藏本次帧格准星？", "当前准星将隐藏，帧格继续运行。已同步的样式和帧格页的开关保持不变。")) return;
            if (!_attached || g!=_generation) return;
            var r=DesktopReticle.HideNow(s.Version); Feedback.Text=r.Success ? "已隐藏当前准星。" : r.Message;
            MarkState(); SetAvailability();
        }
        catch (Exception ex) { if (_attached && g==_generation) Feedback.Text=ex.Message; }
    }
    private async Task<bool> ConfirmEarlyRestoreAsync(string title,string body) => XamlRoot is not null && await new ContentDialog
    { XamlRoot=XamlRoot,Title=title, Content=body, PrimaryButtonText="确认", CloseButtonText="取消", DefaultButton=ContentDialogButton.Close }.ShowWithBackendRecoveryAsync()==ContentDialogResult.Primary;
    // A native Click covers pointer, keyboard and UI Automation. Assigning IsChecked while hydrating,
    // rolling back, or rendering an unknown (indeterminate) value does not raise Click.
    private void ModeFollow_Click(object sender,RoutedEventArgs e)=>SavePreference(resolution:true,linkClick:true);
    private void MarkFollow_Click(object sender,RoutedEventArgs e)=>SavePreference(resolution:false,linkClick:true);
    private void ModeSave_Click(object sender,RoutedEventArgs e)=>SavePreference(resolution:true,linkClick:false);
    private void MarkSave_Click(object sender,RoutedEventArgs e)=>SavePreference(resolution:false,linkClick:false);

    // This projection never replaces a width, height, or style draft. Even if a write throws after
    // committing, show what is actually readable now, not the requested state or a guessed old one.
    private ScreenSettings? ReadSavedFollow(string problem="")
    {
        ScreenSettings? s=null;
        try { s=ScreenPreferences.Read(); }
        catch (Exception ex) { problem+=(problem.Length==0 ? "" : "\n")+"读取显示偏好失败："+ex.Message; }
        _preferencesKnown=s is not null;
        FollowReadRetry.Visibility=s is null ? Visibility.Visible : Visibility.Collapsed;
        if (IsResolution)
        {
            ModeFollow.IsChecked=s?.FollowResolution;
            ModeFollowState.Text=s is null ? "分辨率同步状态未确认。" : s.Width.Length==0 ? "未同步 · 尚未保存分辨率。"
                : $"{(s.FollowResolution ? "已同步到帧格" : "未同步")} · 已保存分辨率：{s.Width} × {s.Height}。";
        }
        else
        {
            MarkFollow.IsChecked=s?.FollowReticle;
            MarkFollowState.Text=s is null ? "准星同步状态未确认。"
                : $"{(s.FollowReticle ? "已同步到帧格" : "未同步")} · {(s.Mark is null ? "默认" : "已保存")}样式：{s.Style.Describe()}。";
        }
        Feedback.Text=problem;
        return s;
    }
    private void FollowReadRetry_Click(object sender,RoutedEventArgs e)
    {
        if (!_attached || _busy) return;
        ReadSavedFollow(); SetAvailability();
    }
    private void SavePreference(bool resolution,bool linkClick)
    {
        if (!_attached || _loading || IsResolution!=resolution) return;
        var requested=(resolution ? ModeFollow : MarkFollow).IsChecked;
        string problem=""; string? success=null;
        try
        {
            if (!_preferencesKnown || requested is not bool follow) throw new InvalidOperationException("请先重新读取同步设置。");
            if (_busy || _frame is null) throw new InvalidOperationException("显示工具尚未就绪，请稍后重试。");
            if (resolution)
            {
                bool onlyDisable=linkClick && !follow;
                _frame.ConfigureDisplayResolution(follow,onlyDisable ? null : ModeWidth.Text,onlyDisable ? null : ModeHeight.Text);
                success=follow ? "分辨率已同步到帧格，可在帧格页单独开关。" : linkClick ? "已取消分辨率同步，保留已保存的尺寸。" : "分辨率设置已保存，未同步到帧格。";
            }
            else
            {
                ReticleStyle? style=null;
                if (!linkClick || follow)
                {
                    if (StyleDraft() is not {} draft) throw new ArgumentException("请核对准星样式并填写六位十六进制颜色。");
                    style=draft;
                    if (_sampleStyle!=style)
                    {
                        if (_pendingMark is not {} r || r.Visit!=_generation || r.Style!=style)
                            throw new InvalidOperationException("样式预览未更新，请核对上方提示。");
                        // Only the original explicit style-save can flush an already queued live edit.
                        // A link click just stores the valid draft; the edit keeps its own owner and timing.
                        if (!linkClick) { _pendingMark=null; if (!PaintDraft(style,r.Owner)) throw new InvalidOperationException("样式预览未更新，请核对上方提示。"); }
                    }
                }
                var result=_frame.ConfigureReticle(follow,style);
                if (!result.Success) throw new InvalidOperationException(result.Message);
                success=result.Message;
            }
        }
        catch (Exception ex) { problem=(resolution ? "分辨率" : "准星")+"设置未确认保存："+ex.Message; }
        var actual=ReadSavedFollow(problem);
        if (success is not null && actual is not null)
            Feedback.Text=(resolution ? actual.FollowResolution : actual.FollowReticle)==requested ? success : "同步设置已变化，请以当前读到的状态为准。";
        SetAvailability();
    }
    private async Task ReadModeAsync()
    {
        int g=_generation, v=++_reads;
        try
        {
            var r=await ScreenResolution.StatusAsync();
            if (!_attached || g!=_generation || v!=_reads) return;
            var current=await Task.Run(()=>new FrameDisplayMode().Read()); // querying active modes is read-only
            if (!_attached || g!=_generation || v!=_reads) return;
            CurrentMode.Text=current is null ? "主显示模式暂不可读；请检查显示器连接或复制显示设置。" : $"当前主显示器：{current.Width} × {current.Height} 像素";
            ModeStatus.Text=r.Message; _reviewToken=r.ReviewToken; SetAvailability();
        }
        catch (Exception ex) { if (_attached && g==_generation && v==_reads) { ModeStatus.Text="读取显示状态失败："+ex.Message; _reviewToken=""; SetAvailability(); } }
    }
    private async void ModeRefresh_Click(object sender,RoutedEventArgs e) => await ReadModeAsync();
    private async void ModeApply_Click(object sender,RoutedEventArgs e)
    {
        if (!ScreenPreferences.Pixels(ModeWidth.Text,out int w) || !ScreenPreferences.Pixels(ModeHeight.Text,out int h))
        { Feedback.Text="请填写 1～65535 之间的整数宽度和高度。"; return; }
        if (_lifetime is null || XamlRoot is not {} root || _frame is not {} frame) return;
        var cancel=_lifetime.Token;
        await RunAsync(()=>frame.TryManualResolutionAsync(w,h,(x,y,d)=>FrameModeFlow.ConfirmResolutionAsync(root,x,y,d,cancel),
            ()=>_attached && IsResolution,cancel));
    }
    private async void ModeRestore_Click(object sender,RoutedEventArgs e)
    {
        var target=ScreenResolution.RestoreTarget; int g=_generation;
        try
        {
            if (target.Frame && !await ConfirmEarlyRestoreAsync("立即恢复本次帧格显示模式？", "主屏将恢复到试切前的模式，帧格继续运行。已同步的分辨率和帧格页的开关保持不变。")) return;
            if (_attached && g==_generation) await RunAsync(()=>ScreenResolution.RestoreManualAsync(target.Id,target.Frame));
        }
        catch (Exception ex) { if (_attached && _generation==g) Feedback.Text=ex.Message; }
    }
    private async void ModeAccept_Click(object sender,RoutedEventArgs e)
    {
        var token=_reviewToken; int g=_generation;
        if (token.Length==0 || XamlRoot is null || _busy) return;
        try
        {
            var choice=await new ContentDialog {XamlRoot=XamlRoot,Title="保留当前显示模式？",Content="仅归档这一次待核对记录，不切换显示模式；以后不会再自动尝试还原这份记录。",
                PrimaryButtonText="保留并归档",CloseButtonText="继续保留记录",DefaultButton=ContentDialogButton.Close}.ShowWithBackendRecoveryAsync();
            if (choice==ContentDialogResult.Primary && _attached && g==_generation) await RunAsync(()=>ScreenResolution.KeepExternalAsync(token));
        }
        catch (Exception ex) { if (_attached && g==_generation) Feedback.Text=ex.Message; }
    }
    private async Task RunAsync(Func<Task<FrameDisplayReply>> action)
    {
        if (!_attached || _busy) return;
        int g=_generation; _busy=true; SetAvailability();
        try { var r=await action(); if (_attached && g==_generation) Feedback.Text=r.Message; }
        catch (Exception ex) { if (_attached && g==_generation) Feedback.Text="显示操作未完成："+ex.Message; }
        finally { if (_attached && g==_generation) { _busy=false; SetAvailability(); await ReadModeAsync(); } }
    }
}
