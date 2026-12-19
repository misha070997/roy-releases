using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Roy.Core.Config;
using Roy.Core.Discovery;

namespace Roy.Core.Fleet;

/// <summary>
/// Этап 7: общие настройки сети. Меняются на любом узле и расходятся на все.
/// Личное (имя, роль, приоритет, пути папок, адреса вручную, ключи) — в config.json каждого узла.
/// Подпись — HMAC ключом сети: принять настройки может только узел этой сети.
/// </summary>
public sealed class FleetSettings
{
    /// <summary>Номер правки. Побеждает больший, при равенстве — больший By.</summary>
    public long Version { get; set; }
    public string By { get; set; } = "";
    public DateTimeOffset At { get; set; }

    /// <summary>Папки сети: код и путь по умолчанию (на каждом ПК путь можно поменять).</summary>
    public List<SyncFolder> Folders { get; set; } = new();
    /// <summary>Коды папок, убранных из синхронизации на всех узлах.</summary>
    public List<string> RemovedFolders { get; set; } = new();
    public List<string> Exclude { get; set; } = new();
    public int HistoryDays { get; set; } = 30;
    public int HistoryBufferHours { get; set; } = 24;
    public int SyncIntervalSeconds { get; set; } = 15;
    public bool LanDiscovery { get; set; } = true;
    public bool TailscalePeers { get; set; } = true;
    public bool Relay { get; set; } = true;

    public string Sig { get; set; } = "";

    public string Stamp => $"{Version}:{By}";

    /// <summary>true, если a новее b.</summary>
    public static bool Newer(long av, string aby, long bv, string bby) =>
        av > bv || (av == bv && string.CompareOrdinal(aby, bby) > 0);

    public static bool TryParseStamp(string? s, out long v, out string by)
    {
        v = 0; by = "";
        var i = s?.IndexOf(':') ?? -1;
        if (i <= 0 || !long.TryParse(s![..i], out v)) return false;
        by = s[(i + 1)..];
        return true;
    }
}

public static class FleetStore
{
    public static string PathIn(string stateDir) => System.IO.Path.Combine(stateDir, "fleet.json");

    public static FleetSettings? Load(string stateDir)
    {
        try
        {
            var p = PathIn(stateDir);
            return File.Exists(p) ? JsonSerializer.Deserialize(File.ReadAllText(p), RoyJsonContext.Default.FleetSettings) : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    public static void Save(string stateDir, FleetSettings f)
    {
        Directory.CreateDirectory(stateDir);
        var p = PathIn(stateDir);
        File.WriteAllText(p + ".tmp", JsonSerializer.Serialize(f, RoyJsonContext.Default.FleetSettings));
        File.Move(p + ".tmp", p, overwrite: true);
    }

    public static void Sign(FleetSettings f, string networkKey) => f.Sig = Mac(f, networkKey);

    public static bool Verify(FleetSettings f, string networkKey) => RoyAuth.FixedEquals(Mac(f, networkKey), f.Sig ?? "");

    private static string Mac(FleetSettings f, string key)
    {
        var sig = f.Sig;
        f.Sig = "";
        try
        {
            // Переносы строк в JSON зависят от системы (Windows — CRLF, Linux — LF), а подпись должна совпадать везде.
            // Берём CRLF: так уже подписаны настройки узлами Windows. Внутри строк JSON переносы экранированы.
            var body = JsonSerializer.Serialize(f, RoyJsonContext.Default.FleetSettings)
                .Replace("\r\n", "\n").Replace("\n", "\r\n");
            return Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(key),
                Encoding.UTF8.GetBytes("roy-fleet1\n" + body)));
        }
        finally { f.Sig = sig; }
    }

    /// <summary>Ошибки в чужих настройках (принимаем только целиком корректные).</summary>
    public static List<string> Validate(FleetSettings f)
    {
        var probe = new NodeConfig { NetworkKey = new string('0', 64) };
        CopyTo(f, probe);
        probe.Folders = f.Folders.ToList();
        var errors = ConfigLoader.Validate(probe);
        if (f.HistoryDays is < 1 or > 3650) errors.Add("historyDays: 1–3650.");
        if (f.HistoryBufferHours is < 1 or > 720) errors.Add("historyBufferHours: 1–720.");
        if (f.Folders.Count > 200 || f.RemovedFolders.Count > 1000 || f.Exclude.Count > 1000) errors.Add("слишком длинные списки.");
        if (f.By.Length is 0 or > 64) errors.Add("by: имя узла.");
        return errors;
    }

    /// <summary>Общие значения → в конфиг узла. Папки: убранные в сети не синхронизируются.</summary>
    public static void ApplyTo(FleetSettings f, NodeConfig c)
    {
        CopyTo(f, c);
        var removed = new HashSet<string>(f.RemovedFolders, StringComparer.OrdinalIgnoreCase);
        c.Folders = c.Folders.Where(x => !removed.Contains(x.Id)).ToList();
    }

    private static void CopyTo(FleetSettings f, NodeConfig c)
    {
        c.Exclude = f.Exclude.ToList();
        c.HistoryDays = f.HistoryDays;
        c.HistoryBufferHours = f.HistoryBufferHours;
        c.SyncIntervalSeconds = f.SyncIntervalSeconds;
        c.LanDiscovery = f.LanDiscovery;
        c.TailscalePeers = f.TailscalePeers;
        c.Relay = f.Relay;
    }

    /// <summary>Папки, которые добавили на других узлах, а здесь ещё не подключили.</summary>
    public static List<SyncFolder> Offered(FleetSettings? f, NodeConfig c)
    {
        if (f is null) return [];
        var removed = new HashSet<string>(f.RemovedFolders, StringComparer.OrdinalIgnoreCase);
        return f.Folders.Where(x => !removed.Contains(x.Id) &&
                                    !c.Folders.Any(y => string.Equals(y.Id, x.Id, StringComparison.OrdinalIgnoreCase))).ToList();
    }

    /// <summary>
    /// Новая редакция после сохранения в окне. before — настройки узла до правки, after — после.
    /// null — общие настройки не менялись (например, поменяли только имя ПК).
    /// </summary>
    public static FleetSettings? Next(FleetSettings? prev, NodeConfig before, NodeConfig after, string node)
    {
        var ids = (NodeConfig x) => x.Folders.Select(f => f.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var b = ids(before);
        var a = ids(after);
        var dropped = b.Where(id => !a.Contains(id)).ToList();
        var added = a.Where(id => !b.Contains(id)).ToList();

        var same = dropped.Count == 0 && added.Count == 0 &&
                   before.Exclude.SequenceEqual(after.Exclude) &&
                   before.HistoryDays == after.HistoryDays && before.HistoryBufferHours == after.HistoryBufferHours &&
                   before.SyncIntervalSeconds == after.SyncIntervalSeconds && before.LanDiscovery == after.LanDiscovery &&
                   before.TailscalePeers == after.TailscalePeers && before.Relay == after.Relay;
        if (same && (prev is null || a.All(id => prev.Folders.Any(f => string.Equals(f.Id, id, StringComparison.OrdinalIgnoreCase)))))
            return null;

        var removed = new HashSet<string>(prev?.RemovedFolders ?? [], StringComparer.OrdinalIgnoreCase);
        foreach (var id in dropped) removed.Add(id);
        foreach (var id in a) removed.Remove(id);

        var folders = (prev?.Folders ?? []).Where(f => !removed.Contains(f.Id)).ToList();
        foreach (var f in after.Folders)
            if (!folders.Any(x => string.Equals(x.Id, f.Id, StringComparison.OrdinalIgnoreCase)))
                folders.Add(new SyncFolder { Id = f.Id, Path = f.Path });

        return new FleetSettings
        {
            Version = (prev?.Version ?? 0) + 1,
            By = node,
            At = DateTimeOffset.UtcNow,
            Folders = folders,
            RemovedFolders = removed.Order(StringComparer.OrdinalIgnoreCase).ToList(),
            Exclude = after.Exclude.ToList(),
            HistoryDays = after.HistoryDays,
            HistoryBufferHours = after.HistoryBufferHours,
            SyncIntervalSeconds = after.SyncIntervalSeconds,
            LanDiscovery = after.LanDiscovery,
            TailscalePeers = after.TailscalePeers,
            Relay = after.Relay,
        };
    }
}
