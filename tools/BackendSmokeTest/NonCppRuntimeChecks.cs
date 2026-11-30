using DeltaNFD.Backends;
using DeltaNFD.Services;
using System.Reflection.PortableExecutable;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text.Json;

internal static class NonCppRuntimeChecks
{
    internal static async Task RunAsync()
    {
        var count = 0;
        void Check(bool ok, string name) { if (!ok) throw new Exception(name); count++; Console.WriteLine("PASS " + name); }
        Check(BackendModules.IsReadOnly(BackendModules.Runtime, BackendCommands.RuntimeNonCppPreview), "non-C++ preview read-only boundary");
        Check(BackendModules.RequiresWriteIntent(BackendModules.Runtime, BackendCommands.RuntimeNonCppRepair), "non-C++ repair requires intent");
        Check(EmergencyPolicyVerifier.CanBlock(BackendCommands.RuntimeNonCppRepair), "non-C++ repair emergency gate");
        Check(new Vc14RepairArgs().Baseline == Vc14Baseline.V144 && new Vc14ReinstallPreview(new([], [], []), [], "", false, "").Baseline == Vc14Baseline.V144, "new contracts fixed 144");
        Check(!Vc14Baseline.V142.IsSupported() && Vc14Baseline.V144.IsSupported(), "only 144 admitted");
        Check(!(await Vc14Maintenance.PreviewAsync(baseline: Vc14Baseline.V142)).CanRepair, "retired baseline preview rejected before system queries");
        Check(!(await Vc14Maintenance.RepairAsync("", null, default, baseline: Vc14Baseline.V142)).Success, "retired baseline repair rejected without execution");
        Check((int)Vc14Baseline.V142 == 0 && (int)Vc14Baseline.V144 == 1, "historical wire values preserved");
        var catalog = NonCppRuntimeMaintenance.Sources();
        Check(catalog.Length == 186, "catalog exact 186");
        Check(catalog.Count(f => f.OsManaged) == 4, "four OS entries excluded");
        Check(catalog.Count(f => f.RegisterCom && !f.OsManaged) == 54, "54 explicit COM exports");
        foreach (var f in catalog) { NonCppRuntimeMaintenance.Validate(f); count++; }
        var root = Path.Combine(Path.GetTempPath(), "DeltaNFD-noncpp-checks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var bytes = File.ReadAllBytes(typeof(NonCppRuntimeChecks).Assembly.Location);
            using var pe = new PEReader(new MemoryStream(bytes));
            var arch = (ushort)pe.PEHeaders.CoffHeader.Machine == 0x8664 ? "x64" : "x86";
            var f = new NonCppSource("d3dx9_43.dll", arch, arch + "/d3dx9_43.dll", Convert.ToHexString(SHA256.HashData(bytes)), "1.0.0.0", bytes.Length, false, false);
            var e = new Fake(root);
            Directory.CreateDirectory(Path.Combine(e.Assets, arch)); Directory.CreateDirectory(Path.GetDirectoryName(e.Target(f))!);
            File.WriteAllBytes(Path.Combine(e.Assets, f.RelativePath), bytes);
            var scan = await NonCppRuntimeMaintenance.PreviewAsync(e, [f], default);
            Check(scan.CanRepair && scan.Files.Single().NeedsRepair, "missing detected");
            Check(!File.Exists(e.Target(f)), "preview never writes target");
            var bad = await NonCppRuntimeMaintenance.RepairAsync(e, [f], "stale", null, default);
            Check(!bad.Success && !File.Exists(e.Target(f)), "stale fingerprint rejected");
            e.Block = "game/authority unknown";
            Check(!(await NonCppRuntimeMaintenance.RepairAsync(e, [f], scan.Fingerprint, null, default)).Success, "environment rejection");
            e.Block = null;
            var applied = await NonCppRuntimeMaintenance.RepairAsync(e, [f], scan.Fingerprint, null, default);
            Check(applied.Success, "missing repair: " + applied.Message);
            Check(File.ReadAllBytes(e.Target(f)).SequenceEqual(bytes), "written bytes verified");
            Check(e.RegisterCount == 0, "non COM never registers");
            scan = await NonCppRuntimeMaintenance.PreviewAsync(e, [f], default);
            Check(!scan.Files.Single().NeedsRepair && scan.CanRepair, "healthy file retained and completed backup not blocker");
            // New public installations carry no DX DLL. An existing backup is still independent of media.
            Directory.Move(e.Assets, e.Assets + "-offline");
            var missingMedia = await NonCppRuntimeMaintenance.PreviewAsync(e, [f], default);
            Check(!missingMedia.CanRepair && missingMedia.RecoveryPending && missingMedia.Blocker.Contains("DirectXMediaImport.exe"), "missing user media has one actionable blocker while preserving the restore state");
            Check((await NonCppRuntimeMaintenance.RestoreAsync(e, [f], null, default)).Success && !File.Exists(e.Target(f)), "created file restored to missing");
            Directory.Move(e.Assets + "-offline", e.Assets);
            File.WriteAllText(e.Target(f), "corrupt old bytes");
            scan = await NonCppRuntimeMaintenance.PreviewAsync(e, [f], default);
            Check(scan.CanRepair && scan.Files.Single().NeedsRepair, "invalid PE classified repairable");
            var beforeAcl = SampleFakeTarget(e, f);
            var corruptRepair = await NonCppRuntimeMaintenance.RepairAsync(e, [f], scan.Fingerprint, null, default);
            var afterAcl = SampleFakeTarget(e, f);
            if (!corruptRepair.Success)
            {
                // The same private Fake root as the original test. Read-only observations; never adjust a target ACL.
                var recordedAcl = SampleFakeJournal(e, f);
                try
                {
                    ReportAclPair("before.path/before.handle", beforeAcl.Path, beforeAcl.Handle);
                    ReportAclPair("after.path/after.handle", afterAcl.Path, afterAcl.Handle);
                    ReportAclPair("before.path/after.path", beforeAcl.Path, afterAcl.Path);
                    ReportAclPair("before.handle/after.path", beforeAcl.Handle, afterAcl.Path);
                    ReportAclPair("journal/before.handle", recordedAcl, beforeAcl.Handle);
                    ReportAclPair("journal/before.path", recordedAcl, beforeAcl.Path);
                    ReportAclPair("journal/after.path", recordedAcl, afterAcl.Path);
                }
                catch (Exception) { Console.WriteLine("ACL-FIXTURE comparisonAvailable=False"); }
            }
            Check(corruptRepair.Success, $"corrupt repair: {corruptRepair.Message}; partial={corruptRepair.IsPartial}; unknown={corruptRepair.OutcomeUnknown}");
            var originalRestore = await NonCppRuntimeMaintenance.RestoreAsync(e, [f], null, default);
            Check(originalRestore.Success, $"existing bytes ACL restore: {originalRestore.Message}; partial={originalRestore.IsPartial}; unknown={originalRestore.OutcomeUnknown}");
            Check(File.ReadAllText(e.Target(f)) == "corrupt old bytes", "original bytes exactly restored");
            var os = f with { Name = "xinput9_1_0.dll", RelativePath = arch + "/xinput9_1_0.dll", OsManaged = true };
            scan = await NonCppRuntimeMaintenance.PreviewAsync(e, [os], default);
            Check(scan.CanRepair && !scan.Files.Single().NeedsRepair, "missing OS component diagnostic only");
            File.WriteAllText(Path.Combine(e.Assets, f.RelativePath), "tampered");
            Check(!(await NonCppRuntimeMaintenance.PreviewAsync(e, [f], default)).CanRepair, "tampered source blocked");
            File.WriteAllBytes(Path.Combine(e.Assets, f.RelativePath), bytes);
            e.Trust = false;
            Check(!(await NonCppRuntimeMaintenance.PreviewAsync(e, [f], default)).CanRepair, "untrusted source blocked");
            e.Trust = true;
            scan = await NonCppRuntimeMaintenance.PreviewAsync(e, [f], default);
            var interrupted = await NonCppRuntimeMaintenance.RepairAsync(e, [f], scan.Fingerprint,
                new SyncProgress(() => File.WriteAllText(Path.Combine(e.Assets, f.RelativePath), "truncated source")), default);
            Check(!interrupted.Success, "staging failure reported");
            Check(File.ReadAllText(e.Target(f)) == "corrupt old bytes", "staging failure leaves original complete");
            Check((await NonCppRuntimeMaintenance.RestoreAsync(e, [f], null, default)).Success, "uncommitted write journal recoverable");
            Check(!Directory.EnumerateFiles(Path.GetDirectoryName(e.Target(f))!, "*.tmp").Any(), "failed stage cleaned");
            File.WriteAllBytes(Path.Combine(e.Assets, f.RelativePath), bytes);
            scan = await NonCppRuntimeMaintenance.PreviewAsync(e, [f], default);
            Check((await NonCppRuntimeMaintenance.RepairAsync(e, [f], scan.Fingerprint, null, default)).Success, "repeat repair keeps earlier backups separate");
            var journalPath = Path.Combine(e.State, "journal.json");
            var journal = JsonSerializer.Deserialize<NonCppJournal>(File.ReadAllText(journalPath))!;
            File.WriteAllText(journalPath, JsonSerializer.Serialize(journal with { Files = [journal.Files[0] with { Acl = "" }] }));
            Check(!(await NonCppRuntimeMaintenance.RestoreAsync(e, [f], null, default)).Success, "missing ACL cannot discharge restore");
            Check(!(await NonCppRuntimeMaintenance.RestoreAsync(e, [f], null, default)).Success && File.Exists(journalPath), "retry verifies ACL even when bytes already restored");
            File.WriteAllText(journalPath, JsonSerializer.Serialize(journal));
            Check((await NonCppRuntimeMaintenance.RestoreAsync(e, [f], null, default)).Success, "valid ACL evidence finishes retry");
            var com = f with { RegisterCom = true };
            scan = await NonCppRuntimeMaintenance.PreviewAsync(e, [com], default);
            Check((await NonCppRuntimeMaintenance.RepairAsync(e, [com], scan.Fingerprint, null, default)).Success && e.RegisterCount == 1, "explicit COM adapter only");
            var restored = await NonCppRuntimeMaintenance.RestoreAsync(e, [com], null, default);
            Check(!restored.Success && restored.OutcomeUnknown, "COM not falsely rolled back");
            Check((await NonCppRuntimeMaintenance.PreviewAsync(e, [com], default)).RecoveryPending, "COM responsibility evidence retained");
        }
        finally { Directory.Delete(root, true); }
        Console.WriteLine($"NonCppRuntimeChecks: {count} passed (fake environment; no Windows/DLL execution)");
    }
    // Fixture-only readback. Descriptors stay in memory: emit only fixed labels, booleans, flags and counts.
    private const AccessControlSections AclParts = AccessControlSections.Owner | AccessControlSections.Group | AccessControlSections.Access;
    private const ControlFlags DaclBits = ControlFlags.DiscretionaryAclPresent | ControlFlags.DiscretionaryAclDefaulted |
        ControlFlags.DiscretionaryAclAutoInheritRequired | ControlFlags.DiscretionaryAclAutoInherited | ControlFlags.DiscretionaryAclProtected;
    private sealed class AclSample(string text, RawSecurityDescriptor raw)
    {
        internal readonly string Text = text;
        internal readonly RawSecurityDescriptor Raw = raw;
    }
    private static AclSample? Observe(Func<AclSample> read)
    {
        try { return read(); }
        catch (Exception) { return null; } // An unavailable observation must never mask the original repair assertion.
    }
    private static AclSample FileSample(FileSecurity value) => new(value.GetSecurityDescriptorSddlForm(AclParts),
        new RawSecurityDescriptor(value.GetSecurityDescriptorBinaryForm(), 0));
    private static (AclSample? Path, AclSample? Handle) SampleFakeTarget(Fake e, NonCppSource f)
    {
        var path = e.Target(f);
        var byPath = Observe(() => FileSample(new FileInfo(path).GetAccessControl(AclParts)));
        var byHandle = Observe(() =>
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return FileSample(stream.GetAccessControl());
        }); // Always close the reader before RepairAsync or any restore is called.
        return (byPath, byHandle);
    }
    private static AclSample? SampleFakeJournal(Fake e, NonCppSource f) => Observe(() =>
    {
        var path = Path.Combine(e.State, "journal.json");
        NonCppRuntimeMaintenance.NoLinks(path);
        if (new FileInfo(path).Length > 1024 * 1024) throw new InvalidDataException();
        var journal = JsonSerializer.Deserialize<NonCppJournal>(File.ReadAllText(path))!;
        var text = journal.Files.Single(x => x.Name == f.Name && x.Architecture == f.Architecture).Acl;
        // The journal stores SDDL, not native ACL bytes. Its RawAcl is decoded from that stored text.
        return new AclSample(text, new RawSecurityDescriptor(text));
    });
    private static byte[]? DaclBytes(RawAcl? acl)
    {
        if (acl is null) return null;
        var bytes = new byte[acl.BinaryLength];
        acl.GetBinaryForm(bytes, 0);
        return bytes;
    }
    private static bool SameAceSequence(RawAcl? a, RawAcl? b)
    {
        if (a is null || b is null) return a is null && b is null;
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; ++i)
            if (!a[i].Equals(b[i])) return false; // GenericAce.Equals compares its binary form, never prints its contents.
        return true;
    }
    private static void ReportAclPair(string pair, AclSample? left, AclSample? right)
    {
        if (left is null || right is null)
        {
            Console.WriteLine($"ACL-FIXTURE {pair} leftAvailable={left is not null} rightAvailable={right is not null}");
            return;
        }
        var a = left.Raw; var b = right.Raw;
        var da = a.DiscretionaryAcl; var db = b.DiscretionaryAcl;
        var ba = DaclBytes(da); var bb = DaclBytes(db);
        var rawEqual = ba is null || bb is null ? ba is null && bb is null : ba.AsSpan().SequenceEqual(bb);
        Console.WriteLine($"ACL-FIXTURE {pair} textEqual={string.Equals(left.Text, right.Text, StringComparison.Ordinal)} " +
            $"ownerEqual={Equals(a.Owner, b.Owner)} groupEqual={Equals(a.Group, b.Group)} " +
            $"daclTextEqual={a.GetSddlForm(AccessControlSections.Access) == b.GetSddlForm(AccessControlSections.Access)} " +
            $"daclBytesEqual={rawEqual} aceOrderEqual={SameAceSequence(da, db)} " +
            $"controlFlags=0x{(ushort)a.ControlFlags:X4}/0x{(ushort)b.ControlFlags:X4} " +
            $"daclFlags=0x{(ushort)(a.ControlFlags & DaclBits):X4}/0x{(ushort)(b.ControlFlags & DaclBits):X4} " +
            $"aclRevision={da?.Revision ?? 0}/{db?.Revision ?? 0} aceCount={da?.Count ?? -1}/{db?.Count ?? -1}");
    }
    private sealed class SyncProgress(Action action) : IProgress<string>
    {
        public void Report(string _) => action();
    }
    private sealed class Fake(string root) : INonCppRuntimeEnvironment
    {
        public string Assets => Path.Combine(root, "assets");
        public string State => Path.Combine(root, "state");
        public string Target(NonCppSource f) => Path.Combine(root, "targets", f.Architecture, f.Name);
        public string? Block; public bool Trust = true; public int RegisterCount;
        public Task<string?> BlockerAsync(CancellationToken token) => Task.FromResult(Block);
        public bool Trusted(string path) => Trust;
        public Task RegisterAsync(NonCppSource f, string path, CancellationToken token) { RegisterCount++; return Task.CompletedTask; }
    }
}
