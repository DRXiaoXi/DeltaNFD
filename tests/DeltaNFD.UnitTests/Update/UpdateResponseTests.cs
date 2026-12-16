using System.Net;
using System.Text;
using System.Text.Json;
using DeltaNFD.Services;

namespace DeltaNFD.UnitTests.Update;

[Trait("Category", "Update")]
[Trait("LegacyCheck", "update-response-checks")]
public sealed class UpdateResponseTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LargeResponsesAreAllowedOnlyForReleaseApi(bool knownLength)
    {
        var config = UpdateService.LoadConfig(null);
        var api = GitHubReleaseSource.ReleasesUrl;
        var large = LargeReleaseBody();
        var text = await Fetch(config, api, Encoding.UTF8.GetBytes(large), knownLength);
        Assert.True(text == large, "Large GitHub body is read through the production HTTP path");
        Assert.True(UpdateService.TryParseUpdateSource(text, config, out var manifest, out _, UpdateChannel.Public)
            && manifest?.Version == "9.0.0", "Large release response selects the expected installer");
        await Assert.ThrowsAsync<InvalidDataException>(() => Fetch(config, UpdateService.OfficialManifestUrl, Encoding.UTF8.GetBytes(large), knownLength));
    }

    [Fact]
    public async Task ValidatesTextEncodingAndOrdinaryManifestSize()
    {
        var config = UpdateService.LoadConfig(null);
        var api = GitHubReleaseSource.ReleasesUrl;
        var multibyte = new string('\u6d4b', 200_000);
        Assert.True(await Fetch(config, UpdateService.OfficialManifestUrl, Encoding.UTF8.GetBytes(multibyte)) == multibyte,
            "The original character limit still accepts multibyte UTF-8 within its byte bound");
        await Assert.ThrowsAsync<InvalidDataException>(() => Fetch(config, UpdateService.OfficialManifestUrl, Encoding.UTF8.GetBytes(new string('a', 262_145))));
        await Assert.ThrowsAsync<InvalidDataException>(() => Fetch(config, api, []));
        Assert.True(await Fetch(config, api, Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes("[]")).ToArray()) == "[]", "UTF-8 BOM remains supported");
        await Assert.ThrowsAsync<DecoderFallbackException>(() => Fetch(config, api, [0xff, 0xff]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OversizeResponsesStopReadingAndDisposeTheBody(bool knownLength)
    {
        var config = UpdateService.LoadConfig(null);
        var api = GitHubReleaseSource.ReleasesUrl;
        var stream = new CountingStream(new byte[UpdateService.MaxGitHubResponseBytes + 32768]);
        using var client = new HttpClient(new Handler(_ =>
        {
            var content = new StreamContent(stream);
            if (knownLength) content.Headers.ContentLength = UpdateService.MaxGitHubResponseBytes + 32768;
            return new(HttpStatusCode.OK) { Content = content };
        }));
        await Assert.ThrowsAsync<InvalidDataException>(() => UpdateService.FetchStringAsync(api, config, default, client));
        Assert.True(stream.BytesRead == (knownLength ? 0 : UpdateService.MaxGitHubResponseBytes + 1),
            "Known length is rejected before reading; unknown length reads at most limit plus one");
        Assert.True(stream.Disposed, "Rejected response stream is disposed");
    }

    [Theory]
    [InlineData(UpdateChannel.Public)]
    [InlineData(UpdateChannel.Internal)]
    public async Task AutomaticSourceFallsBackButExplicitSourceDoesNot(UpdateChannel channel)
    {
        var config = UpdateService.LoadConfig(null);
        var api = GitHubReleaseSource.ReleasesUrl;
        var compact = CompactManifest();
        var seen = new List<string>();
        using var client = new HttpClient(new Handler(request =>
        {
            var url = request.RequestUri!.AbsoluteUri; seen.Add(url);
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(url == api
                ? new byte[UpdateService.MaxGitHubResponseBytes + 1] : Encoding.UTF8.GetBytes(compact)) };
        }));
        var service = new UpdateService(config, client);
        var result = await service.CheckSourcesAsync(config,
            new AppSettings { UpdateChannel = channel, UpdateServer = UpdateServer.Automatic }, new Version(0, 9192), true,
            (url, token) => UpdateService.FetchUpdateSourceAsync(url, config, token,
                (address, cfg, ct) => UpdateService.FetchStringAsync(address, cfg, ct, client)));
        Assert.True(result.HasUpdate && seen.SequenceEqual([api, UpdateService.SelfHostedManifest(channel)]),
            "Automatic mode falls back after a bounded HTTP rejection: " + channel);
        seen.Clear();
        result = await service.CheckSourcesAsync(config,
            new AppSettings { UpdateChannel = channel, UpdateServer = UpdateServer.GitHub }, new Version(0, 9192), true,
            (url, token) => UpdateService.FetchStringAsync(url, config, token, client, UpdateServer.GitHub));
        Assert.True(!result.HasUpdate && seen.SequenceEqual([api]), "Explicit GitHub selection never silently crosses servers");
    }

    [Fact]
    public async Task HonorsCancellation()
    {
        var config = UpdateService.LoadConfig(null);
        var api = GitHubReleaseSource.ReleasesUrl;
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Fetch(config, api, Encoding.UTF8.GetBytes(LargeReleaseBody()), token: cancelled.Token));
    }

    [Fact]
    public async Task StopsWhenPaginationExceedsTheAggregateBudget()
    {
        var config = UpdateService.LoadConfig(null);
        var api = GitHubReleaseSource.ReleasesUrl;
        var page = JsonSerializer.Serialize(Enumerable.Repeat(new { tag_name = "v9.0", body = new string('x', 70_000) }, 100));
        var pageCount = 0;
        await Assert.ThrowsAsync<InvalidDataException>(() => UpdateService.FetchUpdateSourceAsync(api, config, default,
            (_, _, _) => { pageCount++; return Task.FromResult(page); }));
        Assert.True(pageCount == 3, "Pagination stops as soon as the cumulative budget is exceeded");
    }

    [Fact]
    public async Task GitHubReleasesApiUsesBoundedPageSizeAndNormalizesLegacyPerPage100()
    {
        Assert.Equal(20, GitHubReleaseSource.PageSize);
        Assert.EndsWith("?per_page=20", GitHubReleaseSource.ReleasesUrl, StringComparison.Ordinal);

        var config = UpdateService.LoadConfig(null);
        var seen = new List<string>();
        await UpdateService.FetchUpdateSourceAsync(
            "https://api.github.com/repos/DRXiaoXi/DeltaNFD/releases?per_page=100",
            config,
            CancellationToken.None,
            (url, _, _) => { seen.Add(url); return Task.FromResult("[]"); });

        Assert.Single(seen);
        Assert.Equal(GitHubReleaseSource.ReleasesUrl, seen[0]);
    }

    private static string LargeReleaseBody()
    {
        return JsonSerializer.Serialize(new[] { new { tag_name = "v9.0", name = "Beta9.0", draft = false, prerelease = true,
            body = new string('x', 1_586_796), html_url = "https://github.com/DRXiaoXi/DeltaNFD/releases/tag/v9.0",
            assets = new[] { new { name = "DeltaNFD_Setup_9.0_x64.exe", state = "uploaded", size = 1,
                digest = "sha256:" + new string('a', 64), browser_download_url = "https://github.com/DRXiaoXi/DeltaNFD/releases/download/v9.0/setup.exe" } } } });
    }

    private static string CompactManifest()
    {
        var installer = new { url = "https://deltaxiaoxi.xin/updates/packages/9.0/setup.exe", sizeBytes = 1, sha256 = new string('a', 64) };
        return JsonSerializer.Serialize(new { schemaVersion = 1, version = "9.0", displayVersion = "Beta9.0", channel = "beta", installers = new[] { installer } });
    }

    private static async Task<string> Fetch(UpdateConfig config, string url, byte[] data, bool knownLength = false, CancellationToken token = default)
    {
        using var client = new HttpClient(new Handler(_ => new(HttpStatusCode.OK)
            { Content = knownLength ? new ByteArrayContent(data) : new StreamContent(new CountingStream(data)) }));
        return await UpdateService.FetchStringAsync(url, config, token, client);
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var response = respond(request); response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    private sealed class CountingStream(byte[] data) : Stream
    {
        public int BytesRead { get; private set; }
        public bool Disposed { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => BytesRead; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = Math.Min(count, data.Length - BytesRead);
            data.AsSpan(BytesRead, read).CopyTo(buffer.AsSpan(offset)); BytesRead += read; return read;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            var read = Math.Min(buffer.Length, data.Length - BytesRead);
            data.AsMemory(BytesRead, read).CopyTo(buffer); BytesRead += read; return ValueTask.FromResult(read);
        }
        protected override void Dispose(bool disposing) { Disposed = true; base.Dispose(disposing); }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long length) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
