using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using DeltaNFD.GcIpc;

namespace DeltaNFD.Views;

public sealed partial class DeltaGcPage
{
    private const int PageLength = GcJson.PageSize;
    private int _page;
    private bool _showMore;
    private readonly HashSet<string> _expanded = new();

    private static TextBlock Label(string text, string style = "BodyStyle") => new()
    {
        Text = text, Style = (Style)Application.Current.Resources[style], TextWrapping = TextWrapping.Wrap
    };

    private void Tiles_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool narrow = e.NewSize.Width < 575;
        for (int i = 0; i < Tiles.Children.Count; i++)
        {
            var card = (FrameworkElement)Tiles.Children[i];
            Grid.SetRow(card, narrow ? i : 0);
            Grid.SetColumn(card, narrow ? 0 : i);
            Grid.SetColumnSpan(card, narrow ? 3 : 1);
        }
        Tiles.RowSpacing = narrow ? 10 : 0;
    }

    private void Tile_Click(object sender, RoutedEventArgs e)
    {
        int series = int.Parse((string)((Button)sender).Tag);
        Combat.IsChecked = series != 0 || Current?.Summary?.HasGame == true;
        Periodic.IsChecked = series == 0 && Current?.Summary?.UsePeriodic == true;
        Series.SelectedIndex = series;
        Tabs.SelectedIndex = series == 4 ? 1 : 2;
        RefreshBody();
    }

    private void Mode_Changed(object sender, RoutedEventArgs e) => RefreshBody();
    private void Page_Click(object sender, RoutedEventArgs e)
    {
        _page += int.Parse((string)((Button)sender).Tag);
        RefreshBody();
    }

    private void ToggleAdvice(object sender, RoutedEventArgs e)
    {
        _showMore = !_showMore;
        RefreshBody();
    }

    private void PresentOverview(Overview s)
    {
        FpsValue.Text = s.Fps;
        FpsHint.Text = s.FpsHint;
        GcValue.Text = s.Gc;
        GcHint.Text = s.GcHint;
        JankValue.Text = s.Jank;
        JankHint.Text = s.JankHint;
        Hardware.Text = s.Hardware;
        Advice.Children.Clear();
        var notes = new List<string>();
        if (Pro.IsOn)
        {
            var findings = s.Findings;
            Headline.Text = $"诊断详情 · {findings.Length} 项";
            foreach (var f in findings)
            {
                notes.Add(f.ShortTitle + "\n" + f.PlainDetail);
                AddAdvice(f.ShortTitle, f.PlainDetail, f.Severity, notes.Count, null);
            }
        }
        else
        {
            var ordered = s.Items;
            var healthy = s.Healthy;
            Headline.Text = ordered.Length == 0 ? "目前没有优先处理项" :
                _showMore ? $"全部建议 · {ordered.Length} 项" : $"先检查这 {Math.Min(3, ordered.Length)} 项";
            foreach (var item in ordered)
            {
                string title = item.ShortTitle;
                string detail = item.PlainDetail;
                notes.Add(title + "\n" + detail);
                if (_showMore || notes.Count <= 3) AddAdvice(title, detail, item.Severity, notes.Count, item);
            }
            if (ordered.Length > 3)
            {
                var more = new Button { Content = _showMore ? "只看前三项" : $"查看其余 {ordered.Length - 3} 项建议" };
                more.Click += ToggleAdvice;
                Advice.Children.Add(more);
            }
            if (healthy.Length > 0)
            {
                var text = string.Join("\n\n", healthy.Select(x => x.ShortTitle + "\n" + x.PlainDetail));
                notes.Add(text);
                Advice.Children.Add(new Expander { Header = $"其他观察 · {healthy.Length} 项", Content = Label(text),
                    HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch });
            }
        }
        if (notes.Count == 0) Advice.Children.Add(Label("当前日志提供的线索有限。完成一局实战后重新扫描。", "NoteStyle"));
        Body.Text = Headline.Text + "\n" + Hardware.Text + "\n\n" + string.Join("\n\n", notes);
    }

    private void AddAdvice(string title, string detail, string level, int rank, Card? action)
    {
        var content = new StackPanel { Spacing = 10 };
        var body = Label(detail);
        body.IsTextSelectionEnabled = true;
        content.Children.Add(body);
        var caption = action?.ActionTarget switch
        {
            "copy" when !string.IsNullOrWhiteSpace(action.CopyText) => "复制建议参数",
            "stutter_events" or "stutter_overview" => "查看卡顿记录",
            "metrics_mem" => "查看内存趋势",
            "ai" => "生成排查提示词",
            "hardware_issues" or "log_mode_help" => "查看专业诊断",
            _ => null
        };
        if (caption != null && action != null)
        {
            var button = new Button { Content = caption };
            button.Click += (_, _) =>
            {
                try
                {
                    switch (action.ActionTarget)
                    {
                        case "copy":
                            var data = new DataPackage();
                            data.SetText(action.CopyText);
                            Clipboard.SetContent(data);
                            button.Content = "已复制 " + action.CopyText;
                            break;
                        case "ai": Tabs.SelectedIndex = 3; break;
                        case "metrics_mem": Series.SelectedIndex = 2; Tabs.SelectedIndex = 2; break;
                        case "stutter_events": case "stutter_overview": Tabs.SelectedIndex = 1; break;
                        default: Pro.IsOn = true; break;
                    }
                }
                catch (Exception ex) { Error(ex); }
            };
            content.Children.Add(button);
        }
        var severity = level switch { "Severe" => "优先检查", "Elevated" => "建议检查", _ => "参考" };
        var header = new Grid { ColumnSpacing = 12 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var badge = Label(severity, "CaptionStyle");
        badge.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 255, 255, 255));
        var badgeColor = level switch { "Severe" => 0xA83E39, "Elevated" => 0x85500C, _ => 0x366481 };
        header.Children.Add(new Border { Child = badge, CornerRadius = new CornerRadius(4), Padding = new Thickness(7, 2, 7, 2),
            VerticalAlignment = VerticalAlignment.Center, Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255,
                (byte)(badgeColor >> 16), (byte)(badgeColor >> 8), (byte)badgeColor)) });
        var heading = Label(title, "H3Style");
        heading.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(heading, 1);
        header.Children.Add(heading);
        string key = $"{Pro.IsOn}-{rank}-{action?.CategoryTag}";
        var expander = new Expander { Header = header, Content = content, HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, IsExpanded = (rank == 1) ^ _expanded.Contains(key) };
        expander.Expanding += (_, _) => { if (rank == 1) _expanded.Remove(key); else _expanded.Add(key); };
        expander.Collapsed += (_, _) => { if (rank == 1) _expanded.Add(key); else _expanded.Remove(key); };
        Advice.Children.Add(expander);
    }

    private void Table(Reply view)
    {
        var headers = view.Headers;
        _page = view.Page;
        int start = _page * PageLength;
        if (view.Total == 0) { Rows.Children.Add(Label("没有符合当前筛选条件的记录。", "NoteStyle")); return; }
        void Row(string[] values, bool header)
        {
            var grid = new Grid { ColumnSpacing = 10, Padding = new Thickness(4, 5, 4, 5) };
            foreach (var width in new[] { 1.3, 1, 1, 2.2 })
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(width, GridUnitType.Star) });
            for (int i = 0; i < values.Length; i++)
            {
                var text = Label(values[i], header ? "NoteStyle" : i == 1 ? "H3Style" : "BodyStyle");
                text.IsTextSelectionEnabled = true;
                Grid.SetColumn(text, i);
                grid.Children.Add(text);
            }
            Rows.Children.Add(grid);
        }
        Row(headers, true);
        foreach (var row in view.Rows) Row(row, false);
        Pager.Visibility = view.Total > PageLength ? Visibility.Visible : Visibility.Collapsed;
        Prev.IsEnabled = _page > 0;
        Next.IsEnabled = start + PageLength < view.Total;
        PageInfo.Text = $"{start + 1}–{Math.Min(start + PageLength, view.Total)} / {view.Total}";
        Body.Text = string.Join("\t", headers) + "\n" + string.Join("\n", view.Rows.Select(x => string.Join("\t", x)));
    }
}
