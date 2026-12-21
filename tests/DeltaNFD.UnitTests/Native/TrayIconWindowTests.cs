using System.Reflection;
using System.Runtime.InteropServices;
using DeltaNFD.Native;

namespace DeltaNFD.UnitTests.Native;

[Trait("Category", "Native")]
public sealed class TrayIconWindowTests
{
    [Fact]
    public void NotifyIconDataWStructMatchesWin64V4AbiSize()
    {
        var notifyIconDataType = typeof(TrayIconWindow).GetNestedType("NotifyIconDataW", BindingFlags.NonPublic);
        Assert.NotNull(notifyIconDataType);

        // On x64, full NOTIFYICONDATAW (with szTip[128], dwState/Mask, szInfo[256], szInfoTitle[64], guidItem, hBalloonIcon)
        // must be 976 bytes, not the truncated 296-byte V1 size.
        var size = Marshal.SizeOf(notifyIconDataType!);
        Assert.Equal(976, size);
    }
}
