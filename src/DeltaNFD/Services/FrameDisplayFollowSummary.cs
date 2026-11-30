using DeltaNFD.DisplayTools;

namespace DeltaNFD.Services;

/// <summary>Saved choices for the next frame session, not observations of the screen or the current lease owner.</summary>
internal sealed record FrameDisplayFollowSummary(bool ScreenKnown, (bool Enabled, string Width, string Height) ResolutionOptions,
    ReticleStyle? Reticle, bool ColorKnown, string? ColorLabel, string? ColorDigest)
{
    internal int EnabledCount => (ResolutionOptions.Enabled ? 1 : 0) + (Reticle is null ? 0 : 1) + (ColorDigest is null ? 0 : 1);
    internal bool HasUnknown => !ScreenKnown || !ColorKnown;

    internal static FrameDisplayFollowSummary Read()
    {
        // Read each editor's own verified preference. Missing files are normal opt-out; corruption in
        // one store must not hide valid choices from the other. Do not construct the device workspace.
        ScreenSettings? screen = null;
        ColorFollowRule? color = null;
        try { screen = ScreenPreferences.Read(); } catch (Exception ex) when (IsPreferenceError(ex)) { }
        try { color = new ColorFollowStore(Path.Combine(AppDataPaths.Root, "ColorDisplay")).Read(); }
        catch (Exception ex) when (IsPreferenceError(ex)) { }
        var resolution = screen is null ? (false, "", "") : (screen.FollowResolution, screen.Width, screen.Height);
        return new(screen is not null, resolution, screen is { FollowReticle: true } ? screen.Style : null,
            color is not null, color is { Enabled: true } ? SingleLine(color.DisplayLabel) : null,
            color is { Enabled: true } ? color.Digest : null);
    }

    private static bool IsPreferenceError(Exception e) => e is IOException or InvalidDataException or UnauthorizedAccessException
        or System.Security.SecurityException or System.Text.Json.JsonException or ArgumentException or InvalidOperationException or NotSupportedException;
    private static string SingleLine(string label)
    {
        var text = string.Concat(label.Select(c => char.IsControl(c) || char.IsWhiteSpace(c) ? ' ' : c)).Trim();
        return text.Length == 0 ? "已登记的主显示器" : text;
    }

    internal string SelectionText
    {
        get
        {
            var lines = new List<string>(3);
            if (!ScreenKnown) lines.Add("分辨率、桌面准星：设置未能读取，请到「颜色与显示」核对。");
            else
            {
                if (ResolutionOptions is { Enabled: true } r) lines.Add($"分辨率：{r.Width.Trim()} × {r.Height.Trim()}（试切后 15 秒内确认）");
                if (Reticle is { } mark)
                    lines.Add(mark.Shape == ReticleShape.Cross
                        ? $"桌面准星：十字 · {mark.Size} 像素 · 线宽 {mark.Stroke} 像素 · #{mark.Rgb:X6}"
                        : $"桌面准星：圆点 · {mark.Size} 像素 · #{mark.Rgb:X6}");
            }
            if (!ColorKnown) lines.Add("ICC 校准曲线：快照未能读取，请到「颜色与显示」核对。");
            else if (ColorDigest is not null) lines.Add($"ICC 校准曲线：{ColorLabel} · 快照 {ColorDigest[..8]}");
            return lines.Count == 0 ? "未选择显示联动。" : string.Join(Environment.NewLine, lines);
        }
    }
}
