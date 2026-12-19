using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using System.Threading.Channels;
using Roy.Core;
using Roy.Core.Config;
using Roy.Core.Fleet;
using Roy.Core.Status;
using Roy.Core.Web;

namespace Roy.Agent;

/// <summary>Очередь задач для значка в трее (см. TrayTask).</summary>
public sealed class TrayQueue
{
    private readonly Channel<TrayTask> _pending = Channel.CreateUnbounded<TrayTask>();
    private readonly ConcurrentDictionary<string, TrayTaskState> _states = new();
    public DateTimeOffset LastPoll { get; private set; }

    public string Add(string kind, string arg)
    {
        var id = Guid.NewGuid().ToString("N")[..12];
        _states[id] = new TrayTaskState(false, false, "");
        _pending.Writer.TryWrite(new TrayTask(id, kind, arg));
        // Старые результаты не копим
        if (_states.Count > 200)
            foreach (var k in _states.Where(s => s.Value.Done).Select(s => s.Key).Take(100).ToList()) _states.TryRemove(k, out _);
        return id;
    }

    public async Task<TrayTask?> NextAsync(CancellationToken ct)
    {
        LastPoll = DateTimeOffset.Now;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(25));
        try { return await _pending.Reader.ReadAsync(cts.Token); }
        catch (OperationCanceledException) { return null; }
        finally { LastPoll = DateTimeOffset.Now; }
    }

    public void Complete(string id, bool ok, string result) => _states[id] = new TrayTaskState(true, ok, result);

    public TrayTaskState? Get(string id) => _states.TryGetValue(id, out var s) ? s : null;

    public bool TrayAlive => DateTimeOffset.Now - LastPoll < TimeSpan.FromSeconds(40);
}

/// <summary>
/// Веб-окно Roy: страница (из ресурсов сборки) и команды окна. Только с этого компьютера —
/// проверку адреса, Host и заголовка X-Roy-Local делает общий фильтр в Program.cs.
/// Настройки сохраняет сама служба (без запроса прав администратора — так решено для простоты).
/// </summary>
public static class LocalUi
{
    private static readonly Dictionary<string, string> Types = new(StringComparer.OrdinalIgnoreCase)
    {
        [".html"] = "text/html; charset=utf-8", [".js"] = "text/javascript; charset=utf-8",
        [".css"] = "text/css; charset=utf-8", [".svg"] = "image/svg+xml", [".png"] = "image/png", [".ico"] = "image/x-icon",
    };

    /// <summary>Файлы страницы: "/" → index.html, "/app.js" и т.п. Null — такого файла нет.</summary>
    public static (byte[] Data, string Type)? Asset(string path)
    {
        var name = path is "" or "/" ? "index.html" : path.TrimStart('/');
        if (name.Contains("..") || name.Contains('/') || name.Contains('\\')) return null;
        var ext = Path.GetExtension(name);
        if (!Types.TryGetValue(ext, out var type)) return null;
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("ui/" + name);
        if (s is null) return null;
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return (ms.ToArray(), type);
    }

    public static bool IsAsset(string path) => path is "" or "/" ||
        (path.Count(c => c == '/') == 1 && Types.ContainsKey(Path.GetExtension(path)));

    public static void Map(WebApplication app)
    {
        // ---------- задачи для трея ----------
        app.MapGet("/api/local/tasks/next", async (TrayQueue q, CancellationToken ct) =>
            await q.NextAsync(ct) is { } t ? Results.Json(t, RoyJsonContext.Default.TrayTask) : Results.NoContent());
        app.MapPost("/api/local/tasks/{id}/done", async (string id, bool ok, HttpContext ctx, TrayQueue q) =>
        {
            using var r = new StreamReader(ctx.Request.Body);
            q.Complete(id, ok, await r.ReadToEndAsync());
            return Results.Ok();
        });
        app.MapPost("/api/local/tasks", (string kind, string? arg, TrayQueue q) =>
            q.TrayAlive ? Results.Text(q.Add(kind, arg ?? "")) : Results.Problem("Значок Roy в трее не запущен", statusCode: 409));
        app.MapGet("/api/local/tasks/{id}", (string id, TrayQueue q) =>
            q.Get(id) is { } s ? Results.Json(s, RoyJsonContext.Default.TrayTaskState) : Results.NotFound());

        // ---------- настройки ----------
        app.MapGet("/api/local/key", (NodeConfig c) => Results.Text(c.NetworkKey));
        app.MapGet("/api/local/offered", (NodeConfig c, FleetState f) =>
            Results.Json(FleetStore.Offered(f.Current is { Version: > 0 } s ? s : null, c), RoyJsonContext.Default.ListSyncFolder));
        app.MapPost("/api/local/config", async (HttpContext ctx, ConfigPath cp, Restarter restarter) =>
        {
            NodeConfig? e;
            try { e = await JsonSerializer.DeserializeAsync(ctx.Request.Body, RoyJsonContext.Default.NodeConfig); }
            catch (JsonException ex) { return Results.Json(new SaveResult(false, ex.Message), RoyJsonContext.Default.SaveResult); }
            if (e is null) return Results.Json(new SaveResult(false, "пустые настройки"), RoyJsonContext.Default.SaveResult);
            var r = Apply(cp.Value, e);
            if (r.Ok) restarter.Request("настройки изменены в окне", TimeSpan.FromSeconds(1));
            return Results.Json(r, RoyJsonContext.Default.SaveResult);
        });
        app.MapPost("/api/local/restart", (Restarter restarter) =>
        {
            restarter.Request("запрос окна", TimeSpan.FromSeconds(1));
            return Results.Ok();
        });
    }

    /// <summary>Перенос из прежнего окна (ConfigApply): меняются только поля окна, общие настройки расходятся по сети.</summary>
    public static SaveResult Apply(string path, NodeConfig e)
    {
        try
        {
            var cur = ConfigLoader.LoadOrCreate(path);
            var stateDir = ConfigLoader.ResolveStateDirectory(path);
            var fleet = FleetStore.Load(stateDir);
            if (fleet is not null && !FleetStore.Verify(fleet, cur.NetworkKey)) fleet = null;
            var before = JsonSerializer.Deserialize(JsonSerializer.Serialize(cur, RoyJsonContext.Default.NodeConfig),
                RoyJsonContext.Default.NodeConfig)!;
            if (fleet is not null) FleetStore.ApplyTo(fleet, before);
            var keyChanged = !string.IsNullOrWhiteSpace(e.NetworkKey) &&
                             !string.Equals(e.NetworkKey.Trim(), cur.NetworkKey, StringComparison.OrdinalIgnoreCase);

            cur.NodeName = e.NodeName.Trim();
            cur.NodeRole = e.NodeRole;
            cur.Priority = e.Priority;
            cur.Folders = e.Folders.Select(f => new SyncFolder { Id = f.Id.Trim(), Path = f.Path.Trim(), HistoryLimitGb = f.HistoryLimitGb }).ToList();
            cur.Exclude = e.Exclude.Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
            cur.Peers = e.Peers.Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
            cur.Relay = e.Relay;
            cur.LanDiscovery = e.LanDiscovery;
            cur.TailscalePeers = e.TailscalePeers;
            cur.SyncIntervalSeconds = e.SyncIntervalSeconds;
            cur.HistoryDays = e.HistoryDays;
            cur.HistoryBufferHours = e.HistoryBufferHours;
            cur.UpdateKey = e.UpdateKey.Trim();
            // SshUser меняет только значок в трее после включения SSH (нужны права администратора)
            if (!string.IsNullOrWhiteSpace(e.NetworkKey)) cur.NetworkKey = e.NetworkKey.Trim().ToLowerInvariant();

            var errors = ConfigLoader.Validate(cur);
            if (cur.NodeName.Length == 0) errors.Add("Имя устройства не может быть пустым.");
            // Контейнер: папка вне подключённой пропала бы вместе с контейнером
            if (Environment.GetEnvironmentVariable("ROY_DATA") is { Length: > 0 } root && WebAccess.DataRoot is not null)
                foreach (var f in cur.Folders.Where(f => ServerFolders.Resolve(root, f.Path) is null))
                    errors.Add($"Папка «{f.Id}»: путь должен быть внутри {root}.");
            if (errors.Count > 0) return new SaveResult(false, string.Join("\n", errors));

            if (keyChanged)
            {
                try { File.Delete(FleetStore.PathIn(stateDir)); } catch (IOException) { }
            }
            else if (FleetStore.Next(fleet, before, cur, cur.NodeName) is { } next)
            {
                FleetStore.Sign(next, cur.NetworkKey);
                FleetStore.Save(stateDir, next);
            }

            ConfigLoader.Save(path, cur);
            return new SaveResult(true, "Сохранено");
        }
        catch (Exception ex) { return new SaveResult(false, ex.Message); }
    }
}
