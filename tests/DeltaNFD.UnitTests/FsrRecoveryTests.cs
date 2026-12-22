using System.Net;
using DeltaNFD.Services;

namespace DeltaNFD.UnitTests;

public sealed class FsrRecoveryTests
{
    private static FsrWatch Watch() => new(new("root", "target", "original", "source", 4, 3000, 300));

    [Fact]
    public void StopDuringDelayNeverSwapsOrFinishesWhileGameIsAlive()
    {
        var cycle = new FsrCycle(3000, 300, false);
        Assert.Equal(FsrAction.Wait, cycle.Next(0, true, false));
        Assert.Equal(FsrAction.Wait, cycle.Next(1100, true, true));
        Assert.Equal(FsrAction.Wait, cycle.Next(3300, true, true));
        Assert.Equal(FsrAction.Finish, cycle.Next(3340, false, true));
    }

    [Fact]
    public async Task TimeoutWithdrawsOnlyTheExpiredStop()
    {
        var watch = Watch();
        Assert.Null(await watch.RequestStopAsync(TimeSpan.Zero));
        Assert.False(watch.Stopping);
        Assert.False(watch.TryStop());
        Assert.Null(watch.End);
        var valid = watch.RequestStopAsync(TimeSpan.FromSeconds(5));
        Assert.Null(await watch.RequestStopAsync(TimeSpan.Zero));
        Assert.True(watch.Stopping);
        Assert.True(watch.TryStop());
        Assert.False((await valid)!.NeedsRestore);
    }

    [Theory]
    [InlineData(false, "监视停止，请核对文件与备份")]
    [InlineData(false, "失败")]
    [InlineData(true, "已完成")]
    [InlineData(true, "")]
    public async Task StopDecisionOnlyUsesWriteState(bool pending, string text)
    {
        var watch = Watch();
        var waiting = watch.RequestStopAsync(TimeSpan.FromSeconds(5));
        watch.Fail(pending, text);
        var end = await waiting;
        Assert.Equal(pending, end!.NeedsRestore);
        Assert.Equal(text, end.Error);
        Assert.Same(end, await watch.RequestStopAsync(TimeSpan.Zero));
        Assert.False(watch.TryStop());
    }

    [Fact]
    public void ManualRecoveryRequiresMatchingOriginalAndNoConflictingBackup()
    {
        var root = Directory.CreateTempSubdirectory("fsr-check-");
        try
        {
            var folder = root.CreateSubdirectory(@"Binaries\Win64");
            var file = Path.Combine(folder.FullName, "amd_fidelityfx_dx12.dll");
            File.WriteAllText(file, "fixture");
            var plan = new FsrPlan(root.FullName, file, GameGraphics.Hash(file), "not-used", 4, 3000, 300);
            Assert.True(plan.OriginalRestored());
            File.WriteAllText(file, "changed");
            Assert.False(plan.OriginalRestored());
            File.WriteAllText(file, "fixture");
            File.WriteAllText(file + ".deltanfd-conflict.bak", "unrelated");
            Assert.False(plan.OriginalRestored());
        }
        finally { root.Delete(true); }
    }

    private sealed class FakeHttp(string mode, CancellationTokenSource user) : HttpMessageHandler
    {
        internal readonly List<string> Hosts = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Hosts.Add(request.RequestUri!.Host);
            if (mode == "cancel") user.Cancel();
            if (Hosts.Count == 1 && mode is "timeout" or "cancel")
                await Task.Delay(Timeout.Infinite, token);
            if (mode == "client-timeout") throw new TaskCanceledException("HttpClient timeout");
            if (mode == "invalid") return new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
            return new(HttpStatusCode.ServiceUnavailable);
        }
    }

    [Theory]
    [InlineData("503")]
    [InlineData("timeout")]
    [InlineData("client-timeout")]
    [InlineData("cancel")]
    [InlineData("invalid")]
    public async Task FallbackHonorsOnlyCallerCancellationAndCleansPartials(string mode)
    {
        var dir = Directory.CreateTempSubdirectory("fsr-http-");
        try
        {
            var target = Path.Combine(dir.FullName, Fsr411DownloadService.FileName);
            File.WriteAllText(target, "previous");
            using var cts = new CancellationTokenSource();
            var handler = new FakeHttp(mode, cts);
            using var client = new HttpClient(handler);
            Task Run() => Fsr411DownloadService.DownloadFromSourcesAsync(client, () => target,
                TimeSpan.FromMilliseconds(100), null, cts.Token);
            if (mode == "cancel")
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(Run);
                Assert.Single(handler.Hosts);
            }
            else
            {
                var error = await Assert.ThrowsAsync<IOException>(Run);
                Assert.Equal(new[] { "raw.githubusercontent.com", "api.github.com", "github.com" }, handler.Hosts);
                if (mode.Contains("timeout")) Assert.Contains("下载超时", error.Message);
                Assert.False(cts.IsCancellationRequested);
            }
            Assert.Equal("previous", File.ReadAllText(target));
            Assert.Single(dir.GetFiles());
        }
        finally { dir.Delete(true); }
    }
}

