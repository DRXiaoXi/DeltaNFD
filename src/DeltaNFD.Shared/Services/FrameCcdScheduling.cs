namespace DeltaNFD.Services;

internal static class FrameCcdScheduling
{
    // Treat a previously saved immediate rule as a registration for the next Frame session.
    internal static bool IsDualArmed(AppSettings settings) => settings.DualCcdArmed || settings.DualCcdImmediateEnabled;

    internal static (bool Dual, bool Single) Wanted(AppSettings settings)
    {
        if (!settings.FrameModeActive || settings.FrameStartupRecoveryPending) return (false, false);
        return Selected(settings);
    }

    internal static (bool Dual, bool Single) Selected(AppSettings settings)
    {
        var dual = IsDualArmed(settings) && settings.DualCcdFrameEnabled;
        return (dual, !dual && settings.SingleCcdExcludeCpu0Enabled);
    }

    internal static void SetDualEnabled(AppSettings settings, bool enabled)
    {
        var wasSelected = Selected(settings).Dual;
        // Retain the saved registration so the separate Frame switch stays available after disabling Dual CCD.
        settings.DualCcdArmed = enabled || IsDualArmed(settings);
        settings.DualCcdImmediateEnabled = false;
        settings.DualCcdFrameEnabled = enabled;
        if (enabled) settings.DualCcdApplyModeIndex = 1;
        if (enabled || wasSelected) settings.SingleCcdExcludeCpu0Enabled = false;
    }

    internal static void SetSingleEnabled(AppSettings settings, bool enabled)
    {
        if (enabled) SetDualEnabled(settings, false);
        settings.SingleCcdExcludeCpu0Enabled = enabled;
    }
}
