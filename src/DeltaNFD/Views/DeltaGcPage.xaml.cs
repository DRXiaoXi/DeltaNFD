using DeltaNFD.Services;
using DeltaNFD.GcIpc;
using Windows.ApplicationModel.DataTransfer;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Diagnostics;

namespace DeltaNFD.Views;

public sealed partial class DeltaGcPage : Page
{
    

    private void Gc_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dir = Path.Combine(AppContext.BaseDirectory, "Tools", "XiaoXiDeltaGC");
            var exe = Path.Combine(dir, "XiaoXiDeltaGC.exe");
            if (!File.Exists(exe)) throw new IOException("未找到 GC 分析组件，请使用完整的本地构建目录。");
            if (PlayActive || _closed) return;
            _professional.RemoveAll(p => { if (!p.HasExited) return false; p.Dispose(); return true; });
            var child = Process.Start(new ProcessStartInfo(exe)
            {
                UseShellExecute = false, WorkingDirectory = dir,
                Arguments = "--no-api"
            });
            if (child != null) _professional.Add(child);
        }
        catch (Exception ex)
        {
            ResultBar.Title = "无法打开分析工具";
            ResultBar.Message = ex.Message;
            ResultBar.Severity = InfoBarSeverity.Warning;
            ResultBar.IsOpen = true;
        }
    }


    private Sample[] _points = [];
    private bool _ready, _binding;
    private nint Owner => WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);

    public DeltaGcPage()
    {
        InitializeComponent();
        Scenario.Items.Add("自动推荐");
        _poll.Tick += Poll;
        Services.Backends.PageBackendSessions.Manager.ReducedChanged += OnPlayChanged;
        PauseRequested += PauseAnalysis;
        Scenario.SelectedIndex = 0;
        Tabs.RegisterPropertyChangedCallback(Controls.DeskSectionPicker.SelectedIndexProperty, (_, _) => { _page = 0; RefreshBody(); });
        if (App.MainWindow is { } main)
            main.Closed += (_, _) => Shutdown();
        _ready = true;
        RefreshBody();
    }

    private void Error(Exception e)
    {
        ResultBar.Title = "未完成";
        ResultBar.Message = e.Message;
        ResultBar.Severity = InfoBarSeverity.Warning;
        ResultBar.IsOpen = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => _operation?.Cancel();

    private void Selection_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _binding) return;
        _page = 0;
        if (ReferenceEquals(sender, Sessions)) { _expanded.Clear(); _showMore = false; }
        RefreshBody();
    }
    private void Filter_Click(object sender, RoutedEventArgs e) { _page = 0; RefreshBody(); }
    private void Extra_Changed(object sender, TextChangedEventArgs e) => RefreshBody();

    private int _point;
    private double _top;
    private static string ShortTime(string? time) => string.IsNullOrWhiteSpace(time) ? "—" :
        time.Length >= 23 && time[10] == '-' ? time[11..19].Replace('.', ':') + "." + time[20..] : time;

    private void Plot_SizeChanged(object sender, SizeChangedEventArgs e) { if (_ready) Draw(); }

    private void Draw()
    {
        var points = new PointCollection();
        bool empty = _points.Length == 0;
        EmptyPlot.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        Guide.Visibility = Marker.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        PointLabel.Text = AxisMax.Text = AxisMid.Text = AxisMin.Text = FirstTime.Text = LastTime.Text = "";
        if (!empty)
        {
            double max = Math.Max(0.01, _points.Max(x => x.Value));
            var stepSize = Math.Pow(10, Math.Floor(Math.Log10(max)) - 1);
            _top = Math.Ceiling(max / stepSize) * stepSize;
            AxisMax.Text = _top.ToString("0.##");
            AxisMid.Text = (_top / 2).ToString("0.##");
            AxisMin.Text = "0";
            FirstTime.Text = ShortTime(_points[0].Time);
            LastTime.Text = _points.Length > 1 ? ShortTime(_points[^1].Time) : "";
            int step = Math.Max(1, (_points.Length + 999) / 1000);
            for (int i = 0; i < _points.Length; i += step)
            {
                int peak = i;
                for (int j = i + 1; j < Math.Min(i + step, _points.Length); j++)
                    if (_points[j].Value > _points[peak].Value) peak = j;
                points.Add(Location(peak));
            }
            if (step > 1) points.Add(Location(_points.Length - 1));
            ShowPoint(_points.Length - 1);
        }
        Curve.Points = points;
    }

    private Point Location(int index) => new(_points.Length == 1 ? Plot.ActualWidth / 2 :
        Plot.ActualWidth * index / (_points.Length - 1), 162 - 152 * _points[index].Value / _top);

    private void Plot_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_points.Length > 0) ShowPoint(Math.Clamp((int)Math.Round(e.GetCurrentPoint(Plot).Position.X / Math.Max(1, Plot.ActualWidth) * (_points.Length - 1)), 0, _points.Length - 1));
    }

    private void Point_Click(object sender, RoutedEventArgs e)
    {
        if (_points.Length > 0) ShowPoint(Math.Clamp(_point + int.Parse((string)((Button)sender).Tag), 0, _points.Length - 1));
    }

    private string Unit => Series.SelectedIndex switch { 1 => "FPS", 2 => "MB", 3 => "个", _ => "ms" };

    private void ShowPoint(int i)
    {
        _point = i;
        var p = Location(i);
        Canvas.SetLeft(Guide, p.X);
        Canvas.SetLeft(Marker, p.X - 5);
        Canvas.SetTop(Marker, p.Y - 5);
        PointLabel.Text = $"第 {i + 1} / {_points.Length} 条    {ShortTime(_points[i].Time)}    {_points[i].Value:N2} {Unit}";
    }

    private void Render()
    {
        if (!_ready || _binding) return;
        int tab = Tabs.SelectedIndex;
        var s = Current;
        bool overview = tab == 0 && s != null;
        Body.Text = SectionHelp.Text = "";
        Rows.Children.Clear();
        Overview.Visibility = overview ? Visibility.Visible : Visibility.Collapsed;
        Results.Visibility = overview ? Visibility.Collapsed : Visibility.Visible;
        ChartCard.Visibility = tab == 2 && s != null ? Visibility.Visible : Visibility.Collapsed;
        Periodic.Visibility = Series.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
        Exports.Visibility = s != null ? Visibility.Visible : Visibility.Collapsed;
        CopyButton.Content = tab is 1 or 2 or 4 ? "复制本页" : "复制当前内容";
        CsvButton.Visibility = s == null ? Visibility.Collapsed : Visibility.Visible;
        Pager.Visibility = Visibility.Collapsed;
        Body.Visibility = tab == 3 ? Visibility.Visible : Visibility.Collapsed;
        AiTools.Visibility = tab == 3 && s != null ? Visibility.Visible : Visibility.Collapsed;
        SectionTitle.Text = tab switch { 1 => "大卡顿 · 实战优先，按耗时排序", 2 => "采样明细 · 最近的记录在前", 3 => "生成 AI 排查提示词",
            4 => "不同对局的实战表现", _ => "从一份游戏日志开始" };
        UpdateHud();
        if (s == null)
        {
            SectionHelp.Text = _live ? "等待游戏日志…" : tab == 4 ? "选择包含多份日志的文件夹或压缩包。" :
                "在本机玩过游戏，点「自动扫描」。如果日志来自别的电脑，点「打开日志或压缩包」。";
            return;
        }
        SectionHelp.Text = s.Help;
        if (s.Summary != null) PresentOverview(s.Summary);
        if (tab == 2)
        {
            _points = s.Points;
            Metrics.Text = s.Metrics;
            Draw();
        }
        if (tab == 3) Body.Text = s.Text;
        if (s.Headers.Length != 0)
        {
            Table(s);
            if (tab is 1 or 4) Body.Text = s.Help + "\n" + Body.Text;
        }
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var tag = (sender as Button)?.Tag as string;
            var s = Current;
            var client = _client;
            int tab = Tabs.SelectedIndex;
            var text = Body.Text;
            if (s == null || client == null) throw new IOException("请先载入日志。");
            if (tag == "copy")
            {
                var data = new DataPackage();
                data.SetText(text);
                Clipboard.SetContent(data);
                SourceLine.Text = "已复制当前内容。";
                return;
            }
            var query = Request(tag == "csv" ? "csv" : "markdown");
            var dir = Native.FolderPickerDialog.Pick(Owner, null);
            if (dir == null || client != _client || PlayActive) return;
            var path = Path.Combine(dir, $"DeltaGC-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}.{tag}");
            var csv = tag == "csv";
            if (csv || tab != 3)
                text = (await client.SendAsync(query)).Text;
            await File.WriteAllTextAsync(path, text, new System.Text.UTF8Encoding(csv));
            SourceLine.Text = "已导出 · " + path;
        }
        catch (Exception ex) { Error(ex); }
    }
}
