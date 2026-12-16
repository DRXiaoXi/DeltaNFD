using System.Runtime.InteropServices;

namespace DeltaNFD.Services;

/// <summary>Observe appearance broadcasts on this HWND only; no global WinRT event registration in hidden or unpackaged hosts.</summary>
internal sealed class DeskAppearanceSystemWatch : IDisposable
{
    private const uint SysColorChange = 0x0015, SettingChange = 0x001A, ThemeChanged = 0x031A,
        DisplayChanged = 0x007E, PowerBroadcast = 0x0218, CompositionChanged = 0x031E, ColorizationChanged = 0x0320, NcDestroy = 0x0082;
    // Both notification GUIDs are public WinSDK values. The second also covers Windows 11 24H2 energy saver on AC.
    private static readonly Guid BatterySaverGuid = new("E00958C0-C213-4ACE-AC77-FECCED2EEEA5");
    private static readonly Guid EnergySaverGuid = new("550E8400-E29B-41D4-A716-446655440000");
    private nint _batteryNotice, _energyNotice;
    internal static bool IsRemoteSession => GetSystemMetrics(0x1000) != 0; // SM_REMOTESESSION
    private const nuint HookId = 0xD31FA23;
    private readonly SubclassProc _callback;
    private readonly Action _changed;
    private nint _hwnd;

    private DeskAppearanceSystemWatch(nint hwnd, Action changed) { _hwnd = hwnd; _changed = changed; _callback = WndProc; }
    internal static DeskAppearanceSystemWatch? Attach(nint hwnd, Action changed)
    {
        if (hwnd == 0) return null;
        var hook = new DeskAppearanceSystemWatch(hwnd, changed);
        if (!SetWindowSubclass(hwnd, hook._callback, HookId, 0)) return null;
        try
        {
            hook._batteryNotice = RegisterPowerSettingNotification(hwnd, in BatterySaverGuid, 0);
            hook._energyNotice = RegisterPowerSettingNotification(hwnd, in EnergySaverGuid, 0);
            return hook; // older systems may expose just the legacy notification
        }
        catch { hook.Dispose(); throw; }
    }

    private nint WndProc(nint hwnd, uint msg, nint wp, nint lp, nuint id, nuint data)
    {
        // Never run XAML or propagate a managed exception across the native window procedure.
        try
        {
            if (msg == NcDestroy) Dispose();
            else if (msg is SettingChange or SysColorChange or ThemeChanged or DisplayChanged or CompositionChanged or ColorizationChanged ||
                     (msg == PowerBroadcast && wp is 0x8013 or 0x0007 or 0x000A or 0x0012)) _changed();
            // Re-read the public current policy on the UI queue. No dereference of the message payload.
        }
        catch { /* Window/dispatcher teardown. */ }
        return DefSubclassProc(hwnd, msg, wp, lp);
    }

    public void Dispose()
    {
        if (_hwnd == 0) return;
        if (_batteryNotice != 0) { UnregisterPowerSettingNotification(_batteryNotice); _batteryNotice = 0; }
        if (_energyNotice != 0) { UnregisterPowerSettingNotification(_energyNotice); _energyNotice = 0; }
        RemoveWindowSubclass(_hwnd, _callback, HookId);
        _hwnd = 0;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint SubclassProc(nint hwnd, uint msg, nint wp, nint lp, nuint id, nuint data);
    [DllImport("comctl32.dll")][return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetWindowSubclass(nint hwnd, SubclassProc callback, nuint id, nuint data);
    [DllImport("comctl32.dll")][return: MarshalAs(UnmanagedType.Bool)] private static extern bool RemoveWindowSubclass(nint hwnd, SubclassProc callback, nuint id);
    [DllImport("comctl32.dll")] private static extern nint DefSubclassProc(nint hwnd, uint msg, nint wp, nint lp);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern nint RegisterPowerSettingNotification(nint recipient, in Guid powerSettingGuid, uint flags);
    [DllImport("user32.dll")][return: MarshalAs(UnmanagedType.Bool)] private static extern bool UnregisterPowerSettingNotification(nint handle);
}
