using System.Text.Json.Serialization;
using TailSync.Core.Config;
using TailSync.Core.Status;

namespace TailSync.Core;

/// <summary>JSON без рефлексии — нужно для Native AOT и обрезки.</summary>
[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    ReadCommentHandling = System.Text.Json.JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(NodeConfig))]
[JsonSerializable(typeof(AgentStatus))]
public partial class TailSyncJsonContext : JsonSerializerContext;
