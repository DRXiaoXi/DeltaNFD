using DeltaNFD.Backends;
using DeltaNFD.Execution.Procman;
using DeltaNFD.Services;
using DeltaNFD.Services.Backends;

internal static class RtssBackgroundChecks
{
    internal static async Task RunAsync()
    {
        var id = Guid.NewGuid();
        var root = Path.Combine(Path.GetTempPath(), "DeltaNFD-rtss-background-" + id.ToString("N"));
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "isolated-test.marker"), id.ToString("D"));
        AppDataPaths.ConfigureIsolatedDataRoot(root, id);
        try
        {
            var installation = new RtssInstallation(Path.Combine(root, "RTSS"), "7.3.5");
            Directory.CreateDirectory(installation.Profiles);
            const string original = "[Framerate]\r\nLimit=120\r\nLimitDenominator=1\r\nLimitTime=0\r\nSyncLimiter=0\r\n[Other]\r\nKeep=1\r\n";
            File.WriteAllText(installation.Profile, original);
            var backupRoot = Path.Combine(root, "backups");
            var evidence = BackendEvidenceFiles.UnconfirmedPath(BackendModules.Procman);
            var checks = 0;
            void Check(bool condition, string description)
            {
                if (!condition) throw new InvalidOperationException(description);
                checks++;
            }

            var reads = 0;
            var starts = 0;
            var reloads = 0;
            Action? beforeCommit = null;
            RtssServerIdentity? server = new(42, 123);
            var service = new RtssFrameLimiterService(() => { reads++; return installation; },
                _ => new Reload(() => reloads++), backupRoot, () => false,
                _ => beforeCommit?.Invoke(), readServer: _ => server,
                startServer: _ => starts++, serverReady: () => true);
            RtssBackgroundMaintenance Worker() => new(() => service);

            var worker = Worker();
            await worker.CheckWhenDueAsync(id, CancellationToken.None);
            Check(worker.Status is null && reads == 0, "a disabled preference does not access RTSS");

            AppSettingsStore.UpdateRequired(s => s.RtssManagement = new(true, 144, RtssLimiterMode.FrontEdgeSync));
            beforeCommit = () =>
            {
                var cookie = File.ReadAllText(evidence);
                Check(cookie.Contains("\"Phase\":\"intent\"") && cookie.Contains(id.ToString("D")), "write intent precedes profile replacement");
            };
            worker = Worker();
            await worker.CheckWhenDueAsync(id, CancellationToken.None);
            var profile = new RtssFrameLimiterProfile(File.ReadAllBytes(installation.Profile));
            Check(profile.Fps == 144 && profile.Mode == RtssLimiterMode.FrontEdgeSync && reloads == 1, "backend restores the saved profile and reloads RTSS");
            Check(worker.Status?.Profile?.Fps == 144 && !File.Exists(evidence), "verified write clears execution intent and publishes the profile");
            var previousReads = reads;
            await worker.CheckWhenDueAsync(id, CancellationToken.None);
            Check(reads == previousReads && reloads == 1, "backend poll interval is enforced");
            Check(File.ReadAllText(Directory.GetFiles(backupRoot, "*.bak").Single()) == original
                && File.ReadAllText(installation.Profile).Contains("Keep=1"), "backup and unrelated profile keys remain intact");

            File.WriteAllText(evidence, "{}");
            server = null;
            worker = Worker();
            await worker.CheckWhenDueAsync(id, CancellationToken.None);
            Check(starts == 0 && reads == previousReads && worker.Status?.Message.Contains("待核对") == true
                && File.ReadAllText(evidence) == "{}", "existing operation evidence blocks the backend without overwriting it");
            File.Delete(evidence);
            await Worker().CheckWhenDueAsync(id, CancellationToken.None);
            Check(starts == 1 && reloads == 1 && !File.Exists(evidence), "a missing server can be started by the session without GUI polling");

            using var cancel = new CancellationTokenSource();
            beforeCommit = cancel.Cancel;
            server = new(43, 124);
            AppSettingsStore.UpdateRequired(s => s.RtssManagement = new(true, 160, RtssLimiterMode.Async));
            await Worker().CheckWhenDueAsync(id, cancel.Token);
            profile = new RtssFrameLimiterProfile(File.ReadAllBytes(installation.Profile));
            Check(profile.Fps == 144 && reloads == 1 && !File.Exists(evidence), "arriving host work cancels the pre-commit operation cleanly");

            Console.WriteLine($"RTSS background passed: {checks} checks using an isolated profile and fake RTSS.");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private sealed class Reload(Action request) : IRtssProfileReload
    {
        public void Request() => request();
        public void Dispose() { }
    }
}
