namespace DeltaNFD;

internal enum PlayerDeskMove { Stay, Back, Navigate }

/// <summary>只判定是否可以打开栏目，不判定能否执行其中的操作；与侧栏的展开/收起无关。</summary>
internal static class PlayerDeskRoutePolicy
{
    internal static bool IsHub(string? tag) => tag is "playdesk" or "toolsdesk" or "historydesk" or "helpdesk";

    internal static string? GetParameter(string tag, string? pluginId) => IsHub(tag) ? tag : pluginId;

    // 栈项必须按类型和参数二元比较；同类型不同 Hub/插件绝不能复用上一次的页面内容。
    internal static PlayerDeskMove ChooseMove(Type target, object? parameter, Type? current, object? currentParameter,
        Type? previous, object? previousParameter) => current == target && Equals(currentParameter, parameter) ? PlayerDeskMove.Stay
            : previous == target && Equals(previousParameter, parameter) ? PlayerDeskMove.Back : PlayerDeskMove.Navigate;

    internal static bool RequiresStoppedDelta(string tag) => tag is "spoof" or "shader" or "ace" or "runtime" or "gamemods" or "fsr4";

    internal static bool PausedDuringPlay(string tag, bool reduced, bool fsrActive) =>
        reduced && !(tag == "fsr4" && fsrActive) && (RequiresStoppedDelta(tag) || tag is "deltagc" or "nvsettings");

    internal static (bool Enabled, string Reason) Evaluate(string tag, bool? deltaRunning, bool customTarget,
        bool runtimeEnabled, bool pendulumEnabled, bool pendulumSupported, bool knownPlugin,
        string deltaOnlyReason, string systemReadOnlyReason, bool reduced = false)
    {
        bool paused = reduced || deltaRunning == true;
        if (PausedDuringPlay(tag, paused, Services.FsrMonitor.Active))
            return (false, "帧格或游戏正在运行。请关闭帧格并退出游戏后再使用此功能。");
        if (tag == "fsr4" && Services.FsrMonitor.Active) return (true, "");
        if (IsHub(tag) || tag is "dashboard" or "settings" or "frame" or "process" or "rtss" or "deltagc" or "lab" or "plugins" or "nvsettings" or "color-display")
            return (true, "");
        if (tag == "system") return (true, !paused && deltaRunning == false ? "" : systemReadOnlyReason);
        if (tag == "clock")
        {
            if (!pendulumEnabled) return (false, "当前版本未开放钟摆计划。");
            return pendulumSupported ? (true, "") : (false, "钟摆计划需要 Windows 10 1809 或更新系统。");
        }
        if (tag == "runtime" && !runtimeEnabled) return (false, "当前版本未开放运行库功能。");
        if (customTarget && tag is "shader" or "ace" or "gamemods" or "fsr4") return (false, deltaOnlyReason);
        if (RequiresStoppedDelta(tag)) return deltaRunning switch
        {
            false => (true, ""),
            true => (false, "三角洲运行中，请完全退出游戏后使用。"),
            null => (false, "三角洲运行状态待确认，请等待监控恢复。"),
        };
        // 只有按已提交索引生成的 ID 才有独立入口；可打开目录不等于已启用插件。
        return knownPlugin && tag.StartsWith("plugin:", StringComparison.Ordinal) && tag.Length > "plugin:".Length
            ? (true, "") : (false, "该入口已不存在，请返回全部工具查看。");
    }
}
