using System.Security.Cryptography;
using DeltaNFD.ColorStudio;
using DeltaNFD.DisplayNative;
using DeltaNFD.Services;
using D = DeltaNFD.DisplayNative.WindowsSdrDisplay;

// A process-private replacement for the *entire* Windows profile bridge. There is deliberately
// no P/Invoke or machine color directory in this test binary. Files staged by the real lease are
// under the test's new data root; the production lease still has to verify their original bytes.
namespace DeltaNFD.DisplayNative
{
    internal sealed class WindowsMhcNative : IMhcProfileNative
    {
        private static MhcTable Empty => new([], null, null);
        internal MhcSnapshot Current = new(new string('A', 64), new string('B', 64), "夹具主屏", "S-1-5-21-1000", true, false, Empty, Empty, null);
        internal int Reads, Writes;
        internal string? InstalledHash;
        public MhcSnapshot Read(string proposedName) { Reads++; return Current.Freeze(proposedName); }
        public MhcWrite ChangeChecked(MhcSnapshot expected, string proposedName, MhcOp op, MhcFile? file, string? installSourcePath, Func<bool> confirmationIsCurrent)
        {
            if (!Read(proposedName).Matches(expected) || !confirmationIsCurrent()) return new(false, false, "夹具：确认已变化");
            Writes++; var s = Current; var u = s.User;
            switch (op)
            {
                case MhcOp.Install:
                    InstalledHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(installSourcePath!)));
                    if (InstalledHash != file!.Sha256.ToUpperInvariant()) return new(true, false, "夹具：传入了改写的 ICC");
                    Current = s with { Installed = file }; break;
                case MhcOp.Add:
                    if (u.Has(file!)) return new(true, false, "重复关联");
                    u = u with { Associated = [.. u.Associated, file!] };
                    if (u.Default(s.ExtendedMode) is null) u = u.WithDefault(s.ExtendedMode, file);
                    Current = s with { User = u }; break;
                case MhcOp.SetDefault:
                    if (!u.Has(file!)) return new(true, false, "未关联");
                    Current = s with { User = u.WithDefault(s.ExtendedMode, file) }; break;
                case MhcOp.Remove:
                    u = u with { Associated = u.Associated.Where(x => !MhcFile.Same(x, file)).ToArray() };
                    if (MhcFile.Same(u.Default(s.ExtendedMode),file)) u = u.WithDefault(s.ExtendedMode,u.Associated.FirstOrDefault());
                    Current = s with { User = u }; break;
                case MhcOp.EnablePerUser: Current = s with { UsePerUser = true, User = s.System }; break;
                case MhcOp.DisablePerUser: Current = s with { UsePerUser = false }; break;
                default: throw new NotSupportedException();
            }
            return new(true, true, "夹具确认");
        }
    }
}

internal static class NativeProfileChecks
{
    private static Mhc2Profile Synthetic()
    {
        var s = IccSrgb.Create(4); var tags = IccBinary.Directory(s);
        var l = IccBinary.Typed("XYZ ", 20); IccBinary.Wi32(l, 12, 80 << 16);
        var m = IccBinary.Typed("MHC2", 36); IccBinary.Wi32(m, 12, 8192); IccBinary.Wi32(m, 16, 80 << 16);
        tags.Add(new("lumi", l)); tags.Add(new("MHC2", m));
        return Mhc2Profile.TryImport(IccBinary.Pack(s, tags)) ?? throw new InvalidDataException("夹具 MHC2 应分流到原生路径。");
    }
    internal static async Task Run(Action<bool, string> check, string parent)
    {
        CheckMonitorBinding(check);
        var root = Path.Combine(parent, "native-workspace-" + Guid.NewGuid().ToString("N"));
        bool frame = false, offline = false, temporaryMode = false;
        var port = new WindowsMhcNative();
        var lease = new MhcProfileLease(root, port);
        ColorDisplayWorkspace Open() => new(root, frameActive: () => frame, blocked: () => offline, resolutionActive: () => temporaryMode, nativeProfiles: new MhcProfileLease(root,port));
        var w = new ColorDisplayWorkspace(root, frameActive: () => frame, blocked: () => offline, resolutionActive: () => temporaryMode, nativeProfiles: lease);
        var profile = Synthetic();
        CheckInheritedScope(check, parent, profile);
        check(w.CanApplyNativeProfile && !w.CanRestoreNativeProfile && !w.HasNativeObligation && w.CanApplyColor && w.NativeProfileStatus.Length > 0 && port.Reads == 0 && !Directory.Exists(root), "cold MHC status and controls perform no Windows calls or writes");
        temporaryMode = true; check(!(await w.ReviewNativeApplyAsync(profile)).Success && !w.CanApplyNativeProfile && port.Reads == 0,"temporary resolution blocks setting a profile before Windows access"); temporaryMode = false;
        frame = true; check(!(await w.ReviewNativeApplyAsync(profile)).Success && port.Reads == 0,"active frame mode requires an explicit stop before a new native default"); frame = false;
        offline = true; check(!w.CanApplyNativeProfile && !(await w.ReviewNativeApplyAsync(profile)).Success && port.Reads == 0,"offline management blocks a new native default"); offline = false;
        var ticket = await w.ReviewNativeApplyAsync(profile);
        check(ticket.Success && ticket.Message.Contains("夹具主屏") && port.Reads > 0 && port.Writes == 0 && !w.HasNativeObligation && !Directory.Exists(root),"review identifies the monitor but does not install, associate or stage the file");
        w.Transition(true); var late = await w.ApplyNativeAsync(ticket, profile); w.Transition(false);
        check(late.Length != 0 && port.Writes == 0 && !w.HasNativeObligation,"frame transition after confirmation blocks all profile writes");
        var sdrr = D.Reads; var sdrw = D.Writes;
        var foreseen = await w.ReviewNativeApplyAsync(profile);
        var result = await w.ApplyNativeAsync(foreseen, profile);
        check(w.HasNativeObligation && port.Writes > 0 && string.Equals(port.InstalledHash,profile.Sha256,StringComparison.OrdinalIgnoreCase) && MhcFile.Same(port.Current.User.Standard,port.Current.Installed),"MHC installs exact original bytes and verifies its default in current scope: " + result);
        check(!w.HasColorObligation && !w.CanApplyColor && !w.CanEditFollow && !w.CanApplyNativeProfile && w.CanRestoreNativeProfile,"persistent ICC and recoverable temporary SDR have separate state");
        _ = await w.ApplyColorAsync(D.Curve(.95)); _ = w.ConfigureColorFollow(true,D.Curve(.95)); var manual = await w.ReviewTargetAsync();
        check(!manual.Success && !w.FollowColor && D.Writes == sdrw && D.Reads == sdrr,"no legacy LUT or new follow recipe can stack on the native association");
        var writes = port.Writes; _ = await w.RestoreForExitAsync(); _ = await w.StopFollowAsync(); var restarted = Open();
        check(restarted.HasNativeObligation && restarted.CanRestoreNativeProfile && !restarted.CanApplyColor && port.Writes == writes,"exit/stop/reopen never applies or undoes a persistent Windows preference");
        var changed = new MhcFile("external.icc",new string('C',64)); var actual = port.Current;
        port.Current = actual with { User=actual.User with { Associated=[..actual.User.Associated,changed], Standard=changed } };
        var conflict = await restarted.ReviewNativeRestoreAsync(); if (conflict.Success) _ = await restarted.RestoreNativeAsync(conflict);
        check(port.Writes == writes && restarted.HasNativeObligation && MhcFile.Same(port.Current.User.Standard,changed),"an externally changed default is untouched and recoverable metadata survives");
        port.Current = actual; var undo = await restarted.ReviewNativeRestoreAsync(); var restored = await restarted.RestoreNativeAsync(undo);
        check(undo.Success && !restarted.HasNativeObligation && restarted.CanApplyColor && port.Current.User.Standard is null && port.Current.User.Associated.Length == 0 && port.Current.Installed != null && D.Writes == sdrw,"restore original empty default/list, retaining installed bytes without a desktop ramp write: " + restored);
        _ = restarted.ConfigureColorFollow(true,D.Curve(.85)); int reads = port.Reads;
        check(restarted.FollowColor && !restarted.CanApplyNativeProfile && !(await restarted.ReviewNativeApplyAsync(profile)).Success && port.Reads == reads,"a previously approved SDR follow rule must be explicitly disabled; no silent toggle or native probe");
        _ = restarted.ConfigureColorFollow(false,[]); check(!restarted.FollowColor && restarted.CanApplyNativeProfile,"explicitly disabling SDR follow makes native apply available again");
        var reapply = await restarted.ReviewNativeApplyAsync(profile); _ = await restarted.ApplyNativeAsync(reapply,profile);
        check(reapply.Success && restarted.HasNativeObligation && !(await restarted.ReviewNativeKeepExternalAsync()).Success,"an active, effective native default can only be restored, not silently abandoned");
        var active = port.Current; port.Current = active with { User = active.User with { Associated = [..active.User.Associated,changed], Standard = changed } };
        var confirmed = await restarted.ReviewNativeKeepExternalAsync(); var beforeKeep = port.Writes;
        check(confirmed.Success && confirmed.Message.Contains(changed.Name) && restarted.HasNativeObligation && port.Writes == beforeKeep,"external-default review describes the user choice and changes no state");
        var blocked = await restarted.ReviewNativeRestoreAsync(); _ = await restarted.KeepNativeExternalAsync(confirmed);
        check(!blocked.Success && restarted.HasNativeObligation && port.Writes == beforeKeep,"a newer conflicting review invalidates the old keep ticket without dropping recovery metadata");
        var fresh = await restarted.ReviewNativeKeepExternalAsync(); var retained = await restarted.KeepNativeExternalAsync(fresh); var reopened = Open();
        check(fresh.Success && !reopened.HasNativeObligation && reopened.CanApplyNativeProfile && !reopened.CanRestoreNativeProfile && MhcFile.Same(port.Current.User.Standard,changed) && port.Current.User.Has(changed) && port.Writes == beforeKeep,"confirmed keep archives only this app's recovery record across reopening, without changing Windows: " + retained);
    }

    private static void CheckMonitorBinding(Action<bool, string> check)
    {
        const string driver = @"{4d36e96e-e325-11ce-bfc1-08002be10318}\0002";
        const string oldDriver = @"{4d36e96e-e325-11ce-bfc1-08002be10318}\0003";
        const string driverRoot = @"\Registry\Machine\SYSTEM\CurrentControlSet\Control\Class\";
        var active = new MhcMonitorRecord(true, @"\\?\DISPLAY#CURRENT", driverRoot + driver);
        var old = new MhcMonitorRecord(false, @"\\?\DISPLAY#PREVIOUS", driverRoot + oldDriver);
        var legacy = new MhcLegacyMonitorRecord(true, @"MONITOR\CURRENT\" + driver, active.DeviceKey);

        MhcMonitorBinding Match(IReadOnlyList<MhcMonitorRecord> monitors, MhcLegacyMonitorRecord? reported, string? driverKey)
            => MhcProfileMonitorBinding.Match(monitors, active.InterfaceName, reported, driverKey);
        bool Refuses(IReadOnlyList<MhcMonitorRecord> monitors)
        {
            try { _ = Match(monitors, legacy, driver); }
            catch (IOException) { return true; }
            return false;
        }

        check(Match([active], null, null).CanSwitchLegacyScope, "single verified active monitor keeps its existing scope path");
        var verified = Match([active, old], legacy, driver.ToUpperInvariant());
        check(verified.CanSwitchLegacyScope && verified.DeviceKey == active.DeviceKey,
            "a distinct inactive record does not block the exact active Windows color target");
        check(!Match([old, active], legacy, driver).CanSwitchLegacyScope, "legacy lookup may select a historical first record");
        check(!Match([active, old], legacy with { DeviceKey = old.DeviceKey }, driver).CanSwitchLegacyScope,
            "the legacy key must identify the CCD target");
        check(!Match([active, old], legacy with { DeviceId = @"MONITOR\PREVIOUS\" + oldDriver }, driver).CanSwitchLegacyScope,
            "a conflicting legacy ID prevents a scope change even if the device key matches");
        check(!Match([active, old], legacy, oldDriver).CanSwitchLegacyScope && !Match([active, old], legacy, null).CanSwitchLegacyScope,
            "the physically selected SetupAPI instance must confirm the same driver key");
        check(!Match([active, old], null, driver).CanSwitchLegacyScope && !Match([active, old], legacy with { Active = false }, driver).CanSwitchLegacyScope,
            "missing or inactive legacy target cannot authorize the switch");
        check(!Match([active, old with { DeviceKey = active.DeviceKey }], legacy, driver).CanSwitchLegacyScope
            && !Match([active, old with { InterfaceName = active.InterfaceName }], legacy, driver).CanSwitchLegacyScope,
            "an inactive alias sharing the active interface or driver key is ambiguous");
        check(!Match([active, old with { DeviceKey = "" }], legacy, driver).CanSwitchLegacyScope,
            "an incomplete historical entry cannot prove the active legacy key is separate");
        check(Refuses([active, old with { Active = true }]) && Refuses([old with { Active = true }]) && Refuses([old]),
            "cloned, changed or disconnected physical targets never resolve");
    }

    private static void CheckInheritedScope(Action<bool, string> check, string parent, Mhc2Profile profile)
    {
        var root = Path.Combine(parent, "inherited-scope-" + Guid.NewGuid().ToString("N"));
        var port = new WindowsMhcNative();
        var inherited = port.Current with { UsePerUser = false };
        port.Current = inherited;
        var lease = new MhcProfileLease(root, port);
        var apply = lease.ReviewApply(profile);
        check(apply.Success && port.Writes == 0 && !Directory.Exists(root), "preflight can confirm an inherited screen without changing it");
        var applied = lease.Apply(apply, profile);
        check(applied.Success && port.Current.UsePerUser && MhcRules.Applied(port.Current, MhcFile.Proposed(profile.Sha256)),
            "confirmed apply enables current-user scope and verifies the original profile as default");
        var restarted = new MhcProfileLease(root, port);
        var restore = restarted.ReviewRestore();
        var restored = restarted.Restore(restore);
        check(restore.Success && restored.Success && !restarted.HasObligation &&
            MhcRules.Restored(inherited, port.Current, MhcFile.Proposed(profile.Sha256)),
            "restore returns to the original system scope and removes only this association");

        var dormant = new MhcFile("user-saved.icc", new string('A', 64));
        port.Current = port.Current with { User = new MhcTable([dormant], dormant, null) };
        int count = port.Writes;
        check(!restarted.ReviewApply(profile).Success && port.Writes == count,
            "the automatic scope switch cannot overwrite a different dormant user configuration");
    }
}
