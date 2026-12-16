using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using DeltaNFD.Backends;

namespace DeltaNFD.AgentBridge;

public sealed record AgentPipeStatusArgs;
public sealed record AgentPipeSubmitArgs(string Action, Dictionary<string, JsonElement> Arguments, string RequestId);
public sealed record AgentPipeOperationArgs(string OperationId);

internal sealed record AgentCatalogEntry(string Name, string Module, string Description, string? ArgumentType);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(List<AgentCatalogEntry>))]
[JsonSerializable(typeof(AgentEndpoint))]
[JsonSerializable(typeof(AgentRequest))]
[JsonSerializable(typeof(AgentResponse))]
[JsonSerializable(typeof(AgentAction))]
[JsonSerializable(typeof(AgentAction[]))]
[JsonSerializable(typeof(IReadOnlyList<AgentAction>))]
[JsonSerializable(typeof(AgentOperation))]
[JsonSerializable(typeof(AgentPipeStatusArgs))]
[JsonSerializable(typeof(AgentPipeSubmitArgs))]
[JsonSerializable(typeof(AgentPipeOperationArgs))]
[JsonSerializable(typeof(Dictionary<string, JsonElement>))]
[JsonSerializable(typeof(JsonObject))]
[JsonSerializable(typeof(JsonElement))]
internal sealed partial class AgentPipeJsonContext : JsonSerializerContext;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = false,
    NumberHandling = JsonNumberHandling.AllowReadingFromString,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(AgentTweakArgs))]
[JsonSerializable(typeof(AgentGroupArgs))]
public sealed partial class AgentContractsJsonContext : JsonSerializerContext;

public static class AgentBridgeJsonRegistration
{
    private static int _registered;

    public static void EnsureRegistered()
    {
        if (Interlocked.Exchange(ref _registered, 1) != 0) return;
        BackendJson.RegisterResolver(AgentContractsJsonContext.Default);
    }
}
