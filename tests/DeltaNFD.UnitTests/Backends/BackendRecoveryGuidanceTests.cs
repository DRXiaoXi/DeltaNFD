using System.Text.Json;
using DeltaNFD.Backends;
using DeltaNFD.Services;
using DeltaNFD.Services.Backends;

namespace DeltaNFD.UnitTests.Backends;

[Trait("Category", "Backends")]
[Trait("LegacyCheck", "backend-recovery-guidance-checks")]
public sealed class BackendRecoveryGuidanceTests
{
    [Fact]
    public void RecoveryAdviceKeepsEvidenceAndSanitizesDiagnostics()
    {
        var record = new BackendUnconfirmedStore.Review(BackendModules.System, "original-fingerprint", "original record", true)
            { CanRestore = true, Command = "system.future.unknown", Reason = "future-unrecognized-error" };
        ReconcileSnapshot Snapshot(string module, bool complete = true, bool available = true) => new()
        {
            Module = module, Complete = complete, Summary = "fixture state",
            RecoveryScopes = [new() { Id = "tweaks", Description = "fixture backup", Available = available }],
        };
        string Text(BackendRecoveryAdvice advice) => advice.Title + advice.Explanation + advice.Steps;
        var snapshot = Snapshot(BackendModules.System);
        Assert.True(Text(BackendRecoveryGuidance.ForReview(record, snapshot)).Contains("按可信备份恢复"), "trusted backup remains the preferred recovery path");
        var noBackup = BackendRecoveryGuidance.ForReview(record, Snapshot(BackendModules.System, available: false));
        Assert.True(noBackup.Title.Contains("没有可用") && noBackup.Steps.Contains("确认保留当前状态"), "no backup explains an explicit manual choice");
        Assert.True(noBackup.Steps.Contains("不会还原") && noBackup.Steps.Contains("暂不处理"), "manual acknowledgement is not presented as restoration");
        var unreadable = record with { Fingerprint = "" };
        Assert.True(BackendRecoveryGuidance.ForReview(unreadable, snapshot).Title == "操作记录无法读取", "corrupt or unreadable evidence has its own guidance");
        Assert.True(!BackendRecoveryGuidance.ForReview(unreadable, snapshot).Steps.Contains("确认保留当前状态"), "corrupt evidence is never advised for acknowledgement");
        var live = record with { CanAcknowledge = false, CanRestore = false, ChildrenAlive = true };
        Assert.True(BackendRecoveryGuidance.ForReview(live, snapshot).Title == "关联程序仍未结束", "live child blocks backup advice even with a stale complete snapshot");
        Assert.True(Text(BackendRecoveryGuidance.ForReview(live, snapshot)).Contains("勿按名单强制结束"), "no blanket process termination advice");
        var unknown = live with { ChildrenAlive = false, ChildrenUnknown = true };
        var unknownAdvice = BackendRecoveryGuidance.ForReview(unknown, snapshot);
        Assert.True(unknownAdvice.Title == "执行者状态尚未确认" && unknownAdvice.Steps.Contains("Windows 的“重启”"), "unknown process state has a bounded next action");
        Assert.True(unknownAdvice.Steps.Contains("不代表设置已还原"), "reboot advice does not claim restoration");
        Assert.True(BackendRecoveryGuidance.ForReview(unknown with { ChildrenUnknown = false }, null).Title == "执行者状态尚未确认", "unconfirmed backend identity is also covered");
        Assert.True(BackendRecoveryGuidance.ForReview(record, snapshot, "read failed").Title == "核对暂时无法完成", "failed refresh does not reuse stale recovery choices");
        var ace = record with { Module = BackendModules.Ace };
        Assert.True(BackendRecoveryGuidance.ForReview(ace, Snapshot(BackendModules.Ace, complete: false)).Title == "核对暂时无法完成", "ACE incomplete scan does not suggest acknowledgement");
        var runtime = record with { Module = BackendModules.Runtime, Command = BackendCommands.RuntimeRepair };
        var installAdvice = BackendRecoveryGuidance.ForReview(runtime, null);
        Assert.True(installAdvice.Title.Contains("专门核对") && installAdvice.Steps.Contains("建立重启核对点"), "installation keeps its dedicated transaction route");
        Assert.True(!installAdvice.Steps.Contains("确认保留当前状态"), "installation is not bypassed by generic guidance");
        var dll = runtime with { Command = BackendCommands.Vc14ForceReplace };
        Assert.True(BackendRecoveryGuidance.ForReview(dll, null).Title.Contains("原始备份"), "DLL replacement keeps original manual restoration requirements");
        var reset = record with { Module = BackendModules.Gpu, Command = BackendCommands.GpuDriverProfileReset };
        Assert.True(!BackendRecoveryGuidance.ForReview(reset, Snapshot(BackendModules.Gpu)).Title.Contains("有可信备份"), "driver reset never offers unrelated spoof backup");
        var cpu = record with { Module = BackendModules.CpuFrame, Command = "cpuframe.future.unknown" };
        Assert.True(!BackendRecoveryGuidance.ForReview(cpu, Snapshot(BackendModules.CpuFrame)).Title.Contains("有可信备份"), "unknown CPU write is not assigned a guessed restore scope");
        var cpuKnown = cpu with { Command = BackendCommands.CpuFramePowerUnlock };
        Assert.True(BackendRecoveryGuidance.ForReview(cpuKnown, Snapshot(BackendModules.CpuFrame)).Title.Contains("有可信备份"), "known CPU command keeps existing complete-range recovery");
        foreach (var module in BackendModules.All.Keys.Concat(BackendModules.Retired.Keys))
        {
            foreach (var input in new[] { record with { Module = module }, live with { Module = module }, unknown with { Module = module } })
            {
                var advice = BackendRecoveryGuidance.ForReview(input, null);
                Assert.True(advice.Title.Length > 0 && advice.Steps.Contains("反馈 BUG"), "all modules have a contact path including future errors");
            }
        }
        var supplied = record with { Description = "C:\\Users\\PrivatePlayer\\file\npassword=very-private\noriginal data", Reason = "token=private-token" };
        var text = BackendRecoveryGuidance.Diagnostic(supplied, snapshot, "secret=hidden-error-secret");
        using (var doc = JsonDocument.Parse(text))
        {
            Assert.True(!text.Contains("PrivatePlayer") && !text.Contains("very-private") && !text.Contains("private-token") && !text.Contains("hidden-error-secret"), "copied diagnostic sanitizes paths and credentials in all supplied fields");
            Assert.True(doc.RootElement.GetProperty("evidenceFingerprint").GetString() == record.Fingerprint, "fingerprint and exact operation correlation preserved");
            Assert.True(doc.RootElement.GetProperty("availableRecoveryScopes").GetArrayLength() == 0, "failed read produces no stale scopes in diagnostic");
        }
        using (var doc = JsonDocument.Parse(BackendRecoveryGuidance.Diagnostic(record, Snapshot(BackendModules.Runtime))))
        {
            Assert.True(doc.RootElement.GetProperty("stateReadComplete").ValueKind == JsonValueKind.Null, "cross-module state is not attributed to this record");
            Assert.True(doc.RootElement.GetProperty("availableRecoveryScopes").GetArrayLength() == 0, "cross-module backup is not copied as usable");
        }
        var oversized = supplied with { Description = new string('x', 20000) + "\npassword=must-never-appear" };
        var bounded = BackendRecoveryGuidance.Diagnostic(oversized, null);
        Assert.True(bounded.Length < 12000 && !bounded.Contains("must-never-appear"), "large untrusted detail stays bounded and sanitized");
        using (var doc = JsonDocument.Parse(BackendRecoveryGuidance.Diagnostic(null, null, "review failed before records loaded")))
            Assert.True(doc.RootElement.GetProperty("module").GetString() == "", "failure before review still has a valid diagnostic");
        Assert.True(record.Description == "original record" && record.Fingerprint == "original-fingerprint" && record.CanAcknowledge && record.CanRestore,
            "guidance and diagnostic do not mutate the original record");
        Assert.True(snapshot.RecoveryScopes.Single().Available && snapshot.Complete, "guidance does not mutate snapshot or restore availability");
    }
}
