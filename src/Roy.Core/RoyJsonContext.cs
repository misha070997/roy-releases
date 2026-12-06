using System.Text.Json.Serialization;
using Roy.Core.Config;
using Roy.Core.Status;

namespace Roy.Core;

/// <summary>JSON без рефлексии — нужно для Native AOT и обрезки.</summary>
[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    ReadCommentHandling = System.Text.Json.JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(NodeConfig))]
[JsonSerializable(typeof(AgentStatus))]
public partial class RoyJsonContext : JsonSerializerContext;
