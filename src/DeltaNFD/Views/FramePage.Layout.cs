using Microsoft.UI.Xaml;

namespace DeltaNFD.Views;

public sealed partial class FramePage
{
    // The existing dashboard shortcut asks this exact notice to come into view. Reveal its editor
    // even when the current page instance is reused; normal section browsing stays untouched.
    private void OnMemoryGuidanceBringIntoView(UIElement sender, BringIntoViewRequestedEventArgs args)
    {
        if (ReferenceEquals(args.TargetElement, MemoryRecoveryGuidanceInfo) && MemoryRecoveryGuidanceInfo.IsOpen)
            FrameSectionPicker.SelectedIndex = 0;
    }

    public Visibility FrameFeedbackVisibility(string? text) =>
        string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
}
