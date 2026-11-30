// No filesystem, product process or Windows UI is used by this test.
namespace Microsoft.UI.Xaml { public sealed class RoutedEventArgs : EventArgs { } }
namespace Microsoft.UI.Xaml.Navigation { public sealed record NavigationEventArgs(Type SourcePageType); }
namespace Microsoft.UI.Xaml.Controls
{
    public enum ContentDialogResult { None, Primary, Secondary }
    public enum ContentDialogButton { None, Close }
    public sealed class ContentDialog
    {
        public object? XamlRoot { get; set; }
        public string? Title { get; set; } public string? Content { get; set; }
        public string? PrimaryButtonText { get; set; } public string? SecondaryButtonText { get; set; } public string? CloseButtonText { get; set; }
        public ContentDialogButton DefaultButton { get; set; }
        public static Func<ContentDialog, Task<ContentDialogResult>> Prompt = _ => Task.FromResult(ContentDialogResult.None);
        public Task<ContentDialogResult> ShowWithBackendRecoveryAsync() => Prompt(this);
    }
}
namespace WinRT.Interop { public static class WindowNative { public static nint GetWindowHandle(object _) => 0; } }
namespace DeltaNFD.Native { public static class FolderPickerDialog { public static string? Path; public static string? Pick(nint _, object? unused) => Path; } }
namespace DeltaNFD.Views
{
    public sealed class SettingsPage { }
    public sealed class DashboardPage { public SampleHome ViewModel { get; } = new(); }
    public sealed class SampleHome { public int Invalidations; public void OnPlayerDeskDirectoryChanged() => Invalidations++; }
}
namespace DeltaNFD.Services
{
    public sealed record GameTarget(long Generation, bool IsCustom);
    public sealed class FakeTarget
    {
        public GameTarget Current { get; private set; } = new(1, false); public bool IsCustom => Current.IsCustom;
        public event Action<GameTarget>? Changed;
        public int Holds; public void Switch(bool custom) { Current = new(Current.Generation+1, custom); Changed?.Invoke(Current); }
        public IDisposable BeginOperation() { Holds++; return new Release(()=>Holds--); }
        private sealed class Release(Action done) : IDisposable { public void Dispose()=>done(); }
    }
    public static class ServiceLocator { public static FakeTarget GameTarget = new(); }
    public static class Log { public static void Warn(string _) { } }
    public static class OfflineModeGuard { public static bool BlocksNormalAutomation; }
    public static class DeltaForceLocator { public static Func<string[]> Read = ()=>[]; public static string[] FindAllRoots() => Read(); }
}
namespace DeltaNFD
{
    using DeltaNFD.Views;
    using Microsoft.UI.Xaml.Navigation;
    public sealed class TestFrame
    {
        public object? XamlRoot => null; public object Content { get; private set; } = new DashboardPage();
        public event Action<object,NavigationEventArgs>? Navigated;
        public void Go(object next) { Content=next; Navigated?.Invoke(this,new(next.GetType())); }
    }
    public sealed class TestBar { public bool IsOpen, IsEnabled; public string Title = ""; }
    public sealed class TestDispatcher { public bool TryEnqueue(Action a) { a(); return true; } }
    public sealed partial class MainWindow
    {
        public TestFrame ContentFrame = new(); public TestBar PlayerDirectoryNotice = new(); public TestDispatcher DispatcherQueue = new();
        public event EventHandler? Closed; public (string Title,string Detail)? LastError;
        public int ManualPicks; public List<string?> Searches = new(); public Action? WhenPicking;
        private void ReportPageOperationResult(string title, string detail) => LastError=(title,detail);
        private Task RunManualGameDirectoryPickAsync() { ManualPicks++; WhenPicking?.Invoke(); return Task.CompletedTask; }
        private Task RunGameDirectorySearchAsync(string? path) { Searches.Add(path); return Task.CompletedTask; }
        public Task Startup() => EnsureGameDirectoryOnStartupAsync(); public Task CurrentRead=>_deskDirectoryRead;
        public Task Read() => RequestDirectoryInventory(); public Task Pick(bool search) => PlayerPickDirectoryAsync(search);
        public void Later()=>PlayerDirectoryLater_Click(this,new()); public void Close()=>Closed?.Invoke(this,EventArgs.Empty);
    }
}
