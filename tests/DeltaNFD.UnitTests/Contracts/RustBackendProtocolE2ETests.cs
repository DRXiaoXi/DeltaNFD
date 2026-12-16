using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using DeltaNFD.Backends;
using DeltaNFD.Services;
using Microsoft.Win32.SafeHandles;

namespace DeltaNFD.UnitTests.Contracts;

[Trait("Category", "Contracts")]
public sealed class RustBackendProtocolE2ETests
{
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);

    private static string ResolveProbeExe()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var release = Path.Combine(dir.FullName, "src", "rust-backends", "target", "release", "delta-v1-contract-probe.exe");
            if (File.Exists(release)) return release;
            var debug = Path.Combine(dir.FullName, "src", "rust-backends", "target", "debug", "delta-v1-contract-probe.exe");
            if (File.Exists(debug)) return debug;
            dir = dir.Parent;
        }
        throw new FileNotFoundException("未找到 delta-v1-contract-probe.exe，请先在 src/rust-backends 执行 cargo build。");
    }

    private static string ComputeSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    [Fact]
    public void DescribeAndIsolatedEnvGuardMatchV1Contract()
    {
        var exe = ResolveProbeExe();

        // 1) --describe matches exact V1 2-line format
        var describeInfo = new ProcessStartInfo(exe, "--describe")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            CreateNoWindow = true,
        };
        using (var p = Process.Start(describeInfo)!)
        {
            var stdout = p.StandardOutput.ReadToEnd();
            p.WaitForExit(5000);
            Assert.Equal(0, p.ExitCode);
            var lines = stdout.Replace("\r\n", "\n").TrimEnd('\n').Split('\n');
            Assert.Equal(2, lines.Length);
            var spec = BackendModules.All[BackendModules.Ace];
            Assert.Equal($"DeltaNFD official backend: {spec.Id} ({spec.DisplayName}) exe={spec.ExecutableName}", lines[0]);
            Assert.Equal("commands=" + string.Join(",", spec.Commands.OrderBy(c => c, StringComparer.Ordinal)), lines[1]);
        }

        // 2) Invalid DELTANFD_BACKEND_ISOLATED_* returns ExitUsage (2)
        var badEnvInfo = new ProcessStartInfo(exe, "--describe")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        badEnvInfo.Environment["DELTANFD_BACKEND_ISOLATED_ROOT"] = @"C:\nonexistent-isolated-root";
        badEnvInfo.Environment["DELTANFD_BACKEND_ISOLATED_ID"] = "not-a-guid";
        using (var p = Process.Start(badEnvInfo)!)
        {
            p.WaitForExit(5000);
            Assert.Equal(2, p.ExitCode);
        }
    }

    [Fact]
    public async Task FullIpc10HandshakeProgressCancelDuplicateAndGracefulStop()
    {
        var exe = ResolveProbeExe();
        var expectedSha = ComputeSha256(exe);
        var pipeName = "DeltaNFD.RustProbe." + Guid.NewGuid().ToString("N");
        var sessionId = Guid.NewGuid();

        await using var server = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

        var startInfo = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add("--backend");
        startInfo.ArgumentList.Add(BackendModules.Ace);
        startInfo.ArgumentList.Add("--pipe");
        startInfo.ArgumentList.Add(pipeName);
        startInfo.ArgumentList.Add("--host-pid");
        startInfo.ArgumentList.Add(Environment.ProcessId.ToString());

        using var child = Process.Start(startInfo)!;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        await server.WaitForConnectionAsync(cts.Token);
        Assert.True(GetNamedPipeClientProcessId(server.SafePipeHandle, out var clientPid));
        Assert.Equal((uint)child.Id, clientPid);

        // 1) Handshake: hello -> ready (exact V1 BackendClient validation!)
        var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var helloReqId = Guid.NewGuid();
        var helloBytes = BackendMessages.EncodeHello(
            BackendModules.Ace,
            sessionId,
            helloReqId,
            new BackendHello(nonce, AppVersion.NumericText, Path.GetTempPath()));
        await server.WriteAsync(helloBytes, cts.Token);
        await server.FlushAsync(cts.Token);

        var readyFrame = await BackendFrameStream.ReadFrameAsync(server, cts.Token);
        Assert.NotNull(readyFrame);
        Assert.Equal(BackendFrameType.Ready, readyFrame!.Type);
        Assert.Equal(BackendModules.Ace, readyFrame.Module);
        Assert.Equal(sessionId, readyFrame.SessionId);
        Assert.Equal(helloReqId, readyFrame.RequestId);

        var ready = BackendMessages.ParseReady(readyFrame.Payload);
        Assert.Equal(nonce, ready.Nonce);
        Assert.Equal(AppVersion.NumericText, ready.ModuleVersion);
        Assert.Equal(0, ready.ProtocolMinor);
        Assert.Equal(child.Id, ready.Pid);
        // Critical: exact 100ns FILETIME -> .NET UTC ticks parity!
        Assert.Equal(child.StartTime.ToUniversalTime().Ticks, ready.StartTimeUtcTicks);
        Assert.Equal(Path.GetFullPath(exe), Path.GetFullPath(ready.ImagePath), ignoreCase: true);
        Assert.Equal(expectedSha, ready.ImageSha256);
        Assert.Equal(1, ready.GameInstallationScopeVersion);

        // 2) Ping -> Pong
        var pingId = Guid.NewGuid();
        var pingFrame = BackendProtocol.Encode(BackendFrameType.Ping, BackendModules.Ace, sessionId, pingId, "{}");
        await server.WriteAsync(pingFrame, cts.Token);
        var pong = await BackendFrameStream.ReadFrameAsync(server, cts.Token);
        Assert.NotNull(pong);
        Assert.Equal(BackendFrameType.Pong, pong!.Type);
        Assert.Equal(pingId, pong.RequestId);

        // 3) Invoke with ordered progress -> result
        var scanReqId = Guid.NewGuid();
        var invokeBytes = BackendMessages.EncodeInvoke(
            BackendModules.Ace,
            sessionId,
            scanReqId,
            new BackendInvoke(BackendCommands.AceScan, System.Text.Json.JsonSerializer.SerializeToElement(new { echo = "hello-rust" })));
        await server.WriteAsync(invokeBytes, cts.Token);

        var p1Frame = await BackendFrameStream.ReadFrameAsync(server, cts.Token);
        Assert.Equal(BackendFrameType.Progress, p1Frame!.Type);
        var p1 = BackendMessages.ParseProgress(p1Frame.Payload);
        Assert.Equal(25, p1.Percent);
        Assert.Equal("scan", p1.Stage);

        var p2Frame = await BackendFrameStream.ReadFrameAsync(server, cts.Token);
        Assert.Equal(BackendFrameType.Progress, p2Frame!.Type);
        var p2 = BackendMessages.ParseProgress(p2Frame.Payload);
        Assert.Equal(100, p2.Percent);

        var resFrame = await BackendFrameStream.ReadFrameAsync(server, cts.Token);
        Assert.Equal(BackendFrameType.Result, resFrame!.Type);
        Assert.Equal(scanReqId, resFrame.RequestId);
        var res = BackendMessages.ParseResult(resFrame.Payload);
        Assert.Equal(BackendResultStatuses.Ok, res.Status);
        Assert.Equal("ace.scan.ok", res.Code);
        Assert.NotNull(res.Data);
        Assert.Equal("hello-rust", res.Data!.Value.GetProperty("echo").GetString());

        // 4) Duplicate requestId -> request.duplicate
        await server.WriteAsync(invokeBytes, cts.Token);
        var dupFrame = await BackendFrameStream.ReadFrameAsync(server, cts.Token);
        var dupRes = BackendMessages.ParseResult(dupFrame!.Payload);
        Assert.Equal(BackendResultStatuses.Failed, dupRes.Status);
        Assert.Equal("request.duplicate", dupRes.Code);

        // 5) Disallowed command -> command.not-allowed
        var badCmdId = Guid.NewGuid();
        var badCmdBytes = BackendMessages.EncodeInvoke(
            BackendModules.Ace,
            sessionId,
            badCmdId,
            new BackendInvoke("cmd.exe /c whoami", System.Text.Json.JsonSerializer.SerializeToElement(new { })));
        await server.WriteAsync(badCmdBytes, cts.Token);
        var badCmdFrame = await BackendFrameStream.ReadFrameAsync(server, cts.Token);
        var badCmdRes = BackendMessages.ParseResult(badCmdFrame!.Payload);
        Assert.Equal(BackendResultStatuses.Failed, badCmdRes.Status);
        Assert.Equal("command.not-allowed", badCmdRes.Code);

        // 6) In-flight busy rejection + cancel
        var slowId = Guid.NewGuid();
        var slowBytes = BackendMessages.EncodeInvoke(
            BackendModules.Ace,
            sessionId,
            slowId,
            new BackendInvoke(BackendCommands.AceScan, System.Text.Json.JsonSerializer.SerializeToElement(new { sleepMs = 4000 })));
        await server.WriteAsync(slowBytes, cts.Token);
        // Drain the two initial progress frames so we know handler is actively running
        var sp1 = await BackendFrameStream.ReadFrameAsync(server, cts.Token);
        Assert.Equal(BackendFrameType.Progress, sp1!.Type);
        var sp2 = await BackendFrameStream.ReadFrameAsync(server, cts.Token);
        Assert.Equal(BackendFrameType.Progress, sp2!.Type);

        // Send concurrent invoke -> backend.busy
        var busyId = Guid.NewGuid();
        var busyBytes = BackendMessages.EncodeInvoke(
            BackendModules.Ace,
            sessionId,
            busyId,
            new BackendInvoke(BackendCommands.AceCoreCheck, System.Text.Json.JsonSerializer.SerializeToElement(new { })));
        await server.WriteAsync(busyBytes, cts.Token);
        var busyFrame = await BackendFrameStream.ReadFrameAsync(server, cts.Token);
        Assert.Equal(busyId, busyFrame!.RequestId);
        var busyRes = BackendMessages.ParseResult(busyFrame.Payload);
        Assert.Equal("backend.busy", busyRes.Code);

        // Cancel slow request -> command.cancelled
        var cancelBytes = BackendMessages.EncodeCancel(BackendModules.Ace, sessionId, Guid.NewGuid(), slowId);
        await server.WriteAsync(cancelBytes, cts.Token);
        var cancelResFrame = await BackendFrameStream.ReadFrameAsync(server, cts.Token);
        Assert.Equal(slowId, cancelResFrame!.RequestId);
        var cancelRes = BackendMessages.ParseResult(cancelResFrame.Payload);
        Assert.Equal(BackendResultStatuses.Cancelled, cancelRes.Status);
        Assert.Equal("command.cancelled", cancelRes.Code);

        // 7) Graceful Stop -> status(state="stopped", data=OperationResult(true)) + exit 0
        var stopBytes = BackendMessages.EncodeStop(BackendModules.Ace, sessionId, Guid.NewGuid());
        await server.WriteAsync(stopBytes, cts.Token);
        var stoppedFrame = await BackendFrameStream.ReadFrameAsync(server, cts.Token);
        Assert.Equal(BackendFrameType.Status, stoppedFrame!.Type);
        var stopped = BackendMessages.ParseStatus(stoppedFrame.Payload);
        Assert.Equal(BackendMessages.StateStopped, stopped.State);
        Assert.NotNull(stopped.Data);
        var cleanup = BackendJson.Deserialize<OperationResult>(stopped.Data!.Value);
        Assert.True(cleanup.Success);

        Assert.True(child.WaitForExit(5000));
        Assert.Equal(0, child.ExitCode);
    }
}
