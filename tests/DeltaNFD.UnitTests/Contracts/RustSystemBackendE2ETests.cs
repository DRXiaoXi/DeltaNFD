using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DeltaNFD.Backends;
using DeltaNFD.Services;
using DeltaNFD.Services.TweakDb;

namespace DeltaNFD.UnitTests.Contracts;

[Trait("Category", "Contracts")]
public sealed class RustSystemBackendE2ETests
{
    private static string ResolveExe()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var release = Path.Combine(dir.FullName, "src", "rust-backends", "target", "release", "delta-backend-system.exe");
            if (File.Exists(release)) return release;
            dir = dir.Parent;
        }
        throw new FileNotFoundException("未找到 delta-backend-system.exe，请先构建 backend-system。");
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
            BackendModules.System, sessionId, reqId,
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
    public async Task RustSystemBackendMatchesV1ContractsAndReadOnlyCommands()
    {
        var exe = ResolveExe();

        // 0) Exact --describe parity for all 78 commands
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
            var spec = BackendModules.All[BackendModules.System];
            Assert.Equal($"DeltaNFD official backend: {spec.Id} ({spec.DisplayName}) exe={spec.ExecutableName}", lines[0]);
            Assert.Equal("commands=" + string.Join(",", spec.Commands.OrderBy(c => c, StringComparer.Ordinal)), lines[1]);
        }

        var expectedSha = ComputeSha256(exe);
        var testId = Guid.NewGuid();
        var isolatedRoot = Path.Combine(Path.GetTempPath(), "deltanfd-rust-system-e2e-" + testId.ToString("N"));
        Directory.CreateDirectory(isolatedRoot);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(isolatedRoot, "isolated-test.marker"), testId.ToString("D"));
            var pipeName = "DeltaNFD.RustSystem." + Guid.NewGuid().ToString("N");
            var sessionId = Guid.NewGuid();

            await using var server = new NamedPipeServerStream(
                pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

            var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true };
            psi.ArgumentList.Add("--backend");
            psi.ArgumentList.Add(BackendModules.System);
            psi.ArgumentList.Add("--pipe");
            psi.ArgumentList.Add(pipeName);
            psi.ArgumentList.Add("--host-pid");
            psi.ArgumentList.Add(Environment.ProcessId.ToString());
            psi.Environment["DELTANFD_BACKEND_ISOLATED_ROOT"] = isolatedRoot;
            psi.Environment["DELTANFD_BACKEND_ISOLATED_ID"] = testId.ToString("D");

            using var child = Process.Start(psi)!;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await server.WaitForConnectionAsync(cts.Token);

            // 1) Handshake & all 4 capability protocol versions
            var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            await server.WriteAsync(BackendMessages.EncodeHello(
                BackendModules.System, sessionId, Guid.NewGuid(),
                new BackendHello(nonce, AppVersion.NumericText, isolatedRoot)), cts.Token);
            var readyFrame = await BackendFrameStream.ReadFrameAsync(server, cts.Token);
            var ready = BackendMessages.ParseReady(readyFrame!.Payload);
            Assert.Equal(expectedSha, ready.ImageSha256);
            Assert.Equal(GameInstallationProtocol.Version, ready.GameInstallationScopeVersion);
            Assert.Equal(ManualAsdPolicy.Version, ready.ManualAsdVersion);
            Assert.Equal(ClockEnvironmentPolicy.Version, ready.ClockEnvironmentVersion);
            Assert.Equal(NvDisplayContainerChange.LocalSystemProtocolVersion, ready.NvDisplayContainerVersion);

            // 2) Power schemes, hibernate, hetero policies
            var schemesRes = await InvokeAsync(server, sessionId, BackendCommands.SystemPowerSchemes, new { }, cts.Token);
            Assert.Equal(BackendResultStatuses.Ok, schemesRes.Status);
            var schemes = BackendJson.Deserialize<List<PowerSchemeInfo>>(schemesRes.Data!.Value);
            Assert.NotEmpty(schemes);

            var hibRes = await InvokeAsync(server, sessionId, BackendCommands.SystemPowerHibernateGet, new { }, cts.Token);
            Assert.Equal(BackendResultStatuses.Ok, hibRes.Status);
            _ = BackendJson.Deserialize<HibernateStateDto>(hibRes.Data!.Value);

            var heteroRes = await InvokeAsync(server, sessionId, BackendCommands.SystemPowerHeteroList, new { }, cts.Token);
            Assert.Equal(BackendResultStatuses.Ok, heteroRes.Status);
            Assert.Equal(3, BackendJson.Deserialize<List<HeteroPolicyInfo>>(heteroRes.Data!.Value).Count);

            // 3) Pagefile status
            var pfRes = await InvokeAsync(server, sessionId, BackendCommands.SystemPagefileStatus, new { }, cts.Token);
            Assert.Equal(BackendResultStatuses.Ok, pfRes.Status);
            var pf = BackendJson.Deserialize<PagefileStatusDto>(pfRes.Data!.Value);
            Assert.False(string.IsNullOrEmpty(pf.Info.Summary));

            // 4) Memory status
            var memRes = await InvokeAsync(server, sessionId, BackendCommands.SystemMemoryStatus, new { }, cts.Token);
            Assert.Equal(BackendResultStatuses.Ok, memRes.Status);
            var mem = BackendJson.Deserialize<MemoryStatusDto>(memRes.Data!.Value);
            Assert.True(mem.TotalPhys > 0);

            // 5) Clock environment v4, display interrupt, startup list
            var clockRes = await InvokeAsync(server, sessionId, BackendCommands.SystemClockEnvironmentRead, new { }, cts.Token);
            Assert.Equal(BackendResultStatuses.Ok, clockRes.Status);
            var clock = BackendJson.Deserialize<ClockEnvironmentStatus>(clockRes.Data!.Value);
            Assert.True(clock.RecordsReadable);

            var dispRes = await InvokeAsync(server, sessionId, BackendCommands.SystemDisplayInterruptList, new { }, cts.Token);
            Assert.Equal(BackendResultStatuses.Ok, dispRes.Status);
            var disp = BackendJson.Deserialize<DisplayInterruptPriorityReport>(dispRes.Data!.Value);
            Assert.True(disp.Complete);

            var startupRes = await InvokeAsync(server, sessionId, BackendCommands.SystemStartupList, new { }, cts.Token);
            Assert.Equal(BackendResultStatuses.Ok, startupRes.Status);
            var startup = BackendJson.Deserialize<StartupItemReport>(startupRes.Data!.Value);
            Assert.True(startup.Complete);

            // 6) NVIDIA 3 containers status
            foreach (var cmd in new[] { BackendCommands.SystemNvDisplayContainerStatus, BackendCommands.SystemNvTelemetryStatus, BackendCommands.SystemNvLocalSystemStatus })
            {
                var r = await InvokeAsync(server, sessionId, cmd, new { }, cts.Token);
                Assert.Equal(BackendResultStatuses.Ok, r.Status);
                var dto = BackendJson.Deserialize<NvDisplayContainerStatus>(r.Data!.Value);
                Assert.False(string.IsNullOrEmpty(dto.Detail));
            }

            // 7) Shader status & diagnose & game recording
            var shRes = await InvokeAsync(server, sessionId, BackendCommands.SystemShaderStatus, new { }, cts.Token);
            Assert.Equal(BackendResultStatuses.Ok, shRes.Status);
            _ = BackendJson.Deserialize<ShaderStatus>(shRes.Data!.Value);

            var diagRes = await InvokeAsync(server, sessionId, BackendCommands.SystemShaderDiagnose, new { }, cts.Token);
            Assert.Equal(BackendResultStatuses.Ok, diagRes.Status);
            _ = BackendJson.Deserialize<ShaderDiagnosis>(diagRes.Data!.Value);

            var recGameRes = await InvokeAsync(server, sessionId, BackendCommands.SystemGameRecordingStatus, new { }, cts.Token);
            Assert.Equal(BackendResultStatuses.Ok, recGameRes.Status);
            Assert.True(BackendJson.Deserialize<GameRecordingSnapshot>(recGameRes.Data!.Value).Complete);

            // 8) System tweaks, advanced, Bx backups, Bx service group resolve/status, Defender protection state
            var twRes = await InvokeAsync(server, sessionId, BackendCommands.SystemTweaksStatus, new { }, cts.Token);
            Assert.Equal(BackendResultStatuses.Ok, twRes.Status);
            Assert.NotEmpty(BackendJson.Deserialize<List<TweakStatus>>(twRes.Data!.Value));

            var advRes = await InvokeAsync(server, sessionId, BackendCommands.SystemAdvancedStatus, new { }, cts.Token);
            Assert.Equal(BackendResultStatuses.Ok, advRes.Status);
            Assert.NotEmpty(BackendJson.Deserialize<List<AdvancedTweakGroup>>(advRes.Data!.Value));

            var bxBakRes = await InvokeAsync(server, sessionId, BackendCommands.SystemBxBackups, new { }, cts.Token);
            Assert.Equal(BackendResultStatuses.Ok, bxBakRes.Status);
            Assert.True(BackendJson.Deserialize<BxBackupStatus>(bxBakRes.Data!.Value).Readable);

            var bxSvcRes = await InvokeAsync(server, sessionId, BackendCommands.SystemBxServiceGroupStatus, new BxServiceGroupArgs { GroupId = "svc-print" }, cts.Token);
            Assert.Equal(BackendResultStatuses.Ok, bxSvcRes.Status);
            _ = BackendJson.Deserialize<BxState>(bxSvcRes.Data!.Value);

            var defRes = await InvokeAsync(server, sessionId, BackendCommands.SystemDefenderProtectionState, new { }, cts.Token);
            Assert.Equal(BackendResultStatuses.Ok, defRes.Status);
            _ = BackendJson.Deserialize<DefenderProtectionState>(defRes.Data!.Value);

            // 9) Retired / guard rejections
            var drvPrep = await InvokeAsync(server, sessionId, BackendCommands.SystemPendulumDriverPrepare, new { }, cts.Token);
            Assert.Equal(BackendResultStatuses.Failed, drvPrep.Status);

            var fakeBx = await InvokeAsync(server, sessionId, BackendCommands.SystemBxServiceGroupResolve, new BxServiceGroupArgs { GroupId = "nonexistent-group" }, cts.Token);
            Assert.Equal(BackendResultStatuses.Failed, fakeBx.Status);

            var emptyOpt = await InvokeAsync(server, sessionId, BackendCommands.SystemOptimizeRun, new OptimizeRunArgs(), cts.Token);
            Assert.Equal(BackendResultStatuses.Failed, emptyOpt.Status);

            // 10) system.reconcile -> ReconcileSnapshot
            var reconcileRes = await InvokeAsync(server, sessionId, BackendCommands.SystemReconcile, new RecoverArgs(), cts.Token);
            Assert.Equal(BackendResultStatuses.Ok, reconcileRes.Status);
            var reconcileSnap = BackendJson.Deserialize<ReconcileSnapshot>(reconcileRes.Data!.Value);
            Assert.Equal(BackendModules.System, reconcileSnap.Module);
            Assert.True(reconcileSnap.Complete);

            // 11) Graceful stop -> exit 0
            await server.WriteAsync(BackendMessages.EncodeStop(BackendModules.System, sessionId, Guid.NewGuid()), cts.Token);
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
