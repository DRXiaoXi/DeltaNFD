using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using DeltaNFD.Backends;

namespace DeltaNFD.Services;

[JsonSourceGenerationOptions]
[JsonSerializable(typeof(AppSettings))]
[JsonSerializable(typeof(ClockEnvironmentBackup))]
[JsonSerializable(typeof(DisplayInterruptBackup))]
[JsonSerializable(typeof(ManualAsdSession))]
[JsonSerializable(typeof(StartupItemOriginal))]
[JsonSerializable(typeof(StartupItemBackup))]
[JsonSerializable(typeof(List<RegistryValueBackup>))]
[JsonSerializable(typeof(RegistryValueBackup))]
public partial class SharedDefaultJsonContext : JsonSerializerContext
{
}

[JsonSourceGenerationOptions]
[JsonSerializable(typeof(GameVersionState))]
internal partial class GameVersionJsonContext : JsonSerializerContext
{
}

[JsonSourceGenerationOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(DisplayInterruptBackup))]
public partial class DisplayInterruptJsonContext : JsonSerializerContext
{
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(EmergencyPolicyEnvelope))]
[JsonSerializable(typeof(EmergencyPolicy))]
public partial class EmergencyPolicyJsonContext : JsonSerializerContext
{
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(OfflineModeState))]
public partial class OfflineModeJsonContext : JsonSerializerContext
{
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = false,
    NumberHandling = JsonNumberHandling.AllowReadingFromString,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(CpuTopology))]
[JsonSerializable(typeof(AppSettings))]
public partial class SharedWebJsonContext : JsonSerializerContext
{
}

public static class SharedJsonRegistration
{
    private static int _registered;
    public static void EnsureRegistered()
    {
        if (Interlocked.Exchange(ref _registered, 1) != 0) return;
        BackendJson.RegisterResolver(SharedWebJsonContext.Default);
        BackendJson.RegisterDefaultResolver(SharedDefaultJsonContext.Default);
        BackendJson.RegisterDefaultResolver(GameVersionJsonContext.Default);
    }

    internal static readonly SharedDefaultJsonContext Relaxed = new(new JsonSerializerOptions
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });

    internal static readonly SharedDefaultJsonContext RelaxedIndented = new(new JsonSerializerOptions
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });
}
