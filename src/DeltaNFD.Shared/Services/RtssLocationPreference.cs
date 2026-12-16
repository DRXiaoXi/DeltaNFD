using System.Text.Json;

namespace DeltaNFD.Services;

/// <summary>A user preference, never a permission to use an executable. Both the probe and each use validate the program independently.</summary>
internal static class RtssLocationPreference
{
    internal static AppSettings ReadSettings() => ReadAt(AppSettingsStore.DefaultPath);

    private static AppSettings ReadAt(string path)
    {
        // In particular, denied access and malformed JSON do not mean “automatic”.
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var settings = JsonSerializer.Deserialize(stream, SharedDefaultJsonContext.Default.AppSettings) ?? throw new InvalidDataException("RTSS 位置设置为空；请先核对设置文件。");
            // Old settings omit the field and use its empty-string initializer. An explicit null is a damaged value,
            // not the player's request to send a legacy executor to a different installation.
            if (settings.RtssDirectoryOverride is null) throw new InvalidDataException("已存的 RTSS 位置格式异常；未切换为自动检测。");
            return settings;
        }
        catch (FileNotFoundException) { return new(); }
        catch (DirectoryNotFoundException) { return new(); }
    }

    internal static void Change(string expected, string? verifiedDirectory) =>
        ChangeAt(AppSettingsStore.DefaultPath, expected, verifiedDirectory);

    internal static void ChangeAt(string settingsPath, string expected, string? verifiedDirectory)
    {
        ArgumentNullException.ThrowIfNull(expected);
        // null explicitly requests automatic detection. An empty or malformed probe result must never clear a saved path.
        if (verifiedDirectory is not null && (verifiedDirectory.Length is < 4 or > 4096 ||
            !char.IsAsciiLetter(verifiedDirectory[0]) || verifiedDirectory[1] != ':' || verifiedDirectory[2] != '\\' ||
            verifiedDirectory.AsSpan(2).Contains(':') || verifiedDirectory.Contains('/') ||
            !String.Equals(verifiedDirectory, Path.TrimEndingDirectorySeparator(Path.GetFullPath(verifiedDirectory)), StringComparison.Ordinal)))
            throw new ArgumentException("未收到经核验的本机 RTSS 安装目录，原位置保持不变。");
        var next = verifiedDirectory ?? "";
        settingsPath = Path.GetFullPath(settingsPath);
        var evidence = Path.Combine(Path.GetDirectoryName(settingsPath)!, "official-backend-unconfirmed", "procman.json");
        using var gate = new Mutex(false, @"Local\DeltaNFD.RTSS.FrameLimiter");
        var entered = false;
        try
        {
            try { entered = gate.WaitOne(TimeSpan.FromSeconds(2)); } catch (AbandonedMutexException) { entered = true; }
            if (!entered) throw new IOException("RTSS 正在处理另一项操作，请完成后再更换位置。");
            _ = ReadAt(settingsPath);
            AppSettingsStore.UpdateRequired(settingsPath, s =>
            {
                if (!String.Equals(s.RtssDirectoryOverride ?? "", expected, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("RTSS 位置已变化，请刷新后重新选择。原选择未覆盖。");
                if (s.EffectiveRtssManagement.Enabled)
                    throw new InvalidOperationException("请先关闭 RTSS 后台托管，再更换位置。");
                try
                {
                    _ = File.GetAttributes(evidence);
                    throw new InvalidOperationException("进程管理有正在执行或待核对的操作；请先完成，再更换 RTSS 位置。");
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
                // Never carry permission to start/manage an installation across an explicit target change.
                var draft = s.EffectiveRtssManagement with { Enabled = false };
                s.RtssDirectoryOverride = next;
                s.RtssManagement = (s.RtssManagement ?? new()) with { Enabled = false };
                s.RtssManualManagement = next.Length == 0 ? null : draft;
            });
        }
        finally { if (entered) gate.ReleaseMutex(); }
    }
}
