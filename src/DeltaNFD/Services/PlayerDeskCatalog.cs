using System.Globalization;
using System.Text;

namespace DeltaNFD.Services;

// Display metadata only. Tags are destinations, never commands or permission to change settings.
internal sealed record PlayerDeskEntry(string Tag, string Title, string Description, string Aliases = "", PlayerDeskPackage? Package = null)
{
    internal string? PluginIcon { get; init; }
}
// Navigation identity only; neither this stamp nor a visible entry grants permission to run a plugin.
internal sealed record PlayerDeskPackage(string Id, string Version, string Sha256, string State)
{
    internal bool Matches(string id, string version, string sha256, string state) =>
        Id == id && Version == version && string.Equals(Sha256, sha256, StringComparison.OrdinalIgnoreCase) && State == state;
}
internal sealed record PlayerDeskIntent(string Tag, string Title, string Description);
internal sealed record PlayerDeskGroup(string Key, string Title, string Marker,
    IReadOnlyList<PlayerDeskEntry> Entries);
internal sealed record PlayerDeskDefinition(string Tag, string Marker, string Title, string Subtitle, string Footer,
    IReadOnlyList<PlayerDeskGroup> Groups);

internal static class PlayerDeskCatalog
{
    // These are alternate labels for three existing pages, not a second set of actions.
    // Keep the beginner paths deliberately small and don't feature maintenance or specialist controls here.
    internal static IReadOnlyList<PlayerDeskIntent> Intents { get; } =
    [
        new("rtss", "限制游戏帧率", "查看三角洲的 FPS 上限与锁帧模式。"),
        new("shader", "排查进图卡顿", "先看着色器缓存状态，再了解预热步骤。"),
        new("runtime", "检查运行库", "查看电脑上安装的 VC++ 版本。")
    ];

    private static readonly PlayerDeskGroup[] DirectoryGroups =
    [
        new("play", "帧率与调度", "01 / PLAY",
        [
            new("frame", "帧格", "进游戏自动稳帧与清内存，退出自动还原", "一键帧格 帧格模式 自动内存回收 电源锁定 GPU 优先级"),
            new("rtss", "RTSS 锁帧", "给三角洲设定稳定帧率上限，减少掉帧波动", "限帧 帧率限制 帧数上限 FPS RivaTuner Statistics Server"),
            new("lab", "调度改善", "进阶：针对多核、双 CCD 或大小核优化核心分配", "实验室 CPU调度 单CCD 双CCD 锁核 大小核 P核 亲和性"),
            new("clock", "钟摆计划", "进阶：调整系统时钟精度，新手保持默认即可", "时钟 最优时钟 计时器分辨率 定时器 DPC Sleep HPET Pendulum")
        ]),
        new("graphics", "画面与驱动", "02 / GRAPHICS",
        [
            new("color-display", "颜色与显示", "ICC 校色、画面调色、桌面准星与分辨率", "色彩管理 调色 校色 ICC ICM 图片对比 色温 屏幕准星 分辨率 刷新率 帧格分辨率 显示模式 预览和编辑 ICC 颜色配置，查看桌面准星与分辨率 NVIDIA 调色 调整桌面颜色 数字鲜艳度 颜色工坊 ICC ICM 方案分享"),
            new("nvsettings", "显卡设置", "按显卡型号查看驱动优化、DLSS 与中断优先级", "N卡设置 NVIDIA 英伟达 显示设置 显卡驱动 中断优先级 DLSS ReBAR"),
            new("shader", "着色器维护", "解决更新后进图卡顿掉帧，含缓存清理与预热指引", "着色器修复 着色器缓存 编译卡顿 PSOCache D3DSCache NVPH ASD Shader"),
            new("spoof", "显卡伪装", "进阶：特殊兼容场景修改显卡识别型号，随时可还原", "显卡型号 改显卡名 GPU伪装 显卡名称")
        ]),
        new("game", "游戏与组件", "03 / GAME",
        [
            new("gamemods", "游戏改动", "管理全屏优化、洲洲时刻录制组件与 NVIDIA Reflex 修复", "ReflexFix 冷启动 低延迟 Boost 全屏优化 游戏修改 洲洲时刻 精彩时刻 录像 录屏 recorder"),
            new("fsr4", "FSR4", "管理 AMD FSR 4 游戏组件，监视并还原游戏文件", "XiaoXiFSR4Swap 超分辨率 FSR 4.1.1 RX 9000 AMD 监视 还原 备份"),
            new("deltagc", "卡顿检测", "查看对局日志、GC 卡顿和性能趋势", "XiaoXiDeltaGC 晓夕洲 GC 检测 周期卡顿 日志分析 帧率 内存 HUD"),
            new("runtime", "运行库", "检查并修复游戏所需的 VC++ 与 DirectX 运行库", "VC++ VC运行库 VCRedist Visual C++ V14 DirectX 运行时 组件修复"),
            new("ace", "ACE 相关", "检查和清理异常的反作弊残留组件", "ACE相关 反作弊 安全组件 AntiCheatExpert ACE-CORE")
        ]),
        new("system", "系统与扩展", "04 / SYSTEM",
        [
            new("system", "系统优化", "安全调整 Windows 性能项，修改前自动备份原值", "扩展优化库 拓展优化库 系统调整 虚拟内存 页面文件 自启动 电源方案"),
            new("process", "进程管理", "管理后台进程、内存自动回收参数与排除名单", "后台进程 进程规则 任务管理器 进程优先级 CPU亲和性"),
            new("plugins", "拓展插件", "查看、导入与管理第三方拓展插件", "扩展插件 插件管理 插件包 dnfdplugin")
        ])
    ];

    private static readonly PlayerDeskDefinition Tools = new("toolsdesk", "INDEX", "搜索工具",
        "按工具名或用途查找。",
        "工具随当前游戏、显卡和系统状态开放；暂不可用的工具会说明原因。", DirectoryGroups);

    private static readonly PlayerDeskDefinition Play = new("playdesk", "MATCH", "对局设置",
        "先选想调整的内容，再到对应工具查看选项。",
        "帧格跟随当前目标；RTSS 这组设置针对三角洲。打开入口不会替你开启功能。",
    [
        new("session", "帧率与随局功能", "01 / MATCH",
        [
            new("frame", "配置随局功能", "在帧格中选择随当前游戏启停的功能。"),
            new("rtss", "设置帧率上限", "打开 RTSS 锁帧，查看三角洲的上限和锁帧模式。")
        ]),
        new("tuning", "调度与计时", "02 / TUNING",
        [
            new("lab", "调度改善", "查看适合本机处理器的 CCD 或大小核调度选项。"),
            new("clock", "钟摆计划", "查看计时器准备状态、测试和已保存的精度。")
        ])
    ]);

    private static readonly PlayerDeskDefinition History = new("historydesk", "HISTORY", "记录与恢复",
        "先按发生时间找到日志；需要核对设置时，再进入原来的功能页。",
        "这里仅列出文件和页面入口。日志不等于备份，也不代表某次改动已恢复。",
    [
        new("records", "查找操作记录", "01 / RECORDS",
        [
            new("settings", "查找日志与未确认的操作", "前往软件设置：「常规」可打开日志文件夹；断线或超时的任务在「未确认的后端操作」里核对。")
        ]),
        new("backups", "到原页核对备份", "02 / REVIEW",
        [
            new("frame", "帧格", "前往帧格页。页内的「恢复 / 核对电源锁定记录」可能按记录还原电源设置。"),
            new("system", "系统优化", "查看全局备份摘要，以及各设置的原值恢复选项。"),
            new("gamemods", "游戏改动", "在「洲洲时刻」核对所选安装的录制组件和原文件。")
        ])
    ]);

    private static readonly PlayerDeskDefinition Help = new("helpdesk", "GUIDE", "帮助与反馈",
        "找不到工具、遇到卡顿或想反馈问题，可以从这里开始。",
        "切换游戏目标与选择本次维护的安装目录是两回事；涉及共享设置时，请核对原页说明。",
    [
        new("getstarted", "第一次使用", "01 / START",
        [
            new("dashboard", "先看自动检查", "回到开局准备。等待游戏退出或资料不全，不代表出现故障。"),
            new("toolsdesk", "找回熟悉的工具", "打开搜索工具，输入熟悉的名称，例如「限帧」或「着色器」。")
        ]),
        new("support", "排查与反馈", "02 / SUPPORT",
        [
            new("historydesk", "找到问题发生时的记录", "到记录与恢复按时间找日志，再决定是否核对原值。"),
            new("settings", "描述并反馈问题", "到软件设置的「问题反馈」填写复现步骤，预览后再决定是否发送。")
        ])
    ]);

    internal static PlayerDeskDefinition? Resolve(string? tag) => tag switch
    {
        "toolsdesk" => Tools, "playdesk" => Play, "historydesk" => History, "helpdesk" => Help, _ => null
    };

    internal static bool IsInRelease(string tag, bool runtimeUiEnabled, bool pendulumEnabled) => tag switch
    {
        "runtime" => runtimeUiEnabled, "clock" => pendulumEnabled, _ => true
    };

    // Full-width Latin input and spaces in old names (e.g. “Ｎ 卡”, “ACE相关”) are common in Chinese IMEs.
    private static string FoldWidth(string value)
    {
        try { return value.Normalize(NormalizationForm.FormKC); }
        catch (ArgumentException) { return value; } // An incomplete surrogate while editing must not break search.
    }

    internal static string[] SearchTerms(string? query) => string.IsNullOrWhiteSpace(query) ? []
        : FoldWidth(query).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    internal static bool Matches(PlayerDeskGroup group, PlayerDeskEntry entry, IReadOnlyList<string> terms)
    {
        if (terms.Count == 0) return true;
        var intent = Intents.FirstOrDefault(x => x.Tag == entry.Tag);
        // Keep the existing search filter, but also accept the name people saw on the folded shelf.
        var shelfGroup = group.Key == "system" && entry.Tag != "plugins" ? "系统与软件" : "";
        var text = FoldWidth($"{entry.Title}\n{entry.Description}\n{entry.Aliases}\n{entry.Tag}\n{group.Title}\n{shelfGroup}\n{intent?.Title}");
        var compact = string.Concat(text.Where(c => !char.IsWhiteSpace(c)));
        return terms.All(term => compact.Contains(term, StringComparison.OrdinalIgnoreCase));
    }
}

// The log writer creates app_yyyy-MM-dd_HH-mm-ss.log for each session. Do not call Log.CurrentPath
// or OpenFolderInExplorer to obtain a preview: those methods may create a file/directory or prune old logs.
internal sealed record PlayerDeskLogPreview(string Status, IReadOnlyList<string> Lines)
{
    internal static PlayerDeskLogPreview Read(string logDirectory, CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if ((File.GetAttributes(logDirectory) & FileAttributes.ReparsePoint) != 0)
                return new("日志目录为链接，未读取预览。可在软件设置中查看日志位置。", []);

            var options = new EnumerationOptions { RecurseSubdirectories = false, IgnoreInaccessible = false,
                AttributesToSkip = FileAttributes.ReparsePoint };
            var files = new List<(string Name, DateTime ModifiedUtc)>();
            var inspected = 0;
            foreach (var file in new DirectoryInfo(logDirectory).EnumerateFiles("app_*.log", options))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (++inspected > 512) return new("日志较多，未生成预览。请在软件设置中打开完整日志文件夹。", []);
                if (!DateTime.TryParseExact(file.Name, "'app_'yyyy-MM-dd_HH-mm-ss'.log'",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out _)) continue;
                files.Add((file.Name, file.LastWriteTimeUtc));
            }
            var lines = files.OrderByDescending(x => x.ModifiedUtc).ThenByDescending(x => x.Name, StringComparer.Ordinal)
                .Take(3).Select(x => $"{x.Name}　·　最后写入 {x.ModifiedUtc.ToLocalTime():yyyy-MM-dd HH:mm}").ToArray();
            return lines.Length == 0 ? new("还没有找到本机运行日志。", [])
                : new($"按最后写入时间列出最近 {lines.Length} 份，只显示文件信息。", lines);
        }
        catch (DirectoryNotFoundException) { return new("尚未找到日志目录。", []); }
        catch (FileNotFoundException) { return new("未找到日志文件或目录。可在软件设置中查看日志位置。", []); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { return new("日志列表未能读取。可到软件设置查看日志位置；这不代表没有记录。", []); }
    }
}
