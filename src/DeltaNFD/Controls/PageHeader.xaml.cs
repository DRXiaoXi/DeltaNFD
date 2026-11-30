using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeltaNFD.Controls;

/// <summary>Shared reading header. Its two explicit links only use the existing guarded window router.</summary>
public sealed partial class PageHeader : UserControl
{
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title), typeof(string), typeof(PageHeader), new PropertyMetadata(string.Empty));
    public static readonly DependencyProperty SectionLabelProperty = DependencyProperty.Register(
        nameof(SectionLabel), typeof(string), typeof(PageHeader), new PropertyMetadata("工具工作台"));
    public static readonly DependencyProperty SummaryProperty = DependencyProperty.Register(
        nameof(Summary), typeof(string), typeof(PageHeader), new PropertyMetadata(string.Empty));

    public PageHeader() => InitializeComponent();
    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public string SectionLabel { get => (string)GetValue(SectionLabelProperty); set => SetValue(SectionLabelProperty, value); }
    public string Summary { get => (string)GetValue(SummaryProperty); set => SetValue(SummaryProperty, value); }
    public Visibility ShowSummary(string value) => string.IsNullOrWhiteSpace(value) ? Visibility.Collapsed : Visibility.Visible;
    private void OnBackToHome(object sender, RoutedEventArgs e) => App.MainWindow?.NavigateByTag("dashboard");
    private void OnOpenTools(object sender, RoutedEventArgs e) => App.MainWindow?.NavigateByTag("toolsdesk");
}
