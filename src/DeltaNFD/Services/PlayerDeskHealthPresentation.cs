namespace DeltaNFD.ViewModels;

internal enum PlayerDeskCheckStep { None, WaitingForReader, Shader, Ace, AceCore, Runtime }

internal sealed record PlayerDeskHealthInput(bool? DeltaRunning, bool CustomTarget, bool DirectoryReady,
    PlayerDeskCheckStep Step, DateTimeOffset? LastCheck, DashboardHealthState Shader, DashboardHealthState Ace, bool RuntimeAlert,
    bool RuntimeAvailable = true);

internal sealed record PlayerDeskHealthText(string Headline, string Description, string GameState, string CheckStamp,
    string ShaderBadge, string AceBadge);

/// <summary>Text from the current target's existing observations. No clock, I/O, performance estimate or aggregate score.</summary>
internal static class PlayerDeskHealthPresentation
{
    internal static PlayerDeskHealthText Create(PlayerDeskHealthInput input)
    {
        var game = input.DeltaRunning switch { true => "三角洲运行中", false => "三角洲未运行", null => "三角洲状态待确认" };
        var stamp = input.LastCheck is { } at ? $"上次检测：{at:yyyy-MM-dd HH:mm:ss}" : "当前目标尚无检测记录";
        var previous = input.LastCheck.HasValue ? "组件显示上次检测结果。" : "当前目标还没有组件检测记录。";
        string headline, description;
        if (input.DeltaRunning is true)
        {
            headline = "三角洲运行中，组件检测已暂停";
            description = previous + "内存占用独立更新；退出三角洲后会自动检测。";
        }
        else if (input.DeltaRunning is null)
        {
            headline = "等待确认三角洲运行状态";
            description = previous + "确认游戏未运行后会自动检测。内存独立读取，等级待确认。";
        }
        else if (!input.DirectoryReady)
        {
            headline = "等待核对游戏目录";
            description = "目录核对结束后，主页会自动开始组件检测。";
        }
        else if (input.CustomTarget && !input.RuntimeAvailable)
        {
            headline = "当前目标没有适用的组件检测";
            description = "着色器与 ACE 仅适用于三角洲。本版本未启用运行库功能，内存仍独立检测。";
        }
        else if (input.Step == PlayerDeskCheckStep.WaitingForReader)
        {
            headline = "等待上一轮读取结束";
            description = "上一轮的数据不会用于本轮。读取结束后，将自动检测当前目标。";
        }
        else if (input.Step != PlayerDeskCheckStep.None)
        {
            headline = "正在检测组件";
            description = input.Step switch
            {
                PlayerDeskCheckStep.Shader => "正在读取着色器缓存与驱动状态。",
                PlayerDeskCheckStep.Ace => "正在读取 ACE 组件信息。",
                PlayerDeskCheckStep.AceCore => "正在核对 ACE 核心文件与游戏目录。",
                PlayerDeskCheckStep.Runtime => "正在读取 C++ 运行库版本。",
                _ => "正在等待组件返回读取结果。",
            };
        }
        else if (!input.LastCheck.HasValue)
        {
            headline = "尚未开始组件检测";
            description = input.CustomTarget ? "着色器与 ACE 仅适用于三角洲。主页会自动检测其余适用项目。" : "主页会自动读取组件状态，内存占用单独更新。";
        }
        else
        {
            var failed = !input.CustomTarget && (input.Shader == DashboardHealthState.Failed || input.Ace == DashboardHealthState.Failed);
            var attention = input.RuntimeAvailable && input.RuntimeAlert || (!input.CustomTarget && (NeedsAttention(input.Shader) || NeedsAttention(input.Ace)));
            if (failed)
            {
                headline = "部分组件读取失败";
                description = attention ? "还有已确认的提醒。请分别查看下方详情；读取失败的项目可重新检测。" : "请查看下方的读取详情。重新检测前，失败的项目不作正常判断。";
            }
            else if (attention)
            {
                headline = "检测已完成，有项目需关注";
                description = "请查看下方标记的组件与建议，再决定是否处理。";
            }
            else if (!input.CustomTarget && (Unconfirmed(input.Shader) || Unconfirmed(input.Ace)))
            {
                headline = "检测结束，部分状态待确认";
                description = "尚未取得这些组件的明确结果，可查看详情或重新检测。";
            }
            else
            {
                headline = input.CustomTarget ? "本轮组件检测已结束" : "本次组件检测已完成";
                description = input.CustomTarget ? "着色器与 ACE 仅适用于三角洲，未对自定义目标执行这两项检测。"
                    : input.Shader == DashboardHealthState.Normal && input.Ace == DashboardHealthState.Normal ? "本次读取的着色器与 ACE 状态正常。内存占用单独更新。"
                    : "各组件的适用范围与检测说明见下方详情。";
            }
        }

        return new(headline, description, game, stamp, Badge(input, shader: true), Badge(input, shader: false));
    }

    // The retired compatibility policy never contributes an alert. Absence or unreadable versions are not proof of health.
    internal static (DashboardHealthState State, string Text) RuntimeNotice(DeltaNFD.Inspection.RuntimeVersionSnapshot versions)
    {
        if (versions.RequiresUpdate)
            return (DashboardHealthState.Warning, "C++ 运行库低于 14.44：" + versions.OlderVersions + "；可在运行库页选择 14.44 / 14.52 基线。");
        if (versions.Issues.Count > 0 && versions.Entries.Count == 0) return (DashboardHealthState.Failed, "");
        // ReadAsync returns at most one valid 14.x entry per architecture/source (installation + two core DLLs).
        var complete = versions.Issues.Count == 0 && versions.Entries.Count == 6
            && versions.Entries.All(e => e.Architecture is "x64" or "x86"
                && e.Source is "安装版本" or "vcruntime140.dll" or "msvcp140.dll"
                && Version.TryParse(e.Version, out var version) && version.Major == 14)
            && versions.Entries.Select(e => (e.Architecture, e.Source)).Distinct().Count() == 6;
        return (complete ? DashboardHealthState.Normal : DashboardHealthState.Information, "");
    }

    private static bool NeedsAttention(DashboardHealthState state) => state is DashboardHealthState.Warning or DashboardHealthState.Abnormal;
    private static bool Unconfirmed(DashboardHealthState state) => state == DashboardHealthState.Checking || !Enum.IsDefined(state);

    private static string Badge(PlayerDeskHealthInput input, bool shader)
    {
        if (input.CustomTarget) return "不适用";
        var state = shader ? input.Shader : input.Ace;
        var label = state == DashboardHealthState.Checking ? "待确认" : DashboardHealthPresentation.Label(state);
        if (input.DeltaRunning != false || !input.DirectoryReady || input.Step == PlayerDeskCheckStep.WaitingForReader)
            return input.LastCheck.HasValue ? "上次：" + label : "尚无记录";
        if (input.Step == PlayerDeskCheckStep.None) return input.LastCheck.HasValue ? label : "待检测";
        return input.Step switch
        {
            PlayerDeskCheckStep.Shader when shader => "读取中",
            PlayerDeskCheckStep.Ace or PlayerDeskCheckStep.AceCore => shader ? label : "读取中",
            PlayerDeskCheckStep.Runtime => label,
            _ => input.LastCheck.HasValue ? "上次：" + label : "等待检测",
        };
    }
}
