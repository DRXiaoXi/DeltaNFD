using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Data;
using Windows.System;

namespace DeltaNFD.Controls;

/// <summary>One visible task at a time, without unloading the editors. This is local UI state, never a settings binding.</summary>
[Bindable]
public sealed partial class DeskSectionPicker : UserControl
{
    private readonly DeskFlowPanel _rail = new() { Spacing = 6, RowSpacing = 6 };
    private readonly List<(ToggleButton Button, FontIcon Check)> _choices = [];
    private bool _syncing;

    public DeskSectionPicker()
    {
        IsTabStop = false;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        Content = _rail;
    }

    public static readonly DependencyProperty LabelsProperty = DependencyProperty.Register(nameof(Labels), typeof(string), typeof(DeskSectionPicker), new PropertyMetadata("", (d, _) => ((DeskSectionPicker)d).MakeRail()));
    public string Labels { get => (string)GetValue(LabelsProperty); set => SetValue(LabelsProperty, value); }
    public static readonly DependencyProperty SelectedIndexProperty = DependencyProperty.Register(nameof(SelectedIndex), typeof(int), typeof(DeskSectionPicker), new PropertyMetadata(0, (d, _) => ((DeskSectionPicker)d).Synchronize()));
    public int SelectedIndex { get => (int)GetValue(SelectedIndexProperty); set => SetValue(SelectedIndexProperty, value); }

    // Put these on a fresh wrapper around an existing region; the original visibility and policy gates stay on its children.
    public static readonly DependencyProperty IndexProperty = DependencyProperty.RegisterAttached("Index", typeof(int), typeof(DeskSectionPicker), new PropertyMetadata(-1, (d, _) => ShowSection(d)));
    public static int GetIndex(DependencyObject target) => (int)target.GetValue(IndexProperty);
    public static void SetIndex(DependencyObject target, int value) => target.SetValue(IndexProperty, value);
    public static readonly DependencyProperty OwnerProperty = DependencyProperty.RegisterAttached("Owner", typeof(DeskSectionPicker), typeof(DeskSectionPicker), new PropertyMetadata(null, (d, _) => ShowSection(d)));
    public static DeskSectionPicker? GetOwner(DependencyObject target) => (DeskSectionPicker?)target.GetValue(OwnerProperty);
    public static void SetOwner(DependencyObject target, DeskSectionPicker? value) => target.SetValue(OwnerProperty, value);
    private sealed partial class IsCurrent(int index) : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, string language) => value is int current && current == index ? Visibility.Visible : Visibility.Collapsed;
        public object ConvertBack(object value, Type targetType, object parameter, string language) => DependencyProperty.UnsetValue;
    }
    private static void ShowSection(DependencyObject target)
    {
        if (target is not FrameworkElement host || GetIndex(target) < 0) return;
        host.ClearValue(UIElement.VisibilityProperty);
        if (GetOwner(target) is not { } owner) { host.Visibility = Visibility.Collapsed; return; }
        // Native property binding keeps working if a concealed editor's managed wrapper is collected.
        host.SetBinding(UIElement.VisibilityProperty, new Binding { Source = owner, Path = new PropertyPath(nameof(SelectedIndex)), Mode = BindingMode.OneWay, Converter = new IsCurrent(GetIndex(target)) });
    }

    private void MakeRail()
    {
        _rail.Children.Clear(); _choices.Clear();
        var labels = (Labels ?? "").Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < labels.Length; i++)
        {
            var index = i;
            var glyph = new FontIcon { Glyph = "\uE73E", FontSize = 12, Width = 14, VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetAccessibilityView(glyph, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
            var line = new Grid { ColumnSpacing = 5 };
            line.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            line.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            var text = new TextBlock { Text = labels[i], TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(text, 1); line.Children.Add(glyph); line.Children.Add(text);
            var tab = new ToggleButton { Content = line, Padding = new Thickness(10, 6, 12, 6), MinHeight = 38, VerticalContentAlignment = VerticalAlignment.Center, UseSystemFocusVisuals = true };
            AutomationProperties.SetName(tab, labels[i]);
            AutomationProperties.SetAutomationId(tab, $"section-{i}");
            AutomationProperties.SetPositionInSet(tab, i + 1); AutomationProperties.SetSizeOfSet(tab, labels.Length);
            // A click, Space, or an automation Toggle uses exactly the same selection contract.
            tab.Checked += (_, _) => { if (!_syncing) SelectedIndex = index; };
            tab.Unchecked += (_, _) => { if (!_syncing && SelectedIndex == index) Synchronize(); };
            tab.KeyDown += (_, e) => HandleSectionKey(index, e);
            _choices.Add((tab, glyph)); _rail.Children.Add(tab);
        }
        Synchronize();
    }
    private void Synchronize()
    {
        var value = SelectedIndex;
        if (_choices.Count > 0 && (value < 0 || value >= _choices.Count)) { SelectedIndex = 0; return; }
        if (_syncing) return;
        _syncing = true;
        try
        {
            for (int i = 0; i < _choices.Count; i++)
            {
                var selected = i == value; var (button, check) = _choices[i];
                button.IsChecked = selected; button.IsTabStop = selected;
                button.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
                check.Opacity = selected ? 1 : 0;
            }
        }
        finally { _syncing = false; }
    }
    private void HandleSectionKey(int index, KeyRoutedEventArgs e)
    {
        int count = _choices.Count, dir = FlowDirection == FlowDirection.RightToLeft ? -1 : 1;
        if (count == 0) return;
        int to = e.Key switch { VirtualKey.Left => (index - dir + count) % count, VirtualKey.Right => (index + dir + count) % count, VirtualKey.Home => 0, VirtualKey.End => count - 1, _ => -1 };
        if (to < 0) return;
        SelectedIndex = to; _choices[to].Button.Focus(FocusState.Keyboard); e.Handled = true;
    }
}
