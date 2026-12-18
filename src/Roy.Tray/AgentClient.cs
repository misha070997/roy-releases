using System.Net.Http.Json;
using Roy.Core;
using Roy.Core.Config;
using Roy.Core.Discovery;
using Roy.Core.Status;
using Roy.Core.Sync;

namespace Roy.Tray;

/// <summary>Запросы значка в трее к службе на этом компьютере.</summary>
public sealed class AgentClient(int port)
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(40) };
    private static readonly HttpClient UploadHttp = new() { Timeout = Timeout.InfiniteTimeSpan };
    public string Base => $"http://127.0.0.1:{port}/";

    public static int LoadPort()
    {
        try
        {
            var path = ConfigLoader.ResolveConfigPath([]);
            return File.Exists(path) ? ConfigLoader.LoadOrCreate(path).Port : new NodeConfig().Port;
        }
        catch { return new NodeConfig().Port; }
    }

    private HttpRequestMessage Req(HttpMethod m, string path, HttpContent? body = null)
    {
        var r = new HttpRequestMessage(m, Base + path) { Content = body };
        r.Headers.Add("X-Roy-Local", "1");
        return r;
    }

    public async Task<AgentStatus?> StatusAsync()
    {
        using var resp = await Http.SendAsync(Req(HttpMethod.Get, "api/status"));
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadFromJsonAsync(RoyJsonContext.Default.AgentStatus);
    }

    public async Task<List<FolderSyncStatus>> SyncAsync()
    {
        using var resp = await Http.SendAsync(Req(HttpMethod.Get, "api/status/sync"));
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadFromJsonAsync(RoyJsonContext.Default.ListFolderSyncStatus) ?? [];
    }

    public async Task<List<PeerNodeStatus>> PeersAsync()
    {
        using var resp = await Http.SendAsync(Req(HttpMethod.Get, "api/status/peers"));
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadFromJsonAsync(RoyJsonContext.Default.ListPeerNodeStatus) ?? [];
    }

    /// <summary>Ждёт задачу от веб-окна (до 25 с). Null — задач нет.</summary>
    public async Task<TrayTask?> NextTaskAsync(CancellationToken ct)
    {
        using var resp = await Http.SendAsync(Req(HttpMethod.Get, "api/local/tasks/next"), ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NoContent) return null;
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadFromJsonAsync(RoyJsonContext.Default.TrayTask, ct);
    }

    public async Task CompleteAsync(string id, bool ok, string result)
    {
        try { using var _ = await Http.SendAsync(Req(HttpMethod.Post, $"api/local/tasks/{id}/done?ok={(ok ? "true" : "false")}", new StringContent(result))); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { }
    }

    public async Task RestartAgentAsync()
    {
        try { using var _ = await Http.SendAsync(Req(HttpMethod.Post, "api/local/restart")); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { }
    }

    public async Task PushTailscaleAsync(string json)
    {
        try { using var _ = await Http.SendAsync(Req(HttpMethod.Post, "api/local/tailscale", new StringContent(json))); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { }
    }

    public async Task<string> SshPublicKeyAsync()
    {
        using var resp = await Http.SendAsync(Req(HttpMethod.Get, "api/local/ssh"));
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadAsStringAsync()).Trim();
    }

    /// <summary>Отправить подписанное обновление выбранным узлам (через службу этого ПК).</summary>
    public async Task<List<Roy.Core.Fleet.UpdateResult>> PublishUpdateAsync(UpdateSigning.Package p, IEnumerable<string> targets)
    {
        var url = $"api/local/update?v={Uri.EscapeDataString(p.Version)}&sha={p.Sha256}&size={p.Size}" +
                  $"&sig={Uri.EscapeDataString(p.Signature)}&targets={Uri.EscapeDataString(string.Join(',', targets))}";
        using var req = Req(HttpMethod.Post, url, new ByteArrayContent(p.Data));
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        using var resp = await UploadHttp.SendAsync(req, cts.Token);
        return await resp.Content.ReadFromJsonAsync(RoyJsonContext.Default.ListUpdateResult, cts.Token) ?? [];
    }
}
