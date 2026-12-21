using System.Security.Cryptography;
using System.Text.Json;

namespace DeltaNFD.Services;

/// <summary>Reset only tool configuration. Recovery records and system optimization backups never enter this list.</summary>
internal sealed class FactoryResetConfiguration(string root)
{
    private const string ColorPreference = "ColorDisplay/frame-color.json";
    private const string ScreenPreference = "ScreenTools/preferences.json";
    private const string WorkshopEndpoint = "ColorWorkshop/endpoint.txt";
    // This reset component is also built standalone. Keep the ordinary preference name in one contract.
    internal const string LowFrameFile = "FrameLowOccupancy.pref";
    // Exact ordinary preferences only; never enumerate profiles, recovery journals, server storage or archives.
    private static readonly string[] DisplayPreferences = [ColorPreference, ScreenPreference, WorkshopEndpoint, LowFrameFile,
        FrameDisplayParticipation.ResolutionFile, FrameDisplayParticipation.ReticleFile, FrameDisplayParticipation.CalibrationFile];
    private static readonly string[] ConfigurationFiles = ["settings.json", "procman-rules.json", "procman-background.json", .. DisplayPreferences];
    private readonly Dictionary<string, string?> _originalDisplayHashes = new(StringComparer.Ordinal);
    private bool _backedUp;
    private static readonly string[] EvidenceFiles = ["offline-mode.json", "procman-changes.json", "frame-game-priority.json", "frame-nvidia-gpu-share.json", "frame-game-timer-ignore.json"];
    private readonly string _root = Path.GetFullPath(root);
    internal string BackupDirectory { get; private set; } = "";
    internal Action<string>? BeforeReplaceForTests { get; set; }

    internal void Backup()
    {
        _backedUp = false;
        _originalDisplayHashes.Clear();
        CheckDirectory(_root);
        foreach (var name in ConfigurationFiles.Concat(EvidenceFiles)) ReadOptional(name);
        var backupRoot = Path.Combine(_root, "factory-reset-backups");
        EnsureDirectory(backupRoot);
        BackupDirectory = Path.Combine(backupRoot, DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N"));
        EnsureDirectory(BackupDirectory);
        var manifest = new List<FactoryResetManifestEntry>();
        foreach (var name in ConfigurationFiles.Concat(EvidenceFiles))
        {
            var bytes = ReadOptional(name);
            var hash = Fingerprint(bytes);
            if (DisplayPreferences.Contains(name)) _originalDisplayHashes.Add(name, hash);
            if (bytes is not null) SaveBackup(BackupDirectory, name, bytes);
            manifest.Add(new FactoryResetManifestEntry(name, bytes is not null, hash ?? ""));
        }
        SaveBackup(BackupDirectory, "manifest.json", JsonSerializer.SerializeToUtf8Bytes(manifest, DeltaNfdJsonRegistration.IndentedDefault.ListFactoryResetManifestEntry));
        _backedUp = true;
    }

    internal void PauseAutomation()
    {
        RequireBackup();
        var original = ReadOptional("settings.json");
        var settings = original is null ? new AppSettings() : JsonSerializer.Deserialize(original, DeltaNfdDefaultJsonContext.Default.AppSettings)
            ?? throw new InvalidDataException("设置文件为空，未猜测恢复配置。");
        settings.FrameModeActive = settings.DwmRestartOnGameStart = settings.GamePriorityEnabled = settings.GameAffinityRuleEnabled = false;
        settings.SingleCcdExcludeCpu0Enabled = settings.DualCcdImmediateEnabled = settings.DualCcdArmed = false;
        settings.RtssManagement = (settings.RtssManagement ?? new()) with { Enabled = false };
        if (settings.RtssManualManagement is { } manual) settings.RtssManualManagement = manual with { Enabled = false };
        settings.FrameAutomaticMemoryEnabled = false;
        settings.FrameGamePriorityEnabled = false;
        settings.FrameGamePowerThrottlingDisabled = false;
        settings.FrameGameTimerIgnoreEnabled = false;
        settings.OptimalClockEnabled = false;
        settings.OptimalClockResolution100ns = 5130;
        settings.CloseToTrayEnabled = false;
        WriteAtomic("settings.json", JsonSerializer.SerializeToUtf8Bytes(settings, DeltaNfdDefaultJsonContext.Default.AppSettings), original);
    }

    private void CommitDefaults()
    {
        RequireBackup();
        // Capture the settled configuration after recovery: rollback must not resurrect active pre-recovery flags.
        var settled = ConfigurationFiles.ToDictionary(name => name, ReadOptional);
        // Recovery may settle settings.json, but it never edits recipes or screen preferences. A change to
        // either one during handover belongs to another writer and is not included in this reset consent.
        foreach (var name in DisplayPreferences)
            if (Fingerprint(settled[name]) != _originalDisplayHashes[name])
                throw new IOException("显示偏好在备份后发生外部变化，未覆盖：" + name);
        var beforeReset = Path.Combine(BackupDirectory, "after-recovery");
        if (CheckDirectory(beforeReset, allowMissing: true)) beforeReset = Path.Combine(beforeReset, "retry-" + Guid.NewGuid().ToString("N"));
        EnsureDirectory(beforeReset);
        foreach (var pair in settled.Where(p => p.Value is not null)) SaveBackup(beforeReset, pair.Key, pair.Value!);
        var defaults = new Dictionary<string, byte[]?>
        {
            ["settings.json"] = JsonSerializer.SerializeToUtf8Bytes(new AppSettings(), DeltaNfdDefaultJsonContext.Default.AppSettings),
            ["procman-rules.json"] = JsonSerializer.SerializeToUtf8Bytes(new ProcmanRulesResetFile(1, Array.Empty<ProcmanRuleEntry>()), DeltaNfdDefaultJsonContext.Default.ProcmanRulesResetFile),
            ["procman-background.json"] = JsonSerializer.SerializeToUtf8Bytes(new ProcmanBackgroundConfig(), DeltaNfdDefaultJsonContext.Default.ProcmanBackgroundConfig),
            // Both stores define an absent file as all links off with factory defaults. Leave absent
            // paths absent, even when the optional directories do not yet exist. No display API is used.
            [ColorPreference] = null,
            [ScreenPreference] = null,
            [WorkshopEndpoint] = null, // Only the client address; no presets, uploads or server data.
            [LowFrameFile] = null, // Missing is ordinary full WinUI mode; never touch frame recovery evidence.
            [FrameDisplayParticipation.ResolutionFile] = null,
            [FrameDisplayParticipation.ReticleFile] = null,
            [FrameDisplayParticipation.CalibrationFile] = null,
        };
        var written = new List<string>();
        try
        {
            foreach (var pair in defaults)
            {
                BeforeReplaceForTests?.Invoke(pair.Key);
                var prior = settled[pair.Key];
                AssertCurrent(pair.Key, prior);
                if (Same(prior, pair.Value)) continue;
                WriteAtomic(pair.Key, pair.Value, prior);
                written.Add(pair.Key);
                AssertCurrent(pair.Key, pair.Value);
            }
            // Also observe originally missing files and earlier writes again at the commit boundary.
            foreach (var pair in defaults) AssertCurrent(pair.Key, pair.Value);
        }
        catch (Exception error)
        {
            var failures = new List<string>();
            foreach (var name in written.AsEnumerable().Reverse())
            {
                try
                {
                    WriteAtomic(name, settled[name], defaults[name]);
                    AssertCurrent(name, settled[name]);
                }
                catch (Exception rollbackError) { failures.Add(name + "：" + rollbackError.Message); }
            }
            throw new IOException(error.Message + (failures.Count == 0 ? "；已回退本次配置重置，保留恢复后的安全状态。"
                : "；部分配置回退未完成，备份保留：" + string.Join("；", failures)), error);
        }
    }

    internal async Task CommitAfterRecoveryAsync(Func<Task<OperationResult>> recover)
    {
        RequireBackup();
        var result = await recover();
        if (!result.Success || result.IsSkipped || result.IsPartial || result.OutcomeUnknown)
            throw new InvalidOperationException("恢复尚未确认完成，未写入默认配置：" + result.Message);
        CommitDefaults();
    }

    private static bool Same(byte[]? first, byte[]? second) => first is null ? second is null : second is not null && first.AsSpan().SequenceEqual(second);
    private static string? Fingerprint(byte[]? bytes) => bytes is null ? null : Convert.ToHexString(SHA256.HashData(bytes));
    private void AssertCurrent(string name, byte[]? expected)
    {
        if (!Same(ReadOptional(name), expected)) throw new IOException("配置在恢复期间发生外部变化，未覆盖：" + name);
    }
    private void RequireBackup()
    {
        if (!_backedUp || ReadFile(Path.Combine(BackupDirectory, "manifest.json")) is null)
            throw new InvalidOperationException("原配置备份尚未完成，不能重置。");
    }
    private byte[]? ReadOptional(string name) => ReadFile(Path.Combine(_root, name));
    private static byte[]? ReadFile(string path)
    {
        if (!CheckDirectory(Path.GetDirectoryName(path)!, allowMissing: true)) return null;
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) throw new IOException("配置路径不是普通文件：" + path);
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length > 16 * 1024 * 1024) throw new IOException("配置过大，未自动处理：" + path);
        var bytes = new byte[checked((int)file.Length)]; file.ReadExactly(bytes); return bytes;
    }
    private static void SaveBackup(string directory, string name, byte[] bytes)
    {
        var target = Path.Combine(directory, name);
        EnsureDirectory(Path.GetDirectoryName(target)!);
        using (var f = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        { f.Write(bytes); f.Flush(true); }
        if (!Same(ReadFile(target), bytes)) throw new IOException("恢复出厂设置备份复检失败：" + name);
    }
    private void WriteAtomic(string name, byte[]? bytes, byte[]? expected)
    {
        // Use the caller's captured version throughout, not a new snapshot that could accept someone else's edit.
        AssertCurrent(name, expected);
        if (Same(bytes, expected)) return;
        var path = Path.Combine(_root, name);
        var directory = Path.GetDirectoryName(path)!;
        CheckDirectory(directory);
        if (bytes is null)
        {
            // Atomically detach the exact directory entry and VERIFY what we detached. A last-moment
            // replacement is returned without overwriting any newer entry. Retain both versions on conflict.
            var detached = Path.Combine(BackupDirectory, "detached-" + Guid.NewGuid().ToString("N"));
            var held = Path.Combine(detached, name);
            EnsureDirectory(Path.GetDirectoryName(held)!);
            AssertCurrent(name, expected);
            File.Move(path, held, overwrite: false);
            try
            {
                if (!Same(ReadFile(held), expected)) throw new IOException("偏好在提交时被替换：" + name);
            }
            catch (Exception conflict)
            {
                try
                {
                    CheckDirectory(directory); CheckDirectory(Path.GetDirectoryName(held)!);
                    File.Move(held, path, overwrite: false);
                }
                catch (Exception putBack) { throw new IOException("偏好与外部修改均保留，需核对：" + held + "；" + putBack.Message, conflict); }
                throw;
            }
            return;
        }
        // Stage in the checked root; never create an optional preference directory during rollback.
        var temporary = Path.Combine(_root, ".factory-reset-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { file.Write(bytes); file.Flush(true); }
            AssertCurrent(name, expected);
            // A file appearing after a missing-file check must never be overwritten.
            File.Move(temporary, path, overwrite: expected is not null);
        }
        finally
        {
            CheckDirectory(_root);
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
    private static void EnsureDirectory(string path)
    {
        if (CheckDirectory(path, allowMissing: true)) return;
        Directory.CreateDirectory(path);
        CheckDirectory(path);
    }
    private static bool CheckDirectory(string path, bool allowMissing = false)
    {
        // Walk from the volume down: a missing child does not hide a dangling junction, a file in
        // place of an ancestor, or an inaccessible directory. No operation traverses a known reparse point.
        var chain = new Stack<string>();
        for (var d = new DirectoryInfo(path); d is not null; d = d.Parent) chain.Push(d.FullName);
        foreach (var dir in chain)
        {
            FileAttributes attrs;
            try { attrs = File.GetAttributes(dir); }
            catch (FileNotFoundException) when (allowMissing) { return false; }
            catch (DirectoryNotFoundException) when (allowMissing) { return false; }
            if ((attrs & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw new IOException("配置目录不是普通目录或包含链接，未执行重置：" + dir);
        }
        return true;
    }
}
