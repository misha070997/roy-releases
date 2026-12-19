using System.Text;
using System.Text.Json;
using Roy.Core;
using Roy.Core.Config;
using Roy.Core.Status;
using Roy.Core.Web;

namespace Roy.Agent;

/// <summary>
/// Веб-окно на сервере: открывается с других устройств по IP, вход по логину и паролю.
/// Включено, только если в config.json есть webPasswordHash (его задаёт команда setup). На Windows окно остаётся локальным.
/// </summary>
public sealed class WebAccess(NodeConfig cfg, ILogger<WebAccess> log)
{
    private const string Cookie = "roy_session";
    private readonly LoginLimiter _limiter = new();
    private readonly SemaphoreSlim _checking = new(1, 1);

    public bool Enabled => !string.IsNullOrEmpty(cfg.WebPasswordHash);

    /// <summary>Папка сервера, доступная контейнеру. Null — выбор папок через значок в трее (Windows).</summary>
    public static string? DataRoot => OperatingSystem.IsWindows() ? null
        : Environment.GetEnvironmentVariable("ROY_DATA") is { Length: > 0 } d ? d : "/data";

    public static bool AddressAllowed(HttpContext ctx) => WebAuth.IsPrivateAddress(ctx.Connection.RemoteIpAddress);

    /// <summary>Вошёл ли пользователь. Заголовок X-Roy-Local чужая страница послать не может — защита от CSRF.</summary>
    public bool Authorized(HttpContext ctx) => Enabled && AddressAllowed(ctx) && ctx.Request.Headers.ContainsKey("X-Roy-Local") &&
        WebAuth.CheckSession(ctx.Request.Cookies[Cookie], cfg.WebUser, cfg.WebPasswordHash, DateTimeOffset.UtcNow);

    public async Task LoginAsync(HttpContext ctx)
    {
        if (!Enabled || !AddressAllowed(ctx) || !ctx.Request.Headers.ContainsKey("X-Roy-Local"))
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        var ip = ctx.Connection.RemoteIpAddress!.ToString();
        LoginRequest? req = null;
        try
        {
            if (ctx.Request.ContentLength is > 0 and <= 4096)
                req = await JsonSerializer.DeserializeAsync(ctx.Request.Body, RoyJsonContext.Default.LoginRequest, ctx.RequestAborted);
        }
        catch (JsonException) { }

        SaveResult result;
        // По одной проверке за раз: хеш пароля считается долго, и параллельные попытки не должны обойти паузу
        await _checking.WaitAsync(ctx.RequestAborted);
        try
        {
            var now = DateTimeOffset.UtcNow;
            if (_limiter.Wait(ip, now) is { Ticks: > 0 } wait)
                result = new SaveResult(false, $"Слишком много попыток. Подождите {Math.Ceiling(wait.TotalSeconds)} с.");
            else
            {
                var passOk = WebAuth.VerifyPassword(req?.Password ?? "", cfg.WebPasswordHash);
                var userOk = string.Equals(req?.User?.Trim(), cfg.WebUser, StringComparison.OrdinalIgnoreCase);
                if (passOk && userOk)
                {
                    _limiter.Success(ip);
                    ctx.Response.Cookies.Append(Cookie, WebAuth.NewSession(cfg.WebUser, cfg.WebPasswordHash, now), new CookieOptions
                    {
                        HttpOnly = true, SameSite = SameSiteMode.Strict, Secure = ctx.Request.IsHttps, Path = "/",
                        MaxAge = WebAuth.SessionLife, IsEssential = true,
                    });
                    log.LogInformation("Вход в веб-окно с {Ip}", ip);
                    result = new SaveResult(true, "");
                }
                else
                {
                    _limiter.Fail(ip, now);
                    log.LogWarning("Неверный логин или пароль веб-окна с {Ip}", ip);
                    result = new SaveResult(false, "Неверный логин или пароль.");
                }
            }
        }
        finally { _checking.Release(); }
        await Results.Json(result, RoyJsonContext.Default.SaveResult).ExecuteAsync(ctx);
    }

    public static void Map(WebApplication app)
    {
        app.MapPost("/api/local/logout", (HttpContext ctx) => { ctx.Response.Cookies.Delete(Cookie); return Results.Ok(); });
        app.MapGet("/api/local/web", (WebAccess w) =>
            Results.Json(new WebInfo(DataRoot is not null, w.Enabled, DataRoot ?? ""), RoyJsonContext.Default.WebInfo));
        app.MapGet("/api/local/dirs", (string? path) =>
            DataRoot is { } root && ServerFolders.List(root, path) is { } d ? Results.Json(d, RoyJsonContext.Default.ServerDirs) : Results.NotFound());
        app.MapPost("/api/local/dirs", (string parent, string name) =>
        {
            if (DataRoot is not { } root) return Results.NotFound();
            try
            {
                return ServerFolders.Create(root, parent, name) is { } p
                    ? Results.Json(new SaveResult(true, p), RoyJsonContext.Default.SaveResult)
                    : Results.Json(new SaveResult(false, "Недопустимое имя папки."), RoyJsonContext.Default.SaveResult);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Results.Json(new SaveResult(false, "Нет прав на создание папки здесь."), RoyJsonContext.Default.SaveResult);
            }
        });
    }

    /// <summary>
    /// Roy.Agent setup — первая настройка сервера (её вызывает install.sh). Читает из stdin построчно:
    /// логин, пароль, ключ сети (пусто — оставить или создать новый), имя узла (пусто — не менять).
    /// Через stdin, а не аргументы: аргументы видны другим пользователям сервера.
    /// </summary>
    public static int Setup(string configPath)
    {
        using var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        string Line() => (input.ReadLine() ?? "").TrimEnd('\r');
        var user = Line().Trim();
        var password = Line();
        var key = Line().Trim().ToLowerInvariant();
        var name = Line().Trim();

        var isNew = !File.Exists(configPath);
        if (user.Length is 0 or > 64) return Fail("логин: от 1 до 64 символов");
        if (password.Length is < WebAuth.MinPassword or > WebAuth.MaxPassword) return Fail($"пароль: от {WebAuth.MinPassword} символов");
        if (key.Length > 0 && (key.Length < 32 || !key.All(Uri.IsHexDigit))) return Fail("ключ сети: 64 символа 0-9 и a-f, скопируйте его в Roy → Настройки → Ключ сети");

        NodeConfig c;
        try { c = ConfigLoader.LoadOrCreate(configPath); }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { return Fail("config.json: " + ex.Message); }
        if (isNew) c.NodeRole = NodeRoles.Archive;
        if (key.Length > 0) c.NetworkKey = key;
        if (name.Length > 0) c.NodeName = name;
        c.WebUser = user;
        c.WebPasswordHash = WebAuth.HashPassword(password);
        var errors = ConfigLoader.Validate(c);
        if (errors.Count > 0) return Fail(string.Join("; ", errors));
        ConfigLoader.Save(configPath, c);
        Console.WriteLine("Настройки записаны");
        return 0;

        static int Fail(string text) { Console.Error.WriteLine("Ошибка: " + text); return 2; }
    }
}
