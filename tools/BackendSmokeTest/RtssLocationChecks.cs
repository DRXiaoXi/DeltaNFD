using System.Text.Json;
using DeltaNFD.Backends;
using DeltaNFD.Services;

internal static class RtssLocationChecks
{
    // Checks only local preference/transport contracts. No RTSS installation, process or profile is touched.
    internal static void Run()
    {
        var id = Guid.NewGuid();
        var root = Directory.CreateTempSubdirectory("DeltaNFD-rtss-location-").FullName;
        var marker = Path.Combine(root, "isolated-test.marker");
        File.WriteAllText(marker, id.ToString("D"));
        AppDataPaths.ConfigureIsolatedDataRoot(root, id);
        var checks = 0;
        void Check(bool valid, string why) { if (!valid) throw new InvalidOperationException(why); checks++; }
        void MustFail<T>(Action action, string why) where T : Exception
        {
            try { action(); } catch (T) { checks++; return; }
            throw new InvalidOperationException(why);
        }
        var path = AppSettingsStore.DefaultPath;
        try
        {
            var ready = new BackendReady(Convert.ToBase64String(new byte[32]), BackendModules.Procman, "0.9603.0", 0, 1, 1,
                Path.Combine(root, "backend.exe"), new string('a', 64));
            JsonElement Encode(BackendReady r) => JsonSerializer.SerializeToElement(r, BackendJson.SerializerOptions);
            Check(!Encode(ready).TryGetProperty("rtssLocationVersion", out _) && BackendMessages.ParseReady(Encode(ready)).RtssLocationVersion == 0, "old handshake means no location capability");
            Check(BackendMessages.ParseReady(Encode(ready with { RtssLocationVersion = 1 })).RtssLocationVersion == 1, "the Procman executor explicitly supports location selection");
            MustFail<BackendContractException>(() => BackendMessages.ParseReady(Encode(ready with { Module = BackendModules.System, RtssLocationVersion = 1 })), "another module cannot advertise this capability");
            MustFail<BackendContractException>(() => BackendMessages.ParseReady(Encode(ready with { RtssLocationVersion = 2 })), "unknown location version must fail");
            Check(BackendModules.All[BackendModules.Procman].Commands.Contains(BackendCommands.ProcmanRtssLocate) &&
                BackendModules.IsReadOnly(BackendModules.Procman, BackendCommands.ProcmanRtssLocate) && !BackendModules.RequiresWriteIntent(BackendModules.Procman, BackendCommands.ProcmanRtssLocate), "picking a path is a read-only request");
            Check(RtssLocationPreference.ReadSettings().RtssDirectoryOverride == "" && !File.Exists(path), "absent preference does not write settings");

            const string sentinel = "fixture-background";
            var first = Path.Combine(root, "带空格的 第一套");
            var second = Path.Combine(root, "第二套");
            AppSettingsStore.UpdateRequired(s => { s.BackgroundPath = sentinel; s.RtssManagement = new(false, 144, RtssLimiterMode.BackEdgeSync); });
            RtssLocationPreference.Change("", first);
            var s = RtssLocationPreference.ReadSettings();
            Check(s.RtssDirectoryOverride == first && s.EffectiveRtssManagement.Fps == 144 && !s.EffectiveRtssManagement.Enabled, "the selected location round-trips, disabled");
            MustFail<IOException>(() => RtssLocationPreference.Change("", second), "stale choice cannot overwrite first");
            MustFail<ArgumentException>(() => RtssLocationPreference.Change(first, ""), "an empty lookup result is not a request to clear");
            foreach (var invalid in new[] { "relative", @"\\shared\RTSS", @"C:\", @"C:\RTSS:stream", @"C:\a\..\b", @"\\?\C:\rtss" })
                MustFail<ArgumentException>(() => RtssLocationPreference.Change(first, invalid), "noncanonical saved location: " + invalid);
            Check(RtssLocationPreference.ReadSettings().RtssDirectoryOverride == first, "failure leaves first selected");
            AppSettingsStore.UpdateRequired(p => p.EffectiveRtssManagement = new(true, 165, RtssLimiterMode.NvidiaReflex));
            s = RtssLocationPreference.ReadSettings();
            Check(s.RtssManagement.Enabled == false && s.EffectiveRtssManagement.Enabled && s.EffectiveRtssManagement.Fps == 165, "an old backend sees automatic management disabled");
            MustFail<InvalidOperationException>(() => RtssLocationPreference.Change(first, null), "an active management lease is not carried to the automatic location");
            AppSettingsStore.UpdateRequired(p => p.EffectiveRtssManagement = p.EffectiveRtssManagement with { Enabled = false });
            var evidence = Path.Combine(root, "official-backend-unconfirmed", "procman.json");
            Directory.CreateDirectory(Path.GetDirectoryName(evidence)!);
            File.WriteAllText(evidence, "synthetic-unresolved-operation");
            var before = File.ReadAllBytes(path);
            MustFail<InvalidOperationException>(() => RtssLocationPreference.Change(first, second), "pending action preserves its target");
            Check(File.ReadAllBytes(path).SequenceEqual(before) && File.ReadAllText(evidence) == "synthetic-unresolved-operation", "not even a partial preferences write during a pending action");
            File.Delete(evidence); // created just above inside this session's unique marked data root
            RtssLocationPreference.Change(first, second);
            Check(RtssLocationPreference.ReadSettings().RtssDirectoryOverride == second, "changing between two explicit installations");
            RtssLocationPreference.Change(second, null);
            s = RtssLocationPreference.ReadSettings();
            Check(s.RtssDirectoryOverride == "" && s.RtssManualManagement is null && !s.EffectiveRtssManagement.Enabled && s.EffectiveRtssManagement.Fps == 144 && s.BackgroundPath == sentinel, "reset only the override, preserve the automatic profile and unrelated settings");
            Check(!Directory.Exists(first) && !Directory.Exists(second), "location preference never creates third-party directories");
            File.WriteAllText(path, "{\"RtssDirectoryOverride\":null}");
            MustFail<InvalidDataException>(() => RtssLocationPreference.ReadSettings(), "explicit null is not a request to enable the legacy automatic target");
            MustFail<InvalidDataException>(() => RtssLocationPreference.Change("", first), "unreadable original preference cannot be overwritten");
            File.WriteAllText(path, "{broken-settings");
            MustFail<JsonException>(() => RtssLocationPreference.Change("", first), "malformed settings must not reset the target");
            Check(File.ReadAllText(path) == "{broken-settings", "original malformed bytes untouched");
            Console.WriteLine($"RTSS location passed: {checks} checks (isolated preferences and pure protocol).");
        }
        finally
        {
            if (Path.GetFileName(root).StartsWith("DeltaNFD-rtss-location-", StringComparison.Ordinal) && File.ReadAllText(marker) == id.ToString("D") &&
                Path.GetFullPath(Path.GetDirectoryName(root)!).Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())), StringComparison.OrdinalIgnoreCase))
                Directory.Delete(root, recursive: true);
        }
    }
}
