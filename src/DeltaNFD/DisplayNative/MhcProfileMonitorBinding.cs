namespace DeltaNFD.DisplayNative;

internal readonly record struct MhcMonitorRecord(bool Active, string InterfaceName, string DeviceKey);
internal readonly record struct MhcLegacyMonitorRecord(bool Active, string DeviceId, string DeviceKey);
internal readonly record struct MhcMonitorBinding(string DeviceKey, bool CanSwitchLegacyScope);

internal static class MhcProfileMonitorBinding
{
    private const string MonitorClass = @"{4d36e96e-e325-11ce-bfc1-08002be10318}\";
    private const string DriverRoot = @"\Registry\Machine\SYSTEM\CurrentControlSet\Control\Class\";

    internal static MhcMonitorBinding Match(IReadOnlyList<MhcMonitorRecord> records, string targetInterface,
        MhcLegacyMonitorRecord? firstLegacy, string? deviceDriver)
    {
        var active = records.Where(record => record.Active).Take(2).ToArray();
        if (active.Length != 1 || !Same(active[0].InterfaceName, targetInterface))
            throw new IOException("未找到与这台活动物理主屏唯一匹配的监视器接口。");
        var target = active[0];
        if (string.IsNullOrWhiteSpace(target.DeviceKey) || target.DeviceKey.Length >= 127 || target.DeviceKey.Any(char.IsControl))
            throw new IOException("显示目标与用户配置设备键的对应关系不明确。");

        if (records.Count == 1) return new(target.DeviceKey, true);

        // With historical children, legacy source lookup and the active CCD target must identify the same driver key.
        // Resolve that key from the exact monitor interface with SetupAPI before relying on either GDI record.
        var verifiedTarget = records[0].Active && IsMonitorDriver(deviceDriver) && Same(target.DeviceKey, DriverRoot + deviceDriver);
        var sameInLegacyLookup = firstLegacy is { Active: true } legacy && Same(legacy.DeviceKey, target.DeviceKey)
            && IsLegacyMonitorId(legacy.DeviceId, deviceDriver);
        var separateHistory = records.Skip(1).All(record => !Same(record.InterfaceName, targetInterface)
            && record.DeviceKey.StartsWith(DriverRoot, StringComparison.OrdinalIgnoreCase)
            && IsMonitorDriver(record.DeviceKey[DriverRoot.Length..]) && !Same(record.DeviceKey, target.DeviceKey));
        return new(target.DeviceKey, verifiedTarget && sameInLegacyLookup && separateHistory);
    }

    private static bool Same(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static bool IsMonitorDriver(string? value) => value is not null && value.Length == MonitorClass.Length + 4
        && value.StartsWith(MonitorClass, StringComparison.OrdinalIgnoreCase) && value[MonitorClass.Length..].All(char.IsAsciiDigit);

    private static bool IsLegacyMonitorId(string value, string? driverKey)
    {
        const string prefix = @"MONITOR\";
        if (driverKey is null || value.Length >= 127 || value.Any(char.IsControl)
            || !value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        var delimiter = value.IndexOf('\\', prefix.Length);
        return delimiter > prefix.Length && Same(value[(delimiter + 1)..], driverKey);
    }
}
