using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;

namespace DeltaNFD.Controls;

/// <summary>
/// 「ⓘ」说明：附加到标题 TextBlock 上，在标题末尾追加一个 Hyperlink 内联（文本元素，不新增可视元素）。
/// 浮层在第一次点击时才创建。仅展示文字，不调用服务、不触发任何操作。
/// 用法：&lt;TextBlock Text="标题" ui:HelpTip.Text="完整说明"/&gt;
/// </summary>
public static class HelpTip
{
    private const string DefaultSymbolFontName = "Segoe Fluent Icons,Segoe MDL2 Assets";

    public static readonly DependencyProperty TextProperty = DependencyProperty.RegisterAttached(
        "Text", typeof(string), typeof(HelpTip), new PropertyMetadata("", OnTextChanged));
    private static readonly DependencyProperty LinkProperty = DependencyProperty.RegisterAttached(
        "Link", typeof(Hyperlink), typeof(HelpTip), new PropertyMetadata(null));
    private static readonly DependencyProperty FlyoutProperty = DependencyProperty.RegisterAttached(
        "Flyout", typeof(Flyout), typeof(HelpTip), new PropertyMetadata(null));
    private static readonly DependencyProperty TextHookedProperty = DependencyProperty.RegisterAttached(
        "TextHooked", typeof(bool), typeof(HelpTip), new PropertyMetadata(false));

    [ThreadStatic]
    private static FontFamily? _cachedSymbolFont;
    [ThreadStatic]
    private static bool _attaching;

    public static void SetText(DependencyObject element, string value) => element.SetValue(TextProperty, value);
    public static string GetText(DependencyObject element) => (string)element.GetValue(TextProperty);

    private static void OnTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBlock block) return;
        if (block.GetValue(FlyoutProperty) is Flyout { Content: StackPanel panel } && panel.Children.LastOrDefault() is TextBlock body)
            body.Text = GetText(block);
        if (!(bool)block.GetValue(TextHookedProperty))
        {
            block.SetValue(TextHookedProperty, true);
            block.RegisterPropertyChangedCallback(TextBlock.TextProperty, OnBlockTextChanged);
        }
        Attach(block);
        // Text 若在本属性之后才赋值会替换内联；Loaded 时补挂一次。
        block.Loaded -= OnLoaded;
        block.Loaded += OnLoaded;
        block.ActualThemeChanged -= OnThemeChanged;
        block.ActualThemeChanged += OnThemeChanged;
    }

    private static void OnBlockTextChanged(DependencyObject sender, DependencyProperty dp)
    {
        if (sender is TextBlock block) Attach(block);
    }

    private static void OnLoaded(object sender, RoutedEventArgs e)
    {
        var block = (TextBlock)sender;
        Attach(block);
        OnThemeChanged(block, e);
    }

    private static FontFamily ResolveSymbolFont()
    {
        if (_cachedSymbolFont is not null) return _cachedSymbolFont;
        if (Application.Current?.Resources.TryGetValue("SymbolThemeFontFamily", out var font) == true)
        {
            if (font is FontFamily family && !string.IsNullOrWhiteSpace(family.Source))
                return _cachedSymbolFont = family;
            if (font is string source && !string.IsNullOrWhiteSpace(source))
                return _cachedSymbolFont = new FontFamily(source);
        }
        return _cachedSymbolFont = new FontFamily(DefaultSymbolFontName);
    }

    // Native Hyperlink can retain its creation-time system brush when an explicitly themed page first loads.
    // Inherited Foreground changes don't reliably notify a Binding. Sample the resolved title after the theme pass,
    // then share its actual brush with the link and glyph; later color edits update the same object in place.
    private static void SyncInk(TextBlock block)
    {
        if (block.GetValue(LinkProperty) is not Hyperlink link || block.Foreground is not Brush ink) return;
        link.Foreground = ink;
        if (link.Inlines.Count > 0 && link.Inlines[0] is Run glyph) glyph.Foreground = ink;
    }
    private static void OnThemeChanged(FrameworkElement sender, object args)
    {
        if (sender is not TextBlock block || !block.IsLoaded) return;
        SyncInk(block);
        block.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
            () => { if (block.IsLoaded) SyncInk(block); });
    }

    private static void Detach(TextBlock block)
    {
        if (block.GetValue(LinkProperty) is Hyperlink existing)
        {
            var index = block.Inlines.IndexOf(existing);
            if (index >= 0)
            {
                block.Inlines.RemoveAt(index);
                if (index > 0 && block.Inlines[index - 1] is Run { Text: "\u2002" })
                    block.Inlines.RemoveAt(index - 1);
            }
            block.ClearValue(LinkProperty);
        }
        if (block.GetValue(FlyoutProperty) is Flyout flyout)
        {
            flyout.Hide();
            block.ClearValue(FlyoutProperty);
        }
    }

    private static void Attach(TextBlock block)
    {
        if (_attaching) return;
        if (string.IsNullOrWhiteSpace(GetText(block)))
        {
            _attaching = true;
            try { Detach(block); }
            finally { _attaching = false; }
            return;
        }
        if (block.GetValue(LinkProperty) is Hyperlink existing && block.Inlines.Contains(existing)) { SyncInk(block); return; }
        var title = block.Text;
        if (string.IsNullOrEmpty(title)) return;
        _attaching = true;
        try
        {
            var symbolFont = ResolveSymbolFont();
            var link = new Hyperlink { UnderlineStyle = UnderlineStyle.None, FontFamily = symbolFont };
            var icon = new Run { Text = "\uE946", FontFamily = symbolFont, FontWeight = FontWeights.Normal };
            link.Inlines.Add(icon);
            AutomationProperties.SetName(link, "说明：" + title);
            link.Click += (_, _) => Show(block, title);
            block.Inlines.Add(new Run { Text = "\u2002" });
            block.Inlines.Add(link);
            block.SetValue(LinkProperty, link);
            if (block.GetValue(FlyoutProperty) is Flyout { Content: StackPanel panel } && panel.Children.FirstOrDefault() is TextBlock header)
                header.Text = title;
            SyncInk(block);
        }
        finally
        {
            _attaching = false;
        }
    }

    private static void Show(TextBlock block, string title)
    {
        if (block.GetValue(FlyoutProperty) is not Flyout flyout)
        {
            var panel = new StackPanel { Spacing = 6, MaxWidth = 360 };
            panel.Children.Add(new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap, Style = Application.Current.Resources["H3Style"] as Style });
            panel.Children.Add(new TextBlock { Text = GetText(block), IsTextSelectionEnabled = true, Style = Application.Current.Resources["NoteStyle"] as Style });
            flyout = new Flyout { Content = panel, Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
            block.SetValue(FlyoutProperty, flyout);
        }
        flyout.ShowAt(block);
    }
}
