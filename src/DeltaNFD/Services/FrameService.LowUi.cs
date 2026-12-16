using System.Security.Cryptography;
using System.Text.Json;
using DeltaNFD.Backends;
using DeltaNFD.DisplayTools;
using DeltaNFD.Native;
using DeltaNFD.Services.Backends;

namespace DeltaNFD.Services;

// The two presentations use the same ordinary CPU/Procman activation sequence. The Win32
// lifetime pins authenticated clients; the normal window keeps its established page/session clients.
internal sealed record FrameExecutionCalls(Func<Task<OperationResult>> Background, Func<Task> Monitor,
    Func<bool, Task<OperationResult>> GamePower, Func<CpuFrameTempArgs, Task<OperationResult>> ApplyTweaks,
    Func<Task<OperationResult>> RevertTweaks, Func<string, Task<OperationResult>> LockPower, Func<Task<OperationResult>> UnlockPower);

internal static class FrameBackendExecution
{
    internal static Task<OperationResult> SyncAsync(AppSettings s, bool active, string target)
    {
        var cpu = BackendCpuFrameService.Instance;
        return SyncAsync(s, active, target, new(() => BackendProcmanService.Instance.SyncFrameBackgroundAsync(),
            () => cpu.EnsureMonitorAsync(), enabled => cpu.ApplyGamePowerAsync(enabled), args => cpu.ApplyTweaksAsync(args),
            () => cpu.RevertTweaksAsync(), guid => cpu.SetPowerLockAsync(true, guid), () => cpu.UnlockPowerAsync()), false);
    }
    internal static async Task<OperationResult> SyncAsync(AppSettings s, bool active, string target, FrameExecutionCalls calls, bool failFast)
    {
        var results = new List<OperationResult>();
        try
        {
            void Add(OperationResult result)
            {
                results.Add(result);
                if (failFast && !LowFrameLifetime.Confirmed(result)) throw new InvalidOperationException(result.Message);
            }
            Add(await calls.Background().ConfigureAwait(false));
            if (active) await calls.Monitor().ConfigureAwait(false);
            Add(await calls.GamePower(active && s.FrameGamePowerThrottlingDisabled).ConfigureAwait(false));
            if (active && (s.FrameForegroundBoostEnabled || s.FramePowerSaveLatencyEnabled))
            {
                var laptop = s.FramePowerSaveLatencyEnabled && await FrameChassisProbe.GetKindAsync().ConfigureAwait(false) == ChassisKind.Laptop;
                Add(await calls.ApplyTweaks(new()
                {
                    ForegroundResponsiveness = s.FrameForegroundBoostEnabled && s.FrameForegroundResponsivenessEnabled,
                    ForegroundPriority = s.FrameForegroundBoostEnabled && s.FrameForegroundPriorityEnabled,
                    NicPowerOff = s.FramePowerSaveLatencyEnabled && s.FrameNicPowerSavingOffEnabled,
                    UsbSuspendOff = s.FramePowerSaveLatencyEnabled && s.FrameUsbSuspendOffEnabled,
                    PcieAspmOff = s.FramePowerSaveLatencyEnabled && s.FramePcieAspmOffEnabled,
                    LaptopExcluded = laptop,
                }).ConfigureAwait(false));
            }
            else Add(await calls.RevertTweaks().ConfigureAwait(false));
            Add(await (active && s.FramePowerLockEnabled ? calls.LockPower(target) : calls.UnlockPower()).ConfigureAwait(false));
            var text = string.Join("；", results.Select(r => r.Message).Where(m => !string.IsNullOrWhiteSpace(m)));
            return results.All(r => r.Success && !r.IsPartial && !r.OutcomeUnknown) ? OperationResult.Ok(text)
                : new() { Message = text, IsPartial = results.Any(r => r.IsPartial), OutcomeUnknown = results.Any(r => r.OutcomeUnknown) };
        }
        catch (Exception ex)
        {
            Log.Warn("帧格执行同步未完成：" + ex.Message);
            return OperationResult.Fail("帧格执行同步未完成：" + ex.Message);
        }
    }
}

internal static partial class LowFrameEngine
{
    private sealed class LiveOperations : ILowFrameOperations
    {
        private AppSettings? _approved;
        private string? _approvedStamp, _verifiedPowerAlias;
        private BackendClient? _cpu, _proc;
        private bool _cpuTouched, _procTouched, _backgroundTouched, _displayTouched, _cpuRestored, _procRestored, _backgroundSyncedOff;
        private bool _rulesEnabled, _commitAttempted, _reviewMarker;
        internal void CancelPendingStart()
        {
            _displayCancel.Cancel();
            LowFrameDisplayConfirm.CancelPending();
        }
        private FrameDisplayFollowSummary? _displayPlan;
        private readonly CancellationTokenSource _displayCancel = new();
        internal LiveOperations() { } // Do not resolve any services during admission.

        private static bool ExistsStrict(string path)
        {
            try { _ = File.GetAttributes(path); return true; }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }
        private static bool HasOldPower() => new[] { "frame_power_scheme_snapshot.json", "frame_reg_backup.json", "frame_usb_power.json", "frame_pcie_power.json" }
            .Any(name => ExistsStrict(Path.Combine(AppDataPaths.Root, name))) || HasGamePowerBackup();
        private static bool HasGamePowerBackup()
        {
            // Even a read-only CPU backend performs its normal game-power cleanup when it exits.
            // Do not launch it over an earlier process's non-empty/unreadable journal.
            var path = Path.Combine(AppDataPaths.Root, "frame-game-power.json");
            if (!ExistsStrict(path)) return false;
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return true;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length is <= 0 or > 4 * 1024 * 1024) return true;
            using var json = JsonDocument.Parse(stream);
            return json.RootElement.ValueKind != JsonValueKind.Array || json.RootElement.GetArrayLength() != 0;
        }
        internal static string GetAdmissionBlocker()
        {
            try { return Blocker(RtssLocationPreference.ReadSettings(), FrameDisplayFollowSummary.Read()); }
            catch (Exception ex) { return "低占用交接预检未完成，保留当前界面：" + ex.Message; }
        }
        internal static async Task<string> CheckIdleWorkersAsync()
        {
            // The old UI already closed its front door. Grant only this async flow access to
            // query its *existing* client objects. No creation, mutation, ack, archive or recovery.
            using var control = BackendOperationGate.AllowControlOperations();
            try
            {
                var workers = BackendSessions.Snapshot().Where(c => !c.ExitConfirmed).ToArray();
                if (workers.Any(c => c.ModuleId is not (BackendModules.Procman or BackendModules.CpuFrame)))
                    return "仍有其他栏目后端在运行，请先结束该栏目任务，保留当前完整界面。";
                if (workers.Any(c => !Usable(c) || c.HasInvocationInFlight) || workers.GroupBy(c => c.ModuleId).Any(g => g.Count() != 1))
                    return "原后端正在执行、已经断线或存在多份执行者，请先在完整界面核对。";
                foreach (var worker in workers)
                {
                    await VerifyNoLeasesAsync(worker).ConfigureAwait(false);
                    string issue;
                    if (worker.ModuleId == BackendModules.CpuFrame)
                    {
                        var cpu = await Read<CpuFrameStatusSnapshot>(worker, BackendCommands.CpuFrameStatus).ConfigureAwait(false);
                        issue = LowFrameIdleProof.Cpu(cpu, BackendProcmanService.IsFresh(cpu.UpdatedUtc), RtssLocationPreference.ReadSettings().GamePriorityEnabled);
                        if (issue.Length == 0 && (await Read<List<FrameIncompletePowerBackup>>(worker, BackendCommands.CpuFramePowerIncomplete).ConfigureAwait(false)).Count > 0)
                            issue = "帧格有不完整的电源原值；请在完整界面核对。";
                    }
                    else
                    {
                        var proc = await Read<ProcmanStatusSnapshot>(worker, BackendCommands.ProcmanStatus).ConfigureAwait(false);
                        issue = LowFrameIdleProof.Proc(proc, BackendProcmanService.IsFresh(proc.UpdatedUtc));
                    }
                    if (issue.Length != 0) return issue;
                }
                if (BackendSessions.Snapshot().Any(c => c.RequiresAttention || !c.ExitConfirmed && (!workers.Contains(c) || !Usable(c) || c.HasInvocationInFlight)))
                    return "核对期间原执行者或其任务发生变化；保留完整界面。";
                return "";
            }
            catch (Exception ex) { return "原后端尚未通过只读核对，保留完整界面：" + ex.Message; }
        }
        private static string Blocker(AppSettings s, FrameDisplayFollowSummary display)
        {
            if (!LowFramePreference.Enabled) return "尚未选择低占用模式。";
            if (!ElevationHelper.IsElevated) return ElevationHelper.NotElevatedMessage;
            if (s.FrameModeActive) return "帧格已经开启；低占用模式只接收完整界面确认的新一轮开启。";
            if (OfflineModeGuard.BlocksNormalAutomation || AppDataPaths.MigrationWarning is not null || s.FrameStartupRecoveryPending
                || s.FramePowerRestorePending || !string.IsNullOrWhiteSpace(s.FramePowerPreviousSchemeGuid) || HasOldPower())
                return "帧格、脱机模式或电源原值尚待恢复。请先在完整界面核对。";
            if (s.GpuSpoofEnabled || s.GpuSpoofFrameConfigured || !string.IsNullOrWhiteSpace(s.GpuSpoofRegistryPath)
                || !string.IsNullOrWhiteSpace(s.GpuSpoofFakeName) || s.TempSpoofRestorePending)
                return "旧显卡伪装可能需要显卡重载、亮屏确认或重启。请先在完整界面处理，未跳过这些步骤。";
            if (s.RuntimeGuardEnabled) return "运行库防护需要完整界面驻留，已保留该功能；请使用普通帧格。";
            if (SingleInstanceGuard.DeploymentInProgress() || !string.IsNullOrWhiteSpace(s.PendingUpdateVersion)) return "正在部署或有待安装更新，请先在完整界面处理。";
            if (ExistsStrict(Path.Combine(AppDataPaths.Root, "defender-session.json"))) return "有防护恢复记录，请先在完整界面核对。";
            if (s.EffectiveRtssManagement is { Enabled: true, IsValid: false }) return "RTSS 托管参数无效，请重新核对 FPS 和模式。";
            if (s.FramePowerLockEnabled && !string.IsNullOrEmpty(s.FramePowerLockTargetGuid) && !Guid.TryParse(s.FramePowerLockTargetGuid, out _))
                return "所选电源计划的标识无效，请在完整界面重新选择。";
            if (s.CustomGameModeEnabled && (string.IsNullOrWhiteSpace(s.CustomGameExecutablePath) || !Path.IsPathFullyQualified(s.CustomGameExecutablePath)
                || !s.CustomGameExecutablePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))) return "所选游戏目标缺少有效的完整 EXE 路径，请在完整界面核对。";
            if (display.HasUnknown) return "显示联动设置待核对：" + display.ReadIssues;
            if (display.ResolutionOptions is (true, var width, var height) && (!ScreenPreferences.Pixels(width, out _) || !ScreenPreferences.Pixels(height, out _)))
                return "已选分辨率的宽度或高度无效，请在「颜色与显示」修正后开启。";
            if (ColorDisplaySession.RequiresResident) return "已有显示操作、手动准星或临时屏幕设置，请先在完整界面核对或还原。";
            if (display.IsEnabled(FrameDisplayLink.Calibration) && ColorDisplayWorkspace.Shared.HasNativeObligation)
                return "已选帧格 SDR 校准与现有 Windows 原生 ICC 配置冲突，请在完整界面核对。";
            if (BackendUnconfirmedStore.PendingModules().Count != 0 || BackendSessions.Snapshot().Any(c => c.RequiresAttention))
                return "有官方后端操作待核对，请在完整界面处理后再开启。";
            return "";
        }

        // Serialize only activation inputs, not UI placement/theme/timestamps or a live status bit.
        private static bool ExecutionKey(string name) => name.StartsWith("Frame", StringComparison.Ordinal)
            && name is not (nameof(AppSettings.FrameModeActive) or nameof(AppSettings.FrameResumeOnAppStart) or nameof(AppSettings.FrameStartupRecoveryPending)
                or nameof(AppSettings.FramePowerPreviousSchemeGuid) or nameof(AppSettings.FramePowerLockedSchemeGuid) or nameof(AppSettings.FramePowerRestorePending))
            || name.StartsWith("OptimalClock", StringComparison.Ordinal) || name.StartsWith("DualCcd", StringComparison.Ordinal)
            || name.StartsWith("TimerIgnore", StringComparison.Ordinal) || name.StartsWith("GpuSpoof", StringComparison.Ordinal)
            || name.StartsWith("Rtss", StringComparison.Ordinal) || name.StartsWith("Game", StringComparison.Ordinal)
            || name.StartsWith("CustomGame", StringComparison.Ordinal) || name is nameof(AppSettings.DwmRestartOnGameStart)
                or nameof(AppSettings.SingleCcdExcludeCpu0Enabled) or nameof(AppSettings.EmergencyPolicyEnabled) or nameof(AppSettings.UpdateChannel);

        private static string? DigestConfig(string file)
        {
            var path = Path.Combine(AppDataPaths.Root, file);
            if (!ExistsStrict(path)) return null;
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) throw new IOException(file + " 不是普通文件。");
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length is <= 0 or > 16 * 1024 * 1024) throw new InvalidDataException(file + " 长度异常。");
            return Convert.ToHexString(SHA256.HashData(stream));
        }
        private static string BackgroundDigest()
        {
            var path = Path.Combine(AppDataPaths.Root, "procman-background.json");
            ProcmanBackgroundConfig config = new();
            if (ExistsStrict(path))
            {
                if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) throw new IOException("回收参数不是普通文件。");
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                if (stream.Length is <= 0 or > 16 * 1024 * 1024) throw new InvalidDataException("回收配置长度异常。");
                config = JsonSerializer.Deserialize(stream, DeltaNfdDefaultJsonContext.Default.ProcmanBackgroundConfig) ?? throw new InvalidDataException("回收配置为空。");
                if (config.SchemaVersion != 1 || config.ExcludedExecutablePaths is null) throw new InvalidDataException("回收配置版本或排除清单异常。");
            }
            // SaveBackgroundConfig materializes a missing default file and mirrors the current
            // session in AutomaticMemoryEnabled. Neither is a changed player selection.
            return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(config with { AutomaticMemoryEnabled = false }, DeltaNfdDefaultJsonContext.Default.ProcmanBackgroundConfig)));
        }
        internal static string ReadConfigurationStamp() => Stamp(RtssLocationPreference.ReadSettings(), FrameDisplayFollowSummary.Read());
        private static string Stamp(AppSettings s, FrameDisplayFollowSummary display)
        {
            var fields = JsonSerializer.SerializeToElement(s, DeltaNfdDefaultJsonContext.Default.AppSettings).EnumerateObject().Where(p => ExecutionKey(p.Name))
                .OrderBy(p => p.Name, StringComparer.Ordinal).ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal);
            // SavedResolution is a ValueTuple; do not let the default serializer drop its fields.
            var prefs = LowFramePreference.Read();
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new LowFrameConfigStampPayload(1, fields,
                prefs.Enabled, prefs.Revision, display.ScreenKnown, display.SavedResolution.Registered, display.SavedResolution.Width,
                display.SavedResolution.Height, display.Reticle, display.ColorKnown, display.ColorLabel, display.ColorDigest,
                display.ResolutionParticipation, display.ReticleParticipation, display.CalibrationParticipation,
                BackgroundDigest(), DigestConfig("procman-rules.json")), DeltaNfdDefaultJsonContext.Default.LowFrameConfigStampPayload);
            return Convert.ToHexString(SHA256.HashData(bytes));
        }

        public async Task PrepareAndCommitAsync(FrameDisplayFollowSummary expected, string stamp, Action beforeFirstOwnedResource)
        {
            BackendOperationGate.Check();
            void CheckConsent(AppSettings s)
            {
                _displayCancel.Token.ThrowIfCancellationRequested();
                var current = FrameDisplayFollowSummary.Read();
                var blocker = Blocker(s, current);
                if (blocker.Length != 0) throw new InvalidOperationException(blocker);
                if (current != expected || Stamp(s, current) != stamp) throw new InvalidOperationException("配置或目标在确认后发生变化；请返回完整界面重新确认。");
            }
            CheckConsent(RtssLocationPreference.ReadSettings());
            if (BackendSessions.AnyActive) throw new InvalidOperationException("候选进程并非空闲，未接管或替换现有后端。");
            beforeFirstOwnedResource(); // Partially started *observation* workers also need verified exit.
            // Frame is still OFF while these pristine clients inspect their read-only scopes. Never
            // enable a maintenance loop to clear historical obligations just to pass preflight.
            var cpu = BackendCpuFrameService.Instance;
            var proc = BackendProcmanService.Instance;
            await cpu.EnsureObservationAsync().ConfigureAwait(false);
            _cpu = RequireClient(BackendModules.CpuFrame);
            Require(await proc.InvokeAsync(BackendCommands.ProcmanStatus, DeltaNFD.Backends.BackendJson.EmptyArgs).ConfigureAwait(false));
            _proc = RequireClient(BackendModules.Procman);
            await VerifyNoLeasesAsync(_cpu).ConfigureAwait(false);
            await VerifyNoLeasesAsync(_proc).ConfigureAwait(false);
            if ((await Read<List<FrameIncompletePowerBackup>>(_cpu, BackendCommands.CpuFramePowerIncomplete).ConfigureAwait(false)).Count != 0)
                throw new InvalidOperationException("电源原值记录不完整，未开始应用，请在完整界面核对。");
            _rulesEnabled = (await Read<ProcmanRulesListResult>(_proc, BackendCommands.ProcmanRulesList).ConfigureAwait(false)).Rules.Any(r => r.Enabled);
            // Re-read under the cross-process write mutex. Once this callback has armed restoration
            // even a thrown verification/write may already have committed. Never infer ownership from disk.
            AppSettingsStore.UpdateRequired(s =>
            {
                CheckConsent(s);
                if (!ReferenceEquals(_cpu, RequireClient(BackendModules.CpuFrame)) || !ReferenceEquals(_proc, RequireClient(BackendModules.Procman))
                    || BackendSessions.Snapshot().Any(c => !c.ExitConfirmed && c != _cpu && c != _proc)) throw new IOException("已核对的执行者发生变化。");
                _approved = s.Copy(); _displayPlan = expected; _approvedStamp = stamp; _commitAttempted = true;
                s.FrameModeActive = true;
                // A crash goes through BeginLaunch and recovery; no restart may replay this consent.
                s.FrameResumeOnAppStart = false;
            });
        }

        private static BackendClient RequireClient(string module)
        {
            var clients = BackendSessions.Snapshot().Where(c => c.ModuleId == module && !c.ExitConfirmed).ToArray();
            return clients is [var client] && client.IsUsable && !client.RequiresAttention ? client
                : throw new InvalidOperationException(BackendLifecycle.ModuleDisplayName(module) + "没有唯一、可用且已认证的执行者。");
        }
        private static bool Usable(BackendClient? client) => client is { IsUsable: true, RequiresAttention: false, ExitConfirmed: false };
        private static async Task<BackendResult> Submit(BackendClient client, string command, object args)
        {
            if (!Usable(client)) throw new IOException("原后端已断线或有操作待核对，未启动替代执行者：" + client.ModuleId);
            var r = await client.InvokeAsync(command, args, null, default).ConfigureAwait(false);
            if (r.Status != BackendResultStatuses.Ok || r.PendingRestore || r.RequiresReview || client.RequiresAttention)
                throw new InvalidOperationException(command + "：" + r.Message);
            return r;
        }
        private static async Task<OperationResult> Mutate(BackendClient client, string command, object args)
        {
            var r = await Submit(client, command, args).ConfigureAwait(false);
            var outcome = BackendResults.RequireData<OperationResult>(r, command);
            if (!LowFrameLifetime.Confirmed(outcome)) throw new InvalidOperationException(command + "：" + outcome.Message);
            return outcome;
        }
        private static async Task<T> Read<T>(BackendClient client, string command) where T : notnull =>
            BackendResults.RequireData<T>(await Submit(client, command, DeltaNFD.Backends.BackendJson.EmptyArgs).ConfigureAwait(false), command);
        private static async Task VerifyNoLeasesAsync(BackendClient client)
        {
            var state = await Read<ReconcileSnapshot>(client, BackendModules.ReconcileCommand(client.ModuleId) ?? throw new InvalidOperationException("模块缺少恢复核对接口。")).ConfigureAwait(false);
            if (state.Module != client.ModuleId || !state.Complete || !state.RecoveryScopes.Any(s => s.Id == "all") || state.RecoveryScopes.Any(s => s.Available))
                throw new InvalidOperationException(BackendLifecycle.ModuleDisplayName(client.ModuleId) + "仍有旧原值、变化或未核对的记录。" + state.Summary);
        }

        public async Task<OperationResult> ActivateAsync(FrameDisplayFollowSummary expected)
        {
            var s = _approved ?? throw new InvalidOperationException("缺少本次确认。");
            if (!Usable(_cpu) || !Usable(_proc) || _cpu is null || _proc is null) throw new IOException("本轮核对的执行者已断开。");
            void CheckActiveConsent()
            {
                _displayCancel.Token.ThrowIfCancellationRequested();
                var current = RtssLocationPreference.ReadSettings();
                var display = FrameDisplayFollowSummary.Read();
                // The stock power backend materializes the Ultimate template to a real scheme
                // and writes that GUID back as the target. Normalize this one proven output only.
                if (_verifiedPowerAlias is { } alias && StringComparer.OrdinalIgnoreCase.Equals(current.FramePowerLockTargetGuid, alias)
                    && StringComparer.OrdinalIgnoreCase.Equals(current.UltimatePowerSchemeGuid, alias)) current.FramePowerLockTargetGuid = s.FramePowerLockTargetGuid;
                if (!current.FrameModeActive || current.FrameStartupRecoveryPending || current.FrameResumeOnAppStart != false || OfflineModeGuard.BlocksNormalAutomation
                    || SingleInstanceGuard.DeploymentInProgress() || display != expected || Stamp(current, display) != _approvedStamp)
                    throw new InvalidOperationException("开启过程中配置、目标或交接状态变化，已停止执行未经确认的选择。");
            }
            CheckActiveConsent();
            Task<OperationResult> Apply(BackendClient client, string command, object args)
            {
                // Check cancellation before admitting each new write, never interrupt an already
                // submitted write: its verified result is still needed for restoration.
                CheckActiveConsent();
                if (command == BackendCommands.ProcmanFrameBackgroundSync) _backgroundTouched = true;
                if (ReferenceEquals(client, _proc)) _procTouched = true; else _cpuTouched = true;
                return Mutate(client, command, args);
            }
            // Match the normal start: no CCD command (or incidental restore) when neither is selected.
            var ccd = FrameCcdScheduling.Selected(s) != (false, false)
                ? await Apply(_proc, BackendCommands.ProcmanFrameCcdSync, new ProcmanFrameCcdArgs(true)).ConfigureAwait(false) : OperationResult.Ok("");
            async Task<OperationResult> Lock(string guid)
            {
                var result = await Apply(_cpu, BackendCommands.CpuFramePowerLock, new CpuFramePowerLockArgs { Enabled = true, TargetGuid = guid }).ConfigureAwait(false);
                if (StringComparer.OrdinalIgnoreCase.Equals(guid, PowerSchemes.UltimateSchemeTemplateGuid))
                {
                    var actual = await Read<CpuFrameStatusSnapshot>(_cpu, BackendCommands.CpuFrameStatus).ConfigureAwait(false);
                    var saved = RtssLocationPreference.ReadSettings(); var alias = actual.PowerLockedSchemeGuid;
                    if (!actual.PowerLockActive || !BackendProcmanService.IsFresh(actual.UpdatedUtc) || !Guid.TryParse(alias, out var id) || id == Guid.Empty
                        || !new[]{saved.UltimatePowerSchemeGuid, saved.FramePowerLockedSchemeGuid, saved.FramePowerLockTargetGuid}.All(g => StringComparer.OrdinalIgnoreCase.Equals(g, alias)))
                        throw new IOException("卓越性能模板生成的实际电源计划未通过回读。");
                    _verifiedPowerAlias = alias;
                }
                return result;
            }
            var calls = new FrameExecutionCalls(
                () => Apply(_proc, BackendCommands.ProcmanFrameBackgroundSync, DeltaNFD.Backends.BackendJson.EmptyArgs),
                () => Apply(_cpu, BackendCommands.CpuFrameMonitorStart, DeltaNFD.Backends.BackendJson.EmptyArgs),
                enabled => Apply(_cpu, BackendCommands.CpuFrameGamePowerApply, new CpuFrameGamePowerArgs { EcoQos = enabled }),
                args => Apply(_cpu, BackendCommands.CpuFrameTweaksApply, args), () => Apply(_cpu, BackendCommands.CpuFrameTweaksRevert, DeltaNFD.Backends.BackendJson.EmptyArgs),
                Lock,
                () => Apply(_cpu, BackendCommands.CpuFramePowerUnlock, DeltaNFD.Backends.BackendJson.EmptyArgs));
            var sync = await FrameBackendExecution.SyncAsync(s, true, s.FramePowerLockTargetGuid, calls, true).ConfigureAwait(false);
            if (!LowFrameLifetime.Confirmed(sync)) return sync;
            // A monitor-start receipt precedes its first tick. On a busy PC, wait for actual
            // target/affinity state rather than failing a valid custom target or inventing a game.
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            string issue;
            do
            {
                var cpuState = await Read<CpuFrameStatusSnapshot>(_cpu, BackendCommands.CpuFrameStatus).ConfigureAwait(false);
                var procState = await Read<ProcmanStatusSnapshot>(_proc, BackendCommands.ProcmanStatus).ConfigureAwait(false);
                issue = ReadbackIssue(s, cpuState, procState, _rulesEnabled);
                if (issue.Length == 0) break;
                if (elapsed.Elapsed >= TimeSpan.FromSeconds(8)) return OperationResult.Fail(issue);
                await Task.Delay(400, _displayCancel.Token).ConfigureAwait(false);
            } while (true);
            if (s.FrameAutomaticMemoryEnabled && !(await Read<ProcmanBackgroundStatus>(_proc, BackendCommands.ProcmanBackgroundGet).ConfigureAwait(false)).AutomaticMemoryActive)
                return OperationResult.Fail("后台未确认已选择的自动内存回收。");

            CheckActiveConsent();
            var result = OperationResult.Ok("帧格后端已确认开启。" + ccd.Message + " " + sync.Message);
            if (expected.EnabledCount != 0)
            {
                _displayTouched = true;
                if (expected.ResolutionOptions is (true, var width, var height))
                {
                    if (!ScreenPreferences.Pixels(width, out var w) || !ScreenPreferences.Pixels(height, out var h)) return OperationResult.Fail("已确认的分辨率尺寸无效。");
                    var preview = await ScreenResolution.ApplyFrameAsync(w, h, (x, y, deadline) => LowFrameDisplayConfirm.AskAsync(x, y, deadline, _displayCancel.Token)).ConfigureAwait(false);
                    if (!preview.Success || preview.State != FrameDisplayState.Kept) return OperationResult.Fail("本次试切未保留：" + preview.Message);
                    result = OperationResult.Ok(result.Message + "\n" + preview.Message);
                }
                CheckActiveConsent();
                result = await ColorDisplaySession.StartAsync(result, resolutionPending: false, expected).ConfigureAwait(false);
                if (!LowFrameLifetime.Confirmed(result)) return result;
            }
            // Procman's existing RtssBackground idle work owns RTSS; there is no need to spawn a
            // second/reconnecting client. A lost handle remains lost, never replayed from disk.
            // Signed policy polling belongs to the whole process (including the returning full UI).
            CheckActiveConsent();
            if (UpdateService.IsInstalledCopyAt(UpdateService.ReadInstalledLocation(), AppContext.BaseDirectory)) EmergencyPolicyUpdateService.Start(true);
            return result;
        }
        private static void Require(BackendResult result)
        {
            if (result.Status != BackendResultStatuses.Ok || result.PendingRestore || result.RequiresReview)
                throw new InvalidOperationException(result.Message);
        }
        private string ReadbackIssue(AppSettings s, CpuFrameStatusSnapshot cpu, ProcmanStatusSnapshot proc, bool rules)
        {
            if (cpu.Module != BackendModules.CpuFrame || !BackendProcmanService.IsFresh(cpu.UpdatedUtc) || !cpu.MonitorRunning || cpu.GamePowerHasError)
                return "游戏监控或游戏节能回读未确认。" + cpu.GamePowerStatus;
            if (cpu.TargetGeneration <= 0 || cpu.IsCustomTarget != s.CustomGameModeEnabled || s.CustomGameModeEnabled && !string.Equals(cpu.TargetExecutablePath, s.CustomGameExecutablePath, StringComparison.OrdinalIgnoreCase))
                return "后端尚未确认本次选定的游戏目标。";
            if (cpu.PriorityEnabled != s.GamePriorityEnabled || cpu.AffinityRuleMask != (s.GameAffinityRuleEnabled ? s.GameAffinityRuleMask : 0UL))
                return "后端尚未确认本次选择的游戏 CPU 优先级或亲和性规则。";
            if (cpu.PowerLockActive != s.FramePowerLockEnabled || s.FramePowerLockEnabled && !string.IsNullOrEmpty(s.FramePowerLockTargetGuid)
                && !string.Equals(cpu.PowerLockedSchemeGuid, _verifiedPowerAlias ?? s.FramePowerLockTargetGuid, StringComparison.OrdinalIgnoreCase)) return "帧格电源锁定回读与确认项不一致。";
            return LowFrameRunningProof.Proc(proc, BackendProcmanService.IsFresh(proc.UpdatedUtc), FrameCcdScheduling.Selected(s),
                rules || s.FrameGamePriorityEnabled || s.FrameGameGpuPriorityEnabled || s.FrameAutomaticMemoryEnabled, s.FrameGameGpuPriorityEnabled);
        }

        public string RunningStatus
        {
            get
            {
                if (!Usable(_cpu) || !Usable(_proc) || BackendCpuFrameService.Instance.Latest is not { } cpu
                    || BackendProcmanService.Instance.LatestStatus is not { } proc || !BackendProcmanService.Instance.HasCurrentStatus)
                    return "帧格后端连接或心跳待核对；请关闭帧格并检查。";
                var issue = ReadbackIssue(_approved!, cpu, proc, _rulesEnabled);
                if (issue.Length != 0) return issue;
                if (_displayPlan!.IsEnabled(FrameDisplayLink.Reticle) && !DesktopReticle.HasLiveWindow) return "已选准星窗口已结束；未自动重新显示。";
                var status = cpu.GameRunning ? "帧格正在运行 · 目标游戏已启动" : "帧格正在运行 · 等待目标游戏";
                // 'Enabled' is consent, not proof that an RTSS profile has been applied. Relay the actual idle result.
                return !_approved!.EffectiveRtssManagement.Enabled ? status : status + "\nRTSS：" +
                    (proc.RtssBackground?.Message is { Length: > 0 } text ? text : "等待后台核对托管状态");
            }
        }

        public async Task<OperationResult> RestoreAndDrainAsync()
        {
            var failures = new List<string>();
            var isolated = BackendOperationGate.BlockNewOperations();
            using (isolated)
            using (BackendOperationGate.AllowControlOperations())
            {
                // Mark incomplete before restoration starts; failures in one branch never suppress
                // independent cleanup. Do not start a new backend to replace a lost originating client.
                bool off = false;
                if (_commitAttempted)
                {
                    try
                    {
                        AppSettingsStore.UpdateRequired(s => { s.FrameModeActive = false; s.FrameResumeOnAppStart = false; s.FrameStartupRecoveryPending = true; });
                        off = _reviewMarker = true;
                    }
                    catch (Exception ex) { failures.Add("登记待恢复状态：" + ex.Message); }
                }
                CancelPendingStart();
                // There is no reconnecting RTSS supervisor in this process; its actual idle work
                // is drained below with its pinned Procman worker. Preserve the management preference.

                if (_displayTouched)
                {
                    try
                    {
                        var (color, reticle, mode) = await ColorDisplaySession.StopAsync(all: false).ConfigureAwait(false);
                        if (!color.Success || !reticle.Success || !mode.Success || mode.State != FrameDisplayState.Idle || ColorDisplaySession.RequiresResident)
                            throw new IOException(string.Join("；", new[] { color.Message, reticle.Message, mode.Message }.Where(m => m.Length > 0)));
                        _displayTouched = false;
                    }
                    catch (Exception ex) { failures.Add("显示还原：" + ex.Message); }
                }
                if (_procTouched && !_procRestored && _proc is { } proc)
                {
                    if (off && _backgroundTouched && !_backgroundSyncedOff && Usable(proc))
                    {
                        try { await Mutate(proc, BackendCommands.ProcmanFrameBackgroundSync, DeltaNFD.Backends.BackendJson.EmptyArgs).ConfigureAwait(false); _backgroundSyncedOff = true; }
                        catch (Exception ex) { failures.Add("停止帧格后台功能：" + ex.Message); }
                    }
                    try
                    {
                        await Mutate(proc, BackendCommands.ProcmanRestoreAll, DeltaNFD.Backends.BackendJson.EmptyArgs).ConfigureAwait(false);
                        await VerifyNoLeasesAsync(proc).ConfigureAwait(false);
                        var state = await Read<ProcmanStatusSnapshot>(proc, BackendCommands.ProcmanStatus).ConfigureAwait(false);
                        var issue = LowFrameIdleProof.Proc(state, BackendProcmanService.IsFresh(state.UpdatedUtc));
                        if (issue.Length != 0) throw new IOException(issue);
                        _procRestored = true;
                    }
                    catch (Exception ex) { failures.Add("进程管理还原：" + ex.Message); Retain(proc, BackendCommands.ProcmanRestoreAll, failures); }
                }
                if (_cpuTouched && !_cpuRestored && _cpu is { } cpu)
                {
                    try
                    {
                        await Mutate(cpu, BackendCommands.CpuFrameRestore, DeltaNFD.Backends.BackendJson.EmptyArgs).ConfigureAwait(false);
                        await VerifyNoLeasesAsync(cpu).ConfigureAwait(false);
                        var state = await Read<CpuFrameStatusSnapshot>(cpu, BackendCommands.CpuFrameStatus).ConfigureAwait(false);
                        if (!cpu.CpuRestoreConfirmed || state.MonitorRunning || LowFrameIdleProof.Cpu(state, BackendProcmanService.IsFresh(state.UpdatedUtc), false).Length != 0)
                            throw new IOException("监控、游戏节能、电源或临时设置仍待核对。");
                        _cpuRestored = true;
                    }
                    catch (Exception ex) { failures.Add("CPU/帧格还原：" + ex.Message); Retain(cpu, BackendCommands.CpuFrameRestore, failures); }
                }
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                    await BackendOperationGate.WaitForStartsAsync(timeout.Token).ConfigureAwait(false);
                    var failed = await BackendSessions.DrainAllAsync(perBackendTimeout: null).ConfigureAwait(false);
                    if (failed.Count != 0 || !AllExited) failures.Add("后端退出或收尾未确认：" + string.Join("、", failed));
                    if (BackendUnconfirmedStore.PendingModules().Count != 0) failures.Add("有后端操作仍待核对，未归档原始证据。");
                }
                catch (Exception ex) { failures.Add("排空：" + ex.Message); }
                if (_backgroundTouched && !_backgroundSyncedOff) failures.Add("原会话未确认帧格自动后台功能已停用；请在完整界面核对。");
                if (failures.Count == 0)
                {
                    try
                    {
                        if (!_commitAttempted) return OperationResult.Ok("未开启帧格；本次只读预检进程均已退出。原设置与已有恢复记录保留。");
                        if (HasOldPower() || ColorDisplaySession.RequiresResident || FrameDisplayService.HasUnsettledWorker) throw new IOException("仍有电源或显示恢复凭据或工作进程。");
                        AppSettingsStore.UpdateRequired(s =>
                        {
                            if (!off || !s.FrameStartupRecoveryPending || s.FrameModeActive || s.FrameResumeOnAppStart != false || s.FramePowerRestorePending)
                                throw new IOException("帧格关闭状态发生变化，保留恢复登记。");
                            s.FrameStartupRecoveryPending = false;
                        });
                        _reviewMarker = false;
                        return OperationResult.Ok("帧格已关闭，临时设置已核对还原，本次后端已退出。");
                    }
                    catch (Exception ex) { failures.Add("关闭回读：" + ex.Message); }
                }
            }
            var message = "帧格关闭尚未全部确认，请核对恢复记录。" + string.Join("；", failures);
            Log.Warn(message);
            return LowFrameLifetime.Unknown(message);
        }
        private static void Retain(BackendClient client, string command, List<string> failures)
        {
            // Preserve any original unknown request (including its exact identity) instead of replacing it.
            try { if (!client.RequiresAttention && !BackendUnconfirmedStore.PendingModules().Contains(client.ModuleId)) client.RetainRestoreFailure(command); }
            catch (Exception ex) { failures.Add("保留恢复证据：" + ex.Message); }
        }
        private bool AllExited => (_cpu is null || _cpu.ExitConfirmed) && (_proc is null || _proc.ExitConfirmed)
            && BackendSessions.Snapshot().All(c => c.ExitConfirmed);
        public bool CanReturnForReview
        {
            get
            {
                if (!AllExited || DesktopReticle.HasLiveWindow || FrameDisplayService.HasUnsettledWorker) return false;
                if (_commitAttempted && (!_reviewMarker || RtssLocationPreference.ReadSettings() is not
                    { FrameModeActive: false, FrameResumeOnAppStart: false, FrameStartupRecoveryPending: true })) return false;
                // Exit alone is not restoration. In-memory loss may be transferred to explicit UI
                // review ONLY with the exact worker's durable receipt, no opaque/live descendants.
                var reviews = BackendUnconfirmedStore.ReviewAll();
                bool Has(BackendClient? c) => c is not null && reviews.Any(r => r.Module == c.ModuleId && Guid.TryParse(r.SessionId, out var id) && id == c.SessionId);
                return reviews.All(r => r.Fingerprint.Length == 64 && r.CanAcknowledge && !r.ChildrenAlive && !r.ChildrenUnknown)
                    && (!_procTouched || _procRestored || Has(_proc)) && (!_cpuTouched || _cpuRestored || Has(_cpu))
                    && BackendSessions.Snapshot().All(c => !c.RequiresAttention || Has(c));
            }
        }
    }
}
