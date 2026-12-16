using DeltaNFD.ColorStudio;
using DeltaNFD.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeltaNFD.Views;

public sealed partial class ColorDisplayPage
{
    private readonly SemaphoreSlim _decodeGate = new(1, 1), _renderGate = new(1, 1);
    private string? _selectedImagePath; // in-memory selection only; reopening a cached page revalidates the file.
    private ColorProofImage? _image;
    private CancellationTokenSource? _decodeRequest, _renderRequest;
    private string _imageError = "", _renderError = "";
    private static string SamplePath => Path.Combine(AppContext.BaseDirectory, "Assets", "ColorStudio", "sample.jpg");

    private void Zoom_Click(object sender, RoutedEventArgs e)
    {
        Proof.SetZoom(ZoomButton.IsChecked == true);
        ZoomButton.Content = ZoomButton.IsChecked == true ? "返回全图" : "中心放大 2×";
    }
    private void ChooseImage_Click(object sender, RoutedEventArgs e) => _ = RunCommandAsync(async visit =>
    {
        if (_nativeProfile is not null) return;
        var path = await PickFileAsync(visit, [".png", ".jpg", ".jpeg"]);
        if (path is not null && Current(visit) && _nativeProfile is null) await LoadImageAsync(visit, path);
    });
    private void UseSample_Click(object sender, RoutedEventArgs e) => _ = RunCommandAsync(visit => LoadImageAsync(visit, null));

    private async Task LoadImageAsync(Visit visit, string? selectedPath)
    {
        if (!Current(visit) || _nativeProfile is not null) return;
        _decodeRequest?.Cancel();
        var request = _decodeRequest = CancellationTokenSource.CreateLinkedTokenSource(visit.Token);
        var token = request.Token;
        _imageError = "";
        UseSampleButton.Visibility = _selectedImagePath is null ? Visibility.Collapsed : Visibility.Visible;
        RefreshProofState();
        try
        {
            // At most one decoder owns file/codec buffers. Starting another file cancels the prior result;
            // a failed replacement leaves the previous valid pair and the last selected path intact.
            await _decodeGate.WaitAsync(token);
            ColorProofImage image;
            try { image = await Task.Run(() => ColorProofImage.LoadAsync(selectedPath ?? SamplePath, token), token); }
            finally { _decodeGate.Release(); }
            if (!Current(visit) || token.IsCancellationRequested || !ReferenceEquals(_decodeRequest, request)) return;
            _renderRequest?.Cancel();
            Proof.ShowSource(image);
            _image = image; _selectedImagePath = selectedPath;
            ZoomButton.IsChecked = false; ZoomButton.Content = "中心放大 2×"; Proof.SetZoom(false);
            string label = selectedPath is null ? "内置示例：用户提供的游戏截图 · 室内与集装箱" : "本地图片：" + Path.GetFileName(selectedPath);
            SourceCaption.Text = $"{label}\n{image.SourceWidth} × {image.SourceHeight}  ·  SDR / sRGB 预览";
            UseSampleButton.Visibility = selectedPath is null ? Visibility.Collapsed : Visibility.Visible;
            QueueRender(debounce: false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (Current(visit) && ReferenceEquals(_decodeRequest, request))
            {
                var reason = string.IsNullOrWhiteSpace(ex.Message) ? $"文件不是可读取的 JPEG / PNG，或图像元数据无效（0x{ex.HResult:X8}）。" : ex.Message;
                _imageError = (_image is null ? "图片读取失败：" : "换图失败，保留原对照：") + reason;
                if (_image is null) SourceCaption.Text = "可以更换为本地 JPEG 或 PNG 图片。";
            }
        }
        finally
        {
            if (ReferenceEquals(_decodeRequest, request)) { _decodeRequest = null; if (Current(visit)) { RefreshProofState(); UpdateControls(); } }
            request.Dispose();
        }
    }

    private void QueueRender(bool debounce)
    {
        if (_nativeProfile is not null || _document is not { } doc || _visit is not { } visit || _image is not { } image) return;
        _renderRequest?.Cancel();
        var request = _renderRequest = CancellationTokenSource.CreateLinkedTokenSource(visit.Token);
        _renderError = "";
        _ = RenderAsync(visit, request, image, doc, _grade, ProofMode, _desktopRamp, debounce);
    }
    private async Task RenderAsync(Visit visit, CancellationTokenSource request, ColorProofImage image, IccDocument profile, ColorGrade grade, int mode, ushort[] desktopRamp, bool debounce)
    {
        var token = request.Token;
        try
        {
            RefreshProofState();
            if (debounce) await Task.Delay(75, token);
            await _renderGate.WaitAsync(token);
            byte[] result;
            try
            {
                result = await Task.Run(() =>
                {
                    token.ThrowIfCancellationRequested();
                    var output = GC.AllocateUninitializedArray<byte>(image.Pixels.Length);
                    if (mode != 0) IccDocument.ApplyBgra32(image.Pixels, output, desktopRamp, premultiplied: true, cancellationToken: token);
                    else profile.ApplyProofBgra32(image.Pixels, output, grade, premultiplied: true, cancellationToken: token);
                    token.ThrowIfCancellationRequested();
                    return output;
                }, token);
            }
            finally { _renderGate.Release(); }
            if (Current(visit) && ReferenceEquals(_renderRequest, request) && ReferenceEquals(_image, image) && !token.IsCancellationRequested)
                Proof.ShowEffect(result, image.Width, image.Height);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (Current(visit) && ReferenceEquals(_renderRequest, request)) { Proof.ClearEffect(); _renderError = "右图预览失败：" + ex.Message; }
        }
        finally
        {
            if (ReferenceEquals(_renderRequest, request)) { _renderRequest = null; if (Current(visit)) RefreshProofState(); }
            request.Dispose();
        }
    }
    private void RefreshProofState()
    {
        if (_nativeProfile is not null) { ProofState.Text = ""; return; }
        var explanation = ProofMode switch
        {
            1 => "右图仅模拟 ICC 校准表与草稿调色；这是桌面可用的一维曲线，不是显示器实测。",
            2 => "右图只拟合 ICC 中性灰轴与校准曲线，不包含色域及彩色通道混合；不是显示器实测。",
            _ => "右图将 sRGB 转为目标 ICC 的 RGB 编码，再叠加校准曲线；是合成预览，不是显示器实测。"
        };
        string status = _decodeRequest is not null ? "正在读取图片…　" : _renderRequest is not null ? "右图更新中…　" : "";
        ProofState.Text = string.Join("\n", new[] { _imageError, _renderError, status + explanation }.Where(line => line.Length != 0));
    }
}
