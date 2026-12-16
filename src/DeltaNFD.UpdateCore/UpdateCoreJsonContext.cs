using System.Text.Json.Serialization;

namespace DeltaNFD.Updates;

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true, WriteIndented = true)]
[JsonSerializable(typeof(FileUpdateManifest))]
[JsonSerializable(typeof(FileJournal))]
[JsonSerializable(typeof(FileFallbackIntent))]
[JsonSerializable(typeof(FileFallbackReady))]
[JsonSerializable(typeof(string))]
public sealed partial class UpdateCoreJsonContext : JsonSerializerContext;
