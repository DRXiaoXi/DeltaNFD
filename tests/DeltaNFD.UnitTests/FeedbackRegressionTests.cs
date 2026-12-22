using System.Text;
using DeltaNFD.Services;
using DeltaNFD.Services.Backends;

namespace DeltaNFD.UnitTests;

public sealed class FeedbackRegressionTests
{
    private const string Section = "[/Script/GPGlobalDefines.ClientVideoSettingHD]\n";

    [Theory]
    [InlineData("0", "False", "关闭", "无需修复")]
    [InlineData("1", "true", "低延迟", "无需修复")]
    [InlineData("2", "True", "低延迟 + 增强", "无需修复")]
    [InlineData("2", "False", "低延迟 + 增强", "不一致")]
    [InlineData("0", "True", "关闭", "不一致")]
    [InlineData("0", "", "关闭", "不一致")]
    [InlineData("9", "True", "未确定", "无效")]
    public void PreviewMatchesWriterWithoutEditingInput(string mode, string flag, string title, string advice)
    {
        byte[] bytes = Encoding.UTF8.GetBytes("\uFEFF" + Section + $"NVIDIAReflexMode={mode}\nNVIDIAReflex={flag}\n[Other]\nNVIDIAReflex=False");
        var copy = bytes.ToArray();
        var status = GameGraphics.InspectReflex(bytes);
        Assert.Contains(title, status);
        Assert.Contains(advice, status);
        Assert.Contains("NVIDIAReflexMode = " + mode, status);
        Assert.Contains("NVIDIAReflex = " + (flag.Length == 0 ? "空值" : flag), status);
        var repaired = GameGraphics.Reflex(bytes, 1, out var preview);
        Assert.Equal(status, preview);
        Assert.Equal(copy, bytes);
        Assert.Contains("无需修复", GameGraphics.InspectReflex(repaired));
        Assert.Contains("旧开关缺失", GameGraphics.InspectReflex(GameGraphics.Reflex(repaired, -1, out _)));
    }

    [Fact]
    public void PreviewHandlesMultipleInstallationsAndMissingOrDuplicateSettings()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var folder = dir.CreateSubdirectory(@"Saved\Config\WindowsClient");
            var ini = Path.Combine(folder.FullName, "UserSystemSettingHD.ini");
            var data = Section + "NVIDIAReflexMode=1\nNVIDIAReflex=True\nnvidiareflex=False";
            File.WriteAllText(ini, data);
            var status = GameGraphics.ReadReflexStatus([Path.Combine(dir.FullName, "missing"), dir.FullName]);
            Assert.Contains("未找到画质配置", status);
            Assert.Contains("重复键", status);
            Assert.Contains(ini, status);
            Assert.Equal(data, File.ReadAllText(ini));
            Assert.Single(folder.GetFiles());
            Assert.Contains("未找到三角洲安装", GameGraphics.ReadReflexStatus([]));
            Assert.Contains("模式缺失", GameGraphics.InspectReflex(Encoding.UTF8.GetBytes(Section)));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void DisconnectedExitUpdatesPresenceWithoutGrantingExecution()
    {
        var now = DateTimeOffset.UtcNow;
        bool blocked = false;
        using var state = new GameObservationState(_ => throw new Exception(), _ => throw new Exception(), () => blocked, () => now);
        var observed = new List<bool?>();
        state.Changed += () => observed.Add(state.DisplayRunning(false, ""));
        void Heartbeat(bool? delta) => state.Accept(new()
        {
            UpdatedUtc = now, DeltaForceObservedUtc = now, DeltaForceRunning = delta,
            GameRunning = true, MonitorRunning = true, GamePid = 42
        });
        Heartbeat(true);
        state.Unavailable("disconnect");
        state.AcceptFallback(false, now);
        Assert.Equal(new bool?[] { true, null, false }, observed);
        Assert.Null(state.TargetRunning);
        Assert.Null(state.Latest);
        Assert.Null(state.DisplayRunning(true, @"C:\game.exe"));
        Heartbeat(null);
        Assert.False(state.DisplayRunning(false, ""));
        Heartbeat(false);
        state.AcceptFallback(true, now);
        Assert.False(state.DisplayRunning(false, ""));
        now = now.AddSeconds(11);
        Assert.Null(state.DisplayRunning(false, ""));
        state.AcceptFallback(true, now);
        Assert.True(state.DisplayRunning(false, ""));
        blocked = true;
        Assert.Null(state.DisplayRunning(false, ""));
    }

    [Fact]
    public void CustomTargetNeverInheritsDeltaOrAnotherExecutable()
    {
        var now = DateTimeOffset.UtcNow;
        using var state = new GameObservationState(_ => Task.CompletedTask, _ => Task.CompletedTask, () => false, () => now);
        state.Accept(new() { UpdatedUtc = now, DeltaForceObservedUtc = now, DeltaForceRunning = false,
            IsCustomTarget = true, MonitorRunning = true, GameRunning = true, TargetExecutablePath = @"C:\Game.exe" });
        Assert.True(state.DisplayRunning(true, @"C:\game.exe"));
        Assert.Null(state.DisplayRunning(true, @"D:\game.exe"));
        Assert.False(state.DisplayRunning(false, ""));
    }

    [Fact]
    public async Task SystemLeaseTracksEveryBlockerIncludingExitWhileFrameRemainsOn()
    {
        var manager = new PageBackendSessionManager();
        manager.Navigate("system");
        var page = manager.Current!;
        Assert.False(page.IsAvailable);
        Assert.Contains("未知", manager.SystemWriteBlocker);
        manager.ObserveGames(false, false);
        Assert.True(page.IsAvailable);
        manager.ObserveFrame(true);
        manager.ObserveGames(true, false);
        Assert.Contains("三角洲正在运行", manager.SystemWriteBlocker);
        manager.ObserveGames(false, false);
        Assert.Contains("帧格已开启", manager.SystemWriteBlocker);
        Assert.DoesNotContain("三角洲正在运行", manager.SystemWriteBlocker);
        Assert.False(page.IsAvailable);
        manager.ObserveFrame(false);
        Assert.True(page.IsAvailable);
        Assert.Null(manager.SystemWriteBlocker);
        manager.ObserveGames(false, true);
        manager.ObserveGames(false, null);
        Assert.False(page.IsAvailable);
        Assert.Contains("自定义目标退出状态待确认", manager.SystemWriteBlocker);
        manager.ObserveGames(false, false);
        Assert.True(page.IsAvailable);
        manager.ObserveGames(true, false);
        manager.ObserveGames(null, false);
        Assert.False(page.IsAvailable);
        manager.ObserveGames(false, false);
        Assert.True(page.IsAvailable);
        using var admitted = await page.BeginStartAsync(default);
        Assert.False(page.QueueToken.IsCancellationRequested);
    }
}

