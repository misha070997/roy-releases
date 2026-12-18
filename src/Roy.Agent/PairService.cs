using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Roy.Core;
using Roy.Core.Config;
using Roy.Core.Discovery;
using Roy.Core.Fleet;

namespace Roy.Agent;

/// <summary>
/// Подключение нового устройства по коду (вместо ручного копирования ключа сети).
/// Пригласить: окно получает код на 15 минут. Подключиться: агент стучится с кодом ко всем устройствам,
/// которые видит (Tailscale и локальная сеть), получает ключ сети, сохраняет его в config.json и перезапускается.
/// </summary>
public sealed class PairService(NodeConfig cfg, ConfigPath configPath, StatePaths paths, PeerDirectory peers,
    Restarter restarter, ILogger<PairService> log)
{
    private static readonly TimeSpan CodeLife = TimeSpan.FromMinutes(15);
    private const int MaxFailures = 10;
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };

    private readonly Lock _lock = new();
    private string? _code;
    private byte[]? _codeKey;
    private DateTimeOffset _expires;
    private int _failures;
    private readonly SemaphoreSlim _joining = new(1, 1);

    // ---------- приглашающее устройство ----------

    public PairResult Start()
    {
        var code = Pairing.NewCode();
        var key = Pairing.CodeKey(code);
        lock (_lock)
        {
            _code = code;
            _codeKey = key;
            _expires = DateTimeOffset.Now + CodeLife;
            _failures = 0;
        }
        log.LogInformation("Создан код подключения устройства (действует {Min} мин)", (int)CodeLife.TotalMinutes);
        return new PairResult(true, "Код создан", Pairing.Display(code), _expires);
    }

    public void Cancel()
    {
        lock (_lock) { _code = null; _codeKey = null; }
    }

    /// <summary>/api/pair/join — без ключа сети (у нового устройства его ещё нет), поэтому всё проверяется кодом.</summary>
    public IResult Join(PairJoinRequest req)
    {
        byte[] codeKey;
        lock (_lock)
        {
            if (_codeKey is null || DateTimeOffset.Now > _expires) return Results.NotFound();
            codeKey = _codeKey;
        }
        if (req.Node is not { Length: > 0 and <= 64 } || req.Pub is not { Length: > 0 and < 400 } || req.Mac is not { Length: 64 })
            return Results.BadRequest();

        if (!RoyAuth.FixedEquals(Pairing.Mac(codeKey, "join", req.Node, req.Pub), req.Mac))
        {
            lock (_lock)
            {
                if (++_failures >= MaxFailures)
                {
                    _code = null;
                    _codeKey = null;
                    log.LogWarning("Код подключения отменён: слишком много неверных попыток");
                }
            }
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        try
        {
            using var ecdh = Pairing.NewEcdh();
            var pub = Pairing.PublicKey(ecdh);
            var shared = Pairing.SharedKey(ecdh, req.Pub, codeKey, req.Pub, pub);
            var secret = new PairSecret(cfg.NetworkKey, cfg.UpdateKey);
            var (nonce, data) = Pairing.Encrypt(shared, JsonSerializer.SerializeToUtf8Bytes(secret, RoyJsonContext.Default.PairSecret));
            var resp = new PairJoinResponse(cfg.NodeName, pub, Pairing.Mac(codeKey, "host", cfg.NodeName, req.Pub, pub), nonce, data);
            lock (_lock) { _code = null; _codeKey = null; } // код одноразовый
            log.LogInformation("Устройство {Node} подключено к сети по коду", req.Node);
            return Results.Json(resp, RoyJsonContext.Default.PairJoinResponse);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return Results.BadRequest();
        }
    }

    // ---------- новое устройство ----------

    public async Task<PairResult> JoinAsync(string? input, CancellationToken ct)
    {
        if (Pairing.Normalize(input) is not { } code)
            return new PairResult(false, $"Код — {Pairing.CodeLength} букв и цифр, например K7M2-Q9XP.");
        if (!await _joining.WaitAsync(0, ct)) return new PairResult(false, "Подключение уже идёт.");
        try
        {
            var codeKey = Pairing.CodeKey(code);
            // Устройства появляются в течение ~10 с после запуска: пробуем несколько раз
            for (var attempt = 0; attempt < 4; attempt++)
            {
                var targets = peers.PairCandidates();
                foreach (var batch in targets.Chunk(16))
                {
                    var tasks = batch.Select(u => TryJoinAsync(u, codeKey, ct)).ToList();
                    foreach (var t in tasks)
                        if (await t is { } ok) return await ApplyAsync(ok);
                }
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            }
            return new PairResult(false,
                "Не нашёл устройство с этим кодом. Проверьте код и что на обоих устройствах включён Tailscale " +
                "или они в одной локальной сети, и что код на приглашающем устройстве ещё действует.");
        }
        finally { _joining.Release(); }
    }

    private sealed record Joined(string Node, PairSecret Secret);

    private async Task<Joined?> TryJoinAsync(Uri baseUri, byte[] codeKey, CancellationToken ct)
    {
        try
        {
            using var ecdh = Pairing.NewEcdh();
            var pub = Pairing.PublicKey(ecdh);
            var req = new PairJoinRequest(cfg.NodeName, pub, Pairing.Mac(codeKey, "join", cfg.NodeName, pub));
            using var resp = await Http.PostAsJsonAsync(new Uri(baseUri, "api/pair/join"), req, RoyJsonContext.Default.PairJoinRequest, ct);
            if (!resp.IsSuccessStatusCode) return null;
            var r = await resp.Content.ReadFromJsonAsync(RoyJsonContext.Default.PairJoinResponse, ct);
            if (r is null || !RoyAuth.FixedEquals(Pairing.Mac(codeKey, "host", r.Node, pub, r.Pub), r.Mac)) return null;
            var shared = Pairing.SharedKey(ecdh, r.Pub, codeKey, pub, r.Pub);
            var secret = JsonSerializer.Deserialize(Pairing.Decrypt(shared, r.Nonce, r.Data), RoyJsonContext.Default.PairSecret);
            if (secret is null || secret.NetworkKey.Length < 32 || !secret.NetworkKey.All(Uri.IsHexDigit)) return null;
            return new Joined(r.Node, secret);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException
                                       or CryptographicException or FormatException or NotSupportedException)
        {
            return null;
        }
    }

    private Task<PairResult> ApplyAsync(Joined j)
    {
        // Пишем только ключи в исходный config.json (без наложенных общих настроек старой сети)
        var cur = ConfigLoader.LoadOrCreate(configPath.Value);
        cur.NetworkKey = j.Secret.NetworkKey.ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(cur.UpdateKey) && UpdatePackage.IsValidPublicKey(j.Secret.UpdateKey))
            cur.UpdateKey = j.Secret.UpdateKey;
        ConfigLoader.Save(configPath.Value, cur);
        // Общие настройки старой сети не годятся: возьмём настройки новой у её устройств
        try { File.Delete(FleetStore.PathIn(paths.StateDir)); } catch (IOException) { }

        log.LogInformation("Подключено к сети устройства {Node}", j.Node);
        restarter.Request("подключение к сети по коду", TimeSpan.FromSeconds(2));
        return Task.FromResult(new PairResult(true,
            $"Подключено к {j.Node}. Служба перезапускается; через минуту папки этой сети появятся во вкладке «Папки» — " +
            "нажмите там «Подключить» и выберите, где хранить файлы на этом компьютере."));
    }
}

/// <summary>Путь к config.json (для записи ключа после подключения по коду).</summary>
public sealed record ConfigPath(string Value);
