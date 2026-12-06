using TailSync.Core.Config;
using TailSync.Core.Tailscale;

namespace TailSync.Core.Status;

public sealed record AgentStatus(
    string NodeName,
    string NodeRole,
    string Version,
    string Os,
    DateTimeOffset StartedAt,
    string TransportMode,
    string AccountMode,
    TailscaleInfo Tailscale,
    List<FolderStatus> Folders);

public sealed record FolderStatus(string Id, string ConfiguredPath, string ResolvedPath, bool Exists);

public static class StatusBuilder
{
    public static AgentStatus Build(NodeConfig config, DateTimeOffset startedAt, TailscaleInfo tailscale)
    {
        var folders = config.Folders
            .Select(f =>
            {
                var resolved = ConfigLoader.ExpandPath(f.Path);
                return new FolderStatus(f.Id, f.Path, resolved, Directory.Exists(resolved));
            })
            .ToList();

        return new AgentStatus(
            config.NodeName,
            config.NodeRole,
            typeof(StatusBuilder).Assembly.GetName().Version?.ToString(3) ?? "0.0.0",
            System.Runtime.InteropServices.RuntimeInformation.OSDescription,
            startedAt,
            config.TransportMode,
            config.AccountMode,
            tailscale,
            folders);
    }
}
