using DeltaNFD.Services;

namespace DeltaNFD.UnitTests.Services;

[Trait("Category", "Frame")]
public sealed class FrameServiceValidationTests
{
    [Theory]
    [InlineData(@"PCI\VEN_10DE&DEV_2684&SUBSYS_12345678&REV_A1\4&1234&0&0008", true)]
    [InlineData(@"ROOT\DISPLAY\0000", true)]
    [InlineData(@"PCI\VEN_1002&DEV_744C\{12345678-1234-1234-1234-1234567890AB}", true)]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData(@"PCI\VEN_10DE\4&1234&0&0008';calc.exe", false)]
    [InlineData("PCI\\VEN_10DE\\4&1234\" -Confirm:$false", false)]
    [InlineData("PCI\\VEN_10DE\\4&1234;Start-Process", false)]
    [InlineData("PCI\\VEN_10DE\\4&1234`nwhoami", false)]
    [InlineData("PCI\\VEN_10DE\\4&1234\r\nwhoami", false)]
    [InlineData("PCI\\VEN_10DE\\$(calc)", false)]
    [InlineData(@"PCI\VEN_10DE\4&1234 0008", false)]
    [InlineData(@"PCI\VEN_10DE\..", false)]
    [InlineData(@"PCI\VEN_10DE", false)]
    [InlineData(@"PCI\VEN_10DE\1\extra", false)]
    public void IsValidDeviceInstanceIdEnforcesSafePnpFormat(string? id, bool expected)
    {
        Assert.Equal(expected, FrameService.IsValidDeviceInstanceId(id));
    }

    [Theory]
    [InlineData(@"SYSTEM\CurrentControlSet\Enum\PCI\VEN_10DE&DEV_2684\4&1234&0&0008", @"PCI\VEN_10DE&DEV_2684\4&1234&0&0008")]
    [InlineData(@"SYSTEM\CurrentControlSet\Enum\PCI\VEN_10DE\';calc.exe", null)]
    [InlineData(@"SYSTEM\CurrentControlSet\Services\nvlddmkm", null)]
    [InlineData("", null)]
    public void ToDeviceInstanceIdExtractsOnlyValidatedPnpId(string registryPath, string? expected)
    {
        Assert.Equal(expected, FrameService.ToDeviceInstanceId(registryPath));
    }
}
