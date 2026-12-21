using DeltaNFD.Native;
using DeltaNFD.Services;
using DeltaNFD.Views;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;

namespace DeltaNFD;

public sealed partial class MainWindow
{
    private nint _presentationWindow;
    private WindowPresentationHook? _presentationHook;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _resizePresentationTimer;
    private bool _presentationRefreshQueued;
    private bool _uiWasPresented;

    // Losing focus is not minimizing: keep a visible window usable beside other windows.
    internal bool IsUiPresented => WindowPresentationHook.IsPresented(_presentationWindow);

    private void InitializeWindowPresentation()
    {
        _presentationWindow = WinRT.Interop.WindowNative.GetWindowHandle(this);
        _uiWasPresented = IsUiPresented;
        _presentationHook = WindowPresentationHook.Attach(_presentationWindow, QueuePresentationRefresh);
        if (_presentationHook is null) Log.Warn("未能监听窗口最小化通知，将使用常规窗口变更通知。");
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (_presentationWindow != 0) ApplyBackgroundImage();
        });
        BackgroundManager.Changed += ApplyBackgroundImage;
        AppWindow.Changed += AppWindow_PresentationChanged;
        Closed += (_, _) =>
        {
            CancelTrayWorkingSetTrim();
            _resizePresentationTimer?.Stop();
            _resizePresentationTimer = null;
            _presentationWindow = 0;
            _presentationHook?.Dispose();
            _presentationHook = null;
            BackgroundManager.Changed -= ApplyBackgroundImage;
            AppWindow.Changed -= AppWindow_PresentationChanged;
        };
    }

    private void AppWindow_PresentationChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (args.DidVisibilityChange || args.DidPresenterChange)
        {
            _resizePresentationTimer?.Stop();
            QueuePresentationRefresh();
            return;
        }
        if (args.DidSizeChange) QueueDebouncedResizeRefresh();
    }

    private void QueueDebouncedResizeRefresh()
    {
        if (_presentationWindow == 0) return;
        if (_resizePresentationTimer is null)
        {
            var timer = DispatcherQueue.CreateTimer();
            timer.Interval = TimeSpan.FromMilliseconds(150);
            timer.IsRepeating = false;
            timer.Tick += (_, _) => QueuePresentationRefresh();
            _resizePresentationTimer = timer;
        }
        _resizePresentationTimer.Start();
    }

    private void QueuePresentationRefresh()
    {
        // Run after Win32 completes the transition; AppWindow.Size is then the restored size.
        if (_presentationWindow == 0 || _presentationRefreshQueued) return;
        _presentationRefreshQueued = DispatcherQueue.TryEnqueue(() =>
        {
            _presentationRefreshQueued = false;
            if (_presentationWindow != 0) RefreshWindowPresentation();
        });
    }

    private void RefreshWindowPresentation()
    {
        var presented = IsUiPresented;
        if (!presented) ReleaseBackgroundImage();
        else if (BgImage.Visibility == Visibility.Visible && _backgroundPath is { } path)
        {
            // Reuse the current path instead of reading settings on every resize.
            try { LoadBackgroundBitmap(path, BackgroundDecodeWidth()); }
            catch { ReleaseBackgroundImage(); }
        }

        if (_uiWasPresented == presented) return;
        _uiWasPresented = presented;
        QueueDeskAppearance(); // Suspend a hidden/minimized backdrop; merely losing keyboard focus is not a presentation change.
        // Only page-display polling. Do not unload the current page or touch backend ownership.
        switch (ContentFrame.Content)
        {
            case ProcessPage page: page.SetWindowPresented(presented); break;
            case OptimalClockPage page: page.SetWindowPresented(presented); break;
        }
    }

    /// <summary>
    /// 应用背景：按 BackgroundManager 解析（自定义 > 内置 Assets\background.*）显示图片，
    /// 仅更新图片和遮罩的浓度；遮罩颜色随明暗主题，窗口材质由外观路径独立管理。
    /// </summary>
    private void ApplyBackgroundImage()
    {
        try
        {
            var path = BackgroundManager.ResolveCurrent();
            if (path is null)
            {
                ReleaseBackgroundImage();
                _backgroundPath = null;
                BgImage.Visibility = Visibility.Collapsed;
                BgDim.Visibility = Visibility.Collapsed;
                UpdateDeskWallpaperClip();
                return;
            }

            var savedDim = BackgroundManager.DimOpacity;
            var dim = double.IsFinite(savedDim) ? savedDim : 0.55;
            // A dim-only slider change keeps the decoded bitmap. The image commands also signal Changed
            // when replacing a file under the same name; in that case discard its old pixel width as well.
            if (!string.Equals(path, _backgroundPath, StringComparison.OrdinalIgnoreCase) || dim == BgDim.Opacity)
            {
                ReleaseBackgroundImage();
                _backgroundNaturalWidth = 0;
            }
            _backgroundPath = path;
            if (IsUiPresented) LoadBackgroundBitmap(path, BackgroundDecodeWidth());
            BgImage.Visibility = Visibility.Visible;
            BgDim.Opacity = dim;
            BgDim.Visibility = BgDim.Opacity == 0 ? Visibility.Collapsed : Visibility.Visible;
            UpdateDeskWallpaperClip();
        }
        catch
        {
            // 图片失败只隐藏图片层，保留下方已选择的画布和 Windows 背板。
            ReleaseBackgroundImage();
            BgImage.Visibility = Visibility.Collapsed;
            BgDim.Visibility = Visibility.Collapsed;
            UpdateDeskWallpaperClip();
        }
    }

    private string? _backgroundPath;
    private int _backgroundDecodeWidth;
    private int _backgroundNaturalWidth;

    /// <summary>按窗口物理像素宽度解码（320 档位，上限 2560）；UniformToFill 时按 16:10 换算高度需求。</summary>
    private int BackgroundDecodeWidth()
    {
        var size = AppWindow.Size;
        var needed = Math.Max(size.Width, (int)Math.Ceiling(size.Height * 1.6));
        var width = Math.Clamp((needed + 319) / 320 * 320, 960, 2560);
        return _backgroundNaturalWidth > 0 ? Math.Min(width, _backgroundNaturalWidth) : width;
    }

    private void LoadBackgroundBitmap(string path, int decodeWidth)
    {
        if (BgImage.Source is not null && decodeWidth <= _backgroundDecodeWidth) return;
        var bitmap = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage { DecodePixelWidth = decodeWidth };
        bitmap.ImageOpened += (_, _) =>
        {
            // 记录原始宽度，之后不再放大解码。
            if (ReferenceEquals(BgImage.Source, bitmap) && bitmap.PixelWidth > 0) _backgroundNaturalWidth = bitmap.PixelWidth;
        };
        bitmap.UriSource = new Uri(path);
        BgImage.Source = bitmap;
        _backgroundDecodeWidth = decodeWidth;
    }

    private void ReleaseBackgroundImage()
    {
        if (BgImage.Source is not null) BgImage.Source = null;
        _backgroundDecodeWidth = 0;
    }
}
