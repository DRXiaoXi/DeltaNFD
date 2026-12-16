using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DeltaNFD.Backends;
using DeltaNFD.Services;

namespace DeltaNFD.UnitTests.Contracts;

[Trait("Category", "Contracts")]
public sealed class RustRuntimeBackendE2ETests
{
    private static string ResolveExe()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var release = Path.Combine(dir.FullName, "src", "rust-backends", "target", "release", "delta-backend-runtime.exe");
            if (File.Exists(release)) return release;
            dir = dir.Parent;
        }
        throw new FileNotFoundException("未找到 delta-backend-runtime.exe，请先构建 backend-runtime。");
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
            BackendModules.Runtime, sessionId, reqId,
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
    public async Task RustRuntimeBackendMatchesV1ContractsAndReadOnlyCommands()
    {
        var exe = ResolveExe();

        // 0) Exact --describe parity for all 22 commands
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
            var spec = BackendModules.All[BackendModules.Runtime];
            Assert.Equal($"DeltaNFD official backend: {spec.Id} ({spec.DisplayName}) exe={spec.ExecutableName}", lines[0]);
            Assert.Equal("commands=" + string.Join(",", spec.Commands.OrderBy(c => c, StringComparer.Ordinal)), lines[1]);
        }

        var expectedSha = ComputeSha256(exe);
        var testId = Guid.NewGuid();
        var isolatedRoot = Path.Combine(Path.GetTempPath(), "deltanfd-rust-runtime-e2e-" + testId.ToString("N"));
        Directory.CreateDirectory(isolatedRoot);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(isolatedRoot, "isolated-test.marker"), testId.ToString("D"));
            var pipeName = "DeltaNFD.RustRuntime." + Guid.NewGuid().ToString("N");
            var sessionId = Guid.NewGuid();

            await using var server = new NamedPipeServerStream(
                pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

            var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true };
            psi.ArgumentList.Add("--backend");
            psi.ArgumentList.Add(BackendModules.Runtime);
            psi.ArgumentList.Add("--pipe");
            psi.ArgumentList.Add(pipeName);
            psi.ArgumentList.Add("--host-pid");
            psi.ArgumentList.Add(Environment.ProcessId.ToString());
            psi.Environment["DELTANFD_BACKEND_ISOLATED_ROOT"] = isolatedRoot;
            psi.Environment["DELTANFD_BACKEND_ISOLATED_ID"] = testId.ToString("D");

            using var child = Process.Start(psi)!;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await server.WaitForConnectionAsync(cts.Token);

            var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            await server.WriteAsync(BackendMessages.EncodeHello(
                BackendModules.Runtime, sessionId, Guid.NewGuid(),
                new BackendHello(nonce, AppVersion.NumericText, isolatedRoot)), cts.Token);
            var readyFrame = await BackendFrameStream.ReadFrameAsync(server, cts.Token);
            var ready = BackendMessages.ParseReady(readyFrame!.Payload);
            Assert.Equal(expectedSha, ready.ImageSha256);

            // 1) runtime.status -> RuntimeGuardStatus
            var statusRes = await InvokeAsync(server, sessionId, BackendCommands.RuntimeStatus, new { }, cts.Token);
            Assert.Equal(BackendResultStatuses.Ok, statusRes.Status);
            var status = BackendJson.Deserialize<RuntimeGuardStatus>(statusRes.Data!.Value);
            Assert.True(status.IfeoTotal >= 3);

            // 2) runtime.file-use.scan -> RuntimeFileUseScan (live Restart Manager)
            var fileUseRes = await InvokeAsync(server, sessionId, BackendCommands.RuntimeFileUseScan, new RuntimeFileUseScanArgs { Scope = RuntimeFileUseScope.Vc14 }, cts.Token);
            Assert.Equal(BackendResultStatuses.Ok, fileUseRes.Status);
            var fileUse = BackendJson.Deserialize<RuntimeFileUseScan>(fileUseRes.Data!.Value);
            Assert.True(fileUse.Success, $"runtime.file-use.scan failed: {fileUse.Message}");
            Assert.False(string.IsNullOrEmpty(fileUse.SnapshotId));

            // 3) runtime.vc14.scan -> Vc14Scan (live msi.dll)
            var vcScanRes = await InvokeAsync(server, sessionId, BackendCommands.Vc14Scan, new { }, cts.Token);
            Assert.Equal(BackendResultStatuses.Ok, vcScanRes.Status);
            var vcScan = BackendJson.Deserialize<Vc14Scan>(vcScanRes.Data!.Value);
            Assert.NotNull(vcScan.Products);

            // 4) runtime.vc14.preview (retired V142 rejected, V144 accepted)
            var badPrev = await InvokeAsync(server, sessionId, BackendCommands.Vc14Preview, new Vc14RepairArgs { Baseline = Vc14Baseline.V142 }, cts.Token);
            Assert.Equal(BackendResultStatuses.Ok, badPrev.Status);
            var badDto = BackendJson.Deserialize<Vc14ReinstallPreview>(badPrev.Data!.Value);
            Assert.False(badDto.CanRepair);

            var okPrev = await InvokeAsync(server, sessionId, BackendCommands.Vc14Preview, new Vc14RepairArgs { Baseline = Vc14Baseline.V144 }, cts.Token);
            Assert.Equal(BackendResultStatuses.Ok, okPrev.Status);
            var okDto = BackendJson.Deserialize<Vc14ReinstallPreview>(okPrev.Data!.Value);
            Assert.Equal(Vc14Baseline.V144, okDto.Baseline);

            // 5) runtime.vc14.force-replace.preview -> 51 items
            var forcePrevRes = await InvokeAsync(server, sessionId, BackendCommands.Vc14ForceReplacePreview, new Vc14ForceReplaceArgs { Baseline = Vc14Baseline.V144 }, cts.Token);
            Assert.Equal(BackendResultStatuses.Ok, forcePrevRes.Status);
            var forcePrev = BackendJson.Deserialize<Vc14ForceReplacePreview>(forcePrevRes.Data!.Value);
            Assert.Equal(51, forcePrev.Items.Count);

            // 6) runtime.non-cpp.preview -> 186 DirectX items
            var nonCppRes = await InvokeAsync(server, sessionId, BackendCommands.RuntimeNonCppPreview, new { }, cts.Token);
            Assert.Equal(BackendResultStatuses.Ok, nonCppRes.Status);
            var nonCpp = BackendJson.Deserialize<NonCppRuntimePreview>(nonCppRes.Data!.Value);
            Assert.Equal(186, nonCpp.Files.Count);

            // 7) runtime.high-fps.preview rejects StrongMode=true
            var strongRes = await InvokeAsync(server, sessionId, BackendCommands.RuntimeHighFpsPreview, new RuntimeHighFpsArgs { StrongMode = true }, cts.Token);
            Assert.Equal(BackendResultStatuses.Ok, strongRes.Status);
            var strongDto = BackendJson.Deserialize<RuntimeHighFpsPreview>(strongRes.Data!.Value);
            Assert.False(strongDto.CanRepair);

            // 8) runtime.safe-uninstall.preview
            var safeRes = await InvokeAsync(server, sessionId, BackendCommands.RuntimeSafeUninstallPreview, new { }, cts.Token);
            Assert.Equal(BackendResultStatuses.Ok, safeRes.Status);
            var safeDto = BackendJson.Deserialize<RuntimeSafeUninstallPreview>(safeRes.Data!.Value);
            Assert.NotNull(safeDto.Entries);

            // 9) runtime.vc14.legacy-clean explicitly rejected
            var legacyRes = await InvokeAsync(server, sessionId, BackendCommands.Vc14LegacyClean, new { }, cts.Token);
            Assert.Equal(BackendResultStatuses.Failed, legacyRes.Status);

            // 10) runtime.reconcile -> ReconcileSnapshot
            var recRes = await InvokeAsync(server, sessionId, BackendCommands.RuntimeReconcile, new RecoverArgs(), cts.Token);
            Assert.Equal(BackendResultStatuses.Ok, recRes.Status);
            var rec = BackendJson.Deserialize<ReconcileSnapshot>(recRes.Data!.Value);
            Assert.Equal(BackendModules.Runtime, rec.Module);
            Assert.True(rec.Complete);

            // 11) Invalid recover scope rejected
            var badRec = await InvokeAsync(server, sessionId, BackendCommands.RuntimeRecover, new RecoverArgs { Scope = "bad-scope" }, cts.Token);
            Assert.Equal(BackendResultStatuses.Failed, badRec.Status);

            // 12) Graceful stop -> exit 0
            await server.WriteAsync(BackendMessages.EncodeStop(BackendModules.Runtime, sessionId, Guid.NewGuid()), cts.Token);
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
