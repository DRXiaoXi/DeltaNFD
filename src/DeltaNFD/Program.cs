using System.Runtime.CompilerServices;
using DeltaNFD.Native;

namespace DeltaNFD;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        // A retired child invocation must never start a second full application.
        if (args.Length > 0 && args[0] == "--frame-lite-handoff") return;

        InitializeAppSdk(); // preserve the original initialization on all pre-existing launch paths
        if (args is [FrameDisplaySession.Argument]) { RunDisplayHelper(); return; }
        if (LightweightTray.ShouldLaunchUi(args)) StartWinUi();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void InitializeAppSdk()
    {
#if DELTANFD_LATE_WINAPPSDK
        // Call the SDK's own initializer unchanged (including its PID-bound base directory).
        // Other packaging modes retain the SDK's normal module initializer.
        Microsoft.Windows.Foundation.UndockedRegFreeWinRTCS.AutoInitialize.AccessWindowsAppSDK();
#endif
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RunDisplayHelper() => Environment.ExitCode = new FrameDisplaySession(DisplayTools.RecordedDisplay.Create())
        .RunAsync(Console.In, Console.Out).GetAwaiter().GetResult();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void StartWinUi()
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();
        Microsoft.UI.Xaml.Application.Start(p =>
        {
            var dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
            SynchronizationContext.SetSynchronizationContext(new Microsoft.UI.Dispatching.DispatcherQueueSynchronizationContext(dispatcher));
            _ = new App();
        });
    }
}
