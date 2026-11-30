using DeltaNFD.DisplayTools;
using DeltaNFD.Services;
using Device = DeltaNFD.DisplayNative.WindowsSdrDisplay;

internal static class FrameDisplayFollowChecks
{
    internal static void Run(Action<bool, string> check, string parent)
    {
        // Reuse the color integration project's hardware-free binary, not a second implementation of the rules.
        var originalRoot = AppDataPaths.Root;
        var root = Path.Combine(parent, "saved-links-" + Guid.NewGuid().ToString("N"));
        var reads = Device.Reads; var writes = Device.Writes;
        var screenNotices = 0; var colorNotices = 0;
        FrameDisplayFollowSummary? screenAtCommit = null, colorAtCommit = null;
        void OnScreen() { screenNotices++; screenAtCommit = FrameDisplayFollowSummary.Read(); }
        void OnColor() { colorNotices++; colorAtCommit = FrameDisplayFollowSummary.Read(); }
        void BrokenObserver() => throw new IOException("test observer");
        ScreenPreferences.Saved += BrokenObserver; ColorFollowStore.Saved += BrokenObserver;
        ScreenPreferences.Saved += OnScreen; ColorFollowStore.Saved += OnColor;
        AppDataPaths.Root = root;
        try
        {
            var empty = FrameDisplayFollowSummary.Read();
            check(empty is { HasUnknown: false, EnabledCount: 0 } && empty.SelectionText.Contains("未选择") && !Directory.Exists(root),
                "cold overview: genuinely absent files are off, no preference or recovery file created");
            ScreenPreferences.Update(s => s with { FollowResolution = true, Width = "1440", Height = "1080" });
            var resolution = FrameDisplayFollowSummary.Read();
            check(resolution == screenAtCommit && screenNotices == 1 && resolution.EnabledCount == 1 && resolution.ResolutionOptions == (true, "1440", "1080")
                && resolution.SelectionText.Contains("1440 × 1080") && resolution.SelectionText.Contains("15 秒") && !resolution.SelectionText.Contains("已应用"),
                "1440 × 1080 shows the saved trial with confirmation, independently of the frame power state");
            var mark = new ReticleStyle(ReticleShape.Cross, 17, 5, 0x42CE7A);
            ScreenPreferences.Update(s => s with { FollowReticle = true, Mark = mark, FollowResolution = false });
            var reticle = FrameDisplayFollowSummary.Read();
            check(reticle == screenAtCommit && reticle.EnabledCount == 1 && reticle.ResolutionOptions == (false, "1440", "1080")
                && reticle.SelectionText.Contains("十字 · 17 像素 · 线宽 5 像素 · #42CE7A") && !reticle.SelectionText.Contains("1440"),
                "one crosshair reports the saved shape/size/stroke/RGB; disabled saved dimensions are not listed");
            ScreenPreferences.Update(s => s with { FollowResolution = true });
            var store = new ColorFollowStore(Path.Combine(root, "ColorDisplay"));
            var curve = Device.Curve(.88);
            store.Save(true, "fixture-output", "测试屏\r\nA", curve);
            var all = FrameDisplayFollowSummary.Read(); var rule = store.Read();
            check(colorAtCommit == all && colorNotices == 1 && all is { EnabledCount: 3, HasUnknown: false } &&
                all.SelectionText.Split(Environment.NewLine).Length == 3 && all.SelectionText.Contains("测试屏")
                && all.SelectionText.Contains(rule.Digest[..8]) && !all.SelectionText.Contains(".icc", StringComparison.OrdinalIgnoreCase),
                "all three selected; calibration identifies the saved screen and snapshot, not an invented filename");
            curve[40] = 0;
            check(FrameDisplayFollowSummary.Read() == all, "in-memory color draft changes are not changes to the saved snapshot");
            store.Save(true, "fixture-output", "测试屏\r\nA", Device.Curve(1.03));
            var changed = FrameDisplayFollowSummary.Read();
            check(changed != all && changed.ColorLabel == all.ColorLabel && changed.ColorDigest != all.ColorDigest && changed.SelectionText != all.SelectionText,
                "changing only the curve on the same monitor produces a visibly distinct summary and distinct confirmation identity");
            ScreenPreferences.Update(s => s with { FollowReticle = false, FollowResolution = false });
            var colorOnly = FrameDisplayFollowSummary.Read();
            check(colorOnly == screenAtCommit && colorOnly.EnabledCount == 1 && !colorOnly.SelectionText.Contains("1440") && !colorOnly.SelectionText.Contains("准星"),
                "a selected ICC snapshot alone needs no resolution or crosshair option");
            var colorFile = Path.Combine(root, "ColorDisplay", "frame-color.json");
            var screenFile = Path.Combine(root, "ScreenTools", "preferences.json");
            var screenBytes = File.ReadAllBytes(screenFile); var colorBytes = File.ReadAllBytes(colorFile);
            File.WriteAllText(screenFile, "{not-json");
            var badScreen = FrameDisplayFollowSummary.Read();
            check(badScreen is { HasUnknown: true, ScreenKnown: false, ColorKnown: true, EnabledCount: 1 } && badScreen.SelectionText.Contains("ICC")
                && badScreen.SelectionText.Contains("未能读取") && !badScreen.SelectionText.Contains("未选择"),
                "an unreadable screen preference leaves a valid ICC visible and reports unknown instead of off");
            File.WriteAllBytes(screenFile, screenBytes);
            ScreenPreferences.Update(s => s with { FollowResolution = true });
            var colorJson = File.ReadAllText(colorFile).Replace(changed.ColorDigest!, new string('0', 64), StringComparison.Ordinal);
            File.WriteAllText(colorFile, colorJson);
            var badColor = FrameDisplayFollowSummary.Read();
            check(badColor is { HasUnknown: true, ScreenKnown: true, ColorKnown: false, EnabledCount: 1 } && badColor.SelectionText.Contains("1440 × 1080")
                && badColor.SelectionText.Contains("快照未能读取") && !badColor.SelectionText.Contains("fixture-output"),
                "tampered ICC identity is unknown, doesn't expose the bad record or hide the valid resolution");
            File.WriteAllText(screenFile, "{\"Schema\":2}");
            var badBoth = FrameDisplayFollowSummary.Read();
            check(badBoth.HasUnknown && badBoth.EnabledCount == 0 && !badBoth.SelectionText.Contains("未选择") && badBoth.SelectionText.Split(Environment.NewLine).Length == 2,
                "two invalid files show two review messages and never claim empty or applied");
            File.WriteAllBytes(colorFile, colorBytes); File.WriteAllBytes(screenFile, screenBytes);
            var count = screenNotices; var rejected = false;
            try { ScreenPreferences.Update(s => s with { FollowResolution = true, Width = "z", Height = "1080" }); }
            catch (ArgumentException) { rejected = true; }
            check(rejected && screenNotices == count && File.ReadAllBytes(screenFile).SequenceEqual(screenBytes), "invalid dimensions do not broadcast or change saved values");
            count = colorNotices; rejected = false;
            try { store.Save(true, "fixture-output", "invalid", []); } catch (InvalidDataException) { rejected = true; }
            check(rejected && colorNotices == count && File.ReadAllBytes(colorFile).SequenceEqual(colorBytes), "a rejected curve does not broadcast or overwrite the last valid recipe");
            store.Save(false, "", "", []);
            ScreenPreferences.Update(s => s with { FollowReticle = true, Mark = null });
            var dot = FrameDisplayFollowSummary.Read();
            check(dot.EnabledCount == 1 && dot.SelectionText.Contains("圆点 · 9 像素 · #58E7BE") && !dot.SelectionText.Contains("线宽"),
                "legacy null reticle style resolves to the very same default dot applied by frame; no unused cross thickness");
            ScreenPreferences.Update(s => s with { FollowReticle = false });
            var off = FrameDisplayFollowSummary.Read(); var files = Directory.GetFiles(root, "*", SearchOption.AllDirectories);
            check(!off.HasUnknown && off.EnabledCount == 0 && off.SelectionText.Contains("未选择") && files.Length == 2 && Device.Reads == reads && Device.Writes == writes,
                "display summary, saves, clears, validation and recovery notices make zero display reads/writes and create no lease");
        }
        finally
        {
            ScreenPreferences.Saved -= OnScreen; ColorFollowStore.Saved -= OnColor;
            ScreenPreferences.Saved -= BrokenObserver; ColorFollowStore.Saved -= BrokenObserver;
            AppDataPaths.Root = originalRoot;
        }
    }
}
