using System.Runtime.InteropServices;
using DeltaNFD.NvidiaColor;
using Xunit;

namespace DeltaNFD.UnitTests.Inspection;

public sealed class NvApiNativeLayoutTests
{
    [Fact]
    public void StructSizesAndVersionsMatchWin64NvApiAbi()
    {
        Assert.Equal(16, Marshal.SizeOf<NvApiNative.NvGpuDisplayIdsV2>());
        Assert.Equal(0x0003_0010u, NvApiNative.NvGpuDisplayIdsV2.StructVersion);
        Assert.Equal(0, Marshal.OffsetOf<NvApiNative.NvGpuDisplayIdsV2>(nameof(NvApiNative.NvGpuDisplayIdsV2.Version)));
        Assert.Equal(4, Marshal.OffsetOf<NvApiNative.NvGpuDisplayIdsV2>(nameof(NvApiNative.NvGpuDisplayIdsV2.ConnectionType)));
        Assert.Equal(8, Marshal.OffsetOf<NvApiNative.NvGpuDisplayIdsV2>(nameof(NvApiNative.NvGpuDisplayIdsV2.DisplayId)));
        Assert.Equal(12, Marshal.OffsetOf<NvApiNative.NvGpuDisplayIdsV2>(nameof(NvApiNative.NvGpuDisplayIdsV2.Flags)));

        Assert.Equal(20, Marshal.SizeOf<NvApiNative.NvDisplayDvcInfoEx>());
        Assert.Equal(0x0001_0014u, NvApiNative.NvDisplayDvcInfoEx.StructVersion);
        Assert.Equal(0, Marshal.OffsetOf<NvApiNative.NvDisplayDvcInfoEx>(nameof(NvApiNative.NvDisplayDvcInfoEx.Version)));
        Assert.Equal(4, Marshal.OffsetOf<NvApiNative.NvDisplayDvcInfoEx>(nameof(NvApiNative.NvDisplayDvcInfoEx.CurrentLevel)));
        Assert.Equal(8, Marshal.OffsetOf<NvApiNative.NvDisplayDvcInfoEx>(nameof(NvApiNative.NvDisplayDvcInfoEx.MinimumLevel)));
        Assert.Equal(12, Marshal.OffsetOf<NvApiNative.NvDisplayDvcInfoEx>(nameof(NvApiNative.NvDisplayDvcInfoEx.MaximumLevel)));
        Assert.Equal(16, Marshal.OffsetOf<NvApiNative.NvDisplayDvcInfoEx>(nameof(NvApiNative.NvDisplayDvcInfoEx.DefaultLevel)));

        Assert.Equal(12, Marshal.SizeOf<NvApiNative.NvDisplayHueInfo>());
        Assert.Equal(0x0001_000Cu, NvApiNative.NvDisplayHueInfo.StructVersion);
        Assert.Equal(0, Marshal.OffsetOf<NvApiNative.NvDisplayHueInfo>(nameof(NvApiNative.NvDisplayHueInfo.Version)));
        Assert.Equal(4, Marshal.OffsetOf<NvApiNative.NvDisplayHueInfo>(nameof(NvApiNative.NvDisplayHueInfo.CurrentAngle)));
        Assert.Equal(8, Marshal.OffsetOf<NvApiNative.NvDisplayHueInfo>(nameof(NvApiNative.NvDisplayHueInfo.DefaultAngle)));
    }

    [Fact]
    public void DisplayIdsV2FlagBitsDecodeIndividually()
    {
        Assert.True(new NvApiNative.NvGpuDisplayIdsV2 { Flags = 0x0000_0001u }.IsDynamic);
        Assert.True(new NvApiNative.NvGpuDisplayIdsV2 { Flags = 0x0000_0002u }.IsMultiStreamRootNode);
        Assert.True(new NvApiNative.NvGpuDisplayIdsV2 { Flags = 0x0000_0004u }.IsActive);
        Assert.True(new NvApiNative.NvGpuDisplayIdsV2 { Flags = 0x0000_0008u }.IsCluster);
        Assert.True(new NvApiNative.NvGpuDisplayIdsV2 { Flags = 0x0000_0010u }.IsOSVisible);
        Assert.True(new NvApiNative.NvGpuDisplayIdsV2 { Flags = 0x0000_0020u }.IsWFD);
        Assert.True(new NvApiNative.NvGpuDisplayIdsV2 { Flags = 0x0000_0040u }.IsConnected);
        Assert.True(new NvApiNative.NvGpuDisplayIdsV2 { Flags = 0x0002_0000u }.IsPhysicallyConnected);

        var none = new NvApiNative.NvGpuDisplayIdsV2 { Flags = 0u };
        Assert.False(none.IsDynamic || none.IsMultiStreamRootNode || none.IsActive || none.IsCluster
            || none.IsOSVisible || none.IsWFD || none.IsConnected || none.IsPhysicallyConnected);
    }

    [Fact]
    public void FunctionIdsMatchOfficialNvApiQueryInterfaceTable()
    {
        Assert.Equal(0x0150E828u, NvApiNative.IdInitialize);
        Assert.Equal(0x2926AAADu, NvApiNative.IdSysGetDriverAndBranchVersion);
        Assert.Equal(0x35C29134u, NvApiNative.IdGetAssociatedNvidiaDisplayHandle);
        Assert.Equal(0x22A78B05u, NvApiNative.IdGetAssociatedNvidiaDisplayName);
        Assert.Equal(0xAE457190u, NvApiNative.IdDispGetDisplayIdByDisplayName);
        Assert.Equal(0x34EF9506u, NvApiNative.IdGetPhysicalGpusFromDisplay);
        Assert.Equal(0x6533EA3Eu, NvApiNative.IdGetGpuIdFromPhysicalGpu);
        Assert.Equal(0x0078DBA2u, NvApiNative.IdGpuGetConnectedDisplayIds);
        Assert.Equal(0x0E45002Du, NvApiNative.IdGetDvcInfoEx);
        Assert.Equal(0x4A82C2B1u, NvApiNative.IdSetDvcLevelEx);
        Assert.Equal(0x95B64341u, NvApiNative.IdGetHueInfo);
        Assert.Equal(0xF5A0F22Cu, NvApiNative.IdSetHueAngle);
    }
}
