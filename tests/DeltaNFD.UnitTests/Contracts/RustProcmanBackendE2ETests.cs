using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DeltaNFD.Backends;
using DeltaNFD.Services;

namespace DeltaNFD.UnitTests.Contracts;

[Trait("Category", "Contracts")]
public sealed class RustProcmanBackendE2ETests
{
    private static string ResolveExe()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var release = Path.Combine(dir.FullName, "src", "rust-backends", "target", "release", "delta-backend-procman.exe");
            if (File.Exists(release)) return release;
            dir = dir.Parent;
        }
        throw new FileNotFoundException("未找到 delta-backend-procman.exe，请先构建 backend-procman。");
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
            BackendModules.Procman, sessionId, reqId,
            new BackendInvoke(command, JsonSerializer.SerializeToElement(args, BackendJson.SerializerOptions))), ct);
        await server.FlushAsync(ct);

        while (true)
        {
            var frame = await BackendFrameStream.ReadFrameAsync(server, ct);
            Assert.NotNull(frame);
            if (frame!.Type == BackendFrameType.Progress) { _ = BackendMessages.ParseProgress(frame.Payload); continue; }
            if (frame.Type == BackendFrameType.Status) { _ = BackendMessages.ParseStatus(frame.Payload); continue; }
            Assert.Equal(BackendFrameType.Result, frame.Type);
            Assert.Equal(reqId, frame.RequestId);
            return BackendMessages.ParseResult(frame.Payload);
        }
    }

    [Fact]
    public async Task RustProcmanBackendMatchesV1ContractsAndReadOnlyCommands()
    {
        var exe = ResolveExe();

        // 0) Exact --describe parity for all 46 commands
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
            var spec = BackendModules.All[BackendModules.Procman];
            Assert.Equal($"DeltaNFD official backend: {spec.Id} ({spec.DisplayName}) exe={spec.ExecutableName}", lines[0]);
            Assert.Equal("commands=" + string.Join(",", spec.Commands.OrderBy(c => c, StringComparer.Ordinal)), lines[1]);
        }

        // 0b) Probe child fast-path verification
        var probeInfo = new ProcessStartInfo(exe, "--timer-granularity-probe-child")
        {
            UseShellExecute = false, RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8, CreateNoWindow = true,
        };
        using (var pp = Process.Start(probeInfo)!)
        {
            var outText = (await pp.StandardOutput.ReadToEndAsync()).Trim();
            pp.WaitForExit(5000);
            Assert.Equal(0, pp.ExitCode);
            Assert.StartsWith("GRAN:", outText);
        }

        var expectedSha = ComputeSha256(exe);
        var testId = Guid.NewGuid();
        var isolatedRoot = Path.Combine(Path.GetTempPath(), "deltanfd-rust-procman-e2e-" + testId.ToString("N"));
        Directory.CreateDirectory(isolatedRoot);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(isolatedRoot, "isolated-test.marker"), testId.ToString("D"));
            var pipeName = "DeltaNFD.RustProcman." + Guid.NewGuid().ToString("N");
            var sessionId = Guid.NewGuid();

            await using var server = new NamedPipeServerStream(
                pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

            var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true };
            psi.ArgumentList.Add("--backend");
            psi.ArgumentList.Add(BackendModules.Procman);
            psi.ArgumentList.Add("--pipe");
            psi.ArgumentList.Add(pipeName);
            psi.ArgumentList.Add("--host-pid");
            psi.ArgumentList.Add(Environment.ProcessId.ToString());
            psi.Environment["DELTANFD_BACKEND_ISOLATED_ROOT"] = isolatedRoot;
            psi.Environment["DELTANFD_BACKEND_ISOLATED_ID"] = testId.ToString("D");

            using var child = Process.Start(psi)!;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            await server.WaitForConnectionAsync(cts.Token);

            // 1) Handshake & Capability Versions
            var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            await server.WriteAsync(BackendMessages.EncodeHello(
                BackendModules.Procman, sessionId, Guid.NewGuid(),
                new BackendHello(nonce, AppVersion.NumericText, isolatedRoot)), cts.Token);
            await server.FlushAsync(cts.Token);

            var readyFrame = await BackendFrameStream.ReadFrameAsync(server, cts.Token);
            Assert.NotNull(readyFrame);
            Assert.Equal(BackendFrameType.Ready, readyFrame!.Type);
            var ready = BackendMessages.ParseReady(readyFrame.Payload);
            Assert.Equal(child.Id, ready.Pid);
            Assert.Equal(expectedSha, ready.ImageSha256);
            Assert.Equal(1, ready.ClockValueVersion);
            Assert.Equal(2, ready.RtssInstallerVersion);
            Assert.Equal(RtssLocationProbe.CurrentVersion, ready.RtssLocationVersion);

            // 2) procman.status -> ProcmanStatusSnapshot
            var statusRes = await InvokeAsync(server, sessionId, BackendCommands.ProcmanStatus, new { }, cts.Token);
            Assert.Equal(BackendResultStatuses.Ok, statusRes.Status);
            var snap = JsonSerializer.Deserialize<ProcmanStatusSnapshot>(statusRes.Data!.Value.GetRawText(), BackendJson.SerializerOptions)!;
            Assert.Equal("procman", snap.Module);
            Assert.Equal(child.Id, snap.BackendPid);
            Assert.Equal("BelowNormal", snap.BackendPriorityClass);
            Assert.Equal(1, snap.OptimalClock.ClockValueProtocolVersion);

            // 3) procman.process.list -> ProcmanListResult
            var listRes = await InvokeAsync(server, sessionId, BackendCommands.ProcmanList, new ProcmanListArgs { Limit = 20 }, cts.Token);
            Assert.Equal(BackendResultStatuses.Ok, listRes.Status);
            var list = JsonSerializer.Deserialize<ProcmanListResult>(listRes.Data!.Value.GetRawText(), BackendJson.SerializerOptions)!;
            Assert.True(list.TotalCount > 0);
            Assert.NotEmpty(list.Processes);

            // 4) procman.cpu.topology -> ProcmanTopologyResult
            var topoRes = await InvokeAsync(server, sessionId, BackendCommands.ProcmanCpuTopology, new { }, cts.Token);
            Assert.Equal(BackendResultStatuses.Ok, topoRes.Status);
            var topo = JsonSerializer.Deserialize<ProcmanTopologyResult>(topoRes.Data!.Value.GetRawText(), BackendJson.SerializerOptions)!;
            Assert.NotEmpty(topo.Groups);
            Assert.NotEmpty(topo.Processors);

            // 5) procman.native.probe -> ProcmanNativeProbeResult
            var nativeRes = await InvokeAsync(server, sessionId, BackendCommands.ProcmanNativeProbe, new { }, cts.Token);
            Assert.Equal(BackendResultStatuses.Ok, nativeRes.Status);
            var nativeProbe = JsonSerializer.Deserialize<ProcmanNativeProbeResult>(nativeRes.Data!.Value.GetRawText(), BackendJson.SerializerOptions)!;
            Assert.True(nativeProbe.ProcessorGroups >= 1);

            // 6) procman.rules.list -> ProcmanRulesListResult
            var rulesRes = await InvokeAsync(server, sessionId, BackendCommands.ProcmanRulesList, new { }, cts.Token);
            Assert.Equal(BackendResultStatuses.Ok, rulesRes.Status);
            var rules = JsonSerializer.Deserialize<ProcmanRulesListResult>(rulesRes.Data!.Value.GetRawText(), BackendJson.SerializerOptions)!;
            Assert.Empty(rules.Rules);

            // 7) procman.background.get -> ProcmanBackgroundStatus
            var bgRes = await InvokeAsync(server, sessionId, BackendCommands.ProcmanBackgroundGet, new { }, cts.Token);
            Assert.Equal(BackendResultStatuses.Ok, bgRes.Status);
            var bg = JsonSerializer.Deserialize<ProcmanBackgroundStatus>(bgRes.Data!.Value.GetRawText(), BackendJson.SerializerOptions)!;
            Assert.Equal(ProcmanMemoryModes.Normal, bg.Config.MemoryMode);

            // 8) procman.memory.preview -> ProcmanMemoryPreview
            var memRes = await InvokeAsync(server, sessionId, BackendCommands.ProcmanMemoryPreview, new { }, cts.Token);
            Assert.Equal(BackendResultStatuses.Ok, memRes.Status);
            var mem = JsonSerializer.Deserialize<ProcmanMemoryPreview>(memRes.Data!.Value.GetRawText(), BackendJson.SerializerOptions)!;
            Assert.False(string.IsNullOrEmpty(mem.Id));

            // 9) procman.rtss.frame-limiter.status -> RtssFrameLimiterStatus (isolated)
            var rtssRes = await InvokeAsync(server, sessionId, BackendCommands.ProcmanRtssStatus, new { }, cts.Token);
            Assert.Equal(BackendResultStatuses.Ok, rtssRes.Status);
            var rtss = JsonSerializer.Deserialize<RtssFrameLimiterStatus>(rtssRes.Data!.Value.GetRawText(), BackendJson.SerializerOptions)!;
            Assert.Equal(RtssLocationProbe.CurrentVersion, rtss.LocationProtocolVersion);
            Assert.False(rtss.Installer.DetectionComplete);

            // 10) procman.clock.requests.v1 -> TimerRequestSurvey
            var reqRes = await InvokeAsync(server, sessionId, BackendCommands.ProcmanTimerRequestSurvey, new { }, cts.Token);
            Assert.Equal(BackendResultStatuses.Ok, reqRes.Status);
            var survey = JsonSerializer.Deserialize<TimerRequestSurvey>(reqRes.Data!.Value.GetRawText(), BackendJson.SerializerOptions)!;
            Assert.NotNull(survey.Processes);
            // KernelPeriod100ns is legitimately 0 when ETW reports KernelRequestCount == 0 (no kernel driver override).
            Assert.True(survey.KernelPeriod100ns <= 200_000);
            Assert.All(survey.Processes, p => Assert.True(p.Pid > 0 && p.Period100ns > 0));

            // 11) procman.reconcile -> ReconcileSnapshot
            var recRes = await InvokeAsync(server, sessionId, BackendCommands.ProcmanReconcile, new { }, cts.Token);
            Assert.Equal(BackendResultStatuses.Ok, recRes.Status);
            var recSnap = JsonSerializer.Deserialize<ReconcileSnapshot>(recRes.Data!.Value.GetRawText(), BackendJson.SerializerOptions)!;
            Assert.Equal(BackendModules.Procman, recSnap.Module);
            Assert.True(recSnap.Complete);

            // 12) Standalone CCD apply must be rejected
            var ccdRej = await InvokeAsync(server, sessionId, BackendCommands.ProcmanCcdApply, new ProcmanCcdArgs { GameCcdIndex = 0 }, cts.Token);
            Assert.Equal(BackendResultStatuses.Failed, ccdRej.Status);
            Assert.Contains("仅随帧格启动", ccdRej.Message);

            // 13) Graceful stop -> stopped status + exit 0
            await server.WriteAsync(BackendMessages.EncodeStop(BackendModules.Procman, sessionId, Guid.NewGuid()), cts.Token);
            await server.FlushAsync(cts.Token);
            while (true)
            {
                var frame = await BackendFrameStream.ReadFrameAsync(server, cts.Token);
                Assert.NotNull(frame);
                if (frame!.Type == BackendFrameType.Status)
                {
                    var st = BackendMessages.ParseStatus(frame.Payload);
                    if (st.State == BackendMessages.StateStopped) break;
                }
            }
            Assert.True(child.WaitForExit(5000));
            Assert.Equal(0, child.ExitCode);
        }
        finally
        {
            if (Directory.Exists(isolatedRoot)) Directory.Delete(isolatedRoot, true);
        }
    }
}
