using System.Collections.Concurrent;
using System.ComponentModel;
using DeltaNFD.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

// An in-process, inert boundary. Every external call either records an observation or fails.
// No product EXE, display enumeration, backend process, native window, timer, reboot or registry use.
internal static class Probe
{
    internal static readonly ConcurrentQueue<string> Events = new();
    internal static readonly ConcurrentQueue<ContentDialog> Dialogs = new();
    internal static Func<ContentDialog, Task<ContentDialogResult>> Reply = Passive;
    internal static Task<ContentDialogResult> Passive(ContentDialog d) => Task.FromResult(ContentDialogResult.None);
    internal static Task<ContentDialogResult> Dialog(ContentDialog dialog)
    {
        Dialogs.Enqueue(dialog); Events.Enqueue("dialog:" + dialog.Title);
        return Reply(dialog);
    }
}

namespace Microsoft.UI.Dispatching
{
    public sealed class DispatcherQueue
    {
        public static DispatcherQueue GetForCurrentThread() => new();
        public bool TryEnqueue(Action call) { call(); return true; }
        public DispatcherQueueTimer CreateTimer() => new();
    }
    public sealed class DispatcherQueueTimer
    {
        public TimeSpan Interval { get; set; }
        public event Action<object, object> Tick { add { } remove { } }
        public void Start() => throw new InvalidOperationException("A real display countdown is outside this fixture.");
        public void Stop() { }
    }
}
namespace Microsoft.UI.Xaml
{
    public enum TextWrapping { Wrap }
    public enum HorizontalAlignment { Stretch }
    public sealed class XamlRoot { public object? Content { get; set; } }
    public class FrameworkElement
    {
        public bool IsLoaded { get; set; } = true;
        public XamlRoot? XamlRoot { get; set; }
        public Microsoft.UI.Dispatching.DispatcherQueue DispatcherQueue { get; } = new();
    }
}
namespace Microsoft.UI.Xaml.Controls
{
    public enum ContentDialogResult { None, Primary, Secondary }
    public enum ContentDialogButton { None, Primary, Close }
    public sealed class ContentDialogOpenedEventArgs { }
    public sealed class ContentDialog
    {
        public object? Title { get; set; }
        public XamlRoot? XamlRoot { get; set; }
        public object? Content { get; set; }
        public string PrimaryButtonText { get; set; } = "";
        public string SecondaryButtonText { get; set; } = "";
        public string CloseButtonText { get; set; } = "";
        public ContentDialogButton DefaultButton { get; set; }
        public event Action<ContentDialog, ContentDialogOpenedEventArgs>? Opened { add { } remove { } }
        public Task<ContentDialogResult> ShowAsync() => Probe.Dialog(this);
        public void Hide() => throw new InvalidOperationException("No real dialog is mounted.");
    }
    public sealed class TextBlock
    {
        public string Text { get; set; } = "";
        public TextWrapping TextWrapping { get; set; }
        public bool IsTextSelectionEnabled { get; set; }
    }
    public sealed class ScrollViewer { public double MaxHeight { get; set; } public object? Content { get; set; } }
    public sealed class StackPanel { public double MaxWidth { get; set; } public double Spacing { get; set; } public List<object> Children { get; } = new(); }
    public sealed class Expander { public object? Header { get; set; } public object? Content { get; set; } public HorizontalAlignment HorizontalAlignment { get; set; } }
}
namespace DeltaNFD
{
    internal static class App { internal static MainWindow? MainWindow { get; set; } }
    internal sealed class MainWindow
    {
        internal FrameworkElement? Content { get; set; }
        internal bool Available = true;
        internal int Handoffs;
        internal FrameDisplayFollowSummary? Received;
        internal string? Stamp;
        internal Func<Task<string>> Enter = () => Task.FromResult("未配置交接回执。");
        internal (bool Enabled, string Reason) GetPlayerDeskAvailability(string tag) => (tag == "frame" && Available, "帧格栏目正忙。");
        internal void RefreshFrameRecoveryNotice() => Probe.Events.Enqueue("recovery:notice");
        internal Task<string> TryEnterLowFrameAsync(FrameDisplayFollowSummary reviewed, string stamp)
        {
            Interlocked.Increment(ref Handoffs); Received = reviewed; Stamp = stamp;
            Probe.Events.Enqueue("handoff"); return Enter();
        }
    }
}
namespace DeltaNFD.Services
{
    public enum GpuSpoofApplyMode { Reboot, DeviceRestart }
    public interface IFrameService : INotifyPropertyChanged
    {
        bool GpuSpoofEnabled { get; } bool IsGpuSpoofInFrame { get; } string GpuSpoofFakeName { get; }
        string GpuSpoofRegistryPath { get; } GpuSpoofApplyMode GpuSpoofApplyMode { get; } bool FrameModeEnabled { get; }
        Task<bool?> IsPathDrivingDisplayAsync(string path); Task<OperationResult> ActivateFrameModeAsync(); Task<OperationResult> DeactivateFrameModeAsync();
        Task<IReadOnlyList<string>> GetIncompletePowerBackupsAsync(); OperationResult RebootNow();
    }
    public class RecordingFrame : IFrameService
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        public bool GpuSpoofEnabled { get; set; } public bool IsGpuSpoofInFrame { get; set; }
        public string GpuSpoofFakeName => "fixture"; public string GpuSpoofRegistryPath => "fixture";
        public GpuSpoofApplyMode GpuSpoofApplyMode { get; set; } public bool? Driving { get; set; }
        public bool FrameModeEnabled { get; private set; }
        public void SetActive(bool active) { FrameModeEnabled = active; PropertyChanged?.Invoke(this, new(nameof(FrameModeEnabled))); }
        internal int Normal, Stops;
        public Task<bool?> IsPathDrivingDisplayAsync(string path) { Probe.Events.Enqueue("risk:display"); return Task.FromResult(Driving); }
        public Task<OperationResult> ActivateFrameModeAsync() { ++Normal; SetActive(true); Probe.Events.Enqueue("normal"); return Task.FromResult(OperationResult.Ok("fixture")); }
        public Task<OperationResult> DeactivateFrameModeAsync() { ++Stops; SetActive(false); Probe.Events.Enqueue("stop"); return Task.FromResult(OperationResult.Ok("fixture")); }
        public Task<IReadOnlyList<string>> GetIncompletePowerBackupsAsync() => Task.FromResult<IReadOnlyList<string>>([]);
        public OperationResult RebootNow() => throw new InvalidOperationException("Reboot deliberately excluded from this fixture.");
    }
    public sealed partial class FrameService : RecordingFrame
    {
        private readonly SemaphoreSlim _modeTransition = new(1, 1);
        internal SemaphoreSlim TransitionForFixture => _modeTransition;
        internal FrameDisplayFollowSummary? SubmittedSummary;
        internal bool HasResolutionCallback;
        internal Task<OperationResult> ActivateFrameModeAsync(bool automatic, Func<int, int, long, Task<bool>>? confirmResolution,
            (bool Enabled, string Width, string Height)? expectedResolution, FrameDisplayFollowSummary? expectedDisplayLinks)
        {
            if (automatic || expectedResolution != expectedDisplayLinks?.ResolutionOptions) throw new InvalidOperationException("Mismatched normal UI confirmation.");
            HasResolutionCallback = confirmResolution is not null; SubmittedSummary = expectedDisplayLinks; return ActivateFrameModeAsync();
        }
    }
    internal static class ServiceLocator { internal static IFrameService Frame { get; set; } = null!; }
    internal sealed record FrameDisplayFollowSummary((bool Enabled, string Width, string Height) ResolutionOptions, string SelectionText)
    {
        internal static FrameDisplayFollowSummary Current = new((true, "1920", "1080"), "分辨率：1920 × 1080；桌面准星；ICC 校准曲线");
        internal static FrameDisplayFollowSummary Read() { Probe.Events.Enqueue("display:read"); return Current; }
    }
    internal static class LowFrameEngine
    {
        internal static string Stamp = "";
        internal static string GetConfigurationStamp() { Probe.Events.Enqueue("stamp:" + Stamp); return Stamp; }
    }
    internal static class OfflineModeGuard { internal static bool BlocksNormalAutomation { get; set; } }
    internal sealed class Settings { internal bool FrameStartupRecoveryPending { get; set; } }
    internal static class AppSettingsStore
    {
        internal static Settings Value = new(); internal static Settings Read() => Value;
        internal static void UpdateRequired(Action<Settings> update) => update(Value);
    }
    internal static class Log { internal static void Warn(string text) => Probe.Events.Enqueue("warning"); internal static void Error(string text, Exception ex) => Probe.Events.Enqueue("error"); }
    internal sealed record FrameFailureAdvice(string Title, string Explanation, string Steps);
    internal static class FrameFailureGuidance { internal static IReadOnlyList<FrameFailureAdvice> ForResult(OperationResult result) => []; }
}
namespace DeltaNFD.Native { internal static class FrameMiniWindow { internal static bool IsSupported { get; set; } = true; } }
namespace DeltaNFD.Backends
{
    internal static class BackendModules { internal const string CpuFrame = "cpu-frame"; }
    internal static class BackendJson
    {
        internal static readonly System.Text.Json.JsonSerializerOptions DefaultOptions = new()
        {
            TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),
        };
    }
}
namespace DeltaNFD.Services.Backends
{
    internal static class FrameBackendReadiness
    {
        internal static string Blocker = "";
        internal static string DescribeBlocker(bool includesGpu) { Probe.Events.Enqueue("review:check"); return Blocker; }
        internal static string[] RequiredModules(bool includesGpu) => [];
    }
    internal sealed record Attention(string Module);
    internal static class BackendAttention { internal static Attention[] Items = []; internal static Attention[] Snapshot() => Items; }
}
namespace DeltaNFD.Views
{
    internal static class BackendDialogExtensions
    {
        internal static Task<ContentDialogResult> ShowWithBackendRecoveryAsync(this ContentDialog d, bool hasReviewAction = false) => d.ShowAsync();
        internal static Task<ContentDialogResult> ShowGatedAsync(this ContentDialog d, CancellationToken ct = default) => d.ShowAsync();
    }
    internal static class BackendReviewFlow
    {
        internal static Action? Reviewed;
        internal static Task RunAsync(XamlRoot root, string[] modules) { Probe.Events.Enqueue("review:act"); Reviewed?.Invoke(); return Task.CompletedTask; }
    }
}
