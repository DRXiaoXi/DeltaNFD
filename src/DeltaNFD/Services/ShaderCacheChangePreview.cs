namespace DeltaNFD.Services;

/// <summary>The confirmation describes a frozen, read-only observation. This type cannot submit an action.</summary>
internal sealed record ShaderCacheChangePreview(string Scope, int Choice, long TargetGeneration,
    string Gpu, uint? DriverVersion, NvShaderCacheScope[] Before, NvShaderCacheScope[] InheritanceEvidence)
{
    internal uint? Value => NvShaderCacheChoices.Values[Choice];
    internal string Current => string.Join("\n", Before.Select(row => row.Scope + "：" + DescribeOriginal(row)));
    private static string DescribeOriginal(NvShaderCacheScope row)
    {
        if (!string.IsNullOrWhiteSpace(row.Detail)) return row.Detail;
        if (row.State == "inherited") return "继承上级设置";
        if (row.State == "default" || row.Value is not { } raw) return "驱动默认";
        var index = Array.IndexOf(NvShaderCacheChoices.Values, (uint?)raw);
        return index > 0 ? NvShaderCacheChoices.Labels[index] : $"{raw} MB（原始值 0x{raw:X8}）";
    }
    internal string Next => Scope == "game" && Value is null ? "移除游戏的专用覆盖，跟随驱动或全局设置" : NvShaderCacheChoices.Labels[Choice];
    internal string Reach => Scope == "game"
        ? "只改 NVIDIA 的三角洲程序配置。同一游戏的不同安装共用该配置；全局设置、其他游戏配置和缓存文件不变。"
        : "修改 NVIDIA 全局及基础配置。使用这些设置的其他游戏也会受影响；不删除缓存文件。";
    internal string Caution => Value == 0 ? "临时关闭缓存后，请恢复默认，再进游戏预热。" : Value.HasValue
        ? "部分玩家反馈非默认大小可能引起抽帧；不保证改动后帧率提升。" : "此次不清理缓存，也不会替你启动游戏。";
    internal string Undo
    {
        get
        {
            if (Scope == "game" && Before[0] is { } original)
            {
                if (original.State is "default" or "inherited" || original.Detail.Contains("继承", StringComparison.Ordinal))
                    return "如何改回：在「仅三角洲」选择驱动默认，让它重新继承上级配置。";
                var index = Array.IndexOf(NvShaderCacheChoices.Values, original.Value);
                if (index > 0) return $"如何改回：在「仅三角洲」重新选择「{NvShaderCacheChoices.Labels[index]}」并确认。";
            }
            return "如何改回：按操作前记录逐个核对原配置，再手动设回。若原值不在本页选项中，需用支持该值的驱动配置工具；这里没有一键撤销。";
        }
    }
    // Older inspectors carry inherited custom values in Detail rather than in a distinct State.
    internal bool IsDedicatedGameOverride => Scope == "game" && Before[0] is { State: "custom", Value: not null }
        && !Before[0].Detail.Contains("继承", StringComparison.Ordinal);

    internal static ShaderCacheChangePreview? From(NvGpuEnvironmentInfo env, string scope, int choice, long generation)
    {
        if (!env.IsNvidia || !env.NvApiAvailable || env.DrsFilesLocked || env.ShaderCache is null
            || scope is not ("game" or "global") || (uint)choice >= (uint)NvShaderCacheChoices.Values.Length) return null;
        var rows = env.ShaderCache.Scopes.Where(row => scope == "game" ? row.Scope == "三角洲程序设置"
            : row.Scope is "全局设置" or "全局基础设置").OrderBy(row => row.Scope, StringComparer.Ordinal).ToArray();
        if (rows.Count(row => row.Scope == (scope == "game" ? "三角洲程序设置" : "全局设置")) != 1
            || rows.GroupBy(row => row.Scope).Any(group => group.Count() != 1)
            || rows.Any(row => row.State is not ("default" or "inherited" or "custom")
                || (row.State == "custom" && row.Value is null))) return null;
        var inheritance = scope == "game" ? env.ShaderCache.Scopes.Where(row => row.Scope is "全局设置" or "全局基础设置")
            .OrderBy(row => row.Scope, StringComparer.Ordinal).ToArray() : [];
        return new(scope, choice, generation, env.GpuName, env.DriverVersion, rows, inheritance);
    }

    internal bool SameAs(ShaderCacheChangePreview? other) => other is not null && Scope == other.Scope
        && Choice == other.Choice && TargetGeneration == other.TargetGeneration && Gpu == other.Gpu
        && DriverVersion == other.DriverVersion && Before.SequenceEqual(other.Before)
        && InheritanceEvidence.SequenceEqual(other.InheritanceEvidence);
}

internal enum ShaderPreviewStep { Kept, Unavailable, Stale, Submitted }

/// <summary>One foreground confirmation. Re-read after confirmation; never replay or queue a stale choice.</summary>
internal static class ShaderCacheReviewFlow
{
    internal static async Task<(ShaderPreviewStep Step, OperationResult? Result)> RunAsync(string scope, int choice,
        long generation, bool suggested, Func<bool> stillHere, Func<Task<NvGpuEnvironmentInfo>> read,
        Func<ShaderCacheChangePreview, Task<bool>> confirm, Func<IDisposable> holdTarget,
        Func<string, uint?, Task<OperationResult>> apply)
    {
        if (!stillHere()) return (ShaderPreviewStep.Unavailable, null);
        var preview = ShaderCacheChangePreview.From(await read(), scope, choice, generation);
        if (!stillHere() || preview is null || suggested && !preview.IsDedicatedGameOverride) return (ShaderPreviewStep.Unavailable, null);
        if (!await confirm(preview)) return (ShaderPreviewStep.Kept, null);
        using var lease = holdTarget();
        if (!stillHere()) return (ShaderPreviewStep.Stale, null);
        var fresh = ShaderCacheChangePreview.From(await read(), scope, choice, generation);
        if (!stillHere() || !preview.SameAs(fresh)) return (ShaderPreviewStep.Stale, null);
        return (ShaderPreviewStep.Submitted, await apply(preview.Scope, preview.Value));
    }
}
