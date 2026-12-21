using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeltaNFD.Services;

public enum RuntimeAssetPackKind
{
    Vc14Baseline144,
    Vc14Baseline152,
    RuntimeCppOfficial,
    DirectXRepair,
    Vc14FileRepair144,
    Vc14FileRepair152,
}

public enum RuntimeAssetAvailability
{
    Missing,
    Bundled,
    Cached,
}

public sealed record RuntimeAssetFileSpec(
    string RelativePath,
    long ExpectedBytes,
    string ExpectedSha256,
    IReadOnlyList<string> Urls);

public sealed record RuntimeAssetPackStatus(
    RuntimeAssetPackKind Kind,
    string FolderName,
    string DisplayName,
    RuntimeAssetAvailability Availability,
    string ResolvedDirectory,
    int VerifiedFileCount,
    int RequiredFileCount,
    long SizeBytes);

/// <summary>
/// Manages on-demand verified downloads and local offline archive imports for large runtime repair payloads.
/// Never initiates network activity unless explicitly triggered by user action.
/// </summary>
public static class RuntimeAssetDownloader
{
    private const long MaxSingleFileBytes = 128L * 1024 * 1024;
    private const long MaxArchiveBytes = 600L * 1024 * 1024;
    private const long MaxImportUncompressedBytes = 1024L * 1024 * 1024;
    private const int MaxImportEntries = 4096;
    private const int MaxRedirects = 5;

    private static readonly string[] DefaultAllowedHosts =
    [
        "download.microsoft.com",
        "download.visualstudio.microsoft.com",
        "aka.ms",
        "deltaxiaoxi.xin",
        "github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com",
        "githubusercontent.com",
    ];

    private static readonly string[] AllowedImportFolders =
    [
        "Vc14Baseline14.44",
        "Vc14Baseline14.52",
        "RuntimeCppOfficial",
        "DirectXRepair",
        "Vc14FileRepair14.44",
        "Vc14FileRepair14.52",
        "RuntimeHighFps",
        "Vc14OwnershipOriginals",
    ];

    private static readonly HttpClient SharedHttp = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.None,
        ConnectTimeout = TimeSpan.FromSeconds(15),
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    })
    {
        Timeout = TimeSpan.FromMinutes(15),
    };

    static RuntimeAssetDownloader()
    {
        SharedHttp.DefaultRequestHeaders.UserAgent.ParseAdd("DeltaNFD-RuntimeDownloader/1.0");
    }

    public static string BundledAssetsRoot => Path.Combine(AppContext.BaseDirectory, "Assets");

    public static string CacheRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeltaNFD", "RuntimeAssets");

    public static string FolderNameFor(RuntimeAssetPackKind kind) => kind switch
    {
        RuntimeAssetPackKind.Vc14Baseline144 => "Vc14Baseline14.44",
        RuntimeAssetPackKind.Vc14Baseline152 => "Vc14Baseline14.52",
        RuntimeAssetPackKind.RuntimeCppOfficial => "RuntimeCppOfficial",
        RuntimeAssetPackKind.DirectXRepair => "DirectXRepair",
        RuntimeAssetPackKind.Vc14FileRepair144 => "Vc14FileRepair14.44",
        RuntimeAssetPackKind.Vc14FileRepair152 => "Vc14FileRepair14.52",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    public static string DisplayNameFor(RuntimeAssetPackKind kind) => kind switch
    {
        RuntimeAssetPackKind.Vc14Baseline144 => "C++ 14.44 基线（AMD 推荐）",
        RuntimeAssetPackKind.Vc14Baseline152 => "C++ 14.52 基线（Intel 推荐）",
        RuntimeAssetPackKind.RuntimeCppOfficial => "C++ 2005–2013 微软官方原包",
        RuntimeAssetPackKind.DirectXRepair => "DirectX 固定清单修复包",
        RuntimeAssetPackKind.Vc14FileRepair144 => "C++ 14.44 MSI 文件修复包",
        RuntimeAssetPackKind.Vc14FileRepair152 => "C++ 14.52 MSI 文件修复包",
        _ => kind.ToString(),
    };

    public static RuntimeAssetPackKind BaselinePackFor(Vc14Baseline baseline) =>
        baseline == Vc14Baseline.V152 ? RuntimeAssetPackKind.Vc14Baseline152 : RuntimeAssetPackKind.Vc14Baseline144;

    public static IReadOnlyList<RuntimeAssetFileSpec> GetPinnedFiles(RuntimeAssetPackKind kind) => kind switch
    {
        RuntimeAssetPackKind.Vc14Baseline144 => Vc144Files,
        RuntimeAssetPackKind.Vc14Baseline152 => Vc152Files,
        RuntimeAssetPackKind.RuntimeCppOfficial => OfficialCppExeFiles,
        _ => [],
    };

    public const string DirectXRedistUrl =
        "https://download.microsoft.com/download/8/4/A/84A35BF1-DAFE-4AE8-82AF-AD2AE20B6B14/directx_Jun2010_redist.exe";
    public const long DirectXRedistBytes = 100_275_120L;
    public const string DirectXRedistSha256 = "053F76DCBB28802E23341B6A787E3B0791C0FA5C8D4D011B1044172DBF89C73B";

    private static readonly RuntimeAssetFileSpec[] Vc144Files =
    [
        new("vc_redist.x64.exe", 25635768L, "CC0FF0EB1DC3F5188AE6300FAEF32BF5BEEBA4BDD6E8E445A9184072096B713B",
        [
            "https://download.visualstudio.microsoft.com/download/pr/73aabf2e-9532-4f68-99f7-3247081a619c/CC0FF0EB1DC3F5188AE6300FAEF32BF5BEEBA4BDD6E8E445A9184072096B713B/VC_redist.x64.exe",
            "https://deltaxiaoxi.xin/runtime-packs/Vc14Baseline14.44/vc_redist.x64.exe",
            "https://github.com/DRXiaoXi/DeltaNFD/releases/download/runtime-packs-v1/vc_redist.14.44.35211.x64.exe",
        ]),
        new("vc_redist.x86.exe", 13953392L, "0C09F2611660441084CE0DF425C51C11E147E6447963C3690F97E0B25C55ED64",
        [
            "https://download.visualstudio.microsoft.com/download/pr/73aabf2e-9532-4f68-99f7-3247081a619c/0C09F2611660441084CE0DF425C51C11E147E6447963C3690F97E0B25C55ED64/VC_redist.x86.exe",
            "https://deltaxiaoxi.xin/runtime-packs/Vc14Baseline14.44/vc_redist.x86.exe",
            "https://github.com/DRXiaoXi/DeltaNFD/releases/download/runtime-packs-v1/vc_redist.14.44.35211.x86.exe",
        ]),
    ];

    private static readonly RuntimeAssetFileSpec[] Vc152Files =
    [
        new("vc_redist.x64.exe", 18863624L, "9C02C9ED120F671B900E6B9471D890E3B2414117A7E53F4AE2E855466FA2B7C9",
        [
            "https://download.visualstudio.microsoft.com/download/pr/78d061c5-9ef3-42ab-98ed-3309d1095dc4/9C02C9ED120F671B900E6B9471D890E3B2414117A7E53F4AE2E855466FA2B7C9/VC_redist.x64.exe",
            "https://deltaxiaoxi.xin/runtime-packs/Vc14Baseline14.52/vc_redist.x64.exe",
            "https://github.com/DRXiaoXi/DeltaNFD/releases/download/runtime-packs-v1/vc_redist.14.52.37029.x64.exe",
        ]),
        new("vc_redist.x86.exe", 6919464L, "7B0117E6E20E9E349029C000A8A2715A52CF37C15B6BB697B2908E8BC7066CDF",
        [
            "https://download.visualstudio.microsoft.com/download/pr/78d061c5-9ef3-42ab-98ed-3309d1095dc4/7B0117E6E20E9E349029C000A8A2715A52CF37C15B6BB697B2908E8BC7066CDF/VC_redist.x86.exe",
            "https://deltaxiaoxi.xin/runtime-packs/Vc14Baseline14.52/vc_redist.x86.exe",
            "https://github.com/DRXiaoXi/DeltaNFD/releases/download/runtime-packs-v1/vc_redist.14.52.37029.x86.exe",
        ]),
    ];

    // Exact official Microsoft URLs & pinned SHA-256 digests matching RuntimeCppOfficial.catalog.json.
    private static readonly RuntimeAssetFileSpec[] OfficialCppExeFiles =
    [
        new("2005/x64/vcredist.exe", 3179000L, "4487570BD86E2E1AAC29DB2A1D0A91EB63361FCAAC570808EB327CD4E0E2240D",
            ["https://download.microsoft.com/download/8/B/4/8B42259F-5D70-43F4-AC2E-4B208FD8D66A/vcredist_x64.EXE"]),
        new("2005/x86/vcredist.exe", 2710520L, "8648C5FC29C44B9112FE52F9A33F80E7FC42D10F3B5B42B2121542A13E44ADFD",
            ["https://download.microsoft.com/download/8/B/4/8B42259F-5D70-43F4-AC2E-4B208FD8D66A/vcredist_x86.EXE"]),
        new("2008/x64/vcredist.exe", 5211080L, "C5E273A4A16AB4D5471E91C7477719A2F45DDADB76C7F98A38FA5074A6838654",
            ["https://download.microsoft.com/download/5/D/8/5D8C65CB-C849-4025-8E95-C3966CAFD8AE/vcredist_x64.exe"]),
        new("2008/x86/vcredist.exe", 4483040L, "8742BCBF24EF328A72D2A27B693CC7071E38D3BB4B9B44DEC42AA3D2C8D61D92",
            ["https://download.microsoft.com/download/5/D/8/5D8C65CB-C849-4025-8E95-C3966CAFD8AE/vcredist_x86.exe"]),
        new("2010/x64/vcredist.exe", 10277328L, "F3B7A76D84D23F91957AA18456A14B4E90609E4CE8194C5653384ED38DADA6F3",
            ["https://download.microsoft.com/download/1/6/5/165255E7-1014-4D0A-B094-B6A430A6BFFC/vcredist_x64.exe"]),
        new("2010/x86/vcredist.exe", 8993744L, "99DCE3C841CC6028560830F7866C9CE2928C98CF3256892EF8E6CF755147B0D8",
            ["https://download.microsoft.com/download/1/6/5/165255E7-1014-4D0A-B094-B6A430A6BFFC/vcredist_x86.exe"]),
        new("2012/x64/vcredist.exe", 7186992L, "681BE3E5BA9FD3DA02C09D7E565ADFA078640ED66A0D58583EFAD2C1E3CC4064",
            ["https://download.microsoft.com/download/1/6/B/16B06F60-3B20-4FF2-B699-5E9B7962F9AE/VSU_4/vcredist_x64.exe"]),
        new("2012/x86/vcredist.exe", 6554576L, "B924AD8062EAF4E70437C8BE50FA612162795FF0839479546CE907FFA8D6E386",
            ["https://download.microsoft.com/download/1/6/B/16B06F60-3B20-4FF2-B699-5E9B7962F9AE/VSU_4/vcredist_x86.exe"]),
        new("2013/x64/vcredist.exe", 7200744L, "A4BBA7701E355AE29C403431F871A537897C363E215CAFE706615E270984F17C",
            ["https://download.visualstudio.microsoft.com/download/pr/10912041/cee5d6bca2ddbcd039da727bf4acb48a/vcredist_x64.exe"]),
        new("2013/x86/vcredist.exe", 6510136L, "53B605D1100AB0A88B867447BBF9274B5938125024BA01F5105A9E178A3DCDBD",
            ["https://download.visualstudio.microsoft.com/download/pr/10912113/5da66ddebb0ad32ebd4b922fd82e8e25/vcredist_x86.exe"]),
    ];

    public static string ResolvePackDirectory(string folderName, string? bundledRoot = null, string? cacheRoot = null)
    {
        var bundled = Path.Combine(bundledRoot ?? BundledAssetsRoot, folderName);
        var cached = Path.Combine(cacheRoot ?? CacheRoot, folderName);
        var kind = TryKindForFolder(folderName);
        if (kind is { } packKind)
        {
            var bundledStatus = InspectDirectory(packKind, folderName, bundled, RuntimeAssetAvailability.Bundled);
            if (bundledStatus.Availability == RuntimeAssetAvailability.Bundled) return bundled;
            var cachedStatus = InspectDirectory(packKind, folderName, cached, RuntimeAssetAvailability.Cached);
            if (cachedStatus.Availability == RuntimeAssetAvailability.Cached) return cached;
        }
        if (HasFiles(bundled)) return bundled;
        if (HasFiles(cached)) return cached;
        return bundled;
    }

    private static RuntimeAssetPackKind? TryKindForFolder(string folderName) => folderName.ToLowerInvariant() switch
    {
        "vc14baseline14.44" => RuntimeAssetPackKind.Vc14Baseline144,
        "vc14baseline14.52" => RuntimeAssetPackKind.Vc14Baseline152,
        "runtimecppofficial" => RuntimeAssetPackKind.RuntimeCppOfficial,
        "directxrepair" => RuntimeAssetPackKind.DirectXRepair,
        "vc14filerepair14.44" => RuntimeAssetPackKind.Vc14FileRepair144,
        "vc14filerepair14.52" => RuntimeAssetPackKind.Vc14FileRepair152,
        _ => null,
    };

    public static RuntimeAssetPackStatus InspectPack(RuntimeAssetPackKind kind, string? bundledRoot = null, string? cacheRoot = null)
    {
        var folder = FolderNameFor(kind);
        var bundled = Path.Combine(bundledRoot ?? BundledAssetsRoot, folder);
        var cached = Path.Combine(cacheRoot ?? CacheRoot, folder);

        var bundledStatus = InspectDirectory(kind, folder, bundled, RuntimeAssetAvailability.Bundled);
        if (bundledStatus.Availability == RuntimeAssetAvailability.Bundled) return bundledStatus;

        var cachedStatus = InspectDirectory(kind, folder, cached, RuntimeAssetAvailability.Cached);
        if (cachedStatus.Availability == RuntimeAssetAvailability.Cached) return cachedStatus;

        return cachedStatus.VerifiedFileCount >= bundledStatus.VerifiedFileCount ? cachedStatus : bundledStatus;
    }

    private static RuntimeAssetPackStatus InspectDirectory(
        RuntimeAssetPackKind kind, string folder, string resolved, RuntimeAssetAvailability presentAvailability)
    {
        var display = DisplayNameFor(kind);
        var availability = HasFiles(resolved) ? presentAvailability : RuntimeAssetAvailability.Missing;

        var specs = GetPinnedFiles(kind);
        if (specs.Count > 0)
        {
            int ok = 0;
            long bytes = 0;
            if (availability != RuntimeAssetAvailability.Missing)
            {
                foreach (var spec in specs)
                {
                    var p = Path.Combine(resolved, spec.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                    if (File.Exists(p))
                    {
                        var fi = new FileInfo(p);
                        if (fi.Length == spec.ExpectedBytes)
                        {
                            ok++;
                            bytes += fi.Length;
                        }
                    }
                }
            }
            if (ok < specs.Count) availability = RuntimeAssetAvailability.Missing;
            return new(kind, folder, display, availability, resolved, ok, specs.Count, bytes);
        }

        if (kind == RuntimeAssetPackKind.DirectXRepair)
        {
            var dxCatalog = LoadDirectXRepairCatalog();
            int ok = 0;
            long bytes = 0;
            if (availability != RuntimeAssetAvailability.Missing)
            {
                foreach (var item in dxCatalog)
                {
                    var p = Path.Combine(resolved, item.Architecture, item.Name);
                    if (File.Exists(p))
                    {
                        var fi = new FileInfo(p);
                        if (fi.Length == item.Length)
                        {
                            ok++;
                            bytes += fi.Length;
                        }
                    }
                }
            }
            if (ok < dxCatalog.Count) availability = RuntimeAssetAvailability.Missing;
            return new(kind, folder, display, availability, resolved, ok, dxCatalog.Count, bytes);
        }

        int count = 0;
        long total = 0;
        if (availability != RuntimeAssetAvailability.Missing)
        {
            foreach (var f in Directory.EnumerateFiles(resolved, "*", SearchOption.AllDirectories))
            {
                count++;
                total += new FileInfo(f).Length;
            }
            if (count == 0) availability = RuntimeAssetAvailability.Missing;
        }
        return new(kind, folder, display, availability, resolved, count, count, total);
    }

    public static string BuildSummaryText(string? bundledRoot = null, string? cacheRoot = null)
    {
        var packs = new[]
        {
            InspectPack(RuntimeAssetPackKind.Vc14Baseline144, bundledRoot, cacheRoot),
            InspectPack(RuntimeAssetPackKind.Vc14Baseline152, bundledRoot, cacheRoot),
            InspectPack(RuntimeAssetPackKind.RuntimeCppOfficial, bundledRoot, cacheRoot),
            InspectPack(RuntimeAssetPackKind.DirectXRepair, bundledRoot, cacheRoot),
        };
        static string Badge(RuntimeAssetPackStatus s) => s.Availability switch
        {
            RuntimeAssetAvailability.Bundled => "已内置",
            RuntimeAssetAvailability.Cached => $"已缓存 ({s.SizeBytes / 1048576d:0.#} MB)",
            _ => "未下载（按需获取）",
        };
        return $"14.44：{Badge(packs[0])} · 14.52：{Badge(packs[1])} · 2005–2013：{Badge(packs[2])} · DirectX：{Badge(packs[3])}";
    }

    public static bool IsAllowedDownloadUri(Uri uri, IReadOnlyList<string>? extraAllowedHosts = null)
    {
        if (!uri.IsAbsoluteUri || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;
        if (uri.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6) return false;
        var host = uri.Host;
        if (string.IsNullOrWhiteSpace(host)) return false;
        foreach (var allowed in DefaultAllowedHosts)
            if (HostMatches(host, allowed)) return true;
        if (extraAllowedHosts is not null)
            foreach (var allowed in extraAllowedHosts)
                if (!string.IsNullOrWhiteSpace(allowed) && HostMatches(host, allowed)) return true;
        return false;
    }

    private static bool HostMatches(string host, string allowed)
    {
        var norm = allowed.Trim().TrimStart('.');
        return string.Equals(host, norm, StringComparison.OrdinalIgnoreCase)
            || host.EndsWith("." + norm, StringComparison.OrdinalIgnoreCase);
    }

    public static async Task<(bool Success, string Message)> DownloadPackAsync(
        RuntimeAssetPackKind kind,
        IProgress<(string Status, double? Percent)>? progress = null,
        CancellationToken ct = default,
        string? cacheRoot = null,
        HttpClient? httpClient = null)
    {
        if (kind == RuntimeAssetPackKind.DirectXRepair)
            return await DownloadDirectXRepairPackAsync(progress, ct, cacheRoot, httpClient);

        var specs = GetPinnedFiles(kind);
        if (specs.Count == 0)
            return (false, $"{DisplayNameFor(kind)} 当前请通过「导入本地运行库离线包 (.zip)」导入或使用完整离线版。");

        var targetRoot = Path.Combine(cacheRoot ?? CacheRoot, FolderNameFor(kind));
        Directory.CreateDirectory(targetRoot);
        var client = httpClient ?? SharedHttp;

        for (int i = 0; i < specs.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var spec = specs[i];
            var dest = Path.Combine(targetRoot, spec.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(dest) && new FileInfo(dest).Length == spec.ExpectedBytes
                && string.Equals(ComputeSha256(dest), spec.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                progress?.Report(($"已校验本地缓存：{spec.RelativePath} ({i + 1}/{specs.Count})", (i + 1) * 100.0 / specs.Count));
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            var errors = new List<string>();
            bool ok = false;
            foreach (var url in spec.Urls)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report(($"正在下载 {spec.RelativePath} ({i + 1}/{specs.Count})…", i * 100.0 / specs.Count));
                var (downloaded, err) = await DownloadVerifiedFileAsync(client, url, dest, spec.ExpectedBytes, spec.ExpectedSha256,
                    frac => progress?.Report(($"正在下载 {spec.RelativePath} ({i + 1}/{specs.Count})…", (i + frac) * 100.0 / specs.Count)), ct);
                if (downloaded) { ok = true; break; }
                errors.Add($"{new Uri(url).Host}: {err}");
            }
            if (!ok)
                return (false, $"未能获取校验通过的 {spec.RelativePath}（{string.Join("；", errors)}）。可改用「导入本地运行库离线包 (.zip)」。");
        }

        progress?.Report(($"{DisplayNameFor(kind)} 下载并校验完成。", 100));
        return (true, $"{DisplayNameFor(kind)} 已全部通过 SHA-256 校验并缓存至本地。");
    }

    private static async Task<(bool Ok, string Error)> DownloadVerifiedFileAsync(
        HttpClient client, string initialUrl, string destPath, long expectedBytes, string expectedSha256,
        Action<double>? onFraction, CancellationToken ct)
    {
        if (!Uri.TryCreate(initialUrl, UriKind.Absolute, out var currentUri) || !IsAllowedDownloadUri(currentUri))
            return (false, "下载地址不在白名单或非 HTTPS");

        HttpResponseMessage? response = null;
        try
        {
            for (int hop = 0; hop <= MaxRedirects; hop++)
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, currentUri);
                response = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                var status = (int)response.StatusCode;
                if (status is >= 300 and <= 399 && response.Headers.Location is { } loc)
                {
                    var next = loc.IsAbsoluteUri ? loc : new Uri(currentUri, loc);
                    response.Dispose();
                    response = null;
                    if (!IsAllowedDownloadUri(next))
                        return (false, $"重定向目标 {next.Host} 不在白名单或非 HTTPS");
                    currentUri = next;
                    continue;
                }
                break;
            }
            if (response is null) return (false, "重定向次数超出上限");
            if (!response.IsSuccessStatusCode) return (false, $"HTTP {(int)response.StatusCode}");

            var tmp = destPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await using var net = await response.Content.ReadAsStreamAsync(ct);
                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                await using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                {
                    var buf = new byte[81920];
                    long total = 0;
                    int read;
                    while ((read = await net.ReadAsync(buf, ct)) > 0)
                    {
                        total += read;
                        if (total > MaxSingleFileBytes || (expectedBytes > 0 && total > expectedBytes))
                            return (false, "文件大小超过预期上限");
                        sha.AppendData(buf, 0, read);
                        await fs.WriteAsync(buf.AsMemory(0, read), ct);
                        if (expectedBytes > 0) onFraction?.Invoke(Math.Clamp((double)total / expectedBytes, 0, 1));
                    }
                    if (expectedBytes > 0 && total != expectedBytes)
                        return (false, $"字节数不符（实际 {total}，预期 {expectedBytes}）");
                }
                var actualSha = Convert.ToHexString(sha.GetHashAndReset());
                if (!string.Equals(actualSha, expectedSha256, StringComparison.OrdinalIgnoreCase))
                    return (false, "SHA-256 校验不匹配（源版本可能已变更）");

                File.Move(tmp, destPath, overwrite: true);
                return (true, "");
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return (false, "下载请求超时"); }
        catch (Exception ex) { return (false, ex.Message); }
        finally { response?.Dispose(); }
    }

    /// <summary>
    /// Imports runtime pack files from a local .zip archive into CacheRoot with Zip-Slip protection
    /// and strict SHA-256 verification for all pinned files.
    /// </summary>
    public static (bool Success, string Message, int ImportedFiles) ImportOfflineArchive(string zipPath, string? cacheRoot = null)
    {
        if (string.IsNullOrWhiteSpace(zipPath) || !File.Exists(zipPath))
            return (false, "所选离线包文件不存在。", 0);
        var info = new FileInfo(zipPath);
        if (info.Length <= 0 || info.Length > MaxArchiveBytes)
            return (false, "离线包大小超出允许范围（0–600 MB）。", 0);

        var targetBase = Path.GetFullPath(cacheRoot ?? CacheRoot);
        Directory.CreateDirectory(targetBase);

        var pinnedLookup = BuildPinnedLookup();
        var destinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int seenEntries = 0;
        long totalUncompressedBytes = 0;
        var stagedFiles = new List<(string TempPath, string DestPath)>();

        using var archive = ZipFile.OpenRead(zipPath);
        if (archive.Entries.Count > MaxImportEntries)
            return (false, $"离线包条目数超出上限（最多 {MaxImportEntries} 项）。", 0);

        try
        {
            foreach (var entry in archive.Entries)
            {
                seenEntries++;
                if (seenEntries > MaxImportEntries)
                    return (false, $"离线包条目数超出上限（最多 {MaxImportEntries} 项）。", 0);
                if (string.IsNullOrEmpty(entry.Name)) continue; // directory
                if (entry.Length > MaxSingleFileBytes)
                    return (false, $"离线包单文件超出 {MaxSingleFileBytes / (1024 * 1024)} MB 上限：{entry.FullName}", 0);
                if (totalUncompressedBytes + entry.Length > MaxImportUncompressedBytes)
                    return (false, $"离线包解压总量超出 {MaxImportUncompressedBytes / (1024 * 1024)} MB 上限。", 0);

                var norm = entry.FullName.Replace('\\', '/').TrimStart('/');
                if (norm.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase))
                    norm = norm["Assets/".Length..];
                if (norm.Contains("..", StringComparison.Ordinal) || Path.IsPathRooted(norm))
                    return (false, $"离线包包含非法路径：{entry.FullName}", 0);

                var slash = norm.IndexOf('/');
                if (slash <= 0) continue;
                var rootFolder = norm[..slash];
                var matchedFolder = AllowedImportFolders.FirstOrDefault(f => string.Equals(f, rootFolder, StringComparison.OrdinalIgnoreCase));
                if (matchedFolder is null) continue;

                var relInside = norm[(slash + 1)..];
                var dest = Path.GetFullPath(Path.Combine(targetBase, matchedFolder, relInside.Replace('/', Path.DirectorySeparatorChar)));
                var allowedPrefix = Path.GetFullPath(Path.Combine(targetBase, matchedFolder)) + Path.DirectorySeparatorChar;
                if (!dest.StartsWith(allowedPrefix, StringComparison.OrdinalIgnoreCase))
                    return (false, $"离线包路径越界：{entry.FullName}", 0);

                if (!destinations.Add(dest) || relInside.Split('/').Any(p =>
                    p.Length == 0 || p == "." || p.Contains(':') || p.EndsWith('.') || p.EndsWith(' ')))
                    return (false, $"离线包路径重复或无效：{entry.FullName}", 0);
                for (var dir = new DirectoryInfo(Path.GetDirectoryName(dest)!); dir != null; dir = dir.Parent)
                    if (dir.Exists && dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        return (false, "缓存目录含链接，未导入。", 0);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                var tmp = dest + "." + Guid.NewGuid().ToString("N") + ".tmp";
                stagedFiles.Add((tmp, dest));

                long written = 0;
                using (var src = entry.Open())
                using (var dst = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    var buffer = new byte[81920];
                    int read;
                    while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        written += read;
                        if (written > MaxSingleFileBytes)
                            return (false, $"离线包单文件实际展开超出 {MaxSingleFileBytes / (1024 * 1024)} MB 上限：{entry.FullName}", 0);
                        if (totalUncompressedBytes + written > MaxImportUncompressedBytes)
                            return (false, $"离线包实际解压总量超出 {MaxImportUncompressedBytes / (1024 * 1024)} MB 上限。", 0);
                        dst.Write(buffer, 0, read);
                    }
                }

                if (written != entry.Length)
                    return (false, $"离线包内 {matchedFolder}/{relInside} 实际展开大小与 ZIP 元数据不一致，已中止导入。", 0);
                totalUncompressedBytes += written;

                var lookupKey = (matchedFolder + "/" + relInside).ToLowerInvariant();
                if (pinnedLookup.TryGetValue(lookupKey, out var spec))
                {
                    var len = new FileInfo(tmp).Length;
                    var hash = ComputeSha256(tmp);
                    if (len != spec.ExpectedBytes || !string.Equals(hash, spec.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
                        return (false, $"离线包内 {matchedFolder}/{relInside} SHA-256 校验失败，已中止导入。", 0);
                }
                else if (!Path.GetFileName(dest).Equals("readme.txt", StringComparison.OrdinalIgnoreCase))
                    return (false, $"文件未列入 SHA-256 固定清单：{entry.FullName}", 0);
            }

            if (stagedFiles.Count == 0)
                return (false, "压缩包内未找到可识别的运行库目录（如 Vc14Baseline14.44 / Vc14Baseline14.52 / RuntimeCppOfficial / DirectXRepair）。", 0);

            var committed = new Stack<(string Target, string? Backup)>();
            try
            {
                foreach (var (tmp, dest) in stagedFiles)
                {
                    string? backup = null;
                    if (File.Exists(dest))
                    {
                        if (File.GetAttributes(dest).HasFlag(FileAttributes.ReparsePoint))
                            throw new IOException("缓存目标含链接。");
                        backup = tmp + ".bak";
                        File.Replace(tmp, dest, backup);
                    }
                    else File.Move(tmp, dest);
                    committed.Push((dest, backup));
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                var pending = 0;
                foreach (var (target, backup) in committed)
                {
                    try
                    {
                        if (backup is null) File.Delete(target);
                        else File.Move(backup, target, overwrite: true);
                    }
                    catch { pending++; }
                }
                return (false, $"离线包提交失败，已尝试回滚，仍待核对 {pending} 项。{e.Message}", 0);
            }
            foreach (var (_, backup) in committed)
                if (backup != null) try { File.Delete(backup); } catch (IOException) { } catch (UnauthorizedAccessException) { }

            return (true, $"已导入 {stagedFiles.Count} 个文件，运行库载荷已按清单校验。", stagedFiles.Count);
        }
        finally
        {
            foreach (var (tmp, _) in stagedFiles)
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }
    }

    public static (bool Success, string Message) ClearCache(string? cacheRoot = null)
    {
        var root = cacheRoot ?? CacheRoot;
        if (!Directory.Exists(root)) return (true, "本地运行库下载缓存为空，无需清理。");
        long bytes = 0;
        foreach (var f in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            bytes += new FileInfo(f).Length;
        Directory.Delete(root, recursive: true);
        return (true, $"已清理本地运行库下载缓存，释放 {bytes / 1048576d:0.#} MB。");
    }

    private static Dictionary<string, RuntimeAssetFileSpec> BuildPinnedLookup()
    {
        var map = new Dictionary<string, RuntimeAssetFileSpec>(StringComparer.OrdinalIgnoreCase);
        void Add(string folder, IReadOnlyList<RuntimeAssetFileSpec> specs)
        {
            foreach (var s in specs)
                map[(folder + "/" + s.RelativePath).ToLowerInvariant()] = s;
        }
        Add("Vc14Baseline14.44", Vc144Files);
        Add("Vc14Baseline14.52", Vc152Files);
        Add("RuntimeCppOfficial", OfficialCppExeFiles);
        var assembly = typeof(RuntimeAssetDownloader).Assembly;
        foreach (var folder in new[] { "RuntimeCppOfficial", "Vc14FileRepair14.44", "Vc14FileRepair14.52", "Vc14OwnershipOriginals" })
        {
            using var stream = assembly.GetManifestResourceStream(folder + ".catalog.json")
                ?? throw new InvalidDataException($"缺少 {folder} 固定清单。");
            using var doc = JsonDocument.Parse(stream);
            foreach (var group in doc.RootElement.EnumerateArray())
            {
                void Record(JsonElement file, string key)
                {
                    var path = file.GetProperty(key).GetString()!;
                    map[folder + "/" + path] = new(path, file.GetProperty("Bytes").GetInt64(),
                        file.GetProperty("Sha256").GetString()!, []);
                }
                if (group.TryGetProperty("Files", out var files))
                    foreach (var file in files.EnumerateArray()) Record(file, "Path");
                else Record(group, "File");
            }
        }
        using var csv = assembly.GetManifestResourceStream("RuntimeHighFps.csv");
        if (csv != null)
        {
            using var reader = new StreamReader(csv);
            if (reader.ReadLine() != "relative_path,size_bytes,sha256") throw new InvalidDataException("运行库清单格式错误。");
            while (reader.ReadLine() is { } line)
            {
                var fields = line.Split(',');
                if (fields.Length != 3 || !long.TryParse(fields[1], out var length))
                    throw new InvalidDataException("运行库文件记录格式错误。");
                map["RuntimeHighFps/" + fields[0]] = new(fields[0], length, fields[2], []);
            }
            csv.Position = 0;
            map["RuntimeHighFps/payload_manifest_sha256.csv"] = new("payload_manifest_sha256.csv", csv.Length,
                Convert.ToHexString(SHA256.HashData(csv)), []);
        }
        foreach (var dx in LoadDirectXRepairCatalog())
        {
            var rel = $"{dx.Architecture}/{dx.Name}";
            map[("DirectXRepair/" + rel).ToLowerInvariant()] = new(rel, dx.Length, dx.Sha256, []);
        }
        return map;
    }

    private static bool HasFiles(string dir) =>
        Directory.Exists(dir) && Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Any();

    private static async Task<(bool Success, string Message)> DownloadDirectXRepairPackAsync(
        IProgress<(string Status, double? Percent)>? progress,
        CancellationToken ct,
        string? cacheRoot,
        HttpClient? httpClient)
    {
        var baseCache = cacheRoot ?? CacheRoot;
        var targetDir = Path.Combine(baseCache, FolderNameFor(RuntimeAssetPackKind.DirectXRepair));
        var staging = Path.Combine(baseCache, ".dx-staging-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            var redistExe = Path.Combine(staging, "directx_Jun2010_redist.exe");
            var client = httpClient ?? SharedHttp;
            progress?.Report(("正在从微软官方源下载 DirectX June 2010 原包 (95.6 MB)…", 2));
            var (downloaded, err) = await DownloadVerifiedFileAsync(
                client, DirectXRedistUrl, redistExe, DirectXRedistBytes, DirectXRedistSha256,
                frac => progress?.Report(($"正在下载 DirectX June 2010 原包… ({frac * 100:0}%)", 2 + frac * 68)), ct);
            if (!downloaded)
                return (false, $"下载微软 DirectX June 2010 原包失败（{err}）。可改用「导入本地运行库离线包 (.zip)」。");

            return await ExtractAndVerifyDirectXFromRedistAsync(redistExe, targetDir, progress, ct);
        }
        finally
        {
            try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); } catch { }
        }
    }

    internal static async Task<(bool Success, string Message)> ExtractAndVerifyDirectXFromRedistAsync(
        string redistExePath,
        string targetDirectXDir,
        IProgress<(string Status, double? Percent)>? progress = null,
        CancellationToken ct = default)
    {
        if (!File.Exists(redistExePath))
            return (false, "DirectX 安装包文件不存在。");
        var fi = new FileInfo(redistExePath);
        if (fi.Length != DirectXRedistBytes
            || !string.Equals(ComputeSha256(redistExePath), DirectXRedistSha256, StringComparison.OrdinalIgnoreCase))
            return (false, "DirectX June 2010 原包 SHA-256 校验失败，已中止解包。");

        var catalog = LoadDirectXRepairCatalog();
        if (catalog.Count == 0)
            return (false, "内置 DirectX 固定清单为空。");

        var workRoot = CreateAsciiSafeWorkRoot(Path.GetDirectoryName(redistExePath)!);
        var cabDir = Path.Combine(workRoot, "cabs");
        var stageDlls = Path.Combine(workRoot, "dlls");
        Directory.CreateDirectory(cabDir);
        Directory.CreateDirectory(Path.Combine(stageDlls, "x64"));
        Directory.CreateDirectory(Path.Combine(stageDlls, "x86"));

        try
        {
            progress?.Report(("正在静默解包 DirectX CAB 归档…", 72));
            using (var proc = Process.Start(new ProcessStartInfo
            {
                FileName = redistExePath,
                Arguments = $"/Q /T:\"{cabDir}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            }))
            {
                if (proc is null) return (false, "无法启动 DirectX 原包解包进程。");
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(120));
                try { await proc.WaitForExitAsync(timeout.Token); }
                catch (OperationCanceledException)
                {
                    try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                    if (ct.IsCancellationRequested) throw;
                    return (false, "DirectX 原包解包超时（超过 120 秒），已中止解包。可重试或改用「导入本地运行库离线包 (.zip)」。");
                }
                if (proc.ExitCode != 0)
                    return (false, $"DirectX 原包解包失败（退出码 {proc.ExitCode}）。");
            }

            var allowedX64 = new HashSet<string>(
                catalog.Where(e => e.Architecture.Equals("x64", StringComparison.OrdinalIgnoreCase)).Select(e => e.Name),
                StringComparer.OrdinalIgnoreCase);
            var allowedX86 = new HashSet<string>(
                catalog.Where(e => e.Architecture.Equals("x86", StringComparison.OrdinalIgnoreCase)).Select(e => e.Name),
                StringComparer.OrdinalIgnoreCase);

            var cabs = Directory.GetFiles(cabDir, "*.cab", SearchOption.TopDirectoryOnly)
                .OrderBy(DirectXCabExtractor.ChronologicalKey)
                .ToArray();

            progress?.Report(($"正在使用系统原生引擎提取 {catalog.Count} 个 DirectX DLL…", 80));
            await Task.Run(() =>
            {
                foreach (var cab in cabs)
                {
                    ct.ThrowIfCancellationRequested();
                    var name = Path.GetFileName(cab);
                    if (name.EndsWith("_x64.cab", StringComparison.OrdinalIgnoreCase))
                        DirectXCabExtractor.ExtractAllowedFiles(cab, Path.Combine(stageDlls, "x64"), allowedX64);
                    else if (name.EndsWith("_x86.cab", StringComparison.OrdinalIgnoreCase))
                        DirectXCabExtractor.ExtractAllowedFiles(cab, Path.Combine(stageDlls, "x86"), allowedX86);
                }
            }, ct);

            progress?.Report(($"正在逐项核对 {catalog.Count} 个 DirectX DLL 的 SHA-256…", 92));
            var verifiedFiles = new List<(string StagePath, string FinalPath)>(catalog.Count);
            foreach (var entry in catalog)
            {
                ct.ThrowIfCancellationRequested();
                var archDir = Path.Combine(stageDlls, entry.Architecture);
                var matched = Directory.EnumerateFiles(archDir, "*", SearchOption.TopDirectoryOnly)
                    .FirstOrDefault(p => string.Equals(Path.GetFileName(p), entry.Name, StringComparison.OrdinalIgnoreCase));
                if (matched is null)
                    return (false, $"DirectX 解包缺少文件：{entry.Architecture}/{entry.Name}");
                var len = new FileInfo(matched).Length;
                var hash = ComputeSha256(matched);
                if (len != entry.Length || !string.Equals(hash, entry.Sha256, StringComparison.OrdinalIgnoreCase))
                    return (false, $"DirectX 解包文件 SHA-256 校验失败：{entry.Architecture}/{entry.Name}");
                verifiedFiles.Add((matched, Path.Combine(targetDirectXDir, entry.Architecture, entry.Name)));
            }

            Directory.CreateDirectory(Path.Combine(targetDirectXDir, "x64"));
            Directory.CreateDirectory(Path.Combine(targetDirectXDir, "x86"));
            foreach (var (stagePath, finalPath) in verifiedFiles)
                File.Move(stagePath, finalPath, overwrite: true);

            progress?.Report(($"DirectX 修复包全部 {catalog.Count} 个 DLL 校验完成。", 100));
            return (true, $"已从微软官方 DirectX June 2010 原包提取并逐项校验全部 {catalog.Count} 个 DLL，缓存至本地。");
        }
        finally
        {
            try { if (Directory.Exists(workRoot)) Directory.Delete(workRoot, recursive: true); } catch { }
        }
    }

    private static IReadOnlyList<DirectXCatalogEntry>? _cachedDirectXCatalog;

    internal static IReadOnlyList<DirectXCatalogEntry> LoadDirectXRepairCatalog()
    {
        if (_cachedDirectXCatalog is not null) return _cachedDirectXCatalog;
        using var stream = typeof(RuntimeAssetDownloader).Assembly.GetManifestResourceStream("NonCppRuntime.catalog.json")
            ?? throw new InvalidOperationException("缺少内置 DirectX 固定清单资源 NonCppRuntime.catalog.json。");
        var root = JsonSerializer.Deserialize(stream, DirectXCatalogJsonContext.Default.DirectXCatalogRoot)
            ?? throw new InvalidDataException("DirectX 固定清单解析为空。");
        var list = root.Files.Where(f => !f.OsManaged).ToArray();
        _cachedDirectXCatalog = list;
        return list;
    }

    private static bool IsPureAscii(string value)
    {
        foreach (var ch in value)
            if (ch > 0x7F) return false;
        return true;
    }

    internal static string CreateAsciiSafeWorkRoot(string fallbackParent)
    {
        var token = "dx-" + Guid.NewGuid().ToString("N")[..12];
        var candidates = new List<string>();
        if (IsPureAscii(fallbackParent))
            candidates.Add(Path.Combine(fallbackParent, "unpack-" + token));
        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        if (!string.IsNullOrWhiteSpace(programData) && IsPureAscii(programData))
            candidates.Add(Path.Combine(programData, "DeltaNFD", "dx-unpack", token));
        var winRoot = Path.GetPathRoot(Environment.SystemDirectory);
        if (!string.IsNullOrWhiteSpace(winRoot) && IsPureAscii(winRoot))
            candidates.Add(Path.Combine(winRoot, "Windows", "Temp", "DeltaNFD-" + token));
        candidates.Add(Path.Combine(fallbackParent, "unpack-" + token));

        foreach (var candidate in candidates)
        {
            try
            {
                Directory.CreateDirectory(candidate);
                return candidate;
            }
            catch
            {
            }
        }
        return Path.Combine(fallbackParent, "unpack-" + token);
    }

    private static string ComputeSha256(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs));
    }
}

internal sealed class DirectXCatalogRoot
{
    public List<DirectXCatalogEntry> Files { get; set; } = [];
}

internal sealed class DirectXCatalogEntry
{
    public string Name { get; set; } = "";
    public string Architecture { get; set; } = "";
    public string RelativePath { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public long Length { get; set; }
    public bool OsManaged { get; set; }
}

[JsonSerializable(typeof(DirectXCatalogRoot))]
[JsonSerializable(typeof(DirectXCatalogEntry))]
[JsonSerializable(typeof(List<DirectXCatalogEntry>))]
internal sealed partial class DirectXCatalogJsonContext : JsonSerializerContext;
