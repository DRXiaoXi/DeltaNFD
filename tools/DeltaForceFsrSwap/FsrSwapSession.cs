using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace DeltaForceFsrSwap;

internal enum SwapState { Idle, AwaitingGame, Running, Restoring, RecoveryNeeded }

internal sealed record SwapStatus(SwapState State, string Message, string? GameDirectory = null,
    string? Variant = null, DateTimeOffset? Deadline = null);

internal sealed class FsrSwapSession : IDisposable
{
    private static readonly TimeSpan LaunchWindow = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan ExitGracePeriod = TimeSpan.FromSeconds(2);

    private readonly string _dataDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeltaForceFsrSwap");
    private readonly FileStream _instanceLock;

    private RecoveryRecord? _recovery;
    private long? _preparedAt;
    private long? _stoppedAt;
    private bool _sawGame;
    private bool _restoreRequested;
    private bool _restoreFailed;

    internal SwapStatus Status { get; private set; } = new(SwapState.Idle, "请选择三角洲游戏目录和 FSR 4 INT8 DLL。");

    private string JournalPath => Path.Combine(_dataDirectory, "active.json");

    internal FsrSwapSession()
    {
        Directory.CreateDirectory(_dataDirectory);
        try
        {
            _instanceLock = new FileStream(Path.Combine(_dataDirectory, "session.lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex) when ((ex.HResult & 0xFFFF) is 32 or 33)
        {
            throw new InvalidOperationException("工具已在运行，请使用已打开的窗口。", ex);
        }

        try
        {
            using var journal = OpenJournal();
            if (journal is null)
                return;

            var record = JsonSerializer.Deserialize<RecoveryRecord>(journal);
            if (record is null || record.Version != 1 || record.Id == Guid.Empty ||
                string.IsNullOrWhiteSpace(record.GameDirectory) || string.IsNullOrWhiteSpace(record.Variant))
                throw new InvalidDataException("恢复记录格式无效。");

            _recovery = record;
            SetStatus(SwapState.RecoveryNeeded, "发现上次未完成的操作，正在等待确认游戏状态。");
        }
        catch (Exception ex)
        {
            _instanceLock.Dispose();
            throw new InvalidOperationException($"无法读取恢复记录，备份保存在 {_dataDirectory}。{ex.Message}", ex);
        }
    }

    internal static string ResolveGameDirectory(string selectedDirectory) => GameInstallation.Resolve(selectedDirectory);

    internal static string IdentifyVariant(string sourceDll)
    {
        using var source = File.OpenRead(sourceDll);
        return FidelityFxDll.Identify(source).Name;
    }

    internal SwapStatus Prepare(string selectedDirectory, string sourceDll)
    {
        if (_recovery is not null)
            return Status;

        RecoveryRecord? record = null;

        try
        {
            string gameDirectory = ResolveGameDirectory(selectedDirectory);
            EnsureGameStopped(gameDirectory);
            string target = Path.Combine(gameDirectory, GameInstallation.DllName);
            using var source = File.OpenRead(sourceDll);
            var variant = FidelityFxDll.Identify(source);
            record = new RecoveryRecord(1, Guid.NewGuid(), gameDirectory, variant.Name);

            using (var original = File.OpenRead(target))
            {
                FidelityFxDll.ValidateOriginal(original);
                string originalHash = FidelityFxDll.Hash(original);
                CopyAndFlush(target, BackupPath(record));
                if (FidelityFxDll.Hash(BackupPath(record)) != originalHash)
                    throw new IOException("原始 DLL 的备份校验失败。");

                CopyAndFlush(sourceDll, StagePath(record));
                if (FidelityFxDll.Hash(StagePath(record)) != variant.Hash)
                    throw new IOException("INT8 DLL 的暂存文件校验失败。");
            }

            GameInstallation.ValidateTargetDirectory(gameDirectory);
            EnsureGameStopped(gameDirectory);
            WriteJournal(record);
            _recovery = record;
            Overwrite(StagePath(record), target);
            if (FidelityFxDll.Hash(target) != variant.Hash)
                throw new IOException("替换后的 INT8 DLL 校验失败。");

            _preparedAt = Stopwatch.GetTimestamp();
            return SetStatus(SwapState.AwaitingGame, "已就绪。请在 WeGame 或三角洲独立启动器中点击启动。",
                DateTimeOffset.Now + LaunchWindow);
        }
        catch (Exception ex)
        {
            if (record is null)
                return SetStatus(SwapState.Idle, $"准备失败。{ex.Message}");

            if (_recovery is null)
            {
                TryDelete(StagePath(record));
                TryDelete(BackupPath(record));
                return SetStatus(SwapState.Idle, $"准备失败。{ex.Message}");
            }

            return RestoreWhenStopped($"准备失败。{ex.Message} 已还原原件。");
        }
    }

    internal SwapStatus Tick()
    {
        if (_recovery is not { } record || _restoreFailed)
            return Status;

        var processStatus = ObserveGame(record.GameDirectory);
        if (processStatus is not null)
            return processStatus;

        if (_sawGame)
        {
            _stoppedAt ??= Stopwatch.GetTimestamp();
            if (Stopwatch.GetElapsedTime(_stoppedAt.Value) < ExitGracePeriod)
                return SetStatus(SwapState.Running, "正在等待游戏完全退出。");

            return RestoreWhenStopped("已还原原始 DLL。");
        }

        if (_preparedAt is not { } prepared)
            return RestoreWhenStopped("已还原上次会话的原始 DLL。");

        if (_restoreRequested)
            return RestoreWhenStopped("已还原原始 DLL。");

        TimeSpan remaining = LaunchWindow - Stopwatch.GetElapsedTime(prepared);
        if (remaining <= TimeSpan.Zero)
            return RestoreWhenStopped("等待启动超时，已还原原始 DLL。");

        if (Status.State != SwapState.AwaitingGame)
            return SetStatus(SwapState.AwaitingGame, "已就绪。请在 WeGame 或三角洲独立启动器中点击启动。",
                DateTimeOffset.Now + remaining);

        return Status;
    }

    internal SwapStatus CancelOrRetryRestore()
    {
        if (_recovery is null)
            return Status;

        _restoreFailed = false;
        return RestoreWhenStopped("已还原原始 DLL。");
    }

    private SwapStatus RestoreWhenStopped(string successMessage)
    {
        _restoreRequested = true;
        var record = _recovery!;
        var processStatus = ObserveGame(record.GameDirectory);
        if (processStatus is not null)
            return processStatus;

        SetStatus(SwapState.Restoring, "正在从备份还原原始 DLL。");
        try
        {
            GameInstallation.ValidateTargetDirectory(record.GameDirectory);
            EnsureGameStopped(record.GameDirectory);

            string restoreStage = RestoreStagePath(record);
            File.Delete(restoreStage);
            CopyAndFlush(BackupPath(record), restoreStage);
            GameInstallation.ValidateTargetDirectory(record.GameDirectory);
            EnsureGameStopped(record.GameDirectory);
            Overwrite(restoreStage, Path.Combine(record.GameDirectory, GameInstallation.DllName));
            Finish(record);
            return SetStatus(SwapState.Idle, successMessage);
        }
        catch (Exception ex)
        {
            _restoreFailed = true;
            return SetStatus(SwapState.RecoveryNeeded, $"还原未完成。请退出游戏并重试。备份位于 {BackupPath(record)}。{ex.Message}");
        }
    }

    private void Finish(RecoveryRecord record)
    {
        TryDelete(StagePath(record));
        TryDelete(RestoreStagePath(record));
        File.Delete(JournalPath);
        TryDelete(BackupPath(record));
        _recovery = null;
        _preparedAt = null;
        _stoppedAt = null;
        _sawGame = false;
        _restoreRequested = false;
        _restoreFailed = false;
    }

    private void WriteJournal(RecoveryRecord record)
    {
        string staging = Path.Combine(_dataDirectory, $"{record.Id:N}.json.tmp");
        try
        {
            using (var stream = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, record);
                stream.Flush(flushToDisk: true);
            }

            MoveFile(staging, JournalPath, replace: false);
        }
        finally
        {
            TryDelete(staging);
        }
    }

    private FileStream? OpenJournal()
    {
        try { return File.OpenRead(JournalPath); }
        catch (FileNotFoundException) { return null; }
    }

    private SwapStatus SetStatus(SwapState state, string message, DateTimeOffset? deadline = null)
    {
        var next = new SwapStatus(state, message, _recovery?.GameDirectory, _recovery?.Variant, deadline);
        Status = next;
        return next;
    }

    private SwapStatus? ObserveGame(string gameDirectory)
    {
        var state = GameInstallation.GetProcessState(gameDirectory);
        if (state == GameProcessState.Stopped)
            return null;

        _stoppedAt = null;
        if (state == GameProcessState.Unknown)
            return SetStatus(SwapState.RecoveryNeeded, "暂时无法检查游戏进程，工具会继续等待。");

        _sawGame = true;
        return SetStatus(SwapState.Running, state == GameProcessState.Running
            ? "游戏运行中。退出后会自动用备份覆盖原路径。"
            : "检测到三角洲进程，暂时无法确认它属于哪套安装。进程退出后会还原。");
    }

    private static void EnsureGameStopped(string gameDirectory)
    {
        switch (GameInstallation.GetProcessState(gameDirectory))
        {
            case GameProcessState.Running:
                throw new InvalidOperationException("该安装的三角洲仍在运行，请先退出游戏。");
            case GameProcessState.UnidentifiedGame:
            case GameProcessState.Unknown:
                throw new InvalidOperationException("无法确认该安装的游戏是否已退出，请关闭所有三角洲游戏窗口后重试。");
        }
    }

    private string BackupPath(RecoveryRecord record) => Path.Combine(_dataDirectory, $"{record.Id:N}.original.dll");

    private static string StagePath(RecoveryRecord record) =>
        Path.Combine(record.GameDirectory, $".DeltaForceFsrSwap-{record.Id:N}.new.tmp");

    private static string RestoreStagePath(RecoveryRecord record) =>
        Path.Combine(record.GameDirectory, $".DeltaForceFsrSwap-{record.Id:N}.restore.tmp");

    private static void CopyAndFlush(string source, string destination)
    {
        File.Copy(source, destination, overwrite: false);
        using var file = new FileStream(destination, FileMode.Open, FileAccess.Write, FileShare.None);
        file.Flush(flushToDisk: true);
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void Overwrite(string source, string destination) => MoveFile(source, destination, replace: true);

    private static void MoveFile(string source, string destination, bool replace)
    {
        const uint WriteThrough = 0x8;
        const uint ReplaceExisting = 0x1;
        uint flags = replace ? WriteThrough | ReplaceExisting : WriteThrough;
        if (!MoveFileEx(source, destination, flags))
        {
            var error = new Win32Exception(Marshal.GetLastWin32Error());
            throw new IOException($"无法写入 {destination}。{error.Message}", error);
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "MoveFileExW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileEx(string existingFile, string newFile, uint flags);

    public void Dispose() => _instanceLock.Dispose();

    private sealed record RecoveryRecord(int Version, Guid Id, string GameDirectory, string Variant);
}
