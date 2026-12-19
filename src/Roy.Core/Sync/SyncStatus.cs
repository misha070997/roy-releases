namespace Roy.Core.Sync;

public sealed record FolderSyncStatus(
    string Id,
    string Path,
    bool Exists,
    int Files,
    DateTimeOffset? LastScan,
    int Conflicts,
    string History,
    List<PeerSyncStatus> Peers,
    List<string>? Busy = null,
    string? Warning = null,
    long HistoryBytes = 0);

public sealed record PeerSyncStatus(
    string Peer,
    bool Ok,
    DateTimeOffset? LastSuccess,
    int LastApplied,
    string? Error);
