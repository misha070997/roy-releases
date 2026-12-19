using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Roy.Agent;
using Roy.Core;
using Microsoft.AspNetCore.Http.Features;
using Roy.Core.Config;
using Roy.Core.Discovery;
using Roy.Core.Fleet;
using Roy.Core.Logging;
using Roy.Core.Status;
using Roy.Core.Sync;

// Агент: служба Windows или контейнер. Читает config.json, пишет лог,
// отдаёт /api/status и синхронизирует папки с узлами из peers (этап 1).

var configPath = ConfigLoader.ResolveConfigPath(args);
if (args is ["setup", ..]) return WebAccess.Setup(configPath);
var config = ConfigLoader.LoadOrCreate(configPath);
var logDir = ConfigLoader.ResolveLogDirectory(config, configPath);
var startedAt = DateTimeOffset.Now;

// Этап 7: общие настройки сети поверх config.json (только с верной подписью ключом этой сети).
var stateDir = ConfigLoader.ResolveStateDirectory(configPath);
var fleetNow = FleetStore.Load(stateDir);
if (fleetNow is not null && !FleetStore.Verify(fleetNow, config.NetworkKey)) fleetNow = null;
if (fleetNow is not null) FleetStore.ApplyTo(fleetNow, config);

var configErrors = ConfigLoader.Validate(config);
if (configErrors.Count > 0)
{
    using var bootLog = new FileLoggerProvider(logDir);
    var l = bootLog.CreateLogger("Roy.Agent.Startup");
    foreach (var e in configErrors) l.LogError("Ошибка в {Path}: {Error}", configPath, e);
    foreach (var e in configErrors) Console.Error.WriteLine($"Ошибка в {configPath}: {e}");
    return 1;
}

var builder = WebApplication.CreateSlimBuilder(args);

builder.Services.AddWindowsService(o => o.ServiceName = "Roy");
builder.Logging.AddProvider(new FileLoggerProvider(logDir));
builder.WebHost.UseUrls($"http://{config.ListenAddress}:{config.Port}");
builder.Services.ConfigureHttpJsonOptions(o =>
    o.SerializerOptions.TypeInfoResolverChain.Insert(0, RoyJsonContext.Default));

builder.Services.AddSingleton(config);
builder.Services.AddSingleton<TailscaleMonitor>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<TailscaleMonitor>());
builder.Services.AddSingleton(new StatePaths(stateDir));
builder.Services.AddSingleton(new FleetState(fleetNow));
builder.Services.AddSingleton<Restarter>();
builder.Services.AddSingleton<UpdateService>();
builder.Services.AddHostedService<FleetService>();
builder.Services.AddSingleton<PeerDirectory>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<PeerDirectory>());
builder.Services.AddSingleton(new ConfigPath(configPath));
builder.Services.AddSingleton<PairService>();
builder.Services.AddSingleton<TrayQueue>();
builder.Services.AddSingleton<WebAccess>();
builder.Services.AddSingleton<SyncService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<SyncService>());

var app = builder.Build();
var log = app.Logger;

// Доступ: статус (/api/status...) с этого же компьютера — свободно (окно в трее).
// Всё остальное, в том числе файлы, — только с заголовком X-Roy-Key = ключ сети, даже локально.
var keyBytes = Encoding.UTF8.GetBytes(config.NetworkKey);
var web = app.Services.GetRequiredService<WebAccess>();
app.Use(async (ctx, next) =>
{
    var ip = ctx.Connection.RemoteIpAddress;
    var loopback = ip is not null && IPAddress.IsLoopback(ip);
    // С паролем вход нужен и отсюда: прокси на этом же сервере (nginx, Tailscale Funnel) тоже приходит с 127.0.0.1
    if (loopback && !web.Enabled && ctx.Request.Path.StartsWithSegments("/api/status"))
    {
        await next();
        return;
    }

    // Окно сервера: вход по паролю, с устройств своей сети (локальная сеть, Tailscale)
    if (web.Enabled)
    {
        if (ctx.Request.Path.Equals("/api/web/login") && HttpMethods.IsPost(ctx.Request.Method))
        {
            await web.LoginAsync(ctx);
            return;
        }
        if (ctx.Request.Path.StartsWithSegments("/api/local"))
        {
            if (web.Authorized(ctx)) await next();
            else ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }
        if (ctx.Request.Path.StartsWithSegments("/api/status") && web.Authorized(ctx))
        {
            await next();
            return;
        }
    }

    // Веб-окно Roy: страница — только с этого компьютера и по адресу 127.0.0.1/localhost
    if (HttpMethods.IsGet(ctx.Request.Method) && LocalUi.IsAsset(ctx.Request.Path.Value ?? "/"))
    {
        var h = ctx.Request.Host.Host;
        if ((web.Enabled ? WebAccess.AddressAllowed(ctx) : loopback && h is "127.0.0.1" or "localhost") && LocalUi.Asset(ctx.Request.Path.Value ?? "/") is { } asset)
        {
            ctx.Response.ContentType = asset.Type;
            ctx.Response.Headers.CacheControl = "no-cache";
            ctx.Response.Headers["X-Frame-Options"] = "DENY";
            ctx.Response.Headers["Content-Security-Policy"] = "default-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; frame-ancestors 'none'";
            await ctx.Response.Body.WriteAsync(asset.Data);
        }
        else ctx.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }

    // Этап 6: команды окна. Только с этого компьютера, только с Host = 127.0.0.1/localhost (защита от DNS rebinding)
    // и с заголовком X-Roy-Local (браузер не пошлёт его чужой странице без CORS — защита от CSRF).
    if (ctx.Request.Path.StartsWithSegments("/api/local"))
    {
        var host = ctx.Request.Host.Host;
        if (loopback && host is "127.0.0.1" or "localhost" or "[::1]" or "::1" && ctx.Request.Headers.ContainsKey("X-Roy-Local"))
            await next();
        else
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }

    // Подключение нового устройства по коду: у него ещё нет ключа сети, проверка — кодом (PairService)
    if (ctx.Request.Path.Equals("/api/pair/join") && HttpMethods.IsPost(ctx.Request.Method))
    {
        await next();
        return;
    }

    // Узлы подписывают запросы (ключ по сети не идёт). X-Roy-Key оставлен для ручной проверки через curl.
    if (ctx.Request.Headers.TryGetValue(RoyAuth.Header, out var sig) &&
        ctx.Features.Get<IHttpRequestFeature>()?.RawTarget is { } target &&
        RoyAuth.VerifyRequest(config.NetworkKey, sig.ToString(), ctx.Request.Method, target))
    {
        await next();
        return;
    }

    if (ctx.Request.Headers.TryGetValue("X-Roy-Key", out var key) &&
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(key.ToString()), keyBytes))
    {
        await next();
        return;
    }

    ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
});

app.MapGet("/api/status", (NodeConfig c, TailscaleMonitor ts) =>
    StatusBuilder.Build(c, startedAt, ts.Current));

app.MapGet("/api/status/sync", (SyncService s) => s.GetStatus());
app.MapGet("/api/status/peers", (PeerDirectory d) => d.GetStatus());

// Этап 5: пересылка запросов узлу, которого спрашивающий не видит напрямую.
app.MapMethods("/relay/{node}/{**rest}", ["GET", "POST"], (HttpContext ctx, string node, PeerDirectory d) => d.RelayAsync(ctx, node));

app.MapGet("/api/hello", (string? nonce, PeerDirectory d) =>
    nonce is { Length: >= 16 and <= 64 } ? Results.Json(d.Hello(nonce), RoyJsonContext.Default.NodeHello) : Results.BadRequest());

app.MapGet("/api/sync/{id}/index", (string id, SyncService s) =>
    s.Find(id) is { } f
        ? Results.Json(SyncService.SharedIndex(f), RoyJsonContext.Default.FolderIndexData)
        : Results.NotFound());

app.MapGet("/api/sync/{id}/file", (HttpContext ctx, string id, SyncService s) => s.ServeBlockAsync(ctx, id));

// Этап 4: история. Список версий на этом узле, на всех узлах, блоки версии, восстановление.
app.MapGet("/api/history/{id}", (string id, string? path, SyncService s) => s.ListHistory(id, path));
app.MapGet("/api/history/{id}/all", (string id, string path, SyncService s, CancellationToken ct) =>
    s.ListHistoryEverywhereAsync(id, path, ct));
app.MapGet("/api/history/{id}/file", (HttpContext ctx, string id, SyncService s) => s.ServeHistoryBlockAsync(ctx, id));
app.MapPost("/api/history/{id}/restore", (string id, string path, string v, string? node, SyncService s, CancellationToken ct) =>
    s.RestoreAsync(id, path, v, node, ct));

// Этап 6: окно программы (только этот компьютер, см. проверку выше). Ключ сети окну не отдаётся.
app.MapGet("/api/local/config", (NodeConfig c) =>
{
    var copy = JsonSerializer.Deserialize(JsonSerializer.Serialize(c, RoyJsonContext.Default.NodeConfig), RoyJsonContext.Default.NodeConfig)!;
    copy.NetworkKey = "";
    copy.WebPasswordHash = "";
    return Results.Json(copy, RoyJsonContext.Default.NodeConfig);
});
app.MapGet("/api/local/files/{id}", (string id, string? q, SyncService s) => s.LocalFiles(id, q));
app.MapGet("/api/local/conflicts", (SyncService s) => Results.Json(s.LocalConflicts(), RoyJsonContext.Default.ListLocalFileItem));
app.MapGet("/api/local/history/{id}", (string id, string path, SyncService s, CancellationToken ct) =>
    s.ListHistoryEverywhereAsync(id, path, ct));
app.MapPost("/api/local/history/{id}/restore", (string id, string path, string v, string? node, SyncService s, CancellationToken ct) =>
    s.RestoreAsync(id, path, v, node, ct));

// Этап 7: общие настройки и обновления.
app.MapGet("/api/fleet", (FleetState f) =>
    f.Current is { } s ? Results.Json(s, RoyJsonContext.Default.FleetSettings) : Results.NotFound());
app.MapPost("/api/update/offer", (string v, string sha, long size, string sig, string from, UpdateService u) =>
    Results.Json(u.Offer(v, sha, size, sig, from), RoyJsonContext.Default.UpdateResult));
app.MapGet("/api/update/package/{sha}", (string sha, long offset, UpdateService u, CancellationToken ct) =>
    u.ServePackageAsync(sha, offset, ct));

app.MapGet("/api/local/fleet", (FleetState f) =>
{
    var s = f.Current is null ? new FleetSettings() : JsonSerializer.Deserialize(
        JsonSerializer.Serialize(f.Current, RoyJsonContext.Default.FleetSettings), RoyJsonContext.Default.FleetSettings)!;
    s.Sig = "";
    return Results.Json(s, RoyJsonContext.Default.FleetSettings);
});
app.MapPost("/api/local/update", (HttpContext ctx, string v, string sha, long size, string sig, string targets, UpdateService u) =>
    u.PublishAsync(ctx, v, sha, size, sig, targets));

// SSH: открытый ключ сети (окно сверяет с файлом ключа у пользователя). Закрытый ключ окну не отдаётся.
app.MapGet("/api/local/ssh", (NodeConfig c) =>
{
    using var k = SshKeys.FromNetworkKey(c.NetworkKey);
    return Results.Text(SshKeys.PublicLine(k));
});

// Подключение устройств по коду
app.MapPost("/api/pair/join", (PairJoinRequest req, PairService p) => p.Join(req));
app.MapPost("/api/local/pair/start", (PairService p) => Results.Json(p.Start(), RoyJsonContext.Default.PairResult));
app.MapPost("/api/local/tailscale", async (HttpContext ctx, TailscaleMonitor ts) =>
{
    using var r = new StreamReader(ctx.Request.Body);
    var body = await r.ReadToEndAsync();
    if (body.Length > 4_000_000) return Results.BadRequest();
    ts.Push(Roy.Core.Tailscale.TailscaleProbe.ParsePeers(body));
    return Results.Ok();
});
app.MapPost("/api/local/pair/cancel", (PairService p) => { p.Cancel(); return Results.Ok(); });
app.MapPost("/api/local/pair/join", async (string code, PairService p, CancellationToken ct) =>
    Results.Json(await p.JoinAsync(code, ct), RoyJsonContext.Default.PairResult));

LocalUi.Map(app);
WebAccess.Map(app);

app.Services.GetRequiredService<UpdateService>().Cleanup();

app.Lifetime.ApplicationStarted.Register(() =>
{
    if (fleetNow is not null)
        log.LogInformation("Общие настройки сети №{V} (изменил {By})", fleetNow.Version, fleetNow.By);
    log.LogInformation("Roy запущен: узел {Node}, роль {Role}, порт {Port}, передача {Transport}, учётки {Accounts}",
        config.NodeName, config.NodeRole, config.Port, config.TransportMode, config.AccountMode);
    log.LogInformation("Конфиг: {Path}", configPath);
    if (web.Enabled) log.LogInformation("Веб-окно: http://<IP этого сервера>:{Port} (вход по паролю, только из локальной сети и Tailscale)", config.Port);
    foreach (var f in config.Folders)
    {
        var p = ConfigLoader.ExpandPath(f.Path);
        log.LogInformation("Папка {Id}: {Path} ({State})", f.Id, p, Directory.Exists(p) ? "есть" : "НЕ НАЙДЕНА");
    }
    log.LogInformation("Поиск узлов: Tailscale {Ts}, локальная сеть {Lan}, вручную: {Peers}",
        config.TailscalePeers ? "да" : "нет", config.LanDiscovery ? "да" : "нет",
        config.Peers.Count == 0 ? "нет" : string.Join(", ", config.Peers));
});
app.Lifetime.ApplicationStopping.Register(() => log.LogInformation("Roy остановлен"));

app.Run();
return Environment.ExitCode; // этап 7: 3 = перезапуск (применить настройки или обновление)
