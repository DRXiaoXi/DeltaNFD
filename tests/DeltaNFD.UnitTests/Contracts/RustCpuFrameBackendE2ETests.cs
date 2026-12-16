using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DeltaNFD.Backends;
using DeltaNFD.Services;

namespace DeltaNFD.UnitTests.Contracts;

[Trait("Category", "Contracts")]
public sealed class RustCpuFrameBackendE2ETests
{
    private static string ResolveExe()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var release = Path.Combine(dir.FullName, "src", "rust-backends", "target", "release", "delta-backend-cpuframe.exe");
            if (File.Exists(release)) return release;
            dir = dir.Parent;
        }
        throw new FileNotFoundException("未找到 delta-backend-cpuframe.exe，请先构建 backend-cpuframe。");
    }

    private static string ComputeSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static async Task<BackendResult> InvokeAsync(
        NamedPipeServerStream server,
        Guid sessionId,
        string command,
        object args,
        CancellationToken ct)
    {
        var reqId = Guid.NewGuid();
        var bytes = BackendMessages.EncodeInvoke(
            BackendModules.CpuFrame,
            sessionId,
            reqId,
            new BackendInvoke(command, JsonSerializer.SerializeToElement(args, BackendJson.SerializerOptions)));
        await server.WriteAsync(bytes, ct);
        await server.FlushAsync(ct);

        while (true)
        {
            var frame = await BackendFrameStream.ReadFrameAsync(server, ct);
            Assert.NotNull(frame);
            if (frame!.Type is BackendFrameType.Progress or BackendFrameType.Status)
            {
                if (frame.Type == BackendFrameType.Progress) _ = BackendMessages.ParseProgress(frame.Payload);
                else _ = BackendMessages.ParseStatus(frame.Payload);
                continue;
            }
            Assert.Equal(BackendFrameType.Result, frame.Type);
            Assert.Equal(reqId, frame.RequestId);
            return BackendMessages.ParseResult(frame.Payload);
        }
    }

    [Fact]
    public async Task RustCpuFrameBackendMatchesV1ContractsAndHeartbeat()
    {
        var exe = ResolveExe();

        // 0) Exact --describe parity for all 23 commands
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
            var spec = BackendModules.All[BackendModules.CpuFrame];
            Assert.Equal($"DeltaNFD official backend: {spec.Id} ({spec.DisplayName}) exe={spec.ExecutableName}", lines[0]);
            Assert.Equal("commands=" + string.Join(",", spec.Commands.OrderBy(c => c, StringComparer.Ordinal)), lines[1]);
        }

        var expectedSha = ComputeSha256(exe);
        var testId = Guid.NewGuid();
        var isolatedRoot = Path.Combine(Path.GetTempPath(), "deltanfd-rust-cpuframe-e2e-" + testId.ToString("N"));
        Directory.CreateDirectory(isolatedRoot);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(isolatedRoot, "isolated-test.marker"), testId.ToString("D"));
            var pipeName = "DeltaNFD.RustCpuFrame." + Guid.NewGuid().ToString("N");
            var sessionId = Guid.NewGuid();

            await using var server = new NamedPipeServerStream(
                pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

            var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true };
            psi.ArgumentList.Add("--backend");
            psi.ArgumentList.Add(BackendModules.CpuFrame);
            psi.ArgumentList.Add("--pipe");
            psi.ArgumentList.Add(pipeName);
            psi.ArgumentList.Add("--host-pid");
            psi.ArgumentList.Add(Environment.ProcessId.ToString());
            psi.Environment["DELTANFD_BACKEND_ISOLATED_ROOT"] = isolatedRoot;
            psi.Environment["DELTANFD_BACKEND_ISOLATED_ID"] = testId.ToString("D");

            using var child = Process.Start(psi)!;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await server.WaitForConnectionAsync(cts.Token);

            // Handshake
            var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            await server.WriteAsync(BackendMessages.EncodeHello(
                BackendModules.CpuFrame, sessionId, Guid.NewGuid(),
                new BackendHello(nonce, AppVersion.NumericText, isolatedRoot)), cts.Token);
            var readyFrame = await BackendFrameStream.ReadFrameAsync(server, cts.Token);
            var ready = BackendMessages.ParseReady(readyFrame!.Payload);
            Assert.Equal(expectedSha, ready.ImageSha256);
            Assert.Equal(child.StartTime.ToUniversalTime().Ticks, ready.StartTimeUtcTicks);

            // 1) cpuframe.status -> CpuFrameStatusSnapshot
            var statusRes = await InvokeAsync(server, sessionId, BackendCommands.CpuFrameStatus, new { }, cts.Token);
            Assert.Equal(BackendResultStatuses.Ok, statusRes.Status);
            var status = BackendJson.Deserialize<CpuFrameStatusSnapshot>(statusRes.Data!.Value);
            Assert.Equal("cpuframe", status.Module);
            Assert.False(status.MonitorRunning);
            Assert.NotNull(status.DeltaForceRunning);

            // 2) cpuframe.topology -> CpuTopology
            var topoRes = await InvokeAsync(server, sessionId, BackendCommands.CpuFrameTopology, new { }, cts.Token);
            Assert.Equal(BackendResultStatuses.Ok, topoRes.Status);
            var topo = BackendJson.Deserialize<CpuTopology>(topoRes.Data!.Value);
            Assert.True(topo.PhysicalCores > 0);
            Assert.True(topo.LogicalProcessors >= topo.PhysicalCores);
            Assert.False(string.IsNullOrWhiteSpace(topo.CpuName));

            // 3) cpuframe.affinity.check & pending
            var affCheckRes = await InvokeAsync(server, sessionId, BackendCommands.CpuFrameAffinityCheck, new CpuFrameAffinityCheckArgs { Mask = topo.AllMask }, cts.Token);
            Assert.Equal(BackendResultStatuses.Ok, affCheckRes.Status);
            Assert.True(BackendJson.Deserialize<CpuFrameAffinityCheckResult>(affCheckRes.Data!.Value).Ok);

            var affPendRes = await InvokeAsync(server, sessionId, BackendCommands.CpuFrameAffinityPending, new { }, cts.Token);
            Assert.False(BackendJson.Deserialize<CpuFramePendingResult>(affPendRes.Data!.Value).Pending);

            // 4) cpuframe.memory.clean -> tombstone rejected
            var memRes = await InvokeAsync(server, sessionId, BackendCommands.CpuFrameMemoryClean, new { }, cts.Token);
            Assert.Equal(BackendResultStatuses.Failed, memRes.Status);

            // 5) cpuframe.gamepower.apply with coreParking=true -> rejected
            var gpRes = await InvokeAsync(server, sessionId, BackendCommands.CpuFrameGamePowerApply, new CpuFrameGamePowerArgs { CoreParking = true }, cts.Token);
            Assert.Equal(BackendResultStatuses.Failed, gpRes.Status);

            // 6) cpuframe.power.incomplete -> empty list in clean isolated root
            var incRes = await InvokeAsync(server, sessionId, BackendCommands.CpuFramePowerIncomplete, new { }, cts.Token);
            Assert.Equal(BackendResultStatuses.Ok, incRes.Status);
            var incList = BackendJson.Deserialize<List<FrameIncompletePowerBackup>>(incRes.Data!.Value);
            Assert.Empty(incList);

            // 7) cpuframe.reconcile -> ReconcileSnapshot with 6 scopes ("all" + 5)
            var recRes = await InvokeAsync(server, sessionId, BackendCommands.CpuFrameReconcile, new { }, cts.Token);
            Assert.Equal(BackendResultStatuses.Ok, recRes.Status);
            var snap = BackendJson.Deserialize<ReconcileSnapshot>(recRes.Data!.Value);
            Assert.Equal("cpuframe", snap.Module);
            Assert.True(snap.Complete);
            Assert.Equal(6, snap.RecoveryScopes.Count);

            // 8) cpuframe.recover with unknown scope -> rejected cleanly
            var badRecover = await InvokeAsync(server, sessionId, BackendCommands.CpuFrameRecover, new RecoverArgs { Scope = "nonexistent-scope" }, cts.Token);
            Assert.Equal(BackendResultStatuses.Failed, badRecover.Status);

            // 9) cpuframe.offline.restore in clean isolated root -> rejected (not in RestorePending)
            var offRes = await InvokeAsync(server, sessionId, BackendCommands.CpuFrameOfflineRestore, new { }, cts.Token);
            Assert.Equal(BackendResultStatuses.Failed, offRes.Status);

            // 10) monitor start -> verify snapshot shows MonitorRunning=true -> monitor stop
            var startRes = await InvokeAsync(server, sessionId, BackendCommands.CpuFrameMonitorStart, new { }, cts.Token);
            Assert.Equal(BackendResultStatuses.Ok, startRes.Status);
            var statusRunningRes = await InvokeAsync(server, sessionId, BackendCommands.CpuFrameStatus, new { }, cts.Token);
            Assert.True(BackendJson.Deserialize<CpuFrameStatusSnapshot>(statusRunningRes.Data!.Value).MonitorRunning);
            var stopMonRes = await InvokeAsync(server, sessionId, BackendCommands.CpuFrameMonitorStop, new { }, cts.Token);
            Assert.Equal(BackendResultStatuses.Ok, stopMonRes.Status);

            // 11) Graceful Stop -> status(stopped) with OperationResult(true) + exit 0
            await server.WriteAsync(BackendMessages.EncodeStop(BackendModules.CpuFrame, sessionId, Guid.NewGuid()), cts.Token);
            BackendStatus? stopped = null;
            while (stopped?.State != BackendMessages.StateStopped)
            {
                var f = await BackendFrameStream.ReadFrameAsync(server, cts.Token);
                Assert.NotNull(f);
                if (f!.Type == BackendFrameType.Status)
                    stopped = BackendMessages.ParseStatus(f.Payload);
            }
            Assert.NotNull(stopped.Data);
            Assert.True(BackendJson.Deserialize<OperationResult>(stopped.Data!.Value).Success);

            Assert.True(child.WaitForExit(5000));
            Assert.Equal(0, child.ExitCode);
        }
        finally
        {
            try { Directory.Delete(isolatedRoot, recursive: true); } catch { }
        }
    }
}
