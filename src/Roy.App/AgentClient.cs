using System.Net.Http.Json;
using System.Text.Json.Serialization.Metadata;
using Roy.Core;
using Roy.Core.Config;
using Roy.Core.Discovery;
using Roy.Core.Status;
using Roy.Core.Sync;

namespace Roy.App;

/// <summary>Запросы окна к агенту на этом же компьютере.</summary>
public sealed class AgentClient(int port)
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private string Base => $"http://127.0.0.1:{port}/";

    private async Task<T?> GetAsync<T>(string path, JsonTypeInfo<T> type)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, Base + path);
        req.Headers.Add("X-Roy-Local", "1");
        using var resp = await Http.SendAsync(req);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadFromJsonAsync(type);
    }

    public Task<AgentStatus?> StatusAsync() => GetAsync("api/status", RoyJsonContext.Default.AgentStatus);
    public Task<List<PeerNodeStatus>?> PeersAsync() => GetAsync("api/status/peers", RoyJsonContext.Default.ListPeerNodeStatus);
    public Task<List<FolderSyncStatus>?> SyncAsync() => GetAsync("api/status/sync", RoyJsonContext.Default.ListFolderSyncStatus);
    public Task<NodeConfig?> ConfigAsync() => GetAsync("api/local/config", RoyJsonContext.Default.NodeConfig);
    public Task<List<LocalFileItem>?> ConflictsAsync() => GetAsync("api/local/conflicts", RoyJsonContext.Default.ListLocalFileItem);

    public Task<List<LocalFileItem>?> FilesAsync(string folder, string? q) =>
        GetAsync($"api/local/files/{Uri.EscapeDataString(folder)}?q={Uri.EscapeDataString(q ?? "")}", RoyJsonContext.Default.ListLocalFileItem);

    public Task<List<FileVersionInfo>?> HistoryAsync(string folder, string path) =>
        GetAsync($"api/local/history/{Uri.EscapeDataString(folder)}?path={Uri.EscapeDataString(path)}", RoyJsonContext.Default.ListFileVersionInfo);

    public Task<Roy.Core.Fleet.FleetSettings?> FleetAsync() => GetAsync("api/local/fleet", RoyJsonContext.Default.FleetSettings);

    /// <summary>Этап 7: отправить подписанное обновление выбранным узлам (через агента этого ПК).</summary>
    public async Task<List<Roy.Core.Fleet.UpdateResult>> PublishUpdateAsync(UpdateSigning.Package p, IEnumerable<string> targets)
    {
        var url = $"{Base}api/local/update?v={Uri.EscapeDataString(p.Version)}&sha={p.Sha256}&size={p.Size}" +
                  $"&sig={Uri.EscapeDataString(p.Signature)}&targets={Uri.EscapeDataString(string.Join(',', targets))}";
        using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new ByteArrayContent(p.Data) };
        req.Headers.Add("X-Roy-Local", "1");
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        using var resp = await UploadHttp.SendAsync(req, cts.Token);
        return await resp.Content.ReadFromJsonAsync(RoyJsonContext.Default.ListUpdateResult, cts.Token) ?? [];
    }

    public async Task<string> SshPublicKeyAsync()
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, Base + "api/local/ssh");
        req.Headers.Add("X-Roy-Local", "1");
        using var resp = await Http.SendAsync(req);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadAsStringAsync()).Trim();
    }

    // ---------- подключение устройств по коду ----------

    private async Task<PairResult> PostPairAsync(string path)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, Base + path);
        req.Headers.Add("X-Roy-Local", "1");
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        using var resp = await UploadHttp.SendAsync(req, cts.Token);
        return await resp.Content.ReadFromJsonAsync(RoyJsonContext.Default.PairResult, cts.Token)
               ?? new PairResult(false, $"ответ {(int)resp.StatusCode}");
    }

    public Task<PairResult> PairStartAsync() => PostPairAsync("api/local/pair/start");
    public Task<PairResult> PairJoinAsync(string code) => PostPairAsync($"api/local/pair/join?code={Uri.EscapeDataString(code)}");

    /// <summary>Передаёт агенту `tailscale status --json` (служба сама его получить не может).</summary>
    public async Task PushTailscaleAsync(string json)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, Base + "api/local/tailscale") { Content = new StringContent(json) };
        req.Headers.Add("X-Roy-Local", "1");
        try { using var _ = await Http.SendAsync(req); } catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { }
    }

    public async Task PairCancelAsync()
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, Base + "api/local/pair/cancel");
        req.Headers.Add("X-Roy-Local", "1");
        try { using var _ = await Http.SendAsync(req); } catch (HttpRequestException) { }
    }

    private static readonly HttpClient UploadHttp = new() { Timeout = Timeout.InfiniteTimeSpan };

    public async Task<HistoryRestoreResult> RestoreAsync(string folder, string path, string version, string? node)
    {
        var url = $"{Base}api/local/history/{Uri.EscapeDataString(folder)}/restore?path={Uri.EscapeDataString(path)}" +
                  $"&v={Uri.EscapeDataString(version)}" + (node is null ? "" : $"&node={Uri.EscapeDataString(node)}");
        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        req.Headers.Add("X-Roy-Local", "1");
        using var resp = await Http.SendAsync(req);
        try
        {
            return await resp.Content.ReadFromJsonAsync(RoyJsonContext.Default.HistoryRestoreResult)
                   ?? new HistoryRestoreResult(false, $"ответ {(int)resp.StatusCode}");
        }
        catch { return new HistoryRestoreResult(false, $"ответ {(int)resp.StatusCode}"); }
    }
}
