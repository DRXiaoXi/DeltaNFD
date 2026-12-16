using DeltaNFD.ColorStudio;
using Microsoft.UI.Xaml.Controls;

namespace DeltaNFD.Views;

public sealed partial class ColorDisplayPage
{
    // Full profile proof is view-only. The other two views select the very same immutable-by-convention
    // 768-word buffer used by manual apply / follow. Selection or rebuilding it never touches a display.
    private ushort[] _desktopRamp = [];
    private string _rampIssue = "";
    private bool _effectful, _selectingMode;
    private int ProofMode => Math.Clamp(ProofModeSelector.SelectedIndex, 0, 2);
    private bool NeutralAxis => SystemRampSelector.SelectedIndex == 1;
    private string SourceLabel => NeutralAxis ? "ICC 灰阶拟合" : "ICC 校准表与草稿调色";
    private bool HasCurve => _nativeProfile is null && _effectful;

    private void ComputeDesktopRamp()
    {
        if (_document is not { } doc) { _desktopRamp = []; _effectful = false; _rampIssue = ""; return; }
        try
        {
            _desktopRamp = NeutralAxis ? doc.BuildNeutralToneRamp(_grade) : doc.BuildRamp(_grade);
            _effectful = !IccDocument.IsEffectivelyIdentityRamp(_desktopRamp);
            _rampIssue = "";
        }
        catch (Exception ex)
        {
            _desktopRamp = []; _effectful = false;
            _rampIssue = "当前草稿没有可使用的桌面曲线：" + ex.Message;
        }
    }
    private string DesktopHint() => _document is null ? "" : _rampIssue.Length > 0 ? _rampIssue : NeutralAxis
        ? (HasCurve ? "灰阶拟合只匹配中性灰轴，不包含完整色域或彩色通道混合。立即应用与帧格快照使用同一份曲线。" : "灰阶拟合近似恒等，无需应用；保留显示器原曲线。")
        : HasCurve ? "只发送 ICC 校准表叠加草稿调色后的曲线。如果帧格正在持有校准，请先还原。"
        : _document.HasCalibration || !_grade.IsNeutral ? "草稿曲线近似恒等，无需应用；保留显示器原曲线。"
        : "草稿没有 vcgt 校准表。可选择「从 ICC 提取灰阶色调」，或先调整草稿。";

    private void ProofMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _selectingMode || _nativeProfile is not null) return;
        _selectingMode = true;
        try { if (ProofMode > 0) SystemRampSelector.SelectedIndex = ProofMode - 1; }
        finally { _selectingMode = false; }
        OnModeChanged();
    }
    private void SystemRamp_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _selectingMode || _nativeProfile is not null) return;
        _selectingMode = true;
        try { ProofModeSelector.SelectedIndex = NeutralAxis ? 2 : 1; }
        finally { _selectingMode = false; }
        OnModeChanged();
    }
    private void OnModeChanged()
    {
        ComputeDesktopRamp(); UpdateControls();
        Proof.SetMode(ProofMode); Proof.ClearEffect(); QueueRender(debounce: false); RefreshProofState();
    }
}
