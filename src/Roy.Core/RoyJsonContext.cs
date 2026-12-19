using System.Text.Json.Serialization;
using Roy.Core.Config;
using Roy.Core.Discovery;
using Roy.Core.Status;
using Roy.Core.Sync;

namespace Roy.Core;

/// <summary>JSON без рефлексии — нужно для Native AOT и обрезки.</summary>
[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    ReadCommentHandling = System.Text.Json.JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(NodeConfig))]
[JsonSerializable(typeof(TrayTask))]
[JsonSerializable(typeof(TrayTaskState))]
[JsonSerializable(typeof(SaveResult))]
[JsonSerializable(typeof(LoginRequest))]
[JsonSerializable(typeof(WebInfo))]
[JsonSerializable(typeof(Roy.Core.Web.ServerDirs))]
[JsonSerializable(typeof(List<SyncFolder>))]
[JsonSerializable(typeof(AgentStatus))]
[JsonSerializable(typeof(FolderIndexData))]
[JsonSerializable(typeof(List<FolderSyncStatus>))]
[JsonSerializable(typeof(NodeHello))]
[JsonSerializable(typeof(List<PeerNodeStatus>))]
[JsonSerializable(typeof(List<FileVersionInfo>))]
[JsonSerializable(typeof(HistoryRestoreResult))]
[JsonSerializable(typeof(List<LocalFileItem>))]
[JsonSerializable(typeof(Roy.Core.Fleet.FleetSettings))]
[JsonSerializable(typeof(Roy.Core.Fleet.UpdateResult))]
[JsonSerializable(typeof(List<Roy.Core.Fleet.UpdateResult>))]
[JsonSerializable(typeof(PairJoinRequest))]
[JsonSerializable(typeof(PairJoinResponse))]
[JsonSerializable(typeof(PairSecret))]
[JsonSerializable(typeof(PairResult))]
public partial class RoyJsonContext : JsonSerializerContext;
