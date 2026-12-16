using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DeltaNFD.Native;

// No WinUI, settings, named rendezvous, command interpreter, backend or frame operations here.
// The caller confirms before Prepare, rechecks before Commit, and takes BOTH application locks
// after AwaitCommitAfterReady returns. READY promises only that the hidden native window exists.
internal static class LowFrameHandoff
{
    internal const string Argument = "--frame-lite-handoff";
    private const int PrepareMs = 15_000, RecheckMs = 45_000, ReceiptMs = 3_000, ExitMs = 30_000;
    private const int KeySize = 32, IdentitySize = 16, HelloSize = 4 + 2 * IdentitySize + KeySize;
    private const int DigestSize = 64, ProposalSize = DigestSize + KeySize;

    internal static async Task<Offer?> PrepareAsync()
    {
        var deadline = Until(PrepareMs);
        var attempt = Task.Run(() => Prepare(deadline));
        try { return await attempt.WaitAsync(TimeSpan.FromMilliseconds(PrepareMs)).ConfigureAwait(false); }
        catch (TimeoutException)
        {
            // OS image/open/start can take time even without a shell. Don't strand the UI or give
            // a late worker a way to commit; close the unclaimed offer if it races the timeout.
            _ = attempt.ContinueWith(static t =>
            {
                if (t.Status == TaskStatus.RanToCompletion) t.Result?.Dispose();
                else _ = t.Exception;
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return null;
        }
    }

    private static Offer? Prepare(long deadline)
    {
        Link? link = null;
        try
        {
            using var self = Pin((uint)Environment.ProcessId);
            var parent = Identify(self);
            var image = AppHost(parent);
            // No shell, verb/elevation, PATH lookup, custom environment or working-directory override.
            var start = new ProcessStartInfo(image)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true,
                StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = new UTF8Encoding(false)
            };
            start.ArgumentList.Add(Argument);
            // Hold this exact local apphost against replacement between selection and identity checks.
            using var imageLease = File.Open(image, FileMode.Open, FileAccess.Read, FileShare.Read);
            CheckTime(deadline);
            using var child = Process.Start(start) ?? throw new IOException("未创建帧格小窗进程。");
            using var input = child.StandardInput;
            using var output = child.StandardOutput;
            var peer = Identify(child.SafeHandle);
            if (ParentId(child.SafeHandle) != parent.Id || !IsPair(parent, peer)) return null;
            link = Link.Copy(child.SafeHandle, ((FileStream)output.BaseStream).SafeFileHandle,
                ((FileStream)input.BaseStream).SafeFileHandle);
            var key = RandomNumberGenerator.GetBytes(KeySize);
            CheckTime(deadline);
            link.Send(Hello(parent, peer, key));
            var ready = link.Receive(2 * KeySize, deadline);
            var session = Tag(key, "SESSION/1", ready.AsSpan(0, KeySize));
            if (!Matches(ready.AsSpan(KeySize), Tag(session, "READY/1"))) return null;
            link.CheckAlive();
            var offer = new Offer(link, session, Until(RecheckMs));
            link = null;
            return offer;
        }
        catch (Exception ex) when (Expected(ex)) { return null; }
        finally { link?.Dispose(); }
    }

    internal static Candidate? Accept(IReadOnlyList<string> args)
    {
        if (args.Count != 1 || args[0] != Argument) return null;
        Link? link = null;
        try
        {
            using var self = Pin((uint)Environment.ProcessId);
            var child = Identify(self);
            _ = AppHost(child); // Never accept a dotnet.exe / general-purpose host, even from another dotnet.exe.
            // Discover the OS-recorded parent ourselves. Keep the same kernel process object until exit;
            // a PID supplied/reused later, a copied exe at another path or an older dead parent is not it.
            using var pin = Pin(ParentId(self));
            var parent = Identify(pin);
            if (!IsPair(parent, child)) return null;
            using var read = BorrowStandard(-10);
            using var write = BorrowStandard(-11);
            // Both anonymous pipe endpoints were originally opened by our parent. Check this before
            // reading or emitting even one byte: an inherited-from PID alone is not proof of the sender.
            if (read.DangerousGetHandle() == write.DangerousGetHandle() ||
                !ParentPipe(read, parent.Id) || !ParentPipe(write, parent.Id)) return null;
            link = Link.Copy(pin, read, write);
            // We now exclusively own private, non-inheritable duplicates. Don't pass the original
            // handoff handles to future backends or leave stdout attached to a dead UI process.
            RetireStandard(-10, read);
            RetireStandard(-11, write);
            var hello = link.Receive(HelloSize, Until(PrepareMs));
            var key = hello.AsSpan(HelloSize - KeySize).ToArray();
            if (Array.TrueForAll(key, b => b == 0) || !Matches(hello, Hello(parent, child, key))) return null;
            link.CheckAlive();
            var challenge = RandomNumberGenerator.GetBytes(KeySize);
            var candidate = new Candidate(link, challenge, Tag(key, "SESSION/1", challenge));
            link = null;
            return candidate;
        }
        catch (Exception ex) when (Expected(ex)) { return null; }
        finally { link?.Dispose(); }
    }

    internal sealed class Offer : IDisposable
    {
        private readonly Link _link;
        private readonly byte[] _session;
        private readonly long _expires;
        private readonly object _gate = new();
        private bool _used, _sealed, _closed;
        private long _lastPossiblePermit;
        internal Offer(Link link, byte[] session, long expires) => (_link, _session, _expires) = (link, session, expires);

        // Successful return means SEAL was written, not that the new process has started frame
        // mode. In particular a valid proposal or its ACK is never permission.
        internal void Commit(string digest)
        {
            lock (_gate)
            {
                if (_used || _closed) throw new InvalidOperationException("本次帧格交接已结束。");
                _used = true;
            }
            try
            {
                if (!ValidDigest(digest)) throw new ArgumentException("设置摘要必须为 64 位大写十六进制。", nameof(digest));
                CheckTime(_expires);
                _link.CheckAlive();
                var bytes = Encoding.ASCII.GetBytes(digest);
                var receiptDeadline = Math.Min(_expires, Until(ReceiptMs));
                _link.Send([.. bytes, .. Tag(_session, "PROPOSE/1", bytes)]);
                var ack = _link.Receive(KeySize, receiptDeadline);
                if (!Matches(ack, Tag(_session, "ACK/1", bytes))) throw Invalid();
                var seal = Tag(_session, "SEAL/1", bytes);
                lock (_gate)
                {
                    if (_closed) throw new ObjectDisposedException(nameof(Offer));
                    CheckTime(receiptDeadline);
                    _link.CheckAlive();
                    _lastPossiblePermit = Until(ExitMs); // child starts its exit budget BEFORE sending ACK
                    _link.Send(seal); // Last fallible operation. No flush/receipt/peer recheck after this write.
                    _sealed = true;
                }
            }
            catch { Dispose(); throw; }
        }

        // Call before Dispose if the GUI's post-Commit exit callback itself throws. The child
        // requires an exact stream ending at SEAL after the original parent dies. One extra byte
        // invalidates it even if the GUI later exits normally within the exit deadline.
        internal void AbortFailedExit()
        {
            lock (_gate)
            {
                if (_closed) return;
                try { if (_sealed) _link.Send([0]); }
                catch (Exception ex) when (Expected(ex))
                {
                    // If the revoke byte itself can't be delivered, keep this failed exit callback
                    // alive until the pinned child exits or even its latest possible permit expires.
                    // No force kill and no possibly-successful cancellation reported from a pipe error.
                    _link.OutlivePermit(_lastPossiblePermit);
                }
                finally { Dispose(); }
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_closed) return;
                _closed = true;
                _link.Dispose(); // EOF without SEAL is cancellation, even if the UI later exits normally.
            }
        }
    }

    internal sealed class Candidate : IDisposable
    {
        private readonly Link _link;
        private readonly byte[] _challenge, _session;
        private int _used;
        internal Candidate(Link link, byte[] challenge, byte[] session) => (_link, _challenge, _session) = (link, challenge, session);

        // Call once, on the thread that owns the already-created hidden native window.
        internal string? AwaitCommitAfterReady()
        {
            if (Interlocked.Exchange(ref _used, 1) != 0) return null;
            try
            {
                _link.CheckAlive();
                _link.Send([.. _challenge, .. Tag(_session, "READY/1")]);
                var proposal = _link.Receive(ProposalSize, Until(RecheckMs));
                var bytes = proposal.AsSpan(0, DigestSize);
                var digest = Encoding.ASCII.GetString(bytes);
                if (!ValidDigest(digest) || !Matches(proposal.AsSpan(DigestSize), Tag(_session, "PROPOSE/1", bytes))) return null;
                _link.CheckAlive(); // No ACK (and therefore no SEAL) after the real parent has died.
                // Anchor BEFORE ACK: suspending/rescheduling this thread must not renew a permit.
                var exitBy = Until(ExitMs);
                var sealBy = Until(ReceiptMs);
                _link.Send(Tag(_session, "ACK/1", bytes));
                // An immediate clean exit AFTER the final write is normal; consume buffered SEAL first.
                var seal = _link.Receive(KeySize, sealBy, allowBufferedAfterExit: true);
                if (!Matches(seal, Tag(_session, "SEAL/1", bytes)) || !_link.WaitForCleanExit(exitBy)) return null;
                return digest;
            }
            catch (Exception ex) when (Expected(ex)) { return null; }
            finally { Dispose(); }
        }

        public void Dispose() => _link.Dispose();
    }

    private static bool ValidDigest(string? value) => value is { Length: DigestSize } &&
        value.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F');

    private static byte[] Tag(byte[] key, string purpose, ReadOnlySpan<byte> payload = default) =>
        HMACSHA256.HashData(key.AsSpan(), [.. Encoding.ASCII.GetBytes("DeltaNFD/frame-lite/" + purpose + ":"), .. payload]);
    private static bool Matches(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b) => CryptographicOperations.FixedTimeEquals(a, b);

    private sealed record Identity(uint Id, uint Session, long StartTicks, string Image);
    private static bool IsPair(Identity parent, Identity child) => parent.Id != child.Id && parent.StartTicks <= child.StartTicks &&
        parent.Session == child.Session && string.Equals(parent.Image, child.Image, StringComparison.Ordinal); // including case-sensitive NTFS directories

    private static byte[] Hello(Identity parent, Identity child, byte[] key)
    {
        var message = new byte[HelloSize];
        "DFH1"u8.CopyTo(message);
        Put(message.AsSpan(4, IdentitySize), parent);
        Put(message.AsSpan(4 + IdentitySize, IdentitySize), child);
        key.CopyTo(message, HelloSize - KeySize);
        return message;
        static void Put(Span<byte> dest, Identity id)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(dest, id.Id);
            BinaryPrimitives.WriteUInt32LittleEndian(dest[4..], id.Session);
            BinaryPrimitives.WriteInt64LittleEndian(dest[8..], id.StartTicks);
        }
    }

    private static string AppHost(Identity self)
    {
        var entry = Assembly.GetEntryAssembly();
        var procPath = Environment.ProcessPath;
        if (entry is null || entry != typeof(LowFrameHandoff).Assembly ||
            string.IsNullOrEmpty(procPath) ||
            !Path.IsPathFullyQualified(procPath) ||
            !string.Equals(Path.GetFullPath(procPath), self.Image, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.Combine(AppContext.BaseDirectory, entry.GetName().Name + ".exe"), self.Image, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Path.GetFileName(self.Image), "dotnet.exe", StringComparison.OrdinalIgnoreCase)) throw Invalid();
        return self.Image;
    }

    private static Identity Identify(SafeProcessHandle pin)
    {
        if (WaitForSingleObject(pin, 0) != WaitTimeout) throw Invalid();
        var id = GetProcessId(pin);
        var path = new StringBuilder(32_768);
        var size = (uint)path.Capacity;
        if (id == 0 || !ProcessIdToSessionId(id, out var session) || !GetProcessTimes(pin, out var created, out _, out _, out _) ||
            created <= 0 || !QueryFullProcessImageNameW(pin, 0, path, ref size) || !Path.IsPathFullyQualified(path.ToString())) throw Invalid();
        return new(id, session, DateTime.FromFileTimeUtc(created).Ticks, Path.GetFullPath(path.ToString()));
    }

    private static uint ParentId(SafeProcessHandle process)
    {
        var size = Marshal.SizeOf<BasicInformation>();
        if (NtQueryInformationProcess(process, 0, out var info, size, out var returned) != 0 || returned != size ||
            (nuint)info.ProcessId != GetProcessId(process) || (nuint)info.ParentId is 0 or > uint.MaxValue) throw Invalid();
        return (uint)info.ParentId;
    }

    private static SafeProcessHandle Pin(uint pid)
    {
        var pin = OpenProcess(0x00100000 | 0x1000, false, pid); // SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION
        if (!pin.IsInvalid) return pin;
        pin.Dispose();
        throw Invalid();
    }

    private static SafeFileHandle BorrowStandard(int number)
    {
        var handle = new SafeFileHandle(GetStdHandle(number), ownsHandle: false);
        if (!handle.IsInvalid) return handle;
        handle.Dispose();
        throw Invalid();
    }

    private static bool ParentPipe(SafeFileHandle pipe, uint pid) => GetFileType(pipe) == 3 &&
        GetNamedPipeServerProcessId(pipe, out var server) && server == pid &&
        GetNamedPipeClientProcessId(pipe, out var client) && client == pid;

    private static void RetireStandard(int number, SafeFileHandle borrowed)
    {
        if (!SetStdHandle(number, 0)) throw Invalid();
        using var original = new SafeFileHandle(borrowed.DangerousGetHandle(), ownsHandle: true);
    }

    // Never wait on StreamReader.ReadLine, overlapped thread-pool reads or an unlimited WriteFile.
    // There is just one reader and at most one tiny fixed frame outstanding on either private pipe.
    internal sealed class Link : IDisposable
    {
        private readonly SafeProcessHandle _peer;
        private readonly SafeFileHandle _read, _write;
        private Link(SafeProcessHandle peer, SafeFileHandle read, SafeFileHandle write) => (_peer, _read, _write) = (peer, read, write);

        internal static Link Copy(SafeProcessHandle peer, SafeFileHandle read, SafeFileHandle write)
        {
            var p = new SafeProcessHandle(Duplicate(peer), ownsHandle: true);
            try
            {
                var r = new SafeFileHandle(Duplicate(read), ownsHandle: true);
                try
                {
                    var w = new SafeFileHandle(Duplicate(write), ownsHandle: true);
                    try
                    {
                        uint nonBlocking = 1; // PIPE_NOWAIT: a full peer pipe fails/short-writes; never hang the UI.
                        if (!SetNamedPipeHandleState(w, ref nonBlocking, 0, 0)) throw Invalid();
                        return new(p, r, w);
                    }
                    catch { w.Dispose(); throw; }
                }
                catch { r.Dispose(); throw; }
            }
            catch { p.Dispose(); throw; }
        }

        private static nint Duplicate(SafeHandle handle)
        {
            if (!DuplicateHandle(new nint(-1), handle, new nint(-1), out var copy, 0, false, 2)) throw Invalid();
            return copy;
        }

        internal void CheckAlive() { if (WaitForSingleObject(_peer, 0) != WaitTimeout) throw Invalid(); }
        internal bool WaitForCleanExit(long deadline)
        {
            while (true)
            {
                CheckTime(deadline);
                if (PeekNamedPipe(_read, 0, 0, 0, out var tail, 0))
                {
                    if (tail != 0) return false; // revocation, including one posted after we consumed SEAL
                    var state = WaitForSingleObject(_peer, Math.Min(TimeLeft(deadline), 32u));
                    if (state == WaitTimeout) continue;
                    // After the parent exits its private writer must be gone too. An inherited writer
                    // held by another process, or any late extra frame, makes this stream ineligible.
                    if (state != 0 || PeekNamedPipe(_read, 0, 0, 0, out _, 0)) return false;
                }
                if (Marshal.GetLastWin32Error() != 109) return false; // ERROR_BROKEN_PIPE: exact EOF
                if (WaitForSingleObject(_peer, TimeLeft(deadline)) != 0 || !GetExitCodeProcess(_peer, out var code) || code != 0) return false;
                CheckTime(deadline);
                return true;
            }
        }

        internal void OutlivePermit(long deadline)
        {
            while (TimeLeft(deadline) is var ms and > 0)
            {
                if (WaitForSingleObject(_peer, ms) == 0) return;
                if (TimeLeft(deadline) is var left and > 0) Thread.Sleep((int)left);
            }
        }

        internal void Send(byte[] bytes)
        {
            if (bytes.Length > ProposalSize || !WriteFile(_write, bytes, bytes.Length, out var count, 0) || count != bytes.Length) throw Invalid();
        }

        internal byte[] Receive(int size, long until, bool allowBufferedAfterExit = false)
        {
            if (size is <= 0 or > ProposalSize) throw Invalid();
            while (true)
            {
                CheckTime(until);
                if (!allowBufferedAfterExit) CheckAlive();
                if (!PeekNamedPipe(_read, 0, 0, 0, out var available, 0) || available > size) throw Invalid();
                if (available == size)
                {
                    var bytes = new byte[size];
                    if (!ReadFile(_read, bytes, size, out var read, 0) || read != size) throw Invalid();
                    CheckTime(until);
                    return bytes;
                }
                if (allowBufferedAfterExit && WaitForSingleObject(_peer, 0) != WaitTimeout)
                {
                    // The parent may have written and exited between PeekNamedPipe and the wait.
                    if (!PeekNamedPipe(_read, 0, 0, 0, out available, 0) || available != size) throw Invalid();
                    continue;
                }
                Thread.Sleep(10); // Handshake only; there is no resident polling thread or pending read.
            }
        }

        public void Dispose() { _read.Dispose(); _write.Dispose(); _peer.Dispose(); }
    }

    private static bool Expected(Exception ex) => ex is IOException or InvalidDataException or Win32Exception or InvalidOperationException or
        UnauthorizedAccessException or ArgumentException or TimeoutException or NotSupportedException or CryptographicException;
    private static InvalidDataException Invalid() => new("帧格进程身份或一次性交接消息未通过核验。");
    private static long Until(int ms) => Stopwatch.GetTimestamp() + Stopwatch.Frequency * ms / 1000;
    private static uint TimeLeft(long deadline) => (uint)Math.Max(0, Math.Ceiling((deadline - Stopwatch.GetTimestamp()) * 1000.0 / Stopwatch.Frequency));
    private static void CheckTime(long until) { if (Stopwatch.GetTimestamp() >= until) throw new TimeoutException("等待帧格进程交接超时。"); }

    private const uint WaitTimeout = 258;
    [StructLayout(LayoutKind.Sequential)]
    private struct BasicInformation { internal nint Reserved1, Peb, Reserved2, Reserved3, ProcessId, ParentId; }
    [DllImport("ntdll.dll")] private static extern int NtQueryInformationProcess(SafeProcessHandle process, int kind, out BasicInformation info, int size, out int length);
    [DllImport("kernel32.dll")] private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] private static extern uint GetProcessId(SafeProcessHandle process);
    [DllImport("kernel32.dll")] private static extern bool ProcessIdToSessionId(uint pid, out uint session);
    [DllImport("kernel32.dll")] private static extern bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit, out long kernel, out long user);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, StringBuilder buffer, ref uint length);
    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint ms);
    [DllImport("kernel32.dll")] private static extern bool GetExitCodeProcess(SafeProcessHandle handle, out uint code);
    [DllImport("kernel32.dll")] private static extern nint GetStdHandle(int number);
    [DllImport("kernel32.dll")] private static extern bool SetStdHandle(int number, nint handle);
    [DllImport("kernel32.dll")] private static extern uint GetFileType(SafeFileHandle handle);
    [DllImport("kernel32.dll")] private static extern bool GetNamedPipeServerProcessId(SafeFileHandle handle, out uint pid);
    [DllImport("kernel32.dll")] private static extern bool GetNamedPipeClientProcessId(SafeFileHandle handle, out uint pid);
    [DllImport("kernel32.dll")] private static extern bool DuplicateHandle(nint source, SafeHandle handle, nint target, out nint copy, uint access, bool inherit, uint options);
    [DllImport("kernel32.dll")] private static extern bool SetNamedPipeHandleState(SafeFileHandle pipe, ref uint mode, nint count, nint timeout);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool PeekNamedPipe(SafeFileHandle pipe, nint buffer, uint size, nint read, out uint available, nint remaining);
    [DllImport("kernel32.dll")] private static extern bool ReadFile(SafeFileHandle file, [Out] byte[] bytes, int count, out int read, nint overlapped);
    [DllImport("kernel32.dll")] private static extern bool WriteFile(SafeFileHandle file, byte[] bytes, int count, out int written, nint overlapped);
}
