using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;

namespace DeltaNFD.Controls;

public sealed partial class ColorProofPair : UserControl
{
    private WriteableBitmap? _left, _right;
    private double _ratio = 16.0 / 9;

    public ColorProofPair() => InitializeComponent();

    internal void ShowSource(ColorProofImage image)
    {
        // A new source never appears beside a proof of its predecessor.
        Clear();
        _ratio = (double)image.Width / image.Height;
        ResizePair();
        _left = new WriteableBitmap(image.Width, image.Height);
        Upload(_left, image.Pixels);
        OriginalImage.Source = _left;
    }

    internal void ShowEffect(byte[] premultipliedBgra, int width, int height)
    {
        if (_left?.PixelWidth != width || _left.PixelHeight != height) return;
        if (_right?.PixelWidth != width || _right.PixelHeight != height) _right = new WriteableBitmap(width, height);
        Upload(_right, premultipliedBgra);
        EffectImage.Source = _right;
    }

    private static void Upload(WriteableBitmap bitmap, byte[] pixels)
    {
        if (pixels.Length != checked(bitmap.PixelWidth * bitmap.PixelHeight * 4)) throw new InvalidDataException("预览像素数量异常。");
        using var output = bitmap.PixelBuffer.AsStream();
        output.Write(pixels);
        bitmap.Invalidate();
    }

    internal void SetMode(int mode) => EffectLabel.Text = mode switch { 1 => "当前校准曲线效果", 2 => "当前桌面灰阶效果", _ => "当前 ICC 效果" };
    internal void ClearEffect() { EffectImage.Source = null; _right = null; }
    internal void Clear() { OriginalImage.Source = null; _left = null; ClearEffect(); }
    internal void SetZoom(bool magnified)
    {
        double scale = magnified ? 2 : 1;
        OriginalScale.ScaleX = OriginalScale.ScaleY = EffectScale.ScaleX = EffectScale.ScaleY = scale;
    }
    private void PairGrid_SizeChanged(object sender, SizeChangedEventArgs e) => ResizePair();
    private void ResizePair()
    {
        if (PairGrid is null || OriginalViewport is null || EffectViewport is null) return;
        double half = Math.Max(1, (PairGrid.ActualWidth - PairGrid.ColumnSpacing) / 2 - 2);
        double height = Math.Clamp(half / _ratio, 74, 300);
        if (Math.Abs(OriginalViewport.Height - height) > .1) OriginalViewport.Height = EffectViewport.Height = height;
    }
    private void Viewport_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is Grid viewport) viewport.Clip = new RectangleGeometry { Rect = new Rect(0, 0, e.NewSize.Width, e.NewSize.Height) };
    }
}
