using System.Net.Http.Json;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Http.Features;
using Roy.Core;
using Roy.Core.Config;
using Roy.Core.Discovery;
using Roy.Core.Fleet;

namespace Roy.Agent;

/// <summary>Общие настройки сети, действующие на этом узле (state/fleet.json).</summary>
public sealed class FleetState(FleetSettings? current)
{
    public FleetSettings? Current { get; } = current;
}

/// <summary>
/// Этап 7: перезапуск агента, чтобы применить новые общие настройки или новую версию.
/// Код выхода ≠ 0 — Windows перезапускает службу (действия при сбое), Docker — контейнер (restart: unless-stopped).
/// </summary>
public sealed class Restarter(IHostApplicationLifetime life, IHostLifetime hostLifetime, ILogger<Restarter> log)
{
    public const int RestartExitCode = 3;
    private int _requested;

    public void Request(string why, TimeSpan delay)
    {
        if (Interlocked.Exchange(ref _requested, 1) == 1) return;
        log.LogWarning("Перезапуск агента через {Sec} с: {Why}", (int)delay.TotalSeconds, why);
        _ = Task.Run(async () =>
        {
            await Task.Delay(delay);
            Environment.ExitCode = RestartExitCode;
            // Служба Windows: код выхода сообщается диспетчеру служб, тот перезапускает (sc failureflag 1).
            if (OperatingSystem.IsWindows() && hostLifetime is System.ServiceProcess.ServiceBase sb) sb.ExitCode = RestartExitCode;
            life.StopApplication();
        });
    }
}

/// <summary>Этап 7: узнаёт у соседей более новые общие настройки, проверяет подпись и применяет их.</summary>
public sealed class FleetService(NodeConfig cfg, StatePaths paths, FleetState fleet, PeerDirectory peers, Restarter restarter,
    ILogger<FleetService> log) : BackgroundService
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private readonly Dictionary<string, DateTimeOffset> _failed = new(StringComparer.Ordinal);

    public FleetSettings? Current => fleet.Current;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(15), ct); } catch (OperationCanceledException) { return; }
        while (!ct.IsCancellationRequested)
        {
            try { await CheckAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) { log.LogError(ex, "Общие настройки: ошибка"); }
            try { await Task.Delay(TimeSpan.FromSeconds(20), ct); } catch (OperationCanceledException) { break; }
        }
    }

    private async Task CheckAsync(CancellationToken ct)
    {
        var (myV, myBy) = fleet.Current is { } c ? (c.Version, c.By) : (0L, "");
        var best = peers.OnlineFleet()
            .Select(p => FleetSettings.TryParseStamp(p.Fleet, out var v, out var by) ? (p.Node, p.Address, V: v, By: by, Stamp: p.Fleet!) : default)
            .Where(p => p.Node is not null && FleetSettings.Newer(p.V, p.By, myV, myBy) &&
                        !(_failed.TryGetValue(p.Stamp, out var t) && DateTimeOffset.Now - t < TimeSpan.FromMinutes(10)))
            .OrderByDescending(p => p.V).ThenByDescending(p => p.By, StringComparer.Ordinal)
            .FirstOrDefault();
        if (best.Node is null) return;

        var url = new Uri(best.Address, "api/fleet");
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Add(RoyAuth.Header, RoyAuth.SignRequest(cfg.NetworkKey, "GET", url.PathAndQuery));
        FleetSettings? got;
        try
        {
            using var resp = await Http.SendAsync(req, ct);
            resp.EnsureSuccessStatusCode();
            got = await resp.Content.ReadFromJsonAsync(RoyJsonContext.Default.FleetSettings, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            log.LogDebug("Общие настройки от {Node} не получены: {Error}", best.Node, ex.Message);
            return;
        }

        var errors = got is null ? new List<string> { "пустой ответ" } : FleetStore.Validate(got);
        if (got is not null && !FleetStore.Verify(got, cfg.NetworkKey)) errors.Add("подпись не сходится");
        if (got is not null && !FleetSettings.Newer(got.Version, got.By, myV, myBy)) errors.Add("не новее текущих");
        if (errors.Count > 0)
        {
            _failed[best.Stamp] = DateTimeOffset.Now;
            log.LogWarning("Общие настройки от {Node} отклонены: {Errors}", best.Node, string.Join("; ", errors));
            return;
        }

        FleetStore.Save(paths.StateDir, got!);
        log.LogInformation("Получены общие настройки №{V} (изменил {By}) от {Node}", got!.Version, got.By, best.Node);
        restarter.Request("новые общие настройки", TimeSpan.FromSeconds(2));
    }
}

/// <summary>
/// Этап 7: раздача обновлений агента. Пакет подписан ключом администратора (ECDSA), узел проверяет подпись
/// своим updateKey, номер версии (только новее) и SHA-256, затем подменяет Roy.Agent.exe и перезапускается.
/// </summary>
public sealed class UpdateService(NodeConfig cfg, StatePaths paths, PeerDirectory peers, Restarter restarter,
    ILogger<UpdateService> log)
{
    private const int BlockSize = 4 * 1024 * 1024;
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(60) };
    public static readonly string MyVersion = typeof(UpdateService).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    private readonly Lock _lock = new();
    private string? _busy;

    private string Dir => Path.Combine(paths.StateDir, "updates");
    private string PackagePath(string sha) => Path.Combine(Dir, sha.ToLowerInvariant() + ".exe");

    /// <summary>Уборка после прошлого обновления.</summary>
    public void Cleanup()
    {
        try
        {
            if (Environment.ProcessPath is { } exe && File.Exists(exe + ".old")) File.Delete(exe + ".old");
            if (Directory.Exists(Dir))
                foreach (var f in Directory.EnumerateFiles(Dir))
                    if (DateTime.UtcNow - File.GetLastWriteTimeUtc(f) > TimeSpan.FromDays(2)) File.Delete(f);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static string? CanInstallHere()
    {
        if (!OperatingSystem.IsWindows()) return "это не Windows: сервер в Docker обновляется новым архивом roy-server";
        if (Environment.ProcessPath is not { } exe || !Path.GetFileName(exe).Equals("Roy.Agent.exe", StringComparison.OrdinalIgnoreCase))
            return "агент запущен не как Roy.Agent.exe";
        return null;
    }

    private string? Check(string v, string sha, long size, string sig)
    {
        if (string.IsNullOrWhiteSpace(cfg.UpdateKey)) return "на узле не задан ключ обновлений (Управление → Обновления)";
        if (CanInstallHere() is { } why) return why;
        if (!UpdatePackage.IsSha256(sha) || size <= 0 || size > UpdatePackage.MaxSize) return "неверные параметры пакета";
        if (!UpdatePackage.IsNewer(v, MyVersion)) return $"уже стоит версия {MyVersion}";
        if (!UpdatePackage.Verify(cfg.UpdateKey.Trim(), v, UpdatePackage.PlatformWindows, sha, size, sig))
            return "подпись не совпадает с ключом обновлений этого узла";
        return null;
    }

    // ---------- окно этого ПК: отправить обновление ----------

    public async Task<IResult> PublishAsync(HttpContext ctx, string v, string sha, long size, string sig, string targets)
    {
        if (Check(v, sha, size, sig) is { } bad && !(bad.StartsWith("уже стоит") || bad.StartsWith("это не Windows")))
            return Results.Json(new List<UpdateResult> { new(cfg.NodeName, false, bad) }, RoyJsonContext.Default.ListUpdateResult);

        if (ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } lim) lim.MaxRequestBodySize = UpdatePackage.MaxSize;
        Directory.CreateDirectory(Dir);
        var tmp = PackagePath(sha) + ".part";
        await using (var fs = File.Create(tmp))
            await ctx.Request.Body.CopyToAsync(fs, ctx.RequestAborted);
        if (!await VerifyFileAsync(tmp, sha, size, ctx.RequestAborted))
        {
            File.Delete(tmp);
            return Results.Json(new List<UpdateResult> { new(cfg.NodeName, false, "файл не совпал с подписанным") }, RoyJsonContext.Default.ListUpdateResult);
        }
        File.Move(tmp, PackagePath(sha), overwrite: true);

        var results = new List<UpdateResult>();
        var online = peers.Online();
        foreach (var t in targets.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (string.Equals(t, cfg.NodeName, StringComparison.OrdinalIgnoreCase))
            {
                var why = Check(v, sha, size, sig);
                if (why is null)
                {
                    // Сначала даём другим узлам скачать пакет с этого ПК, потом обновляемся сами.
                    _ = Task.Run(async () => { await Task.Delay(TimeSpan.FromMinutes(5)); Install(sha, v); });
                    results.Add(new(t, true, "обновится через 5 минут (сначала пакет скачают другие узлы)"));
                }
                else results.Add(new(t, false, why));
                continue;
            }
            var addr = online.FirstOrDefault(p => string.Equals(p.Node, t, StringComparison.OrdinalIgnoreCase)).Address;
            if (addr is null) { results.Add(new(t, false, "не на связи")); continue; }
            var url = new Uri(addr, $"api/update/offer?v={Uri.EscapeDataString(v)}&sha={sha}&size={size}" +
                                    $"&sig={Uri.EscapeDataString(sig)}&from={Uri.EscapeDataString(cfg.NodeName)}");
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, url);
                req.Headers.Add(RoyAuth.Header, RoyAuth.SignRequest(cfg.NetworkKey, "POST", url.PathAndQuery));
                using var resp = await Http.SendAsync(req, ctx.RequestAborted);
                results.Add(await resp.Content.ReadFromJsonAsync(RoyJsonContext.Default.UpdateResult, ctx.RequestAborted)
                            ?? new(t, false, $"ответ {(int)resp.StatusCode}"));
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
            {
                results.Add(new(t, false, $"нет ответа ({ex.Message})"));
            }
        }
        log.LogInformation("Обновление {V} отправлено: {Res}", v, string.Join("; ", results.Select(r => $"{r.Node}: {r.Message}")));
        return Results.Json(results, RoyJsonContext.Default.ListUpdateResult);
    }

    // ---------- другой узел предлагает обновление ----------

    public UpdateResult Offer(string v, string sha, long size, string sig, string from)
    {
        if (Check(v, sha, size, sig) is { } why)
        {
            log.LogWarning("Обновление {V} от {From} отклонено: {Why}", v, from, why);
            return new(cfg.NodeName, false, why);
        }
        lock (_lock)
        {
            if (_busy is not null) return new(cfg.NodeName, true, "уже скачивает обновление");
            _busy = sha;
        }
        log.LogInformation("Обновление {V} от {From}: скачиваю", v, from);
        _ = Task.Run(async () =>
        {
            try
            {
                if (await DownloadAsync(from, sha, size)) Install(sha, v);
            }
            catch (Exception ex) { log.LogError(ex, "Обновление {V}: ошибка", v); }
            finally { lock (_lock) _busy = null; }
        });
        return new(cfg.NodeName, true, "принято, скачивает и перезапустится");
    }

    private async Task<bool> DownloadAsync(string from, string sha, long size)
    {
        var addr = peers.Online().FirstOrDefault(p => string.Equals(p.Node, from, StringComparison.OrdinalIgnoreCase)).Address;
        if (addr is null) { log.LogWarning("Обновление: узел {From} пропал", from); return false; }
        Directory.CreateDirectory(Dir);
        var tmp = PackagePath(sha) + ".part";
        await using (var fs = File.Create(tmp))
        {
            while (fs.Length < size)
            {
                var url = new Uri(addr, $"api/update/package/{sha}?offset={fs.Length}");
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Add(RoyAuth.Header, RoyAuth.SignRequest(cfg.NetworkKey, "GET", url.PathAndQuery));
                using var resp = await Http.SendAsync(req);
                resp.EnsureSuccessStatusCode();
                var data = await resp.Content.ReadAsByteArrayAsync();
                if (data.Length == 0 || fs.Length + data.Length > size) throw new InvalidDataException("неверный размер пакета");
                await fs.WriteAsync(data);
            }
        }
        if (!await VerifyFileAsync(tmp, sha, size, default))
        {
            File.Delete(tmp);
            log.LogWarning("Обновление: SHA-256 не совпал, пакет удалён");
            return false;
        }
        File.Move(tmp, PackagePath(sha), overwrite: true);
        return true;
    }

    public async Task<IResult> ServePackageAsync(string sha, long offset, CancellationToken ct)
    {
        if (!UpdatePackage.IsSha256(sha)) return Results.BadRequest();
        var p = PackagePath(sha);
        if (!File.Exists(p)) return Results.NotFound();
        await using var fs = File.OpenRead(p);
        if (offset < 0 || offset >= fs.Length) return Results.BadRequest();
        fs.Seek(offset, SeekOrigin.Begin);
        var buf = new byte[(int)Math.Min(BlockSize, fs.Length - offset)];
        var n = await fs.ReadAtLeastAsync(buf, buf.Length, throwOnEndOfStream: false, ct);
        if (n < buf.Length) Array.Resize(ref buf, n);
        return Results.Bytes(buf, "application/octet-stream");
    }

    private static async Task<bool> VerifyFileAsync(string path, string sha, long size, CancellationToken ct)
    {
        await using var fs = File.OpenRead(path);
        if (fs.Length != size) return false;
        var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(fs, ct));
        return string.Equals(hash, sha, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Подмена exe: запущенный файл можно переименовать, новый кладётся на его место.</summary>
    private void Install(string sha, string v)
    {
        var exe = Environment.ProcessPath!;
        var old = exe + ".old";
        var next = exe + ".new";
        try
        {
            File.Copy(PackagePath(sha), next, overwrite: true);
            if (File.Exists(old)) File.Delete(old);
            File.Move(exe, old);
            try { File.Move(next, exe); }
            catch { File.Move(old, exe); throw; }
            log.LogInformation("Обновление {V} установлено ({Exe})", v, exe);
            restarter.Request($"обновление до {v}", TimeSpan.FromSeconds(2));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.LogError("Обновление {V} не установлено: {Error}. Нужны права на запись в папку агента " +
                         "(один раз сохраните настройки в окне Roy или перезапустите install-service.ps1).", v, ex.Message);
            try { File.Delete(next); } catch { }
        }
    }
}
