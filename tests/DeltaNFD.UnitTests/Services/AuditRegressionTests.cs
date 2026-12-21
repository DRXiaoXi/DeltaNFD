using System.IO.Compression;
using System.Security.Cryptography;
using DeltaNFD.Inspection;
using DeltaNFD.Services;

namespace DeltaNFD.UnitTests.Services;

public sealed class AuditRegressionTests
{
    [Fact]
    public void OfflineCommitRollsBackEarlierReplacementOnDirectoryConflict()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var cache = Path.Combine(dir.FullName, "cache");
            var first = Path.Combine(cache, "DirectXRepair/x64/readme.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(first)!);
            File.WriteAllText(first, "old");
            Directory.CreateDirectory(Path.Combine(cache, "DirectXRepair/x86/readme.txt"));
            var path = Path.Combine(dir.FullName, "input.zip");
            using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
                foreach (var arch in new[] { "x64", "x86" })
                {
                    using var entry = archive.CreateEntry($"DirectXRepair/{arch}/readme.txt").Open();
                    entry.Write("new"u8);
                }
            var result = RuntimeAssetDownloader.ImportOfflineArchive(path, cache);
            Assert.False(result.Success);
            Assert.Equal("old", File.ReadAllText(first));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void SettingsSnapshotsAndDamagedFilesAreIsolated()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "settings.json");
            Assert.True(AppSettings.Save(path, new AppSettings()));
            AppSettingsStore.Read(path).TimerIgnoreExtraProcesses.Add("test.exe");
            Assert.Empty(AppSettingsStore.Read(path).TimerIgnoreExtraProcesses);
            File.WriteAllText(path, "{");
            Assert.Throws<IOException>(() => AppSettingsStore.Update(path, s => s.FrameModeActive = true));
            Assert.Equal("{", File.ReadAllText(path));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void GameObservationStateConnectionPauseDisposeNotifiesAndRestoresFallback()
    {
        var state = new GameObservationState(
            _ => Task.CompletedTask,
            _ => Task.CompletedTask,
            () => false);

        var notifyCount = 0;
        state.Changed += () => Interlocked.Increment(ref notifyCount);

        Assert.True(state.CanUseReadOnlyFallback);
        using (var pause = state.PauseConnections())
        {
            Assert.False(state.CanUseReadOnlyFallback);
            // Disposing inside using block must notify listeners so DeltaObservationFallback resumes.
        }

        Assert.True(state.CanUseReadOnlyFallback);
        Assert.True(Volatile.Read(ref notifyCount) >= 1);
    }

    [Fact]
    public void AppSettingsStoreAllowsConcurrentReadWithDeleteShareDuringAtomicSave()
    {
        var dir = Path.Combine(Path.GetTempPath(), "deltanfd-settings-share-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "settings.json");
            var initial = new AppSettings { AutoUpdateCheckEnabled = false };
            Assert.True(AppSettings.Save(path, initial));

            // Hold an open reader with ReadWrite | Delete share (same as AppSettings.OpenReadShared)
            // while performing an atomic save replacement.
            using (var concurrentReader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                var updated = new AppSettings { AutoUpdateCheckEnabled = true };
                Assert.True(AppSettings.Save(path, updated));
                Assert.True(concurrentReader.Length > 0);
            }

            var loaded = AppSettingsStore.ReadRequired(path);
            Assert.True(loaded.AutoUpdateCheckEnabled);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void UpdateServiceNormalizePopulatesInternalManifestUrlsWhenOnlyManifestUrlsConfigured()
    {
        var custom = new UpdateConfig
        {
            ManifestUrls = ["https://mirror.example.com/updates/update.json"],
            InternalManifestUrls = [],
        };

        var normalized = UpdateService.Normalize(custom);

        Assert.NotEmpty(normalized.ManifestUrls);
        Assert.NotEmpty(normalized.InternalManifestUrls);
        Assert.Contains(normalized.InternalManifestUrls, u => u.Contains("internal", StringComparison.OrdinalIgnoreCase) || u.Contains("releases", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void OfflineArchiveImportIsAtomicWhenLaterEntryFailsSha256()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "deltanfd-rt-atomic-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            var cache = Path.Combine(tmp, "cache");
            var zipPath = Path.Combine(tmp, "partial-tampered.zip");
            using (var z = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                var first = z.CreateEntry("Assets/DirectXRepair/x64/readme.txt");
                using (var s = first.Open()) s.Write("valid-first-entry"u8);

                var second = z.CreateEntry("Assets/DirectXRepair/x64/d3dx9_43.dll");
                using (var s = second.Open()) s.Write(SHA256.HashData("tampered"u8));
            }

            var (ok, msg, count) = RuntimeAssetDownloader.ImportOfflineArchive(zipPath, cache);
            Assert.False(ok);
            Assert.Contains("SHA-256", msg);
            Assert.Equal(0, count);
            Assert.False(File.Exists(Path.Combine(cache, "DirectXRepair", "x64", "readme.txt")));
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
    }

    [Fact]
    public void DirectXWorkRootPrefersPureAsciiPathForNonAsciiUserFolder()
    {
        var nonAsciiParent = Path.Combine(Path.GetTempPath(), "deltanfd-用户中文路径-" + Guid.NewGuid().ToString("N"));
        var workRoot = RuntimeAssetDownloader.CreateAsciiSafeWorkRoot(nonAsciiParent);
        try
        {
            Assert.True(Directory.Exists(workRoot));
            Assert.All(workRoot, ch => Assert.True(ch <= 0x7F, $"Expected pure ASCII path for DirectX /T:, got '{workRoot}'"));
        }
        finally
        {
            try { if (Directory.Exists(workRoot)) Directory.Delete(workRoot, recursive: true); } catch { }
            try { if (Directory.Exists(nonAsciiParent)) Directory.Delete(nonAsciiParent, recursive: true); } catch { }
        }
    }

    [Theory]
    [InlineData("Microsoft Visual C++ 2022 X64 Minimum Runtime - 14.52.37029", "14.52.37029", Vc14Severity.Evaluation)]
    [InlineData("Microsoft Visual C++ 2022 X64 Minimum Runtime - 14.51.0", "14.51.0", Vc14Severity.Evaluation)]
    [InlineData("Microsoft Visual C++ 2022 X64 Minimum Runtime - 14.50.0", "14.50.0", Vc14Severity.Evaluation)]
    [InlineData("Microsoft Visual C++ 2022 X64 Minimum Runtime - 14.44.35211", "14.44.35211", Vc14Severity.Normal)]
    public void Vc14CatalogClassifies1452ByVersionWithoutNameFallback(string name, string version, Vc14Severity expected)
    {
        Assert.Equal(expected, Vc14CatalogInspection.Classify(name, version));
    }

    [Fact]
    public void HpetHardwareOrdinalOrderMatchesRustByteOrder()
    {
        string[] values = [@"ACPI\PNP0103", "*PNP0103", @"ACPI\VEN_PNP&DEV_0103"];
        var ordered = values.Select(v => v.ToUpperInvariant()).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(["*PNP0103", @"ACPI\PNP0103", @"ACPI\VEN_PNP&DEV_0103"], ordered);
    }
}
