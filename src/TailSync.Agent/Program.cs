using System.Net;
using System.Security.Cryptography;
using System.Text;
using TailSync.Agent;
using TailSync.Core;
using TailSync.Core.Config;
using TailSync.Core.Logging;
using TailSync.Core.Status;

// Этап 0: агент стартует как служба Windows или в контейнере,
// читает/создаёт config.json, пишет лог и отдаёт /api/status.

var configPath = ConfigLoader.ResolveConfigPath(args);
var config = ConfigLoader.LoadOrCreate(configPath);
var logDir = ConfigLoader.ResolveLogDirectory(config, configPath);
var startedAt = DateTimeOffset.Now;

var configErrors = ConfigLoader.Validate(config);
if (configErrors.Count > 0)
{
    using var bootLog = new FileLoggerProvider(logDir);
    var l = bootLog.CreateLogger("TailSync.Agent.Startup");
    foreach (var e in configErrors) l.LogError("Ошибка в {Path}: {Error}", configPath, e);
    foreach (var e in configErrors) Console.Error.WriteLine($"Ошибка в {configPath}: {e}");
    return 1;
}

var builder = WebApplication.CreateSlimBuilder(args);

builder.Services.AddWindowsService(o => o.ServiceName = "TailSync");
builder.Logging.AddProvider(new FileLoggerProvider(logDir));
builder.WebHost.UseUrls($"http://{config.ListenAddress}:{config.Port}");
builder.Services.ConfigureHttpJsonOptions(o =>
    o.SerializerOptions.TypeInfoResolverChain.Insert(0, TailSyncJsonContext.Default));

builder.Services.AddSingleton(config);
builder.Services.AddSingleton<TailscaleMonitor>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<TailscaleMonitor>());

var app = builder.Build();
var log = app.Logger;

// Доступ: с этого же компьютера — свободно (окно в трее),
// с других узлов — только с заголовком X-TailSync-Key = ключ сети.
var keyBytes = Encoding.UTF8.GetBytes(config.NetworkKey);
app.Use(async (ctx, next) =>
{
    var ip = ctx.Connection.RemoteIpAddress;
    if (ip is not null && IPAddress.IsLoopback(ip))
    {
        await next();
        return;
    }

    if (ctx.Request.Headers.TryGetValue("X-TailSync-Key", out var key) &&
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(key.ToString()), keyBytes))
    {
        await next();
        return;
    }

    ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
});

app.MapGet("/api/status", (NodeConfig c, TailscaleMonitor ts) =>
    StatusBuilder.Build(c, startedAt, ts.Current));

app.Lifetime.ApplicationStarted.Register(() =>
{
    log.LogInformation("TailSync запущен: узел {Node}, роль {Role}, порт {Port}, передача {Transport}, учётки {Accounts}",
        config.NodeName, config.NodeRole, config.Port, config.TransportMode, config.AccountMode);
    log.LogInformation("Конфиг: {Path}", configPath);
    foreach (var f in config.Folders)
    {
        var p = ConfigLoader.ExpandPath(f.Path);
        log.LogInformation("Папка {Id}: {Path} ({State})", f.Id, p, Directory.Exists(p) ? "есть" : "НЕ НАЙДЕНА");
    }
});
app.Lifetime.ApplicationStopping.Register(() => log.LogInformation("TailSync остановлен"));

app.Run();
return 0;
