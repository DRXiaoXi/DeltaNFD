using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DeltaNFD.Native;
using Microsoft.Win32.SafeHandles;

// A separate, non-elevated WinExe apphost. No product assembly/service, installer, window or
// application-data path is loaded. Every simulated action is one record in its own fixture cwd.
internal static class Program
{
    private const string RootVariable = "DELTA_FRAME_HANDOFF_FIXTURE_DIRECTORY";
    private const string Marker = ".frame-handoff-fixture";
    private const string Digest = "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF";
    private static string Exe => Path.ChangeExtension(typeof(Program).Assembly.Location, ".exe");
    private static string Case => Path.GetFileName(Environment.CurrentDirectory);
    private static string Dotnet => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe");
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            if (args is ["run" or "quick", var directory]) return Run(directory, args[0] == "quick").GetAwaiter().GetResult();
            if (!InFixture()) return 91;
            if (args is ["parent"]) return Parent();
            if (args.Length > 0 && args[0] == LowFrameHandoff.Argument) return Child(args);
            return 90;
        }
        catch (Exception ex)
        {
            if (InFixture()) File.WriteAllText($"error-{Environment.ProcessId}.txt", ex.ToString());
            return 99;
        }
    }

    private static bool InFixture() => Environment.GetEnvironmentVariable(RootVariable) is { } dir &&
        string.Equals(Path.GetFullPath(dir), Environment.CurrentDirectory, StringComparison.OrdinalIgnoreCase) && File.Exists(Marker);
    private static void Check(bool check, string detail) { if (!check) throw new Exception(detail); }
    private static void Record(string name, object value) => File.WriteAllText(name, JsonSerializer.Serialize(value, Json));

    private static async Task<int> Run(string directory, bool quick)
    {
        var root = Path.Combine(Path.GetFullPath(directory), $"run-{DateTime.UtcNow:yyyyMMddTHHmmssfffZ}-{Environment.ProcessId}");
        Directory.CreateDirectory(root);
        var scenarios = quick ? new[] { "success", "dispose", "foreign-parent", "generic-host" } : new[] {
            "success", "double-commit", "dispose", "lowercase", "short-digest", "parent-dies-before", "abnormal-exit", "lock-race", "exit-callback-failed", "revoke-io-timeout",
            "no-confirmation", "exit-timeout", "no-ready", "bad-ready", "no-ack", "bad-ack", "dispose-during-commit", "foreign-parent", "foreign-pipes", "other-image-dir", "generic-host", "extra-cli", "empty-stdin",
            "wrong-parent-pid", "wrong-child-pid", "wrong-start", "wrong-session", "zero-nonce", "oversized-hello", "wrong-proposal", "missing-seal", "wrong-seal", "late-seal", "trailing-after-seal" };
        var results = await Task.WhenAll(scenarios.Select(scenario => Task.Run(async () =>
        {
            var watch = Stopwatch.StartNew();
            var dir = Path.Combine(root, scenario);
            Directory.CreateDirectory(dir);
            await File.WriteAllTextAsync(Path.Combine(dir, Marker), "private fixture data; not a product permit\n");
            try
            {
                var generic = scenario is "generic-host" or "foreign-parent";
                var psi = new ProcessStartInfo(generic ? Dotnet : Exe) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = dir };
                if (generic) psi.ArgumentList.Add(typeof(Program).Assembly.Location);
                if (scenario == "foreign-pipes") { psi.RedirectStandardInput = true; psi.RedirectStandardOutput = true; psi.StandardInputEncoding = new UTF8Encoding(false); }
                psi.ArgumentList.Add("parent");
                psi.Environment[RootVariable] = dir;
                using var p = Process.Start(psi) ?? throw new Exception("fixture parent did not start");
                var limit = TimeSpan.FromSeconds(70);
                if (scenario == "success")
                {
                    await UntilFile(dir, "committed", limit);
                    await Task.Delay(220);
                    Check(!p.HasExited && !File.Exists(Path.Combine(dir, "child.done")), "child did not wait for original parent exit");
                    await File.WriteAllTextAsync(Path.Combine(dir, "let-parent-exit"), "test controller only");
                }
                await p.WaitForExitAsync().WaitAsync(limit);
                var expectedExit = scenario is "parent-dies-before" or "abnormal-exit" ? 17 : 0;
                Check(p.ExitCode == expectedExit, $"fixture parent exit {p.ExitCode}, expected {expectedExit}");
                if (scenario == "foreign-pipes")
                {
                    using var reader = p.StandardOutput; using var writer = p.StandardInput;
                    Check(reader.BaseStream.ReadByte() == -1, "private reply leaked to the grandparent's inherited pipe");
                }
                if (scenario != "generic-host")
                {
                    await UntilFile(dir, "child.done", limit);
                    var child = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(dir, "child.json"))).RootElement;
                    var expectedEnabled = scenario is "success" or "double-commit";
                    Check(child.GetProperty("enabled").GetBoolean() == expectedEnabled, "unexpected fake start count");
                    if (expectedEnabled || scenario == "lock-race")
                    {
                        Check(child.GetProperty("digest").GetString() == Digest && child.GetProperty("observedParentExit").GetBoolean(), "digest/exit mismatch");
                        Check(child.GetProperty("hiddenWindow").GetBoolean(), "READY without hidden native window");
                    }
                    if (scenario is "wrong-parent-pid" or "wrong-child-pid" or "wrong-start" or "wrong-session" or "zero-nonce" or "oversized-hello" or
                        "extra-cli" or "empty-stdin" or "foreign-parent" or "foreign-pipes" or "other-image-dir") Check(!child.GetProperty("accepted").GetBoolean(), "rejected origin/HELLO was accepted");
                    if (scenario is "dispose" or "lowercase" or "short-digest" or "parent-dies-before" or "abnormal-exit" or "no-confirmation" or "exit-callback-failed" or
                        "exit-timeout" or "wrong-proposal" or "missing-seal" or "wrong-seal" or "late-seal" or "trailing-after-seal") Check(child.GetProperty("accepted").GetBoolean() &&
                        child.GetProperty("digest").ValueKind == JsonValueKind.Null && child.GetProperty("hiddenWindow").GetBoolean(), "invalid later phase not distinguished from initial rejection");
                    if (scenario is "bad-ack" or "no-ack" or "dispose-during-commit") Check(!child.GetProperty("sealSeen").GetBoolean(), "failed Commit left final permit in pipe");
                }
                else Check(!File.Exists(Path.Combine(dir, "child.json")), "dotnet multiplexing host started child");
                return new { scenario, pass = true, milliseconds = watch.ElapsedMilliseconds, error = "" };
            }
            catch (Exception ex) { return new { scenario, pass = false, milliseconds = watch.ElapsedMilliseconds, error = ex.Message }; }
        })));
        var report = new { passed = results.Count(r => r.pass), total = results.Length, fixture = Exe, winExe = true, realProductOrBackend = false, results };
        var reportPath = Path.Combine(root, "results.json");
        await File.WriteAllTextAsync(reportPath, JsonSerializer.Serialize(report, Json));
        await File.WriteAllTextAsync(Path.Combine(directory, quick ? "latest-quick.json" : "latest-results.json"), JsonSerializer.Serialize(new { reportPath, report.passed, report.total }, Json));
        return results.All(r => r.pass) ? 0 : 1;
    }

    private static async Task UntilFile(string dir, string name, TimeSpan limit)
    {
        var watch = Stopwatch.StartNew();
        while (!File.Exists(Path.Combine(dir, name))) { if (watch.Elapsed > limit) throw new TimeoutException(name); await Task.Delay(20); }
    }

    private static int Parent()
    {
        File.WriteAllText("parent.id", Environment.ProcessId.ToString());
        if (Case == "generic-host") { Check(LowFrameHandoff.PrepareAsync().GetAwaiter().GetResult() is null, "generic host accepted"); return 0; }
        if (Case == "foreign-pipes")
        {
            // Force STARTF_USESTDHANDLES via stderr; stdin/out deliberately come from our own
            // parent. The actual immediate parent is still the correct apphost, but did NOT make them.
            var passthrough = new ProcessStartInfo(Exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
            passthrough.ArgumentList.Add(LowFrameHandoff.Argument);
            using var child = Process.Start(passthrough)!;
            Check(child.WaitForExit(5000) && child.ExitCode == 0, "third-party pipe sender not rejected promptly");
            return 0;
        }
        if (Case is "foreign-parent" or "other-image-dir" or "extra-cli" or "empty-stdin" or "wrong-parent-pid" or "wrong-child-pid" or "wrong-start" or "wrong-session" or
            "zero-nonce" or "oversized-hello" or "wrong-proposal" or "missing-seal" or "wrong-seal" or "late-seal" or "trailing-after-seal") return RawParent();
        using var offer = LowFrameHandoff.PrepareAsync().GetAwaiter().GetResult();
        if (Case is "no-ready" or "bad-ready") { Check(offer is null, "premature READY"); return 0; }
        Check(offer is not null, "valid hidden WinExe child failed to prepare");
        Check(File.Exists("hidden"), "parent received READY before test window was created");
        if (Case == "dispose") { offer!.Dispose(); UntilFile(".", "child.done", TimeSpan.FromSeconds(7)).GetAwaiter().GetResult(); return 0; }
        if (Case == "parent-dies-before") Environment.Exit(17); // deliberately skip managed cleanup
        if (Case == "no-confirmation") { UntilFile(".", "child.done", TimeSpan.FromSeconds(57)).GetAwaiter().GetResult(); return 0; }
        if (Case == "dispose-during-commit")
        {
            var started = Task.Run(() => { try { offer!.Commit(Digest); return true; } catch { return false; } });
            UntilFile(".", "proposal-seen", TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            offer!.Dispose();
            Check(!started.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult(), "concurrent disposal left a committed offer");
            return 0;
        }
        if (Case is "lowercase" or "short-digest" or "no-ack" or "bad-ack")
        {
            var failed = false;
            try { offer!.Commit(Case == "lowercase" ? Digest.ToLowerInvariant() : Case == "short-digest" ? Digest[..63] : Digest); }
            catch { failed = true; }
            Check(failed, "invalid digest or receipt succeeded");
            return 0; // A later clean exit must not revive any proposed digest.
        }
        offer!.Commit(Digest);
        File.WriteAllText("committed", "only the SEAL was handed off");
        if (Case == "exit-callback-failed")
        {
            try { throw new IOException("fixture GUI failed before exit"); } catch { offer.AbortFailedExit(); }
            UntilFile(".", "child.done", TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            return 0; // Later ordinary exit does not revive the sealed but revoked proposal.
        }
        if (Case == "revoke-io-timeout")
        {
            UntilFile(".", "input-closed", TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            var watch = Stopwatch.StartNew();
            offer.AbortFailedExit();
            Check(watch.Elapsed > TimeSpan.FromSeconds(26) && watch.Elapsed < TimeSpan.FromSeconds(37), "did not outlive the permit with a broken revoke channel");
            File.WriteAllText("fallback-finished", "no forced termination; permit lifetime elapsed while original parent remained alive");
            return 0;
        }
        if (Case == "double-commit")
        {
            var failed = false;
            try { offer.Commit(Digest); } catch (InvalidOperationException) { failed = true; }
            Check(failed, "offer committed twice");
        }
        offer.Dispose();
        if (Case == "success") UntilFile(".", "let-parent-exit", TimeSpan.FromSeconds(12)).GetAwaiter().GetResult();
        if (Case == "exit-timeout") UntilFile(".", "child.done", TimeSpan.FromSeconds(42)).GetAwaiter().GetResult();
        return Case == "abnormal-exit" ? 17 : 0;
    }

    private static int Child(string[] args)
    {
        Check(!string.Equals(Path.GetDirectoryName(Exe), Environment.CurrentDirectory, StringComparison.OrdinalIgnoreCase), "cwd replaced by binary directory");
        using var fixtureParent = Process.GetProcessById(int.Parse(File.ReadAllText("parent.id")));
        if (Case is "bad-ready" or "no-ack" or "bad-ack" or "dispose-during-commit" or "revoke-io-timeout") return RawChild();
        if (Case == "foreign-pipes")
        {
            Check(GetNamedPipeServerProcessId(GetStdHandle(-10), out var creatorIn) && GetNamedPipeServerProcessId(GetStdHandle(-11), out var creatorOut) &&
                creatorIn == creatorOut && creatorIn != fixtureParent.Id && creatorIn != Environment.ProcessId, "negative control must actually inherit two third-party pipes");
        }
        using var candidate = LowFrameHandoff.Accept(args);
        if (candidate is null) return Finish(accepted: false);
        if (Case == "no-ready") { Check(fixtureParent.WaitForExit(23_000), "parent did not time out waiting for READY"); return Finish(accepted: true); }
        var hwnd = CreateWindowExW(0, "STATIC", "Frame handoff private fixture", 0x80000000, 0, 0, 12, 12, 0, 0, 0, 0);
        Check(hwnd != 0 && !IsWindowVisible(hwnd), "failed to create invisible fixture window");
        try
        {
            File.WriteAllText("hidden", "own never-shown HWND");
            var digest = candidate.AwaitCommitAfterReady();
            Check(candidate.AwaitCommitAfterReady() is null, "candidate returned its permit twice");
            var observedParentExit = fixtureParent.WaitForExit(0);
            var enabled = false;
            if (digest is not null)
            {
                var label = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Environment.CurrentDirectory)))[..24];
                using var a = new Mutex(false, @"Local\DeltaNFD.Check.FrameA." + label);
                using var b = new Mutex(false, @"Local\DeltaNFD.Check.FrameB." + label);
                using var held = new ManualResetEventSlim(); using var leave = new ManualResetEventSlim();
                var raced = Case == "lock-race" ? Task.Run(() => { b.WaitOne(); try { held.Set(); leave.Wait(TimeSpan.FromSeconds(4)); } finally { b.ReleaseMutex(); } }) : null;
                if (raced is not null) Check(held.Wait(TimeSpan.FromSeconds(3)), "fixture racing lock holder did not enter");
                if (a.WaitOne(0)) { try { if (b.WaitOne(0)) { try { enabled = true; } finally { b.ReleaseMutex(); } } } finally { a.ReleaseMutex(); } }
                leave.Set(); raced?.GetAwaiter().GetResult();
            }
            return Finish(true, digest, observedParentExit, enabled, hiddenWindow: true);
        }
        finally { DestroyWindow(hwnd); }
    }

    private static int Finish(bool accepted, string? digest = null, bool observedParentExit = false, bool enabled = false, bool hiddenWindow = false, bool? sealSeen = null)
    {
        Record("child.json", new { accepted, digest, observedParentExit, enabled, hiddenWindow, sealSeen, pid = Environment.ProcessId, cwd = Environment.CurrentDirectory });
        File.WriteAllText("child.done", "");
        return 0;
    }

    // Independent test peer deliberately corrupts one element at a time. It never starts the
    // product; fixed spoof data exists only here. The counterpart executes the exact linked source.
    private static int RawParent()
    {
        var exe = Exe;
        if (Case == "other-image-dir")
        {
            var mirror = Directory.CreateDirectory(Path.Combine(Environment.CurrentDirectory, "same-bytes-different-directory")).FullName;
            foreach (var suffix in new[] { ".exe", ".dll", ".deps.json", ".runtimeconfig.json" })
            {
                var file = Path.ChangeExtension(Exe, suffix);
                File.Copy(file, Path.Combine(mirror, Path.GetFileName(file)));
            }
            exe = Path.Combine(mirror, Path.GetFileName(Exe));
        }
        var start = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = new UTF8Encoding(false) };
        start.ArgumentList.Add(LowFrameHandoff.Argument);
        if (Case == "extra-cli") start.ArgumentList.Add(Digest);
        using var self = Process.GetCurrentProcess();
        using var child = Process.Start(start)!;
        using var input = child.StandardInput; using var output = child.StandardOutput;
        if (Case is "foreign-parent" or "other-image-dir" or "extra-cli" or "empty-stdin")
        {
            input.Close(); Check(child.WaitForExit(5000) && child.ExitCode == 0, "bad CLI/foreign parent did not exit promptly");
            Check(output.BaseStream.ReadByte() == -1, "stranger received output");
            return 0;
        }
        var key = RandomNumberGenerator.GetBytes(32);
        if (Case == "zero-nonce") Array.Clear(key);
        var hello = new byte[Case == "oversized-hello" ? 69 : 68]; "DFH1"u8.CopyTo(hello);
        AddIdentity(hello.AsSpan(4), self); AddIdentity(hello.AsSpan(20), child); key.CopyTo(hello, 36);
        if (Case == "wrong-parent-pid") hello[4] ^= 1;
        if (Case == "wrong-child-pid") hello[20] ^= 1;
        if (Case == "wrong-start") hello[12] ^= 1;
        if (Case == "wrong-session") hello[8] ^= 1;
        input.BaseStream.Write(hello); input.BaseStream.Flush();
        if (Case is not ("wrong-proposal" or "missing-seal" or "wrong-seal" or "late-seal" or "trailing-after-seal"))
        {
            Check(child.WaitForExit(5000), "malformed HELLO did not close");
            Check(output.BaseStream.ReadByte() == -1, "malformed HELLO received data");
            return 0;
        }
        var ready = Get(output.BaseStream, 64);
        var session = Tag(key, "SESSION/1", ready[..32]);
        Check(ready[32..].SequenceEqual(Tag(session, "READY/1")), "independent peer rejected READY");
        var digest = Encoding.ASCII.GetBytes(Digest); var tag = Tag(session, "PROPOSE/1", digest);
        if (Case == "wrong-proposal") tag[0] ^= 1;
        input.BaseStream.Write([..digest, ..tag]); input.BaseStream.Flush();
        if (Case == "wrong-proposal") { Check(child.WaitForExit(5000), "corrupt proposal did not close"); return 0; }
        Check(Get(output.BaseStream, 32).SequenceEqual(Tag(session, "ACK/1", digest)), "missing proposal ACK");
        if (Case == "wrong-seal") { var seal = Tag(session, "SEAL/1", digest); seal[0] ^= 1; input.BaseStream.Write(seal); input.BaseStream.Flush(); }
        if (Case == "late-seal")
        {
            Check(child.WaitForExit(7000), "child ignored SEAL deadline");
            var late = Tag(session, "SEAL/1", digest);
            Check(!WriteFile(((FileStream)input.BaseStream).SafeFileHandle, late, late.Length, out var count, 0) && count == 0,
                "expired candidate still accepted pipe bytes");
        }
        if (Case == "trailing-after-seal")
        {
            input.BaseStream.Write(Tag(session, "SEAL/1", digest)); input.BaseStream.Flush();
            Thread.Sleep(150); // append AFTER the child had time to consume the otherwise valid seal
            input.BaseStream.WriteByte(0x77); input.BaseStream.Flush();
        }
        // Exit normally. A lost, counterfeit, late or tailed final SEAL must stay rejected.
        return 0;
    }

    private static int RawChild()
    {
        using var input = new FileStream(new SafeFileHandle(GetStdHandle(-10), true), FileAccess.Read);
        using var output = new FileStream(new SafeFileHandle(GetStdHandle(-11), false), FileAccess.Write);
        var hello = Get(input, 68); var key = hello[36..]; var challenge = RandomNumberGenerator.GetBytes(32);
        var session = Tag(key, "SESSION/1", challenge); var ready = Tag(session, "READY/1");
        if (Case == "bad-ready") ready[0] ^= 1;
        // A protocol-only negative peer; this file satisfies the fake parent's readiness assertion.
        File.WriteAllText("hidden", "malformed-peer substitution; no real READY accepted as permission");
        output.Write([.. challenge, ..ready]); output.Flush();
        if (Case == "bad-ready") return Finish(false);
        var proposal = Get(input, 96); var digest = proposal[..64];
        Check(proposal[64..].SequenceEqual(Tag(session, "PROPOSE/1", digest)), "fixture got invalid proposal");
        File.WriteAllText("proposal-seen", "only a proposal");
        if (Case == "revoke-io-timeout")
        {
            output.Write(Tag(session, "ACK/1", digest)); output.Flush();
            Check(Get(input, 32).SequenceEqual(Tag(session, "SEAL/1", digest)), "test did not reach post-commit reversal");
            input.Dispose(); // deny the revoke write, but keep this genuinely pinned candidate process alive
            File.WriteAllText("input-closed", "inject revoke-channel failure");
            UntilFile(".", "fallback-finished", TimeSpan.FromSeconds(41)).GetAwaiter().GetResult();
            return Finish(true, sealSeen: true);
        }
        if (Case == "bad-ack") { var ack = Tag(session, "ACK/1", digest); ack[0] ^= 1; output.Write(ack); output.Flush(); }
        var remainingByte = input.ReadByte(); // fake parent/disposal has a real 3s deadline
        return Finish(true, sealSeen: remainingByte != -1);
    }

    private static void AddIdentity(Span<byte> dest, Process process)
    {
        BinaryPrimitives.WriteInt32LittleEndian(dest, process.Id);
        BinaryPrimitives.WriteInt32LittleEndian(dest[4..], process.SessionId);
        BinaryPrimitives.WriteInt64LittleEndian(dest[8..], process.StartTime.ToUniversalTime().Ticks);
    }
    private static byte[] Tag(byte[] key, string kind, byte[]? data = null) => HMACSHA256.HashData(key.AsSpan(), [.. Encoding.ASCII.GetBytes("DeltaNFD/frame-lite/" + kind + ":"), ..data ?? []]);
    private static byte[] Get(Stream stream, int count) { var buffer = new byte[count]; stream.ReadExactly(buffer); return buffer; }
    [DllImport("kernel32.dll")] private static extern nint GetStdHandle(int std);
    [DllImport("kernel32.dll")] private static extern bool GetNamedPipeServerProcessId(nint pipe, out uint pid);
    [DllImport("kernel32.dll")] private static extern bool WriteFile(SafeFileHandle handle, byte[] bytes, int size, out int sent, nint overlapped);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern nint CreateWindowExW(uint ex, string cls, string title, uint style, int x, int y, int w, int h, nint parent, nint menu, nint module, nint p);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint hwnd);
}
