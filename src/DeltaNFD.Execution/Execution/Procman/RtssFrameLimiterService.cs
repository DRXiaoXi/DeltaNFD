using System.Security.Cryptography;
using System.Text;
using DeltaNFD.Backends;
using DeltaNFD.Services;

namespace DeltaNFD.Execution.Procman;

/// <summary>Manual edits and opt-in management of the verified Delta Force RTSS profile.</summary>
public sealed class RtssFrameLimiterService
{
    private const string ProfileHint = "请先在 RTSS 中添加三角洲主程序（DeltaForceClient-Win64-Shipping.exe）并保存专用配置，再刷新。";
    private const int MaxProfileBytes = 256 * 1024;
    private readonly Func<RtssInstallation?> _discover;
    private readonly Func<RtssInstallation, IRtssProfileReload> _openReload;
    private readonly string _backupRoot;
    private readonly Action<string>? _beforeCommitForTests;
    private readonly Func<bool> _blocked;
    private readonly Func<RtssManagementSettings> _readManagement;
    private readonly Func<RtssInstallation, RtssServerIdentity?> _readServer;
    private readonly Action<RtssInstallation> _startServer;
    private readonly Func<bool> _serverReady;
    private readonly object _managementGate = new();
    private AppliedManagement? _appliedManagement;
    private long _lastStart;

    private sealed record AppliedManagement(RtssServerIdentity Server, RtssManagementSettings Settings, string Fingerprint);

    public RtssFrameLimiterService() : this(RtssInstallation.Discover, installation => installation.OpenReload(),
        Path.Combine(AppDataPaths.Root, "rtss-profile-backups"), () => OfflineModeGuard.BlocksNormalAutomation) { }

    internal RtssFrameLimiterService(Func<RtssInstallation?> discover, Func<RtssInstallation, IRtssProfileReload> reload,
        string backupRoot, Func<bool> blocked, Action<string>? beforeCommitForTests = null,
        Func<RtssManagementSettings>? readManagement = null, Func<RtssInstallation, RtssServerIdentity?>? readServer = null,
        Action<RtssInstallation>? startServer = null, Func<bool>? serverReady = null)
    {
        (_discover, _openReload, _backupRoot, _blocked, _beforeCommitForTests) = (discover, reload, backupRoot, blocked, beforeCommitForTests);
        _readManagement = readManagement ?? (() => AppSettingsStore.ReadRequired().RtssManagement ?? new());
        _readServer = readServer ?? (installation => installation.ReadServer());
        _startServer = startServer ?? (installation => installation.StartMinimized());
        _serverReady = serverReady ?? RtssInstallation.HasReadyServerMemory;
    }

    public RtssFrameLimiterStatus ReadStatus(bool includeManagement = false)
    {
        RtssInstallation? installation = null;
        try
        {
            installation = _discover();
            var status = ReadProfile(installation);
            if (!includeManagement) return status;
            try { return InspectManagement(installation, status, _readManagement()); }
            catch (Exception ex) { return status with { ManagementMessage = "RTSS 托管核对失败：" + ex.Message }; }
        }
        catch (Exception ex) { return new() { Version = installation?.Version ?? "", Message = "无法核对 RTSS 配置：" + ex.Message }; }
    }

    private static RtssFrameLimiterStatus ReadProfile(RtssInstallation? installation)
    {
        if (installation is null) return new() { Message = "未找到 Program Files 下可用的 RTSS 安装。" };
        if (!File.Exists(installation.Profile)) return new() { Version = installation.Version, Message = ProfileHint };
        return Read(installation, ReadBytes(installation.Profile));
    }

    private RtssFrameLimiterStatus InspectManagement(RtssInstallation? installation, RtssFrameLimiterStatus profile, RtssManagementSettings desired)
    {
        if (!desired.Enabled) return profile;
        if (_blocked()) return profile with { ManagementMessage = "恢复期间已暂停 RTSS 托管。" };
        if (!desired.IsValid) return profile with { ManagementMessage = "请重新保存有效的 FPS 和锁帧模式。" };
        if (installation is null || profile.Fingerprint.Length != 64) return profile with { ManagementMessage = profile.Message };
        var server = _readServer(installation);
        if (server is null) return profile with { ManagementNeedsSync = true, ManagementMessage = "正在等待 RTSS 后台启动。" };
        if (!_serverReady()) return profile with { ManagementMessage = "RTSS 进程已启动，正在等待服务就绪。" };
        return IsManagementApplied(server.Value, desired, profile)
            ? profile with { ManagementMessage = "RTSS 后台已就绪，三角洲配置已核对并请求重载。" }
            : profile with { ManagementNeedsSync = true, ManagementMessage = "RTSS 已在后台运行，等待应用已保存的配置。" };
    }

    private bool IsManagementApplied(RtssServerIdentity server, RtssManagementSettings desired, RtssFrameLimiterStatus profile) =>
        profile.Fps == desired.Fps && profile.Mode == desired.Mode &&
        Volatile.Read(ref _appliedManagement) == new AppliedManagement(server, desired, profile.Fingerprint);

    public BackendResult Maintain(CancellationToken token, Func<bool>? canRun = null)
    {
        const string command = BackendCommands.ProcmanRtssMaintain;
        lock (_managementGate)
        {
            try
            {
                var desired = _readManagement();
                if (!desired.Enabled || !desired.IsValid || _blocked() || canRun?.Invoke() == false)
                    return BackendResult.Failed(command, "RTSS 托管未启用、设置无效或恢复尚未完成。");

                var installation = _discover() ?? throw new IOException("没有找到可用的 RTSS 安装。");
                var profile = ReadProfile(installation);
                if (profile.Fingerprint.Length != 64) return BackendResult.Failed(command, profile.Message);
                bool StillWanted() => !_blocked() && canRun?.Invoke() != false && _readManagement() == desired;
                var server = _readServer(installation);
                token.ThrowIfCancellationRequested();
                if (!StillWanted()) return BackendResult.Cancelled(command, "RTSS 托管设置已变化，已停止本次操作。");
                if (server is null)
                {
                    var now = Environment.TickCount64;
                    if (_lastStart != 0 && now - _lastStart < 15_000)
                        return BackendResult.Ok(command, "等待 RTSS 后台启动。", profile);
                    _lastStart = now;
                    _startServer(installation);
                    return BackendResult.Ok(command, "已请求最小化启动 RTSS，服务就绪后会应用配置。", profile);
                }
                if (!_serverReady()) return BackendResult.Ok(command, "正在等待 RTSS 后台服务就绪。", profile);
                if (IsManagementApplied(server.Value, desired, profile))
                    return BackendResult.Ok(command, "RTSS 后台和配置均已核对。", profile);

                var result = ApplyCore(new(desired.Fps, desired.Mode, profile.Fingerprint), token, command, StillWanted);
                if (result.Status == BackendResultStatuses.Ok && result.Data is { } data)
                {
                    var confirmed = BackendJson.Deserialize<RtssFrameLimiterStatus>(data);
                    Volatile.Write(ref _appliedManagement, new AppliedManagement(server.Value, desired, confirmed.Fingerprint));
                }
                return result;
            }
            catch (OperationCanceledException) { return BackendResult.Cancelled(command, "RTSS 托管操作已取消。"); }
            catch (Exception ex) { return BackendResult.Failed(command, "RTSS 托管未完成：" + ex.Message); }
        }
    }

    public BackendResult Apply(RtssFrameLimiterChange change, CancellationToken token) =>
        ApplyCore(change, token, BackendCommands.ProcmanRtssChange);

    private BackendResult ApplyCore(RtssFrameLimiterChange change, CancellationToken token, string command, Func<bool>? stillWanted = null)
    {
        if (!change.IsValid) return BackendResult.Failed(command, "请输入 1～1000 的整数 FPS 并选择锁帧模式；关闭上限请用独立按钮。");
        if (_blocked()) return BackendResult.Failed(command, "脱机模式或恢复期间不可写入 RTSS 配置。");

        var attempted = false;
        RtssFrameLimiterStatus? verified = null;
        using var mutex = new Mutex(false, @"Local\DeltaNFD.RTSS.FrameLimiter");
        var entered = false;
        try
        {
            try { entered = mutex.WaitOne(TimeSpan.FromSeconds(3)); } catch (AbandonedMutexException) { entered = true; }
            if (!entered) return BackendResult.Failed(command, "正在保存另一项 RTSS 设置，请刷新后重试。");
            token.ThrowIfCancellationRequested();
            var installation = _discover() ?? throw new IOException("没有找到可用的 RTSS 安装。");
            var path = installation.Profile;
            if (!File.Exists(path)) throw new IOException(ProfileHint);
            var original = ReadBytes(path);
            if (!string.Equals(Fingerprint(installation, original), change.Fingerprint, StringComparison.Ordinal))
                throw new IOException("RTSS 配置已变化，请刷新后重新选择；未覆盖原值。");
            var updated = new RtssFrameLimiterProfile(original).Apply(change);
            using var reload = _openReload(installation); // missing/untrusted API is a pre-write failure
            if (!original.AsSpan().SequenceEqual(updated))
            {
                var other = Backup(original);
                var temporary = Path.Combine(installation.Profiles, ".deltanfd-" + Guid.NewGuid().ToString("N") + ".tmp");
                try
                {
                    WriteNew(temporary, updated);
                    _beforeCommitForTests?.Invoke(path);
                    token.ThrowIfCancellationRequested();
                    if (_blocked() || stillWanted?.Invoke() == false || !ReadBytes(path).AsSpan().SequenceEqual(original))
                        throw new IOException("当前状态或 RTSS 配置已变化，请刷新后重试；未覆盖外部修改。");
                    // Retain the original independently of RTSS. Replace as one file, preserving the target ACL.
                    attempted = true;
                    File.Replace(temporary, path, null);
                    if (!ReadBytes(path).AsSpan().SequenceEqual(updated))
                        throw new IOException("写后文件与请求不符；原配置备份在 " + other);
                }
                finally { if (File.Exists(temporary)) File.Delete(temporary); }
            }
            var actual = ReadBytes(path);
            if (!actual.AsSpan().SequenceEqual(updated)) throw new IOException("RTSS 配置在重载前发生了变化，请刷新后核对。");
            var status = Read(installation, actual);
            var limitMatches = change.Fps == 0 ? !status.HasLimit : status.Fps == change.Fps;
            if (!limitMatches || change.Mode.HasValue && status.Mode != change.Mode)
                throw new IOException("未能确认 RTSS 的锁帧配置。");
            verified = status;
            if (stillWanted?.Invoke() == false) throw new IOException("托管设置已变化，已停止重载。");
            reload.Request();
            return BackendResult.Ok(command, "配置已核对，已请求 RTSS 重载；未验证游戏内实际帧率。", status);
        }
        catch (OperationCanceledException) when (!attempted)
        {
            return BackendResult.Cancelled(command, "RTSS 操作已取消，未写入配置。");
        }
        catch (Exception ex)
        {
            if (verified is not null) return BackendResult.PartialResult(command,
                "已核对配置文件，但 RTSS 重载未确认：" + ex.Message, [], verified, requiresReview: false);
            if (attempted) return BackendResult.PartialResult(command, "RTSS 写入结果未确认，原配置备份已保留：" + ex.Message, []);
            return BackendResult.Failed(command, "RTSS 未写入：" + ex.Message);
        }
        finally { if (entered) mutex.ReleaseMutex(); }
    }

    private static RtssFrameLimiterStatus Read(RtssInstallation installation, byte[] bytes)
    {
        var profile = new RtssFrameLimiterProfile(bytes);
        return new()
        {
            Version = installation.Version, Fingerprint = Fingerprint(installation, bytes),
            HasLimit = profile.HasLimit, Fps = profile.Fps, Mode = profile.Mode,
            Message = "三角洲专用配置：" + profile.LimitLabel + (profile.Mode.HasValue ? "。" : "；未单独设定锁帧模式。"),
        };
    }

    private static string Fingerprint(RtssInstallation installation, byte[] bytes)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes(installation.Profile.ToUpperInvariant() + "\0" + installation.Version + "\0"));
        hash.AppendData(bytes);
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static byte[] ReadBytes(string path)
    {
        RtssInstallation.RejectLink(Path.GetDirectoryName(path)!, isDirectory: true);
        RtssInstallation.RejectLink(path, isDirectory: false);
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length is 0 or > MaxProfileBytes) throw new IOException("RTSS 配置为空或超过安全读取上限。");
        var bytes = new byte[checked((int)file.Length)];
        file.ReadExactly(bytes);
        return bytes;
    }

    private string Backup(byte[] bytes)
    {
        // Only create a new backup; never follow a junction or overwrite an existing file.
        for (var node = new DirectoryInfo(_backupRoot); node is not null; node = node.Parent)
            if (node.Exists) RtssInstallation.RejectLink(node.FullName, isDirectory: true);
        Directory.CreateDirectory(_backupRoot);
        RtssInstallation.RejectLink(_backupRoot, isDirectory: true);
        var copy = Path.Combine(_backupRoot, "DeltaForce-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N") + ".bak");
        WriteNew(copy, bytes);
        if (!ReadBytes(copy).AsSpan().SequenceEqual(bytes)) throw new IOException("RTSS 原配置备份回读不一致。");
        return copy;
    }

    private static void WriteNew(string path, byte[] bytes)
    {
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        file.Write(bytes);
        file.Flush(true);
    }
}
