using DeltaNFD.DisplayTools;

namespace DeltaNFD.Services;

/// <summary>The immutable, verified choices for a new frame session. Never infer ownership from this record.</summary>
internal sealed record FrameDisplayFollowSummary(bool ScreenKnown, (bool Registered, string Width, string Height) SavedResolution,
    ReticleStyle? Reticle, bool ColorKnown, string? ColorLabel, string? ColorDigest,
    bool? ResolutionParticipation, bool? ReticleParticipation, bool? CalibrationParticipation)
{
    internal static readonly IReadOnlyList<FrameDisplayLink> Items = Array.AsReadOnly(Enum.GetValues<FrameDisplayLink>());
    internal bool Registered(FrameDisplayLink item) => item switch
    {
        FrameDisplayLink.Resolution => SavedResolution.Registered, FrameDisplayLink.Reticle => Reticle is not null,
        FrameDisplayLink.Calibration => ColorDigest is not null, _ => false
    };
    internal bool? Participates(FrameDisplayLink item) => item switch
    {
        FrameDisplayLink.Resolution => ResolutionParticipation, FrameDisplayLink.Reticle => ReticleParticipation,
        FrameDisplayLink.Calibration => CalibrationParticipation, _ => null
    };
    internal bool IsEnabled(FrameDisplayLink item) => Registered(item) && Participates(item) == true;
    internal (bool Enabled, string Width, string Height) ResolutionOptions => (IsEnabled(FrameDisplayLink.Resolution), SavedResolution.Width, SavedResolution.Height);
    internal bool AllowsResolution(int width, int height) => IsEnabled(FrameDisplayLink.Resolution)
        && ScreenPreferences.Pixels(SavedResolution.Width, out var w) && ScreenPreferences.Pixels(SavedResolution.Height, out var h)
        && w == width && h == height;
    internal int RegisteredCount => Items.Count(Registered);
    internal int EnabledCount => Items.Count(IsEnabled);
    internal bool HasUnknown => !ScreenKnown || !ColorKnown || Items.Any(item => Registered(item) && !Participates(item).HasValue);
    internal bool SameItem(FrameDisplayLink item, FrameDisplayFollowSummary other) => Participates(item) == other.Participates(item) && item switch
    {
        FrameDisplayLink.Resolution => ScreenKnown == other.ScreenKnown && SavedResolution == other.SavedResolution,
        FrameDisplayLink.Reticle => ScreenKnown == other.ScreenKnown && Reticle == other.Reticle,
        FrameDisplayLink.Calibration => ColorKnown == other.ColorKnown && ColorLabel == other.ColorLabel && ColorDigest == other.ColorDigest,
        _ => false
    };

    internal static FrameDisplayFollowSummary Read()
    {
        // Read only the editors' saved data. Invalid input from one source does not hide the other.
        ScreenSettings? screen = null;
        ColorFollowRule? color = null;
        try { screen = ScreenPreferences.Read(); } catch (Exception ex) when (IsPreferenceError(ex)) { }
        try { color = new ColorFollowStore(Path.Combine(AppDataPaths.Root, "ColorDisplay")).Read(); }
        catch (Exception ex) when (IsPreferenceError(ex)) { }
        var resolution = screen is null ? (false, "", "") : (screen.FollowResolution, screen.Width, screen.Height);
        var mark = screen is { FollowReticle: true } ? screen.Style : null;
        var calibrated = color is { Enabled: true };
        return new(screen is not null, resolution, mark, color is not null, calibrated ? SingleLine(color!.DisplayLabel) : null,
            calibrated ? color!.Digest : null,
            screen is { FollowResolution: true } ? FrameDisplayParticipation.Read(FrameDisplayLink.Resolution) : false,
            mark is not null ? FrameDisplayParticipation.Read(FrameDisplayLink.Reticle) : false,
            calibrated ? FrameDisplayParticipation.Read(FrameDisplayLink.Calibration) : false);
    }

    internal static bool IsPreferenceError(Exception e) => e is IOException or InvalidDataException or UnauthorizedAccessException
        or System.Security.SecurityException or System.Text.Json.JsonException or ArgumentException or InvalidOperationException or NotSupportedException;
    private static string SingleLine(string label)
    {
        var text = string.Concat(label.Select(c => char.IsControl(c) || char.IsWhiteSpace(c) ? ' ' : c)).Trim();
        return text.Length == 0 ? "已登记的主显示器" : text;
    }
    internal static string Title(FrameDisplayLink item) => item switch
    {
        FrameDisplayLink.Resolution => "分辨率", FrameDisplayLink.Reticle => "桌面准星",
        FrameDisplayLink.Calibration => "ICC 校准曲线", _ => throw new ArgumentOutOfRangeException(nameof(item))
    };
    internal string Detail(FrameDisplayLink item) => item switch
    {
        FrameDisplayLink.Resolution when SavedResolution.Registered => $"{SavedResolution.Width.Trim()} × {SavedResolution.Height.Trim()}（试切后 15 秒内确认）",
        FrameDisplayLink.Reticle when Reticle is { } mark => mark.Describe(),
        FrameDisplayLink.Calibration when ColorDigest is not null => $"{ColorLabel} · 快照 {ColorDigest[..8]}", _ => ""
    };
    internal string ReadIssues
    {
        get
        {
            var lines = new List<string>();
            if (!ScreenKnown) lines.Add("分辨率、桌面准星：设置未能读取，请到「颜色与显示」核对。");
            if (!ColorKnown) lines.Add("ICC 校准曲线：快照未能读取，请到「颜色与显示」核对。");
            var damaged = Items.Where(item => Registered(item) && !Participates(item).HasValue).Select(Title).ToArray();
            if (damaged.Length > 0) lines.Add(string.Join("、", damaged) + "：帧格开关未能读取，暂不执行。可重读；若仍异常，请先备份，再还原该项有效记录或通过「软件设置 → 恢复出厂」重置。");
            return string.Join(Environment.NewLine, lines);
        }
    }
    // Confirmation lists only actual work, even when all three recipes are still stored in their editors.
    internal string SelectionText
    {
        get
        {
            var lines = Items.Where(IsEnabled).Select(item => Title(item) + "：" + Detail(item)).ToList();
            if (HasUnknown) lines.Add(ReadIssues);
            return lines.Count == 0 ? "未选择显示联动。" : string.Join(Environment.NewLine, lines);
        }
    }
}
