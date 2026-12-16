using System.Diagnostics;
using DeltaNFD.Inspection;
using DeltaNFD.Native;
using DeltaNFD.Services;

namespace DeltaNFD.UnitTests.Inspection;

[Trait("Category", "Inspection")]
public sealed class NativeSystemProbeTests
{
    [Fact]
    public async Task NativeProbesReturnValidDataFastWithoutPowerShell()
    {
        var sw = Stopwatch.StartNew();

        // 1) SMBIOS chassis & board info
        var chassis = NativeSystemProbe.TryReadSmbiosChassisTypes();
        Assert.NotNull(chassis);
        Assert.NotEmpty(chassis!);
        var board = NativeSystemProbe.TryReadSmbiosBoardInfo();
        Assert.NotNull(board);

        // 2) Active display driving adapter PnP IDs via CCD
        var activeAdapters = NativeSystemProbe.TryGetActiveDisplayAdapterInstanceIds();
        Assert.NotNull(activeAdapters);
        Assert.Equal(@"PCI\VEN_10DE&DEV_2684\4&1234&0&0008",
            NativeSystemProbe.NormalizeDeviceInterfacePathToInstanceId(@"\\?\PCI#VEN_10DE&DEV_2684#4&1234&0&0008#{1ca05180-a699-450a-9a0c-de4fbe3ddd89}"));

        // 3) Present display adapters via SetupAPI + CfgMgr32
        var enumOk = NativeSystemProbe.TryEnumeratePresentDisplayAdapters(out var present);
        Assert.True(enumOk);
        Assert.NotEmpty(present);
        Assert.All(present, a => Assert.False(string.IsNullOrWhiteSpace(a.PnpDeviceId)));

        // 4) DriveInspector via IOCTL_STORAGE_QUERY_PROPERTY (zero WMI)
        var drives = DriveInspector.GetFixedDriveReports();
        Assert.NotEmpty(drives);
        Assert.Contains(drives, d => d.IsSystemDrive);

        // 5) Kernel BootTime via NtQuerySystemInformation(3)
        var bootTicks = NativeSystemProbe.TryReadKernelBootUtcTicks();
        Assert.NotNull(bootTicks);
        Assert.True(bootTicks!.Value > 600_000_000_000_000_000L);
        Assert.Equal(bootTicks.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
            PendulumGlobalInspection.CurrentBootId);

        // 6) ShaderInspection & NvidiaDriverSeriesInspection
        var shaderDriver = ShaderInspection.ReadCurrentDriver();
        Assert.NotEqual(ShaderGpuDetectionState.Unknown, shaderDriver.State);
        var nvSeries = await NvidiaDriverSeriesInspection.ReadAsync();
        Assert.False(nvSeries.DriverUnknown);

        // 7) CPUID HypervisorPresent & SCM service probe
        var hv = NativeSystemProbe.TryReadHypervisorPresent();
        Assert.NotNull(hv);
        Assert.False(NativeSystemProbe.IsServiceRunning("DeltaNFD_NonExistent_Service_Probe_9999"));

        // 8) Native Task Scheduler COM (ITaskService) & WMI DeviceGuard COM (IWbemLocator) — zero PowerShell
        var tasks = NativeComProbes.TryQueryAllScheduledTasks();
        Assert.NotNull(tasks);
        Assert.NotEmpty(tasks!);
        Assert.All(tasks!.Keys, k => Assert.StartsWith("\\", k, StringComparison.Ordinal));

        var dg = NativeComProbes.TryQueryDeviceGuard();
        Assert.NotNull(dg);
        Assert.InRange(dg!.VbsStatus, 0, 2);

        sw.Stop();
        // All 9 hardware/OS/COM probes combined should complete well under 1.5 seconds (zero PowerShell!)
        Assert.True(sw.ElapsedMilliseconds < 1500, $"Native probes took too long: {sw.ElapsedMilliseconds}ms");
    }
}
