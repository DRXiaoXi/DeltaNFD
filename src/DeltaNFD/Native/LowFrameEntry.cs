namespace DeltaNFD.Native;

// The caller holds input/backend admission throughout and releases it on any failed check.
// Prepare verifies the child HWND before touching an otherwise healthy idle backend session.
internal static class LowFrameEntry
{
    internal static async Task<string> RunAsync(string digest, Func<Task<string>> check, Func<Task<string>> drain,
        Func<Task<LowFrameHandoff.Offer?>> prepare, Action exit)
    {
        if (digest is not { Length: 64 } || digest.Any(c => !(c is >= '0' and <= '9' or >= 'A' and <= 'F')))
            return "未取得本次开启确认，请重新开启帧格。";
        var blocker = await check();
        if (blocker.Length != 0) return blocker;
        using var offer = await prepare();
        if (offer is null) return "轻量小窗未就绪。完整界面已保留，帧格未开启；请确认使用完整的 x64 程序目录。";
        blocker = await check();
        if (blocker.Length != 0) return blocker;
        blocker = await drain();
        if (blocker.Length != 0) return blocker;
        blocker = await check();
        if (blocker.Length != 0) return blocker;
        offer.Commit(digest);
        try { exit(); }
        catch { offer.AbortFailedExit(); throw; }
        return "";
    }
}
