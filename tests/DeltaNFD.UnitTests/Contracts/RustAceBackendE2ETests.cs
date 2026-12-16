using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text.Json;
using DeltaNFD.Backends;
using DeltaNFD.Services;

namespace DeltaNFD.UnitTests.Contracts;

[Trait("Category", "Contracts")]
public sealed class RustAceBackendE2ETests
{
    private static string ResolveAceExe()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var release = Path.Combine(dir.FullName, "src", "rust-backends", "target", "release", "delta-backend-ace.exe");
            if (File.Exists(release)) return release;
            dir = dir.Parent;
        }
        throw new FileNotFoundException("未找到 delta-backend-ace.exe，请先构建 backend-ace。");
    }

    private static string ComputeSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static async Task<BackendResult> InvokeAndAwaitResultAsync(
        NamedPipeServerStream server,
        Guid sessionId,
        string command,
        object args,
        CancellationToken ct)
    {
        var reqId = Guid.NewGuid();
        var bytes = BackendMessages.EncodeInvoke(
            BackendModules.Ace,
            sessionId,
            reqId,
            new BackendInvoke(command, JsonSerializer.SerializeToElement(args, BackendJson.SerializerOptions)));
        await server.WriteAsync(bytes, ct);
        await server.FlushAsync(ct);

        while (true)
        {
            var frame = await BackendFrameStream.ReadFrameAsync(server, ct);
            Assert.NotNull(frame);
            if (frame!.Type == BackendFrameType.Progress)
            {
                _ = BackendMessages.ParseProgress(frame.Payload);
                continue;
            }
            Assert.Equal(BackendFrameType.Result, frame.Type);
            Assert.Equal(reqId, frame.RequestId);
            return BackendMessages.ParseResult(frame.Payload);
        }
    }

    [Fact]
    public async Task RustAceBackendExecutesAllReadOnlyCommandsAndEnforcesCleanGuards()
    {
        var exe = ResolveAceExe();
        var expectedSha = ComputeSha256(exe);
        var testId = Guid.NewGuid();
        var isolatedRoot = Path.Combine(Path.GetTempPath(), "deltanfd-rust-ace-e2e-" + testId.ToString("N"));
        Directory.CreateDirectory(isolatedRoot);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(isolatedRoot, "isolated-test.marker"), testId.ToString("D"));
            var pipeName = "DeltaNFD.RustAce." + Guid.NewGuid().ToString("N");
            var sessionId = Guid.NewGuid();

            await using var server = new NamedPipeServerStream(
                pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

            var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true };
            psi.ArgumentList.Add("--backend");
            psi.ArgumentList.Add(BackendModules.Ace);
            psi.ArgumentList.Add("--pipe");
            psi.ArgumentList.Add(pipeName);
            psi.ArgumentList.Add("--host-pid");
            psi.ArgumentList.Add(Environment.ProcessId.ToString());
            psi.Environment["DELTANFD_BACKEND_ISOLATED_ROOT"] = isolatedRoot;
            psi.Environment["DELTANFD_BACKEND_ISOLATED_ID"] = testId.ToString("D");

            using var child = Process.Start(psi)!;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await server.WaitForConnectionAsync(cts.Token);

            // Handshake
            var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            var helloId = Guid.NewGuid();
            await server.WriteAsync(BackendMessages.EncodeHello(
                BackendModules.Ace, sessionId, helloId,
                new BackendHello(nonce, AppVersion.NumericText, isolatedRoot)), cts.Token);
            var readyFrame = await BackendFrameStream.ReadFrameAsync(server, cts.Token);
            var ready = BackendMessages.ParseReady(readyFrame!.Payload);
            Assert.Equal(expectedSha, ready.ImageSha256);
            Assert.Equal(1, ready.GameInstallationScopeVersion);
            Assert.Equal(child.StartTime.ToUniversalTime().Ticks, ready.StartTimeUtcTicks);

            // 1) ace.scan -> deserializes into exact V1 AceScanResult
            var scanRes = await InvokeAndAwaitResultAsync(server, sessionId, BackendCommands.AceScan, new GameInstallationArgs(), cts.Token);
            Assert.Equal(BackendResultStatuses.Ok, scanRes.Status);
            Assert.NotNull(scanRes.Data);
            var scan = BackendJson.Deserialize<AceScanResult>(scanRes.Data!.Value);
            Assert.Equal(6, scan.Services.Count);
            Assert.NotEmpty(scan.Paths);

            // 2) ace.core -> deserializes into exact V1 AceCoreCheckResult
            var coreRes = await InvokeAndAwaitResultAsync(server, sessionId, BackendCommands.AceCoreCheck, new GameInstallationArgs(), cts.Token);
            Assert.Equal(BackendResultStatuses.Ok, coreRes.Status);
            Assert.NotNull(coreRes.Data);
            var core = BackendJson.Deserialize<AceCoreCheckResult>(coreRes.Data!.Value);
            Assert.False(string.IsNullOrWhiteSpace(core.Summary));

            // 3) ace.reconcile -> deserializes into exact V1 ReconcileSnapshot
            var recRes = await InvokeAndAwaitResultAsync(server, sessionId, BackendCommands.AceReconcile, new { }, cts.Token);
            Assert.Equal(BackendResultStatuses.Ok, recRes.Status);
            Assert.NotNull(recRes.Data);
            var snapshot = BackendJson.Deserialize<ReconcileSnapshot>(recRes.Data!.Value);
            Assert.Equal(BackendModules.Ace, snapshot.Module);
            Assert.Single(snapshot.RecoveryScopes);
            Assert.False(snapshot.RecoveryScopes[0].Available);

            // 4) ace.vircheck -> deserializes into exact V1 AceVirtualizationCheckResult
            var virtRes = await InvokeAndAwaitResultAsync(server, sessionId, BackendCommands.AceVirtCheck, new { }, cts.Token);
            Assert.Equal(BackendResultStatuses.Ok, virtRes.Status);
            Assert.NotNull(virtRes.Data);
            var virt = BackendJson.Deserialize<AceVirtualizationCheckResult>(virtRes.Data!.Value);
            Assert.Equal(2, virt.Hardware.Count);
            Assert.NotEmpty(virt.System);

            // 5) Write Custom target into isolated settings.json and invoke ace.clean -> blocked + ExitAfterCommands exits 0!
            await File.WriteAllTextAsync(Path.Combine(isolatedRoot, "settings.json"), """{"GameTargetMode":"Custom"}""");
            var cleanRes = await InvokeAndAwaitResultAsync(server, sessionId, BackendCommands.AceClean, new GameInstallationArgs
            {
                Selection = new GameInstallationSelection { AllInstallations = true, SharedCleanupConfirmed = true }
            }, cts.Token);
            Assert.Equal(BackendResultStatuses.Failed, cleanRes.Status);
            Assert.Equal("ace.custom-target", cleanRes.Code);

            // ace.clean is in ExitAfterCommands: backend should send status(stopped) and exit 0 automatically
            var stopFrame = await BackendFrameStream.ReadFrameAsync(server, cts.Token);
            Assert.NotNull(stopFrame);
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
