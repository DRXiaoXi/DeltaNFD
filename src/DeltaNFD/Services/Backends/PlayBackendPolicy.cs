using DeltaNFD.Backends;

namespace DeltaNFD.Services.Backends;

/// <summary>Only the automation pair may stay resident. Recovery is short-lived and retains the normal gates.</summary>
internal static class PlayBackendPolicy
{
    private static readonly AsyncLocal<Recovery?> Scope = new();

    internal static bool Retained(string module) => module is BackendModules.CpuFrame or BackendModules.Procman;

    internal static void Check(string module)
    {
        if (!PageBackendSessions.Manager.Reduced || Retained(module) || BackendOperationGate.HasControl()) return;
        var scope = Scope.Value;
        if (scope != null && scope.Module == module && scope.Active) return;
        throw new PageBackendUnavailableException(PageBackendSessionManager.PauseReason);
    }

    internal static IDisposable FinishRestore(string module)
    {
        var scope = new Recovery(module, Scope.Value);
        Scope.Value = scope;
        return scope;
    }

    private sealed class Recovery(string module, Recovery? previous) : IDisposable
    {
        internal string Module => module;
        internal volatile bool Active = true;
        public void Dispose()
        {
            Active = false;
            if (ReferenceEquals(Scope.Value, this)) Scope.Value = previous;
        }
    }
}
