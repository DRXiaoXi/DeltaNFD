using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DeltaNFD.Backends;
using DeltaNFD.Services;

namespace DeltaNFD.UnitTests.Contracts;

[Trait("Category", "Contracts")]
public sealed class RustGpuBackendE2ETests
{
    private static string ResolveExe()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var release = Path.Combine(dir.FullName, "src", "rust-backends", "target", "release", "delta-backend-gpu.exe");
            if (File.Exists(release)) return release;
            dir = dir.Parent;
        }
        throw new FileNotFoundException("未找到 delta-backend-gpu.exe，请先构建 backend-gpu。");
    }

    private static string ComputeSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static async Task<BackendResult> InvokeAsync(
        NamedPipeServerStream server, Guid sessionId, string command, object args, CancellationToken ct)
    {
        var reqId = Guid.NewGuid();
        await server.WriteAsync(BackendMessages.EncodeInvoke(
            BackendModules.Gpu, sessionId, reqId,
            new BackendInvoke(command, JsonSerializer.SerializeToElement(args, BackendJson.SerializerOptions))), ct);
        await server.FlushAsync(ct);

        while (true)
        {
            var frame = await BackendFrameStream.ReadFrameAsync(server, ct);
            Assert.NotNull(frame);
            if (frame!.Type == BackendFrameType.Progress) { _ = BackendMessages.ParseProgress(frame.Payload); continue; }
            Assert.Equal(BackendFrameType.Result, frame.Type);
            Assert.Equal(reqId, frame.RequestId);
            return BackendMessages.ParseResult(frame.Payload);
        }
    }

    [Fact]
    public async Task RustGpuBackendMatchesV1ContractsAndReadOnlyCommands()
    {
        var exe = ResolveExe();

        // 0) Exact --describe parity for all 19 commands
        var descInfo = new ProcessStartInfo(exe, "--describe")
        {
            UseShellExecute = false, RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8, CreateNoWindow = true,
        };
        using (var dp = Process.Start(descInfo)!)
        {
            var outText = await dp.StandardOutput.ReadToEndAsync();
            dp.WaitForExit(5000);
            Assert.Equal(0, dp.ExitCode);
            var lines = outText.Replace("\r\n", "\n").TrimEnd('\n').Split('\n');
            var spec = BackendModules.All[BackendModules.Gpu];
            Assert.Equal($"DeltaNFD official backend: {spec.Id} ({spec.DisplayName}) exe={spec.ExecutableName}", lines[0]);
            Assert.Equal("commands=" + string.Join(",", spec.Commands.OrderBy(c => c, StringComparer.Ordinal)), lines[1]);
        }

        var expectedSha = ComputeSha256(exe);
        var testId = Guid.NewGuid();
        var isolatedRoot = Path.Combine(Path.GetTempPath(), "deltanfd-rust-gpu-e2e-" + testId.ToString("N"));
        Directory.CreateDirectory(isolatedRoot);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(isolatedRoot, "isolated-test.marker"), testId.ToString("D"));
            var pipeName = "DeltaNFD.RustGpu." + Guid.NewGuid().ToString("N");
            var sessionId = Guid.NewGuid();

            await using var server = new NamedPipeServerStream(
                pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

            var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true };
            psi.ArgumentList.Add("--backend");
            psi.ArgumentList.Add(BackendModules.Gpu);
            psi.ArgumentList.Add("--pipe");
            psi.ArgumentList.Add(pipeName);
            psi.ArgumentList.Add("--host-pid");
            psi.ArgumentList.Add(Environment.ProcessId.ToString());
            psi.Environment["DELTANFD_BACKEND_ISOLATED_ROOT"] = isolatedRoot;
            psi.Environment["DELTANFD_BACKEND_ISOLATED_ID"] = testId.ToString("D");

            using var child = Process.Start(psi)!;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await server.WaitForConnectionAsync(cts.Token);

            var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            await server.WriteAsync(BackendMessages.EncodeHello(
                BackendModules.Gpu, sessionId, Guid.NewGuid(),
                new BackendHello(nonce, AppVersion.NumericText, isolatedRoot)), cts.Token);
            var readyFrame = await BackendFrameStream.ReadFrameAsync(server, cts.Token);
            var ready = BackendMessages.ParseReady(readyFrame!.Payload);
            Assert.Equal(expectedSha, ready.ImageSha256);
            Assert.Equal(NvDriverSettingPolicy.SaveProtocolVersion, ready.NvSettingsSaveVersion);
            Assert.Equal(NvDisplayContainerChange.ProtocolVersion, ready.NvDisplayContainerVersion);

            // 1) gpu.spoof.status -> List<DisplayAdapterInfo>
            var adaptersRes = await InvokeAsync(server, sessionId, BackendCommands.GpuSpoofStatus, new { }, cts.Token);
            Assert.Equal(BackendResultStatuses.Ok, adaptersRes.Status);
            var adapters = BackendJson.Deserialize<List<DisplayAdapterInfo>>(adaptersRes.Data!.Value);
            Assert.NotNull(adapters);
            // Headless CI VMs may have zero PCI display adapters; validate schema for every adapter present.
            Assert.All(adapters, a => Assert.False(string.IsNullOrWhiteSpace(a.RegistryPath)));

            // 2) gpu.watch.evaluate -> List<GpuSpoofInvalidation>
            var watchRes = await InvokeAsync(server, sessionId, BackendCommands.GpuWatchEvaluate, new { }, cts.Token);
            Assert.Equal(BackendResultStatuses.Ok, watchRes.Status);
            Assert.Empty(BackendJson.Deserialize<List<GpuSpoofInvalidation>>(watchRes.Data!.Value));

            // 3) gpu.driver.status -> NvGpuEnvironmentInfo
            var envRes = await InvokeAsync(server, sessionId, BackendCommands.GpuDriverStatus, new { }, cts.Token);
            Assert.Equal(BackendResultStatuses.Ok, envRes.Status);
            var env = BackendJson.Deserialize<NvGpuEnvironmentInfo>(envRes.Data!.Value);
            Assert.NotNull(env);

            // 4) gpu.driver.read -> dictionary (or null if no NVAPI)
            var readRes = await InvokeAsync(server, sessionId, BackendCommands.GpuDriverRead, new NvDriverRestoreArgs(), cts.Token);
            Assert.Equal(BackendResultStatuses.Ok, readRes.Status);

            // 5) gpu.nv-display-container.status -> NvDisplayContainerStatus
            var nvdRes = await InvokeAsync(server, sessionId, BackendCommands.GpuNvDisplayContainerStatus, new { }, cts.Token);
            Assert.Equal(BackendResultStatuses.Ok, nvdRes.Status);
            var nvd = BackendJson.Deserialize<NvDisplayContainerStatus>(nvdRes.Data!.Value);
            Assert.False(string.IsNullOrWhiteSpace(nvd.Detail));

            // 6) gpu.reconcile (default, dlss-indicator, nv-display-container, driver-settings)
            foreach (var scope in new[] { "", "dlss-indicator", "nv-display-container", "driver-settings" })
            {
                var recRes = await InvokeAsync(server, sessionId, BackendCommands.GpuReconcile, new RecoverArgs { Scope = scope }, cts.Token);
                Assert.Equal(BackendResultStatuses.Ok, recRes.Status);
                var snap = BackendJson.Deserialize<ReconcileSnapshot>(recRes.Data!.Value);
                Assert.Equal("gpu", snap.Module);
            }

            // 7) Invalid recover scope & invalid shader cache rejected cleanly
            var badRec = await InvokeAsync(server, sessionId, BackendCommands.GpuRecover, new RecoverArgs { Scope = "bad-scope" }, cts.Token);
            Assert.Equal(BackendResultStatuses.Failed, badRec.Status);

            var badCache = await InvokeAsync(server, sessionId, BackendCommands.GpuShaderCacheApply, new NvShaderCacheApplyArgs { Scope = "bad", Value = 999 }, cts.Token);
            Assert.Equal(BackendResultStatuses.Failed, badCache.Status);

            // 8) Graceful stop -> exit 0
            await server.WriteAsync(BackendMessages.EncodeStop(BackendModules.Gpu, sessionId, Guid.NewGuid()), cts.Token);
            var stopFrame = await BackendFrameStream.ReadFrameAsync(server, cts.Token);
            Assert.Equal(BackendFrameType.Status, stopFrame!.Type);
            Assert.Equal(BackendMessages.StateStopped, BackendMessages.ParseStatus(stopFrame.Payload).State);
            Assert.True(child.WaitForExit(5000));
            Assert.Equal(0, child.ExitCode);
        }
        finally
        {
            try { Directory.Delete(isolatedRoot, recursive: true); } catch { }
        }
    }
}
