using DeltaNFD.Services;

namespace DeltaNFD.UnitTests;

public sealed class StandardFrameTests
{
    [Fact]
    public void FrameRunsInTheNormalApplication()
    {
        var app = typeof(FrameService).Assembly;
        Assert.NotNull(app.GetType("DeltaNFD.Services.FrameBackendExecution"));
        Assert.NotNull(app.GetType("DeltaNFD.Native.LightweightTray"));
        Assert.NotNull(app.GetType("DeltaNFD.Native.FrameDisplaySession"));
        foreach (var type in new[] { "Native.LowFrameHost", "Native.LowFrameHandoff", "Native.FrameMiniWindow",
            "Services.LowFrameEngine", "Services.LowFramePreference", "Native.LowFrameRun" })
            Assert.Null(app.GetType("DeltaNFD." + type));
    }

    [Fact]
    public void InterruptedSessionStillRequiresRecoveryBeforeOrdinaryResume()
    {
        var settings = new AppSettings { FsrAutoReplaceEnabled = true };
        FrameSessionState.UserSetActive(settings, true);
        FrameSessionState.BeginLaunch(settings);
        Assert.False(settings.FrameModeActive);
        Assert.True(settings.FrameStartupRecoveryPending);
        Assert.False(FrameSessionState.CanResume(settings));
        settings.FrameStartupRecoveryPending = false;
        Assert.True(FrameSessionState.CanResume(settings));
        Assert.True(settings.FsrAutoReplaceEnabled);
        FrameSessionState.UserSetActive(settings, false);
        Assert.False(FrameSessionState.CanResume(settings));
    }

    [Fact]
    public void ExplicitShutdownDoesNotReactivateAnInactiveSession()
    {
        var settings = new AppSettings();
        FrameSessionState.UserSetActive(settings, false);
        FrameSessionState.BeginShutdown(settings);
        FrameSessionState.CompleteExit(settings);
        FrameSessionState.BeginLaunch(settings);
        Assert.False(settings.FrameModeActive);
        Assert.False(settings.FrameStartupRecoveryPending);
        Assert.False(FrameSessionState.CanResume(settings));
    }
}
