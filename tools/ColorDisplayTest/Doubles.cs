// This project excludes the Windows display implementation. No native display call is linked.
using DeltaNFD.Native;
namespace DeltaNFD.Services
{
    internal static class AppDataPaths { internal static string Root = null!; }
    internal static class OfflineModeGuard { internal static bool BlocksNormalAutomation; }
    internal sealed record Settings(bool FrameModeActive);
    internal static class AppSettingsStore { internal static bool Frame; internal static Settings ReadRequired() => new(Frame); }
    internal static class Log { internal static void Warn(string msg) { } }
}
namespace DeltaNFD.Native
{
    internal enum FrameDisplayState { Idle, Preview, Kept, RestorePending }
    internal sealed record FrameDisplayReply(bool Success, FrameDisplayState State, string Message);
}
namespace DeltaNFD.DisplayTools
{
    internal static class DesktopReticle
    {
        internal static bool HasLiveWindow, Fail; internal static int Stops;
        internal static (bool Success,string Message) SetFrameActive(bool active, ReticleStyle? expectedStyle = null)
        {
            if (!active) Stops++;
            if (Fail) return (false, "reticle-failed");
            // No native window in this project. Accept only the style supplied by the admitted frame selection.
            HasLiveWindow = active && expectedStyle is not null;
            return (true, "");
        }
        internal static (bool Success,string Message) Shutdown() => SetFrameActive(false);
    }
    internal static class ScreenResolution
    {
        internal static bool HasOutstanding, IsFrameOwned; internal static int Writes;
        internal static Action? BeforeRestore;
        internal static Task<FrameDisplayReply> RestoreAllAsync() => Clean(true);
        internal static Task<FrameDisplayReply> RestoreFrameAsync() => Clean(IsFrameOwned);
        private static Task<FrameDisplayReply> Clean(bool doRestore) { if (HasOutstanding && doRestore) { BeforeRestore?.Invoke(); HasOutstanding=IsFrameOwned=false; Writes++; } return Task.FromResult(new FrameDisplayReply(true,FrameDisplayState.Idle,"")); }
    }
}
namespace DeltaNFD.DisplayNative
{
    internal sealed class WindowsSdrDisplay : ISdrDisplay
    {
        internal static string Id=new('A',64), Guard=new('B',64); internal static bool DisplayAvailable=true, DriverReject;
        internal static ushort[] Ramp=Curve(1); internal static int Reads,Writes; internal static Action? BeforeSet;
        internal static ushort[] Curve(double power) => Enumerable.Range(0,768).Select(i=>(ushort)Math.Round(Math.Pow((i%256)/255d,power)*65535)).ToArray();
        public SdrSample Read() { ++Reads; if(!DisplayAvailable) throw new InvalidOperationException("fixture HDR/unavailable"); return new(new(Id,Guard,"fixture-GDI","可撤回测试屏"), (ushort[])Ramp.Clone()); }
        public SdrWriteResult SetChecked(SdrSample expected, ushort[] wanted)
        { BeforeSet?.Invoke(); if (!Read().Matches(expected)) return new(false,false,"fixture changed"); Writes++; if (DriverReject) return new(true,false,"fixture reject"); Ramp=(ushort[])wanted.Clone(); return new(true,true,""); }
    }
}
