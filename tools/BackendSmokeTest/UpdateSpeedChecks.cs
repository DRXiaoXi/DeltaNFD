using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using DeltaNFD.Services;

internal static class UpdateSpeedChecks
{
    internal static async Task RunAsync()
    {
        const string github = "https://github.com/DRXiaoXi/DeltaNFD/releases/download/v9.0/setup.exe";
        const string hosted = "https://deltaxiaoxi.xin/updates/packages/9.0/setup.exe";
        const string cdn = "https://release-assets.githubusercontent.com/setup.exe";
        const string tagged = "https://api.github.com/repos/DRXiaoXi/DeltaNFD/releases/tags/v9.0";
        const int sampleLength = 1024 * 1024;
        var payload = new byte[2 * sampleLength];
        new Random(9).NextBytes(payload);
        var hash = Convert.ToHexString(SHA256.HashData(payload));
        var id = Guid.NewGuid();
        var root = Path.Combine(Path.GetTempPath(), "DeltaNFD-update-speed-" + id.ToString("N"));
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "isolated-test.marker"), id.ToString("D"));
        AppDataPaths.ConfigureIsolatedDataRoot(root, id);
        var count = 0;
        void Check(bool ok, string description)
        {
            if (!ok) throw new InvalidOperationException(description);
            count++;
        }

        UpdateManifest Release(params string[] urls) => new()
        {
            Version = "9.0", DisplayVersion = "Beta9.0", Channel = "beta",
            ReleasePageUrl = "https://github.com/DRXiaoXi/DeltaNFD/releases/tag/v9.0",
            Installers = urls.Select(url => new UpdateInstallerInfo { Url = url, Sha256 = hash, SizeBytes = payload.Length }).ToList(),
        };

        async Task<(UpdateDownloadResult Result, List<(string Url, bool Probe)> Seen, List<string> Stages)> Download(
            string scenario, UpdateServer server = UpdateServer.Automatic)
        {
            AppSettingsStore.Update(s => { s.UpdateServer = server; s.UpdateChannel = UpdateChannel.Public; s.UpdateMode = UpdateMode.FullInstaller; });
            var seen = new List<(string, bool)>();
            var stages = new List<string>();
            using var cancel = new CancellationTokenSource();
            using var client = new HttpClient(new Handler(async (request, token) =>
            {
                var url = request.RequestUri!.AbsoluteUri;
                var range = request.Headers.Range?.Ranges.Single();
                seen.Add((url, range is not null));
                if (url == tagged)
                {
                    var digest = scenario == "other-identity" ? new string('f', 64) : hash;
                    return new(HttpStatusCode.OK) { Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        tag_name = "v9.0", name = "Beta9.0", draft = false, prerelease = true,
                        assets = new[] { new { name = "DeltaNFD_Setup_9.0_x64.exe", state = "uploaded",
                            browser_download_url = github, size = payload.Length, digest = "sha256:" + digest } },
                    })) };
                }
                if (range is null)
                {
                    var data = url == hosted && scenario == "bad-fast-hash" ? new byte[payload.Length] : payload;
                    return new(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };
                }

                Check(range.From == 0 && range.To == sampleLength - 1 && request.Headers.Range?.Unit == "bytes", "probe requests at most one MiB");
                if (scenario == "cancel") { cancel.Cancel(); token.ThrowIfCancellationRequested(); }
                if (scenario == "changed") AppSettingsStore.Update(s => s.UpdateServer = UpdateServer.GitHub);
                if (scenario == "redirect" && url == github)
                    return new(HttpStatusCode.Redirect) { Headers = { Location = new Uri(cdn) } };
                if (scenario == "bad-samples" && url == github)
                    return new(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
                var githubFast = scenario is "redirect" or "tag";
                var fast = githubFast ? url != hosted : url == hosted;
                await Task.Delay(fast ? 2 : 95, token);
                return new(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent(payload, 0, sampleLength)
                    {
                        Headers = { ContentRange = new ContentRangeHeaderValue(0, sampleLength - 1,
                            scenario == "bad-samples" ? payload.Length + 1 : payload.Length) },
                    },
                };
            }));
            var update = new UpdateService(UpdateService.LoadConfig(null), client, Path.Combine(root, Guid.NewGuid().ToString("N")));
            var release = scenario is "tag" or "other-identity" ? Release(hosted) : Release(github, hosted);
            try
            {
                var result = await update.DownloadAsync(release, new CaptureProgress(stages), cancel.Token);
                return (result, seen, stages);
            }
            catch (OperationCanceledException) when (scenario == "cancel")
            {
                return (UpdateDownloadResult.Fail("cancelled"), seen, stages);
            }
        }

        try
        {
            var faster = await Download("own-faster");
            Check(faster.Result.Success && faster.Seen.SequenceEqual([(github, true), (hosted, true), (hosted, false)])
                && faster.Stages.Any(s => s.Contains("测速结果") && s.Contains("优先使用自建服务器")), "the faster, matching source is downloaded");
            var redirected = await Download("redirect");
            Check(redirected.Result.Success && redirected.Seen.SequenceEqual([(github, true), (cdn, true), (hosted, true), (github, false)]),
                "Range survives the official redirect and GitHub can win");
            var hashFailure = await Download("bad-fast-hash");
            Check(hashFailure.Result.Success && hashFailure.Seen.TakeLast(2).SequenceEqual([(hosted, false), (github, false)])
                && File.ReadAllBytes(hashFailure.Result.InstallerPath).SequenceEqual(payload), "a fast but corrupt installer falls back to a verified mirror");
            var invalid = await Download("bad-samples");
            Check(invalid.Result.Success && invalid.Seen.SequenceEqual([(github, true), (hosted, true), (github, false)]),
                "ignored Range or inconsistent size does not influence source priority");
            var tag = await Download("tag");
            Check(tag.Result.Success && tag.Seen.SequenceEqual([(tagged, false), (github, true), (hosted, true), (github, false)]),
                "the tagged official release supplies a matching mirror without fetching a release list");
            var mismatch = await Download("other-identity");
            Check(mismatch.Result.Success && mismatch.Seen.SequenceEqual([(tagged, false), (hosted, false)]),
                "a mirror with a different digest is never probed or downloaded");
            var explicitChoice = await Download("own-faster", UpdateServer.GitHub);
            Check(explicitChoice.Result.Success && explicitChoice.Seen.SequenceEqual([(github, false)]), "manual source does not probe or access the other source");
            var cancelled = await Download("cancel");
            Check(!cancelled.Result.Success && cancelled.Seen.SequenceEqual([(github, true)]), "cancellation stops the second probe and all downloads");
            var changed = await Download("changed");
            Check(!changed.Result.Success && changed.Seen.All(r => r.Probe), "changed user selection stops before a real download");
            Console.WriteLine($"Update speed checks: {count} passed (mock HTTP and synthetic packages).");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => send(request, token);
    }

    private sealed class CaptureProgress(List<string> stages) : IProgress<UpdateProgressInfo>
    {
        public void Report(UpdateProgressInfo value) => stages.Add(value.Stage);
    }
}
