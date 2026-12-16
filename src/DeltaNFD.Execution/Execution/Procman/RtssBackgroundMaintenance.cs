using System.Diagnostics;
using DeltaNFD.Backends;
using DeltaNFD.Services;
using DeltaNFD.Services.Backends;

namespace DeltaNFD.Execution.Procman;

/// <summary>RTSS maintenance runs only in the idle, authenticated Procman session.</summary>
internal sealed class RtssBackgroundMaintenance(Func<RtssFrameLimiterService> service)
{
    private long _nextCheck;
    private long _nextAttempt;
    internal RtssBackgroundStatus? Status { get; private set; }

    internal Task CheckWhenDueAsync(Guid sessionId, CancellationToken token)
    {
        var now = Environment.TickCount64;
        if (now < _nextCheck || token.IsCancellationRequested) return Task.CompletedTask;
        _nextCheck = now + 6000;
        return Task.Run(() => Check(sessionId, now, token));
    }

    private void Check(Guid sessionId, long now, CancellationToken token)
    {
        RtssManagementSettings? settings = null;
        try
        {
            settings = AppSettingsStore.ReadRequired().EffectiveRtssManagement;
            if (settings is not { Enabled: true })
            {
                Status = null;
                _nextAttempt = 0;
                return;
            }
            if (Status?.Settings != settings) _nextAttempt = 0;
            if (!MayMaintain())
            {
                Status = new(settings, null, "更新、恢复或紧急策略期间已暂停 RTSS 托管。");
                return;
            }

            var path = BackendEvidenceFiles.UnconfirmedPath(BackendModules.Procman);
            if (EvidenceExists(path))
            {
                Status = new(settings, null, "进程管理有未完成或待核对的操作，RTSS 托管暂缓。");
                return;
            }

            var rtss = service();
            var profile = rtss.ReadStatus(includeManagement: true);
            if (!profile.ManagementNeedsSync || now < _nextAttempt)
            {
                var message = profile.ManagementNeedsSync && Status?.Settings == settings
                    ? Status.Message : profile.ManagementMessage;
                Status = new(settings, profile, message);
                return;
            }
            token.ThrowIfCancellationRequested();
            if (!MayMaintain()) return;

            // Use the same evidence path and schema as commands sent by the frontend. The
            // no-overwrite publication also arbitrates with an arriving manual write.
            using var process = Process.GetCurrentProcess();
            var intent = new
            {
                Module = BackendModules.Procman, Phase = "intent", Command = BackendCommands.ProcmanRtssMaintain,
                RequestId = Guid.NewGuid().ToString("D"), SessionId = sessionId.ToString("D"),
                Pid = process.Id, StartTicks = process.StartTime.ToUniversalTime().Ticks,
                Path = Environment.ProcessPath ?? "", CreatedUtc = DateTimeOffset.UtcNow,
            };
            BackendEvidenceFiles.WriteJson(path, intent);
            var result = rtss.Maintain(token, MayMaintain, profile.Fingerprint);
            if (result.PendingRestore || result.Status == BackendResultStatuses.Partial && result.RequiresReview)
            {
                BackendEvidenceFiles.WriteJson(path, new
                {
                    intent.Module, Phase = "unconfirmed", intent.Command, intent.RequestId, intent.SessionId,
                    intent.Pid, intent.StartTicks, intent.Path, intent.CreatedUtc, Reason = result.Status,
                    ResultDetail = result.Message[..Math.Min(result.Message.Length, 1024)],
                }, overwrite: true);
                profile = profile with { Fingerprint = "" };
            }
            else File.Delete(path);

            if (result.Status == BackendResultStatuses.Ok && result.Data is { } data)
                profile = BackendJson.Deserialize<RtssFrameLimiterStatus>(data);
            else if (result.Status != BackendResultStatuses.Cancelled) _nextAttempt = now + 30_000;
            Publish(settings, profile, result.Message, result.Status is BackendResultStatuses.Failed or BackendResultStatuses.Partial);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _nextAttempt = now + 30_000;
            if (settings is not null) Publish(settings, null, "RTSS 托管未完成：" + ex.Message, warning: true);
            else
            {
                var previous = Status;
                Status = null;
                if (previous is not null) Log.Warn("RTSS 托管无法读取设置：" + ex.Message);
            }
        }
    }

    private void Publish(RtssManagementSettings settings, RtssFrameLimiterStatus? profile, string message, bool warning)
    {
        if (warning && Status?.Message != message) Log.Warn(message);
        Status = new(settings, profile, message);
    }

    private static bool EvidenceExists(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static bool MayMaintain()
    {
        if (OfflineModeGuard.BlocksNormalAutomation
            || EmergencyPolicies.BlockReason(BackendCommands.ProcmanRtssMaintain) is not null) return false;
        try
        {
            if (!Mutex.TryOpenExisting(@"Local\DeltaNFD_7A3E9C4D_Deployment", out var deployment)) return true;
            deployment.Dispose();
            return false;
        }
        catch (UnauthorizedAccessException) { return false; }
    }
}
