using System.Text.Json.Serialization;
using DeltaNFD.Services;
using DeltaNFD.Services.TweakDb;

namespace DeltaNFD.Inspection;

internal sealed record ClockEnvStatusFingerprint(ClockEnvironmentSystem system, string revision);

internal sealed record HpetDeviceIdentityFingerprint(
    string Id,
    string[] Hardware,
    string Class,
    string Service,
    string Driver);

internal sealed record GuardRegistryFingerprint(string Name, GuardRegistryValue Value);

internal sealed record PendulumGlobalFingerprint(
    bool supported,
    PendulumRegistryValue value,
    string bootId,
    PendulumGlobalRecord? record);

internal sealed record TimerRecoveryFingerprint(
    bool BcdReadable,
    string DynamicTick,
    string PlatformTick,
    string BootId,
    bool RecoveryIncomplete,
    bool PendingRestart);

internal sealed record Vc14ScanFingerprint(Vc14Entry[] Products, string Legacy);

[JsonSourceGenerationOptions]
[JsonSerializable(typeof(DpcPendulumJournal))]
[JsonSerializable(typeof(List<GpuSpoofWatchEntry>))]
[JsonSerializable(typeof(GuardProtectionState))]
[JsonSerializable(typeof(BxBackupFile))]
[JsonSerializable(typeof(PendulumGlobalRecord))]
[JsonSerializable(typeof(PendulumPreparationRecord))]
[JsonSerializable(typeof(TimerRecoveryRecord))]
[JsonSerializable(typeof(Vc14MsiStateDiagnostic))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(KeyValuePair<string, ClockEnvironmentInspection.ParsedBcd>[]))]
[JsonSerializable(typeof(ClockEnvStatusFingerprint))]
[JsonSerializable(typeof(HpetDeviceIdentityFingerprint))]
[JsonSerializable(typeof(GuardRegistryFingerprint))]
[JsonSerializable(typeof(PendulumGlobalFingerprint))]
[JsonSerializable(typeof(TimerRecoveryFingerprint))]
[JsonSerializable(typeof(Vc14ScanFingerprint))]
internal sealed partial class InspectionJsonContext : JsonSerializerContext;
