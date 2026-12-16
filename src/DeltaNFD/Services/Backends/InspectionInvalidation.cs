using DeltaNFD.Backends;

namespace DeltaNFD.Services.Backends;

internal static class InspectionInvalidation
{
    internal static void AfterCommand(string command, object args)
    {
        if (!BackendModules.IsAllowed(BackendModules.System, command) || !BackendModules.IsMutating(BackendModules.System, command)) return;
        LowMemoryHealthCache.Invalidate();
        if (command == BackendCommands.SystemBxRestoreAll) { OptimizationScan.Invalidate(); return; }
        var data = args is System.Text.Json.JsonElement je
            ? je
            : System.Text.Json.JsonSerializer.SerializeToElement(args, BackendJson.SerializerOptions.GetTypeInfo(args.GetType()));
        if (command is BackendCommands.SystemBxApply or BackendCommands.SystemBxGearApply)
        {
            if (data.TryGetProperty("sectionId", out var section) && data.TryGetProperty("name", out var name))
                OptimizationScan.ForgetItem(section.GetString() ?? "", name.GetString() ?? "");
        }
        if (command == BackendCommands.SystemBxServiceGroupApply) OptimizationScan.ForgetGroups();
        if (command is BackendCommands.SystemTweaksApply or BackendCommands.SystemTweaksRestore or BackendCommands.SystemLowMemoryApply)
        {
            // These aliases share native state with the basic/UP entries.
            OptimizationScan.ForgetItem("basic", "setsaccel");
            OptimizationScan.ForgetItem("basic", "HAGS");
            OptimizationScan.ForgetItem("basic", "Sysmain");
            OptimizationScan.ForgetTweaks();
        }
        SystemInspectionCache.Invalidate();
    }
}
