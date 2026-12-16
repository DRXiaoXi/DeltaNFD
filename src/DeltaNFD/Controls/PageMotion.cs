using System.Numerics;
using System.Runtime.CompilerServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;

namespace DeltaNFD.Controls;

/// <summary>
/// Navigation visuals only. Never cancels navigation, invokes commands, or opens page sessions.
/// Runs purely on the Windows Composition thread (zero UI-thread per-frame dependent animations).
/// </summary>
public static class PageMotion
{
    private sealed class State(Frame frame)
    {
        internal TransitionCollection OriginalTransitions = frame.ContentTransitions;
        internal CompositionScopedBatch? Batch;
        internal int Generation;
        internal readonly List<(Visual Visual, float Opacity, bool HasTranslation, Vector3 Origin)> Targets = [];

        internal void Stop()
        {
            Generation++;
            Batch = null;
            foreach (var target in Targets)
            {
                try
                {
                    target.Visual.StopAnimation("Opacity");
                    target.Visual.Opacity = target.Opacity;
                    if (target.HasTranslation)
                    {
                        target.Visual.Properties.StopAnimation("Translation");
                        target.Visual.Properties.InsertVector3("Translation", target.Origin);
                    }
                }
                catch { }
            }
            Targets.Clear();
        }
    }

    private static readonly ConditionalWeakTable<Frame, State> States = new();
    public static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached("Enabled", typeof(bool), typeof(PageMotion), new PropertyMetadata(false, Changed));
    public static readonly DependencyProperty StaggerProperty = DependencyProperty.RegisterAttached("Stagger", typeof(bool), typeof(PageMotion), new PropertyMetadata(false));
    public static void SetEnabled(DependencyObject d, bool value) => d.SetValue(EnabledProperty, value);
    public static bool GetEnabled(DependencyObject d) => (bool)d.GetValue(EnabledProperty);
    public static void SetStagger(DependencyObject d, bool value) => d.SetValue(StaggerProperty, value);
    public static bool GetStagger(DependencyObject d) => (bool)d.GetValue(StaggerProperty);

    private static bool IsHome(Type? type) => type?.FullName == "DeltaNFD.Views.DashboardPage";

    private static void Changed(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Frame frame) return;
        if (e.NewValue is true) { States.GetValue(frame, f => new(f)); frame.Navigating += Navigating; frame.Navigated += Navigated; frame.Unloaded += Unloaded; }
        else { frame.Navigating -= Navigating; frame.Navigated -= Navigated; frame.Unloaded -= Unloaded; if (States.TryGetValue(frame, out var s)) { s.Stop(); frame.ContentTransitions = s.OriginalTransitions; } States.Remove(frame); }
    }

    private static void Unloaded(object sender, RoutedEventArgs e) { if (States.TryGetValue((Frame)sender, out var s)) s.Stop(); }

    private static void Navigating(object sender, NavigatingCancelEventArgs e)
    {
        var frame = (Frame)sender; var state = States.GetValue(frame, f => new(f)); state.Stop();
        frame.ContentTransitions = IsHome(e.SourcePageType) ? state.OriginalTransitions : new TransitionCollection { new NavigationThemeTransition { DefaultNavigationTransitionInfo = new SuppressNavigationTransitionInfo() } };
    }

    private static void Navigated(object sender, NavigationEventArgs e)
    {
        if (IsHome(e.SourcePageType) || e.Content is not FrameworkElement content) return;
        var frame = (Frame)sender; var state = States.GetValue(frame, f => new(f)); state.Stop();
        try { Animate(state, content); } catch { state.Stop(); } // A visual failure must not interrupt page functionality.
    }

    private static void Animate(State state, FrameworkElement content)
    {
        if (!HoverLift.AreAnimationsEnabled()) return;
        var panels = GetStagger(content) ? FindStaggerPanel(content) : null;
        var targets = panels is null ? new[] { content } : panels.Children.OfType<FrameworkElement>().ToArray();
        if (targets.Length == 0) return;

        var compositor = ElementCompositionPreview.GetElementVisual(content).Compositor;
        var easeOut = compositor.CreateCubicBezierEasingFunction(new Vector2(0.215f, 0.61f), new Vector2(0.355f, 1f));
        var durationMs = panels is null?200:160;
        var duration = TimeSpan.FromMilliseconds(durationMs);
        var slideDelta = panels is null ? -12f : 8f;
        var generation = ++state.Generation;

        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        state.Batch = batch;
        for (var index = 0; index < targets.Length; index++)
        {
            var element = targets[index];
            if (element.Visibility != Visibility.Visible) continue;
            var visual = ElementCompositionPreview.GetElementVisual(element);
            var targetOpacity = visual.Opacity;
            var delay = TimeSpan.FromMilliseconds(panels is null ? 0 : Math.Min(index,4) * 40);

            // Avoid taking over a Translation channel owned by HoverLift on the same element.
            var animateTranslation = !HoverLift.GetEnabled(element);
            var origin = Vector3.Zero;
            if (animateTranslation)
            {
                if (visual.Properties.TryGetVector3("Translation", out var existing) == CompositionGetValueStatus.Succeeded)
                    origin = existing;
                else
                    ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            }

            state.Targets.Add((visual, targetOpacity, animateTranslation, origin));

            var fade = compositor.CreateScalarKeyFrameAnimation();
            fade.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
            fade.DelayTime = delay;
            fade.Duration = duration;
            fade.InsertKeyFrame(0f, 0f);
            fade.InsertKeyFrame(1f, targetOpacity);
            visual.StartAnimation("Opacity", fade);

            if (animateTranslation)
            {
                var slide = compositor.CreateVector3KeyFrameAnimation();
                slide.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
                slide.DelayTime = delay;
                slide.Duration = duration;
                slide.InsertKeyFrame(0f, origin + new Vector3(0f, slideDelta, 0f));
                slide.InsertKeyFrame(1f, origin, easeOut);
                visual.Properties.StartAnimation("Translation", slide);
            }
        }
        batch.End();
        batch.Completed += (_, _) =>
        {
            if (state.Generation == generation) state.Targets.Clear();
            batch.Dispose();
        };
    }

    private static Panel? FindStaggerPanel(DependencyObject root)
    {
        if (root is Panel panel && GetStagger(panel)) return panel;
        if (root is ContentControl control && control.Content is DependencyObject childContent)
        {
            var logical = FindStaggerPanel(childContent); if (logical is not null) return logical;
        }
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++) { var found = FindStaggerPanel(VisualTreeHelper.GetChild(root, i)); if (found is not null) return found; }
        return null;
    }
}
