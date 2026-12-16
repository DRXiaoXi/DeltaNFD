using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace DeltaNFD.Controls;

/// <summary>Action rows wrap at their actual content width (including scaled text), without a second template or focus order.</summary>
public sealed partial class DeskFlowPanel : Panel
{
    public static readonly DependencyProperty SpacingProperty = DependencyProperty.Register(nameof(Spacing), typeof(double), typeof(DeskFlowPanel), new PropertyMetadata(8d, OnMeasureValueChanged));
    public static readonly DependencyProperty RowSpacingProperty = DependencyProperty.Register(nameof(RowSpacing), typeof(double), typeof(DeskFlowPanel), new PropertyMetadata(8d, OnMeasureValueChanged));
    public double Spacing { get => (double)GetValue(SpacingProperty); set => SetValue(SpacingProperty, value); }
    public double RowSpacing { get => (double)GetValue(RowSpacingProperty); set => SetValue(RowSpacingProperty, value); }
    private static void OnMeasureValueChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args) => ((DeskFlowPanel)sender).InvalidateMeasure();
    private static double Gap(double n) => double.IsFinite(n) && n >= 0 ? n : 0;
    protected override Size MeasureOverride(Size availableSize) => Layout(availableSize.Width, arrange: false);
    protected override Size ArrangeOverride(Size finalSize) { Layout(finalSize.Width, arrange: true); return finalSize; }
    private Size Layout(double width, bool arrange)
    {
        var limit = double.IsNaN(width) ? double.PositiveInfinity : Math.Max(0, width);
        var horizontalGap = Gap(Spacing); var verticalGap = Gap(RowSpacing);
        double x = 0, y = 0, rowHeight = 0, widest = 0; bool rowEmpty = true;
        foreach (var child in Children)
        {
            if (child.Visibility == Visibility.Collapsed) continue;
            if (!arrange) child.Measure(new Size(limit, double.PositiveInfinity));
            var size = child.DesiredSize; var w = Math.Min(size.Width, limit);
            if (!rowEmpty && x + horizontalGap + w > limit)
            {
                y += rowHeight + verticalGap; rowHeight = 0; x = 0; rowEmpty = true;
            }
            if (!rowEmpty) x += horizontalGap;
            if (arrange) child.Arrange(new Rect(x, y, w, size.Height));
            x += w; widest = Math.Max(widest, x); rowHeight = Math.Max(rowHeight, size.Height); rowEmpty = false;
        }
        return new Size(widest, y + rowHeight);
    }
}
