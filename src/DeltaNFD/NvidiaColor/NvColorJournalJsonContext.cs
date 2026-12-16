using System.Text.Json.Serialization;

namespace DeltaNFD.NvidiaColor;

[JsonSourceGenerationOptions(
    MaxDepth = 6,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(NvRecord))]
internal sealed partial class NvColorJournalJsonContext : JsonSerializerContext;
