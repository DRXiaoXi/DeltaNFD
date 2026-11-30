using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace DeltaNFD.Controls;

/// <summary>Attach a native navigation button to a named, already-visible section on this page. No routing or commands.</summary>
public static class DeskJump
{
    public static readonly DependencyProperty ToProperty = DependencyProperty.RegisterAttached(
        "To", typeof(FrameworkElement), typeof(DeskJump), new PropertyMetadata(null, Changed));
    public static FrameworkElement? GetTo(DependencyObject value) => (FrameworkElement?)value.GetValue(ToProperty);
    public static void SetTo(DependencyObject value, FrameworkElement? target) => value.SetValue(ToProperty, target);
    private static void Changed(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Button b) return;
        b.Click -= Jump;
        if (e.NewValue is FrameworkElement) b.Click += Jump;
    }
    private static void Jump(object sender, RoutedEventArgs args)
    {
        if (sender is not Button button || !button.IsLoaded || GetTo(button) is not { IsLoaded: true } target ||
            target.XamlRoot != button.XamlRoot) return;
        static Page? VisiblePage(DependencyObject element)
        {
            for (DependencyObject? p = element; p is not null; p = VisualTreeHelper.GetParent(p))
            {
                if (p is UIElement { Visibility: Visibility.Collapsed }) return null;
                if (p is Page page) return page;
            }
            return null;
        }
        if (VisiblePage(button) is not { } page || !ReferenceEquals(page, VisiblePage(target))) return;
        // Move the reading position, not a toggle or selection. Native keyboard focus moves with the visit.
        if (target is Control own && own.IsTabStop && own.IsEnabled) own.Focus(FocusState.Programmatic);
        else if (FocusManager.FindFirstFocusableElement(target) is Control first) first.Focus(FocusState.Programmatic);
        target.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = 0 });
    }
}
