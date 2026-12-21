using System.IO.Compression;
using System.Security.Cryptography;
using DeltaNFD.Services;
using Xunit;

namespace DeltaNFD.UnitTests.Services;

public sealed class RuntimeAssetDownloaderTests
{
    [Theory]
    [InlineData("https://download.microsoft.com/download/8/B/4/vcredist_x64.EXE", true)]
    [InlineData("https://download.visualstudio.microsoft.com/download/pr/10912041/vcredist_x64.exe", true)]
    [InlineData("https://aka.ms/vs/17/release/vc_redist.x64.exe", true)]
    [InlineData("https://deltaxiaoxi.xin/runtime-packs/Vc14Baseline14.44/vc_redist.x64.exe", true)]
    [InlineData("https://github.com/DRXiaoXi/DeltaNFD/releases/download/runtime-packs-v1/a.exe", true)]
    [InlineData("http://download.microsoft.com/vcredist.exe", false)]
    [InlineData("https://evil.example.com/vcredist.exe", false)]
    [InlineData("https://127.0.0.1/vcredist.exe", false)]
    [InlineData("https://download.microsoft.com.evil.com/vcredist.exe", false)]
    public void DownloadAllowlistEnforcesHttpsAndTrustedHosts(string url, bool expected)
    {
        Assert.Equal(expected, RuntimeAssetDownloader.IsAllowedDownloadUri(new Uri(url)));
    }

    [Fact]
    public void PinnedCatalogHasExactOfficialMicrosoftUrlsAndSha256()
    {
        var v144 = RuntimeAssetDownloader.GetPinnedFiles(RuntimeAssetPackKind.Vc14Baseline144);
        var v152 = RuntimeAssetDownloader.GetPinnedFiles(RuntimeAssetPackKind.Vc14Baseline152);
        var cpp = RuntimeAssetDownloader.GetPinnedFiles(RuntimeAssetPackKind.RuntimeCppOfficial);

        Assert.Equal(2, v144.Count);
        Assert.Equal(2, v152.Count);
        Assert.Equal(10, cpp.Count);
        Assert.All(v144.Concat(v152), f => Assert.StartsWith("https://download.visualstudio.microsoft.com/download/pr/", f.Urls[0], StringComparison.Ordinal));
        Assert.StartsWith("https://download.microsoft.com/", RuntimeAssetDownloader.DirectXRedistUrl, StringComparison.Ordinal);

        foreach (var file in v144.Concat(v152).Concat(cpp))
        {
            Assert.True(file.ExpectedBytes > 0);
            Assert.Equal(64, file.ExpectedSha256.Length);
            Assert.All(file.Urls, u => Assert.True(RuntimeAssetDownloader.IsAllowedDownloadUri(new Uri(u)), u));
        }

        var dx = RuntimeAssetDownloader.LoadDirectXRepairCatalog();
        Assert.Equal(182, dx.Count);
        Assert.All(dx, entry =>
        {
            Assert.True(entry.Length > 0);
            Assert.Equal(64, entry.Sha256.Length);
            Assert.False(entry.OsManaged);
        });

        var mar2009 = DirectXCabExtractor.ChronologicalKey("Mar2009_XAudio_x64.cab");
        var aug2009 = DirectXCabExtractor.ChronologicalKey("Aug2009_XAudio_x64.cab");
        var jun2010 = DirectXCabExtractor.ChronologicalKey("Jun2010_XAudio_x64.cab");
        Assert.True(mar2009.CompareTo(aug2009) < 0);
        Assert.True(aug2009.CompareTo(jun2010) < 0);
    }

    [Fact]
    public async Task LiveDirectXRedistExtractsAndVerifiesAll182DllsWhenProvided()
    {
        var redist = Environment.GetEnvironmentVariable("DELTANFD_LIVE_DX_REDIST");
        if (string.IsNullOrWhiteSpace(redist) || !File.Exists(redist)) return;

        var tmp = Path.Combine(Path.GetTempPath(), "deltanfd-dx-e2e-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            var dxOut = Path.Combine(tmp, "DirectXRepair");
            var (ok, msg) = await RuntimeAssetDownloader.ExtractAndVerifyDirectXFromRedistAsync(redist, dxOut);
            Assert.True(ok, msg);

            var status = RuntimeAssetDownloader.InspectPack(
                RuntimeAssetPackKind.DirectXRepair,
                Path.Combine(tmp, "empty-bundled"),
                tmp);
            Assert.Equal(RuntimeAssetAvailability.Cached, status.Availability);
            Assert.Equal(182, status.VerifiedFileCount);
            Assert.Equal(182, status.RequiredFileCount);
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
    }

    [Fact]
    public void OfflineArchiveImportRejectsZipSlipAndTamperedPinnedFiles()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "deltanfd-rt-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            var cache = Path.Combine(tmp, "cache");
            var traversalZip = Path.Combine(tmp, "traversal.zip");
            using (var z = ZipFile.Open(traversalZip, ZipArchiveMode.Create))
            {
                var entry = z.CreateEntry("DirectXRepair/../escape.dll");
                using var w = new StreamWriter(entry.Open());
                w.Write("bad");
            }
            var (ok1, msg1, count1) = RuntimeAssetDownloader.ImportOfflineArchive(traversalZip, cache);
            Assert.False(ok1);
            Assert.Contains("非法路径", msg1);
            Assert.Equal(0, count1);

            var tamperedZip = Path.Combine(tmp, "tampered.zip");
            using (var z = ZipFile.Open(tamperedZip, ZipArchiveMode.Create))
            {
                var entry = z.CreateEntry("Assets/Vc14Baseline14.44/vc_redist.x64.exe");
                using var s = entry.Open();
                s.Write(new byte[] { 1, 2, 3, 4 });
            }
            var (ok2, msg2, _) = RuntimeAssetDownloader.ImportOfflineArchive(tamperedZip, cache);
            Assert.False(ok2);
            Assert.Contains("SHA-256", msg2);

            // Tampered DirectX catalog DLL must ALSO be rejected during offline archive import.
            var tamperedDxZip = Path.Combine(tmp, "tampered-dx.zip");
            using (var z = ZipFile.Open(tamperedDxZip, ZipArchiveMode.Create))
            {
                var entry = z.CreateEntry("Assets/DirectXRepair/x64/d3dx9_43.dll");
                using var s = entry.Open();
                s.Write(SHA256.HashData("demo"u8));
            }
            var (okDx, msgDx, countDx) = RuntimeAssetDownloader.ImportOfflineArchive(tamperedDxZip, cache);
            Assert.False(okDx);
            Assert.Contains("SHA-256", msgDx);
            Assert.Equal(0, countDx);

            var goodZip = Path.Combine(tmp, "good.zip");
            using (var z = ZipFile.Open(goodZip, ZipArchiveMode.Create))
            {
                var entry = z.CreateEntry("Assets/DirectXRepair/x64/readme.txt");
                using var s = entry.Open();
                s.Write(SHA256.HashData("demo"u8));
            }
            var (ok3, _, count3) = RuntimeAssetDownloader.ImportOfflineArchive(goodZip, cache);
            Assert.True(ok3);
            Assert.Equal(1, count3);
            Assert.True(File.Exists(Path.Combine(cache, "DirectXRepair", "x64", "readme.txt")));

            // Incomplete DirectX cache (0 verified DLLs out of 182) must NOT be reported as ready.
            var partialStatus = RuntimeAssetDownloader.InspectPack(RuntimeAssetPackKind.DirectXRepair, Path.Combine(tmp, "empty-bundled"), cache);
            Assert.Equal(RuntimeAssetAvailability.Missing, partialStatus.Availability);
            Assert.Equal(182, partialStatus.RequiredFileCount);

            var (cleared, _) = RuntimeAssetDownloader.ClearCache(cache);
            Assert.True(cleared);
            Assert.False(Directory.Exists(cache));
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
    }
}
