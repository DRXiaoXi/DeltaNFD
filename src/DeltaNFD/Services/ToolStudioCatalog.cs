namespace DeltaNFD.Services;

// The groups describe uses and support an optional filter; they are never an extra navigation step.
internal static class ToolStudioCatalog
{
    internal static IReadOnlyList<PlayerDeskGroup> VisibleGroups(bool runtime, bool clock, IReadOnlyList<PlayerDeskEntry> reviewedImports)
    {
        var groups = PlayerDeskCatalog.Resolve("toolsdesk")!.Groups.Select(group => group with
        {
            Entries = group.Entries.Where(entry => PlayerDeskCatalog.IsInRelease(entry.Tag, runtime, clock)).ToArray()
        }).Where(group => group.Entries.Count != 0).ToList();
        if (reviewedImports.Count != 0)
            groups.Add(new("imports", "已导入的插件", "05 / IMPORTS", "\uEA86", reviewedImports));
        return groups;
    }

    // Old guide titles and subjects are still searchable, but never replace a tool's name or open another route.
    private static string LegacyUsage(string tag) => tag switch
    {
        "rtss" => "控制游戏帧率 帧率上限",
        "shader" => "排查进图卡顿 着色器缓存",
        "runtime" => "检查运行环境 VC++ 运行库",
        "color-display" => "对比屏幕颜色 颜色与显示",
        "frame" => "让设置随游戏启停 随局功能",
        "process" => "查看后台占用 进程占用",
        "nvsettings" => "核对显卡设置 显示设备",
        "lab" => "了解处理器调度 处理器布局",
        "gamemods" => "核对全屏与录制状态 游戏文件状态",
        "system" => "查看系统调整记录 系统设置备份",
        "clock" => "读懂计时器记录 计时准备状态",
        "plugins" => "辨认本机插件 插件身份",
        _ => ""
    };

    internal static bool Matches(PlayerDeskGroup group, PlayerDeskEntry entry, IReadOnlyList<string> terms) =>
        terms.Count == 0 || PlayerDeskCatalog.Matches(group, entry with { Aliases = $"{entry.Aliases} {LegacyUsage(entry.Tag)}" }, terms);
}
