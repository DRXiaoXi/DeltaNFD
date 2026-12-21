using System.Runtime.CompilerServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using DeltaNFD.AgentBridge;
using DeltaNFD.Backends;
using DeltaNFD.DisplayNative;
using DeltaNFD.DisplayTools;
using DeltaNFD.Native;
using DeltaNFD.Services.Backends;
using DeltaNFD.Services.Plugins;
using DeltaNFD.Services.TweakDb;

namespace DeltaNFD.Services;

internal sealed record ColorFollowDigestPayload(string id, ushort[] values);

internal sealed record FactoryResetManifestEntry(string File, bool Exists, string Sha256);

internal sealed record ProcmanRulesResetFile(int SchemaVersion, ProcmanRuleEntry[] Rules);

internal sealed record LowFrameConfigStampPayload(
    int Schema,
    Dictionary<string, JsonElement> Fields,
    bool Enabled,
    Guid Revision,
    bool ScreenKnown,
    bool Registered,
    string Width,
    string Height,
    ReticleStyle? Reticle,
    bool ColorKnown,
    string? ColorLabel,
    string? ColorDigest,
    bool? ResolutionParticipation,
    bool? ReticleParticipation,
    bool? CalibrationParticipation,
    string Background,
    string? Rules);

internal sealed record BugFeedbackReportPayload(
    int schemaVersion,
    string requestId,
    DateTime createdUtc,
    string appVersion,
    string osVersion,
    string title,
    string area,
    string description,
    string contact,
    int logCount,
    List<string> notices);

internal sealed record BackendRecoveryDiagnosticPayload(
    string reportType,
    string appVersion,
    string osVersion,
    string module,
    string command,
    string phase,
    string request,
    string session,
    string evidenceFingerprint,
    string reason,
    bool? canAcknowledgeRecord,
    bool? canReadRecovery,
    bool? childrenAlive,
    bool? childrenUnknown,
    bool? stateReadComplete,
    string stateReadSummary,
    string[] availableRecoveryScopes,
    bool keepCurrentAllowedByPolicy,
    string error,
    string originalRecordSummary,
    string note);

internal sealed record BackendStaticBackupOutcome(string Module, string? Command, string Outcome, string Message);

internal sealed record BackendLateRestoreOutcome(string Outcome, Guid RequestId, BackendResult Result);

internal sealed record BackendDefenderCleanupOutcome(string Outcome, Guid SessionId);

internal sealed record BackendRecoveryArchiveOutcome(
    string Module,
    string Outcome,
    string Scope,
    string Message,
    DateTimeOffset VerifiedUtc,
    ReconcileSnapshot? Snapshot);

internal sealed record RuntimeCorruptOutcome(
    string Outcome,
    string Fingerprint,
    string? BootId,
    bool Repaired,
    DateTimeOffset Utc);

internal sealed record PluginReconnectPayload(string nonce, string hostVersion, int hostPid, string runId);

internal sealed record PluginTargetPayload(long generation, string executablePath, int pid, string startTimeUtcTicks);

internal sealed record PluginBackupIdsPayload(string[] backupIds);

internal sealed record McpServerEntryPayload(string command, string[] args);

internal sealed record McpServersConfigPayload(Dictionary<string, McpServerEntryPayload> mcpServers);

internal sealed record McpStatusPayload(
    string version,
    bool enabled,
    bool elevated,
    bool? deltaRunning,
    IReadOnlyList<string> pendingModules,
    bool frameActive,
    string message,
    int actions);

internal sealed record McpOptimizationItemPayload(
    string Name,
    string? Description,
    string? Risk,
    List<string> NoSupport,
    string? ValidationError);

internal sealed record McpOptimizationsCatalogPayload(
    BxSection[] sections,
    Dictionary<string, McpOptimizationItemPayload[]> items,
    BxServiceGroup[] serviceGroups,
    string[] deepTweaks);

internal sealed record McpFrameStatusPayload(bool active, CpuFrameStatusSnapshot? snapshot);

internal sealed record McpReviewResultPayload(IReadOnlyList<string> pendingModules);

internal sealed record DefenderPostApplyArgs(bool batchNotStarted);

internal sealed record RtssLocateArgs(string path, bool isExecutable);

internal sealed record SystemTweakArg(SystemTweak tweak);

internal sealed record AdvancedGroupArg(string groupId);

internal sealed record PowerPreserveRecoverArgs(string Scope, IReadOnlyList<FrameIncompletePowerBackup> Confirmed);

internal sealed record MhcArchivePayload(
    int Schema,
    string PreviousDigest,
    MhcRecord OriginalRecord,
    MhcSnapshot RetainedReading);

[JsonSourceGenerationOptions]
[JsonSerializable(typeof(AppSettings))]
[JsonSerializable(typeof(ColorFollowRule))]
[JsonSerializable(typeof(ColorFollowDigestPayload))]
[JsonSerializable(typeof(FrameDisplayReply))]
[JsonSerializable(typeof(ResolutionReceipt))]
[JsonSerializable(typeof(ScreenSettings))]
[JsonSerializable(typeof(ProcmanBackgroundConfig))]
[JsonSerializable(typeof(ProcmanRulesResetFile))]
[JsonSerializable(typeof(List<FactoryResetManifestEntry>))]
[JsonSerializable(typeof(LowFrameConfigStampPayload))]
[JsonSerializable(typeof(BugFeedbackReportPayload))]
[JsonSerializable(typeof(BackendRecoveryDiagnosticPayload))]
[JsonSerializable(typeof(BackendUnconfirmedStore.Evidence))]
[JsonSerializable(typeof(BackendStaticBackupOutcome))]
[JsonSerializable(typeof(BackendLateRestoreOutcome))]
[JsonSerializable(typeof(BackendDefenderCleanupOutcome))]
[JsonSerializable(typeof(BackendRecoveryArchiveOutcome))]
[JsonSerializable(typeof(RuntimeCorruptRecordReview.Checkpoint))]
[JsonSerializable(typeof(RuntimeCorruptOutcome))]
[JsonSerializable(typeof(List<PluginAuthorizationProof>))]
[JsonSerializable(typeof(List<PluginManagedRun>))]
[JsonSerializable(typeof(PluginReconnectPayload))]
[JsonSerializable(typeof(PluginTargetPayload))]
[JsonSerializable(typeof(PluginBackupIdsPayload))]
[JsonSerializable(typeof(List<GitHubReleaseSource.Release>))]
[JsonSerializable(typeof(UpdateManifest))]
[JsonSerializable(typeof(List<JsonElement>))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(Dictionary<string, JsonElement>))]
[JsonSerializable(typeof(McpServersConfigPayload))]
internal sealed partial class DeltaNfdDefaultJsonContext : JsonSerializerContext;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = false,
    NumberHandling = JsonNumberHandling.AllowReadingFromString,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(McpStatusPayload))]
[JsonSerializable(typeof(McpOptimizationsCatalogPayload))]
[JsonSerializable(typeof(McpFrameStatusPayload))]
[JsonSerializable(typeof(McpReviewResultPayload))]
[JsonSerializable(typeof(IReadOnlyList<NvSettingDef>))]
[JsonSerializable(typeof(NvSettingDef[]))]
[JsonSerializable(typeof(DefenderPostApplyArgs))]
[JsonSerializable(typeof(RtssLocateArgs))]
[JsonSerializable(typeof(SystemTweakArg))]
[JsonSerializable(typeof(AdvancedGroupArg))]
[JsonSerializable(typeof(PowerPreserveRecoverArgs))]
internal sealed partial class DeltaNfdWebJsonContext : JsonSerializerContext;

[JsonSourceGenerationOptions(
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    PropertyNameCaseInsensitive = true,
    NumberHandling = JsonNumberHandling.AllowReadingFromString)]
[JsonSerializable(typeof(UpdateConfig))]
[JsonSerializable(typeof(UpdateManifest))]
internal sealed partial class UpdateServiceJsonContext : JsonSerializerContext;

[JsonSourceGenerationOptions(
    MaxDepth = 12,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(MhcRecord))]
[JsonSerializable(typeof(MhcArchivePayload))]
internal sealed partial class MhcJournalJsonContext : JsonSerializerContext;

[JsonSourceGenerationOptions(
    MaxDepth = 8,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(SdrRecord))]
internal sealed partial class SdrJournalJsonContext : JsonSerializerContext;

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(List<PluginBackupEntry>))]
[JsonSerializable(typeof(List<PluginHandoffEntry>))]
[JsonSerializable(typeof(List<PluginIndexEntry>))]
internal sealed partial class PluginStoresJsonContext : JsonSerializerContext;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(PluginLogEntry))]
internal sealed partial class PluginDiagnosticsJsonContext : JsonSerializerContext;

internal static class DeltaNfdJsonRegistration
{
    private static int _registered;

    internal static readonly DeltaNfdDefaultJsonContext IndentedDefault = new(new JsonSerializerOptions
    {
        WriteIndented = true,
    });

    internal static readonly DeltaNfdDefaultJsonContext RelaxedIndented = new(new JsonSerializerOptions
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });

    internal static readonly MhcJournalJsonContext MhcJournal = new(new JsonSerializerOptions
    {
        MaxDepth = 12,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters =
        {
            new JsonStringEnumConverter<MhcPhase>(allowIntegerValues: false),
            new JsonStringEnumConverter<MhcOp>(allowIntegerValues: false),
        },
    });

    internal static readonly PluginStoresJsonContext PluginStores = new(new JsonSerializerOptions
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters =
        {
            new JsonStringEnumConverter<PluginBackupStatus>(allowIntegerValues: false),
            new JsonStringEnumConverter<PluginHandoffState>(allowIntegerValues: false),
            new JsonStringEnumConverter<PluginPackageState>(allowIntegerValues: false),
        },
    });

    [ModuleInitializer]
    internal static void EnsureRegistered()
    {
        if (Interlocked.Exchange(ref _registered, 1) != 0) return;
        SharedJsonRegistration.EnsureRegistered();
        AgentBridgeJsonRegistration.EnsureRegistered();
        BackendJson.RegisterResolver(DeltaNfdWebJsonContext.Default);
        BackendJson.RegisterDefaultResolver(DeltaNfdDefaultJsonContext.Default);
        AgentPipe.RegisterResolver(DeltaNfdWebJsonContext.Default);
    }
}
