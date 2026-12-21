using System.Text.Json;
using System.Text.Json.Nodes;
using DeltaNFD.Backends;
using DeltaNFD.Services;

namespace DeltaNFD.AgentBridge;

public sealed record AgentAction(string Name, string Module, string Description, string? ArgumentType,
    bool Mutating, JsonElement InputSchema);

/// <summary>Explicit reviewed public actions, never a wildcard export of the backend command table.</summary>
public static class AgentCatalog
{
    private static readonly Dictionary<string, Type> KnownArgumentTypes = new(StringComparer.Ordinal)
    {
        [nameof(GpuSpoofApplyArgs)] = typeof(GpuSpoofApplyArgs),
        [nameof(GpuSpoofPathArgs)] = typeof(GpuSpoofPathArgs),
        [nameof(GpuDriverNameRestoreArgs)] = typeof(GpuDriverNameRestoreArgs),
        [nameof(NvDriverRestoreArgs)] = typeof(NvDriverRestoreArgs),
        [nameof(NvDriverApplyArgs)] = typeof(NvDriverApplyArgs),
        [nameof(NvDriverReadOnlyArgs)] = typeof(NvDriverReadOnlyArgs),
        [nameof(NvShaderCacheApplyArgs)] = typeof(NvShaderCacheApplyArgs),
        [nameof(RuntimeFileUseScanArgs)] = typeof(RuntimeFileUseScanArgs),
        [nameof(RuntimeFileUseCloseArgs)] = typeof(RuntimeFileUseCloseArgs),
        [nameof(RuntimeHighFpsArgs)] = typeof(RuntimeHighFpsArgs),
        [nameof(NonCppRuntimeRepairArgs)] = typeof(NonCppRuntimeRepairArgs),
        [nameof(RuntimeSafeUninstallArgs)] = typeof(RuntimeSafeUninstallArgs),
        [nameof(Vc14RepairArgs)] = typeof(Vc14RepairArgs),
        [nameof(Vc14ForceReplaceArgs)] = typeof(Vc14ForceReplaceArgs),
        [nameof(RuntimeSelectModeArgs)] = typeof(RuntimeSelectModeArgs),
        [nameof(RuntimeCleanupLegacyArgs)] = typeof(RuntimeCleanupLegacyArgs),
        [nameof(RuntimeUe4RepairArgs)] = typeof(RuntimeUe4RepairArgs),
        [nameof(AgentTweakArgs)] = typeof(AgentTweakArgs),
        [nameof(AgentGroupArgs)] = typeof(AgentGroupArgs),
        [nameof(PowerSetSchemeArgs)] = typeof(PowerSetSchemeArgs),
        [nameof(PowerHibernateSetArgs)] = typeof(PowerHibernateSetArgs),
        [nameof(PowerHeteroSetArgs)] = typeof(PowerHeteroSetArgs),
        [nameof(TimerRecoveryArgs)] = typeof(TimerRecoveryArgs),
        [nameof(LowMemoryApplyArgs)] = typeof(LowMemoryApplyArgs),
        [nameof(GameRecordingArgs)] = typeof(GameRecordingArgs),
        [nameof(ShaderRecoveryCleanArgs)] = typeof(ShaderRecoveryCleanArgs),
        [nameof(PagefileSetArgs)] = typeof(PagefileSetArgs),
        [nameof(BxStatusArgs)] = typeof(BxStatusArgs),
        [nameof(BxItemArgs)] = typeof(BxItemArgs),
        [nameof(BxApplyArgs)] = typeof(BxApplyArgs),
        [nameof(BxGearApplyArgs)] = typeof(BxGearApplyArgs),
        [nameof(BxServiceGroupArgs)] = typeof(BxServiceGroupArgs),
        [nameof(BxServiceGroupApplyArgs)] = typeof(BxServiceGroupApplyArgs),
        [nameof(DefenderPreflightArgs)] = typeof(DefenderPreflightArgs),
        [nameof(OptimizeRunArgs)] = typeof(OptimizeRunArgs),
        [nameof(ProcessMaintenanceArgs)] = typeof(ProcessMaintenanceArgs),
        [nameof(ProcmanListArgs)] = typeof(ProcmanListArgs),
        [nameof(ProcmanDetailArgs)] = typeof(ProcmanDetailArgs),
        [nameof(ProcmanSetArgs)] = typeof(ProcmanSetArgs),
        [nameof(ProcmanResetArgs)] = typeof(ProcmanResetArgs),
        [nameof(ProcmanReleaseArgs)] = typeof(ProcmanReleaseArgs),
        [nameof(ProcmanRulesSaveArgs)] = typeof(ProcmanRulesSaveArgs),
        [nameof(ProcmanRulesDeleteArgs)] = typeof(ProcmanRulesDeleteArgs),
        [nameof(ProcmanMemoryTrimArgs)] = typeof(ProcmanMemoryTrimArgs),
        [nameof(ProcmanBackgroundConfig)] = typeof(ProcmanBackgroundConfig),
    };

    public static IReadOnlyList<AgentAction> Actions { get; } = Load();

    private static IReadOnlyList<AgentAction> Load()
    {
        AgentBridgeJsonRegistration.EnsureRegistered();
        using var stream = typeof(AgentCatalog).Assembly.GetManifestResourceStream("DeltaNFD.AgentBridge.actions.json")!;
        var entries = JsonSerializer.Deserialize(stream, AgentPipeJsonContext.Default.ListAgentCatalogEntry)!;
        return entries.Select(e =>
        {
            if (e.Module != "app" && !BackendModules.IsAllowed(e.Module, e.Name))
                throw new InvalidOperationException("MCP 目录与后端合同不一致：" + e.Name);
            var schema = e.ArgumentType is null ? EmptySchema() : Schema(ArgumentType(e.ArgumentType), 0);
            var mutating = e.Module == "app" ? e.Name is not ("app.status" or "gpu.settings.catalog" or "system.optimizations.catalog" or "system.low-memory.status" or "frame.status")
                : BackendModules.IsMutating(e.Module, e.Name);
            if (mutating) schema["required"] = new JsonArray(((JsonObject)schema["properties"]!).Select(p => (JsonNode?)JsonValue.Create(p.Key)).ToArray());
            return new AgentAction(e.Name, e.Module, e.Description, e.ArgumentType,
                mutating, JsonSerializer.SerializeToElement(schema, AgentPipeJsonContext.Default.JsonObject));
        }).ToArray();
    }

    public static AgentAction Require(string name) => Actions.FirstOrDefault(a => a.Name == name)
        ?? throw new ArgumentException("未开放的操作：" + name);

    private static Type ArgumentType(string name) => KnownArgumentTypes.TryGetValue(name, out var type)
        ? type
        : throw new InvalidOperationException("MCP 目录包含未登记的参数类型：" + name);

    public static JsonElement Validate(string action, JsonElement arguments)
    {
        AgentBridgeJsonRegistration.EnsureRegistered();
        var spec = Require(action);
        if (arguments.ValueKind != JsonValueKind.Object || arguments.GetRawText().Length > 65536)
            throw new ArgumentException("arguments 必须是至多 64KiB 的 JSON 对象。");
        ValidateShape(spec.InputSchema, arguments, "arguments");
        if (spec.ArgumentType is not null)
        {
            try
            {
                _ = JsonSerializer.Deserialize(arguments.GetRawText(), BackendJson.SerializerOptions.GetTypeInfo(ArgumentType(spec.ArgumentType)))
                    ?? throw new ArgumentException("参数不可为空。");
            }
            catch (JsonException ex) { throw new ArgumentException("参数取值超出合同允许范围。", ex); }
        }
        return arguments.Clone();
    }

    private static JsonObject EmptySchema() => new() { ["type"] = "object", ["properties"] = new JsonObject(), ["additionalProperties"] = false };
    private static JsonObject Schema(Type original, int depth)
    {
        if (depth > 12) throw new InvalidOperationException("MCP 参数类型递归过深。");
        var nullable = Nullable.GetUnderlyingType(original);
        var type = nullable ?? original;
        JsonObject result;
        if (type.IsEnum) result = new() { ["type"] = "string", ["enum"] = new JsonArray(EnumNames(type).Select(s => (JsonNode?)JsonValue.Create(s)).ToArray()) };
        else if (type == typeof(string) || type == typeof(Guid) || type == typeof(DateTimeOffset)) result = new() { ["type"] = "string", ["maxLength"] = 8192 };
        else if (type == typeof(bool)) result = new() { ["type"] = "boolean" };
        else if (type.IsPrimitive || type == typeof(decimal)) result = new() { ["type"] = type == typeof(float) || type == typeof(double) || type == typeof(decimal) ? "number" : "integer" };
        else if (type.IsArray || (type.IsGenericType && type.GetGenericArguments().Length == 1 && typeof(System.Collections.IEnumerable).IsAssignableFrom(type)))
            result = new() { ["type"] = "array", ["maxItems"] = 2000, ["items"] = Schema(type.IsArray ? type.GetElementType()! : type.GetGenericArguments()[0], depth + 1) };
        else
        {
            result = EmptySchema();
            var props = (JsonObject)result["properties"]!;
            var typeInfo = BackendJson.SerializerOptions.GetTypeInfo(type);
            foreach (var p in typeInfo.Properties)
            {
                if (p.Get is null) continue;
                if (type == typeof(NvDriverApplyArgs) && p.Name.Equals(nameof(NvDriverApplyArgs.RebarWarningAccepted), StringComparison.OrdinalIgnoreCase))
                    continue;
                props[p.Name] = Schema(p.PropertyType, depth + 1);
            }
            // Mutable DTO defaults remain backend-defined; callers may omit fields, never invent them.
        }
        if (nullable is not null) return new() { ["anyOf"] = new JsonArray(result, new JsonObject { ["type"] = "null" }) };
        return result;
    }

    private static string[] EnumNames(Type enumType) => enumType switch
    {
        _ when enumType == typeof(RuntimeFileUseScope) => Enum.GetNames<RuntimeFileUseScope>(),
        _ when enumType == typeof(Vc14Baseline) => Enum.GetNames<Vc14Baseline>(),
        _ when enumType == typeof(Vc14RepairMode) => Enum.GetNames<Vc14RepairMode>(),
        _ when enumType == typeof(RuntimeGuardMode) => Enum.GetNames<RuntimeGuardMode>(),
        _ when enumType == typeof(SystemTweak) => Enum.GetNames<SystemTweak>(),
        _ when enumType == typeof(LowMemoryAction) => Enum.GetNames<LowMemoryAction>(),
        _ when enumType == typeof(NvSettingKind) => Enum.GetNames<NvSettingKind>(),
        _ when enumType == typeof(FrameCpuPriority) => Enum.GetNames<FrameCpuPriority>(),
        _ when enumType == typeof(FrameIoPriority) => Enum.GetNames<FrameIoPriority>(),
        _ when enumType == typeof(FrameMemoryPriority) => Enum.GetNames<FrameMemoryPriority>(),
        _ when enumType == typeof(FrameGpuPriority) => Enum.GetNames<FrameGpuPriority>(),
        _ when enumType == typeof(DefenderGuardDecision) => Enum.GetNames<DefenderGuardDecision>(),
        _ when enumType == typeof(ClockEnvironmentAction) => Enum.GetNames<ClockEnvironmentAction>(),
        _ when enumType == typeof(ClockValueAction) => Enum.GetNames<ClockValueAction>(),
        _ when enumType == typeof(OptimalClockScanMode) => Enum.GetNames<OptimalClockScanMode>(),
        _ when enumType == typeof(RtssLimiterMode) => Enum.GetNames<RtssLimiterMode>(),
        _ when enumType == typeof(StartupItemScope) => Enum.GetNames<StartupItemScope>(),
        _ when enumType == typeof(StartupItemAction) => Enum.GetNames<StartupItemAction>(),
        _ when enumType == typeof(NvContainerTarget) => Enum.GetNames<NvContainerTarget>(),
        _ when enumType == typeof(ManualAsdStage) => Enum.GetNames<ManualAsdStage>(),
        _ when enumType == typeof(ShaderDriverState) => Enum.GetNames<ShaderDriverState>(),
        _ when enumType == typeof(ShaderGpuDetectionState) => Enum.GetNames<ShaderGpuDetectionState>(),
        _ when enumType == typeof(ShaderDiagLevel) => Enum.GetNames<ShaderDiagLevel>(),
        _ when enumType == typeof(ShaderCacheLayout) => Enum.GetNames<ShaderCacheLayout>(),
        _ when enumType == typeof(DeltaNFD.Services.TweakDb.BxState) => Enum.GetNames<DeltaNFD.Services.TweakDb.BxState>(),
        _ when enumType == typeof(AdvancedRisk) => Enum.GetNames<AdvancedRisk>(),
        _ when enumType == typeof(AdvancedCategory) => Enum.GetNames<AdvancedCategory>(),
        _ when enumType == typeof(AceVirtStatus) => Enum.GetNames<AceVirtStatus>(),
        _ when enumType == typeof(AceCoreCheckLevel) => Enum.GetNames<AceCoreCheckLevel>(),
        _ when enumType == typeof(Vc14Severity) => Enum.GetNames<Vc14Severity>(),
        _ => throw new NotSupportedException("MCP 参数枚举未在 AOT 映射表中登记：" + enumType.FullName),
    };

    private static void ValidateShape(JsonElement schema, JsonElement value, string path)
    {
        if (schema.TryGetProperty("anyOf", out var choices))
        {
            foreach (var child in choices.EnumerateArray())
            { try { ValidateShape(child, value, path); return; } catch (ArgumentException) { } }
            throw new ArgumentException(path + " 参数类型不符。");
        }
        var kind = schema.GetProperty("type").GetString();
        var valid = kind switch
        {
            "object" => value.ValueKind == JsonValueKind.Object,
            "array" => value.ValueKind == JsonValueKind.Array && value.GetArrayLength() <= 2000,
            "string" => value.ValueKind == JsonValueKind.String && value.GetString()!.Length <= 8192,
            "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "integer" => value.ValueKind == JsonValueKind.Number && (value.TryGetInt64(out _) || value.TryGetUInt64(out _)),
            "number" => value.ValueKind == JsonValueKind.Number,
            "null" => value.ValueKind == JsonValueKind.Null,
            _ => false,
        };
        if (!valid) throw new ArgumentException(path + " 参数类型或长度不符。");
        if (schema.TryGetProperty("enum", out var names) && !names.EnumerateArray().Any(x => x.GetString() == value.GetString()))
            throw new ArgumentException(path + " 枚举值不符，请使用目录中的名称。");
        if (kind == "object")
        {
            if (schema.TryGetProperty("required", out var required))
                foreach (var field in required.EnumerateArray())
                    if (!value.TryGetProperty(field.GetString()!, out _)) throw new ArgumentException(path + " 缺少显式参数：" + field.GetString());
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in value.EnumerateObject())
            {
                if (!seen.Add(property.Name) || !schema.GetProperty("properties").TryGetProperty(property.Name, out var child))
                    throw new ArgumentException(path + " 包含未知或重复字段：" + property.Name);
                ValidateShape(child, property.Value, path + "." + property.Name);
            }
        }
        if (kind == "array") foreach (var item in value.EnumerateArray()) ValidateShape(schema.GetProperty("items"), item, path + "[]");
    }
}

public sealed class AgentTweakArgs { public DeltaNFD.Services.SystemTweak? Tweak { get; set; } }
public sealed class AgentGroupArgs { public string GroupId { get; set; } = ""; }
