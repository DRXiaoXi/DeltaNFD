using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32;
using DeltaNFD.Services;

namespace DeltaNFD.Inspection;

/// <summary>Fixed-key, query-only inspection. A registry value alone is not proof of a completed restart.</summary>
public static class PendulumGlobalInspection
{
    public static bool Supported => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763);
    public static bool ExperimentalWindows10 => Supported && !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000);
    public const string KeyPath = @"SYSTEM\CurrentControlSet\Control\Session Manager\kernel";
    public const string ValueName = "GlobalTimerResolutionRequests";
    public static string RecordPath => Path.Combine(AppDataPaths.Root, "pendulum-global-settings.json");
    private static readonly Lazy<string> Boot = new(ReadBootId);
    public static string CurrentBootId => Boot.Value;
    public static Task<PendulumGlobalStatus> ReadAsync() => InspectionScheduler.Run(Read);

    public static PendulumRegistryValue ReadValue()
    {
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = machine.OpenSubKey(KeyPath);
        var value = key?.GetValue(ValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        if (value is null) return new(false, 0);
        if (key!.GetValueKind(ValueName) != RegistryValueKind.DWord || value is not int number || number is not (0 or 1))
            throw new IOException("全局精度配置类型或数值异常，未将其视为已启用。");
        return new(true, number);
    }

    public static PendulumGlobalRecord? ReadRecord()
    {
        if (!File.Exists(RecordPath)) return null;
        if ((File.GetAttributes(RecordPath) & FileAttributes.ReparsePoint) != 0 || new FileInfo(RecordPath).Length > 64 * 1024)
            throw new IOException("全局精度设置记录的类型或大小异常。");
        var record = JsonSerializer.Deserialize(File.ReadAllText(RecordPath), InspectionJsonContext.Default.PendulumGlobalRecord)
            ?? throw new IOException("全局精度设置记录为空。");
        if (!Guid.TryParseExact(record.Id, "N", out _) || record.Original is null || record.Original.Value is not (0 or 1)
            || string.IsNullOrWhiteSpace(record.WrittenBootId)) throw new IOException("全局精度设置记录损坏。");
        return record;
    }

    public static PendulumGlobalStatus Read() => ClockEnvironmentInspection.Decorate(ReadCore());
    private static PendulumGlobalStatus ReadCore()
    {
        // Win10 的实验路径不以未确认有效的 Win11 注册表设置作为前提，也不触碰该键。
        if (ExperimentalWindows10)
        {
            try { return DpcPendulumInspection.Evaluate(ReadSystemVersion(), DpcPendulumInspection.Read()); }
            catch (Exception ex) { return new() { Supported = true, ExperimentalWindows10 = true,
                Message = "无法核实 Win10 系统修订版本，暂不允许扫描与锁定。" + ex.Message }; }
        }
        var supported = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000);
        try { return Evaluate(supported, ReadValue(), CurrentBootId, ReadRecord()); }
        catch (Exception ex) { return new() { Supported = supported, Message = "全局生效精度状态未确认：" + ex.Message }; }
    }

    /// <summary>OSVersion 不一定含累计更新修订号；使用只读 UBR 绑定实验结果。</summary>
    public static Version ReadSystemVersion()
    {
        var version = Environment.OSVersion.Version;
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = machine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
        if (key?.GetValue("UBR", null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not int revision || revision < 0
            || key.GetValueKind("UBR") != RegistryValueKind.DWord)
            throw new IOException("系统 UBR 类型或数值不可读。");
        return new(version.Major, version.Minor, version.Build, revision);
    }

    public static PendulumGlobalStatus EvaluateWindows10(Version version, PendulumWin10DriverStatus? driver = null)
    {
        var supported = version.Major == 10 && version.Minor == 0 && version.Build is >= 17763 and < 22000;
        var platform = "win10-kernel-resolution-v3/" + version + "/" + PendulumWin10DriverInspection.ExpectedDriverSha256;
        return new()
        {
            Supported = supported, Readable = supported, ExperimentalWindows10 = supported,
            Win10Driver = driver,
            PlatformId = platform, Fingerprint = platform,
            Message = supported
                ? driver?.Message ?? "Windows 10 钟摆计划需先开启测试签名模式并重启，安装和启动自研驱动；准备状态尚未确认。"
                : "此系统版本不在 Windows 10 兼容范围（1809 及以后）。",
        };
    }

    public static PendulumGlobalStatus Evaluate(bool supported, PendulumRegistryValue value, string bootId, PendulumGlobalRecord? record)
    {
        var configured = value.Exists && value.Value == 1;
        var pending = record is { Completed: false };
        var registration = configured && record is null;
        var confirmed = configured && record is { Completed: true, TargetEnabled: true }
            && bootId.Length > 0 && record.WrittenBootId.Length > 0 && bootId != record.WrittenBootId;
        var mismatch = record is { Completed: true } && configured != record.TargetEnabled;
        var message = !supported ? "此系统不支持钟摆计划当前路径。"
            : bootId.Length == 0 ? "无法确认本次系统启动身份，钟摆计划暂不可用。"
            : pending ? "上次全局精度设置尚未完成，请刷新并重新确认设置；记录已保留。"
            : mismatch ? "全局精度配置在上次操作后发生变化，请重新确认并重启电脑。"
            : registration ? "检测到注册表已开启，但缺少重启确认记录；请登记当前设置并重启电脑。"
            : !configured ? "先开启全局生效精度，再手动重启电脑，才能使用钟摆计划。"
            : !confirmed ? "全局精度配置已保存，必须重启电脑后才能使用钟摆计划；重开工具不能代替重启。"
            : "全局生效精度已开启，且已确认完成系统重启；钟摆计划可用。";
        var fingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new PendulumGlobalFingerprint(supported, value, bootId, record), InspectionJsonContext.Default.PendulumGlobalFingerprint)));
        return new() { Supported = supported, Readable = bootId.Length > 0, Configured = configured,
            BootConfirmed = confirmed && !mismatch, NeedsRegistration = registration || mismatch,
            PendingRecovery = pending, BootId = bootId, Fingerprint = fingerprint, Message = message };
    }

    private static string ReadBootId()
    {
        if (DeltaNFD.Native.NativeSystemProbe.TryReadKernelBootUtcTicks() is { } nativeTicks && nativeTicks > 0)
            return nativeTicks.ToString(CultureInfo.InvariantCulture);
        return "";
    }

    public static string NormalizeBootId(string value)
    {
        if (value.Length > 0 && value.All(char.IsAsciiDigit) && long.TryParse(value, out var ticks) && ticks > 0) return value;
        if (TryParseDmtfUtcTicks(value, out var dmtfTicks))
            return dmtfTicks.ToString(CultureInfo.InvariantCulture);
        return "";
    }

    private static bool TryParseDmtfUtcTicks(string value, out long utcTicks)
    {
        utcTicks = 0;
        if (string.IsNullOrEmpty(value) || value.Length != 25 || value[14] != '.') return false;
        var sign = value[21];
        if (sign is not ('+' or '-')) return false;
        if (!int.TryParse(value.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var year)
            || !int.TryParse(value.AsSpan(4, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var month)
            || !int.TryParse(value.AsSpan(6, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var day)
            || !int.TryParse(value.AsSpan(8, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var hour)
            || !int.TryParse(value.AsSpan(10, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var minute)
            || !int.TryParse(value.AsSpan(12, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var second)
            || !long.TryParse(value.AsSpan(15, 6), NumberStyles.None, CultureInfo.InvariantCulture, out var micros)
            || !int.TryParse(value.AsSpan(22, 3), NumberStyles.None, CultureInfo.InvariantCulture, out var offsetMin))
            return false;
        try
        {
            var offset = TimeSpan.FromMinutes(sign == '-' ? -offsetMin : offsetMin);
            utcTicks = new DateTimeOffset(year, month, day, hour, minute, second, offset).AddTicks(micros * 10).UtcTicks;
            return utcTicks > 0;
        }
        catch
        {
            return false;
        }
    }
}
