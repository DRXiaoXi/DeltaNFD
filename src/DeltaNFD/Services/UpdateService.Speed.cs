using System.Diagnostics;
using System.Net;

namespace DeltaNFD.Services;

public sealed partial class UpdateService
{
    private const int MinimumSpeedSampleBytes = 32 * 1024;
    private const int MaximumSpeedSampleBytes = 1024 * 1024;
    private static readonly TimeSpan SpeedProbeTimeout = TimeSpan.FromSeconds(4);

    private sealed record DownloadSpeedSample(string GitHub, string SelfHosted, long SizeBytes);

    private async Task<UpdateServer> PrepareInstallerSourcesAsync(UpdateManifest release, Version version, AppSettings settings,
        List<UpdateInstallerInfo> installers, List<string> errors, IProgress<UpdateProgressInfo>? progress, CancellationToken token)
    {
        var github = installers.Where(i => UpdateUrlRewriter.IsGitHubUrl(i.Url)).ToList();
        var selfHosted = installers.Where(i => UpdateUrlRewriter.IsSelfHostedUrl(i.Url)).ToList();
        var sources = UpdateServerPolicy.ManifestSources(_config, settings).ToArray();
        var hostedManifest = SelfHostedManifest(settings.UpdateChannel);
        var other = github.Count > 0 && selfHosted.Count == 0 && sources.Contains(hostedManifest, StringComparer.OrdinalIgnoreCase)
            ? UpdateServer.SelfHosted
            : selfHosted.Count > 0 && github.Count == 0 && sources.Any(GitHubReleaseSource.IsRepositoryReleasesApi)
                ? UpdateServer.GitHub : UpdateServer.Automatic;

        if (other != UpdateServer.Automatic)
        {
            var anchor = other == UpdateServer.GitHub ? selfHosted : github;
            var otherName = DownloadSourceName(other);
            progress?.Report(new() { Stage = "正在核对同版本的" + otherName + "下载地址" });
            try
            {
                using var lookup = CancellationTokenSource.CreateLinkedTokenSource(token);
                lookup.CancelAfter(SpeedProbeTimeout);
                var url = other == UpdateServer.GitHub ? GitHubReleaseSource.TagApiUrl(release, version) : hostedManifest;
                var json = await FetchStringAsync(url, _config, lookup.Token, _httpClient, other).ConfigureAwait(false);
                var parsed = other == UpdateServer.GitHub
                    ? GitHubReleaseSource.TryParse("[" + json + "]", _config, out var mirror, out var reason, settings.UpdateChannel)
                    : TryParseManifest(json, _config, out mirror, out reason);
                if (!parsed || mirror is null) throw new InvalidDataException("备用清单不可用：" + reason);
                if (!TryParseVersion(mirror.Version, out var mirrorVersion)
                    || CompareVersions(version, mirrorVersion) != 0
                    || UpdateChannelPolicy.Classify(release.Version, release.DisplayVersion, release.Channel)
                        != UpdateChannelPolicy.Classify(mirror.Version, mirror.DisplayVersion, mirror.Channel)
                    || !UpdateChannelPolicy.Allows(settings.UpdateChannel, mirror))
                    throw new InvalidDataException("备用清单版本或通道与当前更新不一致。");
                var matches = (mirror.Installers ?? []).Where(i => UpdateServerPolicy.Allows(other, i.Url)
                    && anchor.Any(original => SameInstaller(original, i)))
                    .DistinctBy(i => i.Url, StringComparer.OrdinalIgnoreCase).ToList();
                if (matches.Count == 0) throw new InvalidDataException("备用包的大小或 SHA256 与当前安装包不一致。");
                installers.AddRange(matches);
                if (other == UpdateServer.GitHub) github = matches;
                else selfHosted = matches;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                errors.Add(otherName + "：" + ex.Message);
                Log.Warn("更新：备用下载地址未核对通过 · " + otherName + " · " + ex.Message);
            }
        }

        // A speed comparison must use matching bytes, even if the manifest lists several packages.
        var sample = (from first in github
                      where first.SizeBytes >= MinimumSpeedSampleBytes
                      from second in selfHosted
                      where SameInstaller(first, second)
                      orderby first.SizeBytes descending
                      select new DownloadSpeedSample(first.Url, second.Url, first.SizeBytes)).FirstOrDefault();
        return await ChooseFasterSourceAsync(sample, progress, token).ConfigureAwait(false);
    }

    private DownloadSpeedSample? FindSpeedSample(IEnumerable<string> urls, long sizeBytes)
    {
        var candidates = urls.Where(u => IsAllowedUrl(u, _config, out _)).ToList();
        var github = candidates.FirstOrDefault(UpdateUrlRewriter.IsGitHubUrl);
        var own = candidates.FirstOrDefault(UpdateUrlRewriter.IsSelfHostedUrl);
        return github is not null && own is not null ? new(github, own, sizeBytes) : null;
    }

    private async Task<UpdateServer> ChooseFasterSourceAsync(DownloadSpeedSample? sample,
        IProgress<UpdateProgressInfo>? progress, CancellationToken token)
    {
        if (sample is null) return UpdateServer.Automatic;

        // Measure consecutively so the two requests don't compete for the same connection bandwidth.
        progress?.Report(new() { Stage = "正在测试 GitHub 下载速度" });
        var github = await MeasureSourceAsync(sample.GitHub, sample.SizeBytes, UpdateServer.GitHub, token).ConfigureAwait(false);
        progress?.Report(new() { Stage = "正在测试自建服务器下载速度" });
        var own = await MeasureSourceAsync(sample.SelfHosted, sample.SizeBytes, UpdateServer.SelfHosted, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var preferred = own > (github ?? 0) ? UpdateServer.SelfHosted
            : github.HasValue ? UpdateServer.GitHub : UpdateServer.Automatic;
        string Rate(double? rate) => rate.HasValue ? $"{rate.Value / 1024:F0} KiB/s" : "无可用样本";
        var summary = $"GitHub {Rate(github)} · 自建服务器 {Rate(own)}";
        var selection = preferred == UpdateServer.Automatic ? "按原顺序尝试" : "优先使用" + DownloadSourceName(preferred);
        Log.Info("更新：测速结果 · " + summary + " · " + selection);
        progress?.Report(new() { Stage = "测速结果 · " + summary + " · " + selection });
        return preferred;
    }

    private async Task<double?> MeasureSourceAsync(string url, long sizeBytes, UpdateServer server, CancellationToken token)
    {
        var expected = Math.Min(sizeBytes, MaximumSpeedSampleBytes);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(SpeedProbeTimeout);
        var elapsed = Stopwatch.StartNew();
        var received = 0;
        try
        {
            using var response = await SendGetAsync(_httpClient, url, _config, server, timeout.Token, expected).ConfigureAwait(false);
            var range = response.Content.Headers.ContentRange;
            if (response.StatusCode != HttpStatusCode.PartialContent || range is null
                || !string.Equals(range.Unit, "bytes", StringComparison.OrdinalIgnoreCase)
                || range.From != 0 || range.To != expected - 1 || range.Length != sizeBytes
                || response.Content.Headers.ContentLength is { } length && length != expected
                || response.Content.Headers.ContentEncoding.Any(e => !e.Equals("identity", StringComparison.OrdinalIgnoreCase)))
                return null;

            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            var buffer = new byte[BufferSize];
            while (received < expected)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, expected - received)), timeout.Token)
                    .ConfigureAwait(false);
                if (read == 0) return null;
                received += read;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            if (received < MinimumSpeedSampleBytes) return null;
        }
        catch (Exception ex)
        {
            Log.Warn("更新：测速请求失败 · " + DownloadSourceName(server) + " · " + ex.Message);
            return null;
        }
        return received / Math.Max(elapsed.Elapsed.TotalSeconds, 0.001);
    }

    private static int DownloadSourceRank(string url, UpdateServer preferred) => UpdateUrlRewriter.IsGitHubUrl(url)
        ? preferred == UpdateServer.SelfHosted ? 1 : 0
        : UpdateUrlRewriter.IsSelfHostedUrl(url) ? preferred == UpdateServer.SelfHosted ? 0 : 1 : 2;

    private static string DownloadSourceName(string url) => UpdateUrlRewriter.IsGitHubUrl(url) ? "GitHub"
        : UpdateUrlRewriter.IsSelfHostedUrl(url) ? "自建服务器" : HostOf(url);

    private static string DownloadSourceName(UpdateServer server) => server == UpdateServer.GitHub ? "GitHub" : "自建服务器";
}
