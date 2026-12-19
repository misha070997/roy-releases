using System.Net.Http.Json;
using Roy.Core;
using Roy.Core.Config;
using Roy.Core.Sync;

namespace Roy.Agent;

/// <summary>
/// Этап 4: история файлов.
/// archive — хранит все старые версии <see cref="NodeConfig.HistoryDays"/> дней и забирает их с ПК;
/// holder — ПК с высшим приоритетом, если архивов нет в сети: делает то же самое временно;
/// buffer — остальные ПК: держат свои версии <see cref="NodeConfig.HistoryBufferHours"/> часов, пока их не заберут.
/// </summary>
public sealed partial class SyncService
{
    private static readonly TimeSpan CleanupEvery = TimeSpan.FromHours(1);
    private static readonly TimeSpan CollectEvery = TimeSpan.FromMinutes(5);

    public const string RoleArchive = "archive";
    public const string RoleHolder = "holder";
    public const string RoleBuffer = "buffer";

    private string DecideHistoryRole()
    {
        if (_cfg.NodeRole == NodeRoles.Archive) return RoleArchive;
        var online = _peers.OnlineRoles();
        if (online.Any(n => n.Role == NodeRoles.Archive)) return RoleBuffer;
        // Среди ПК на связи историю держит самый приоритетный (при равенстве — первый по имени).
        var best = online.Select(n => (n.Node, n.Priority))
            .Append((_cfg.NodeName, _cfg.Priority))
            .OrderByDescending(n => n.Priority)
            .ThenBy(n => n.Item1, StringComparer.OrdinalIgnoreCase)
            .First();
        return string.Equals(best.Item1, _cfg.NodeName, StringComparison.OrdinalIgnoreCase) ? RoleHolder : RoleBuffer;
    }

    private async Task HistoryRoundAsync(FolderRuntime f, CancellationToken ct)
    {
        var role = DecideHistoryRole();
        if (role != f.HistoryRole)
        {
            _log.LogInformation("Папка {Id}: история — {Role}", f.Id, role switch
            {
                RoleArchive => $"храню все версии {_cfg.HistoryDays} дн. (архивный узел)",
                RoleHolder => $"архивов нет в сети, храню версии {_cfg.HistoryDays} дн. за всех",
                _ => $"храню свои версии {_cfg.HistoryBufferHours} ч., их забирает архив или главный ПК",
            });
            f.HistoryRole = role;
        }

        if (role != RoleBuffer && DateTimeOffset.Now - f.LastCollect >= CollectEvery)
        {
            f.LastCollect = DateTimeOffset.Now;
            foreach (var (node, address) in _peers.Online())
            {
                var peerRole = _peers.OnlineRoles().FirstOrDefault(n => n.Node == node).Role;
                if (peerRole == NodeRoles.Archive) continue; // у архива своя полная история
                await CollectFromAsync(f, node, address, ct);
            }
        }

        if (DateTimeOffset.Now - f.LastCleanup >= CleanupEvery)
        {
            f.LastCleanup = DateTimeOffset.Now;
            var keep = role == RoleBuffer ? TimeSpan.FromHours(_cfg.HistoryBufferHours) : TimeSpan.FromDays(_cfg.HistoryDays);
            var removed = VersionStore.Cleanup(f.Root, keep);
            f.HistoryDirty = true;
            if (removed > 0) _log.LogInformation("Папка {Id}: удалено старых версий {Count} (без обращения дольше {Keep})",
                f.Id, removed, role == RoleBuffer ? $"{_cfg.HistoryBufferHours} ч." : $"{_cfg.HistoryDays} дн.");
        }
        TrimHistory(f);
    }

    /// <summary>Лимит истории этой папки на этом устройстве. Не чаще раза в минуту и только если история менялась.</summary>
    private void TrimHistory(FolderRuntime f)
    {
        if (!f.HistoryDirty || DateTimeOffset.Now - f.LastTrim < TimeSpan.FromMinutes(1)) return;
        f.LastTrim = DateTimeOffset.Now;
        f.HistoryDirty = false;
        try
        {
            var (removed, bytes) = VersionStore.Trim(f.Root, f.HistoryLimit);
            f.HistoryBytes = bytes;
            if (removed > 0) _log.LogInformation("Папка {Id}: история больше лимита {Limit} ГБ, удалено самых старых версий: {Count}",
                f.Id, f.HistoryLimit >> 30, removed);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            f.HistoryDirty = true;
            _log.LogWarning("Папка {Id}: размер истории не проверен: {Error}", f.Id, ex.Message);
        }
    }

    /// <summary>Забирает с узла версии, которых здесь ещё нет (по пути и содержимому).</summary>
    private async Task CollectFromAsync(FolderRuntime f, string peer, Uri baseUri, CancellationToken ct)
    {
        try
        {
            using var req = Request(new Uri(baseUri, $"api/history/{f.Id}"));
            using var resp = await Http.SendAsync(req, ct);
            resp.EnsureSuccessStatusCode();
            var remote = await resp.Content.ReadFromJsonAsync(RoyJsonContext.Default.ListFileVersionInfo, ct) ?? [];
            var kept = VersionStore.List(f.Root, null);
            var mine = kept.Select(v => (v.Path, v.Hash)).ToHashSet();

            var got = 0;
            foreach (var v in remote.OrderByDescending(x => x.Saved))
            {
                ct.ThrowIfCancellationRequested();
                if (!PathGuard.TryNormalize(v.Path, out var rel) || rel != v.Path) continue;
                if (FolderScanner.IsExcluded(rel, f.Self)) continue;
                if (mine.Contains((rel, v.Hash))) continue;
                if (!VersionStore.Fits(kept, v, f.HistoryLimit)) continue;
                try
                {
                    await DownloadVersionAsync(f, baseUri, rel, v, VersionDest(f, rel, v.Id), ct);
                    mine.Add((rel, v.Hash));
                    kept.Add(v);
                    f.HistoryDirty = true;
                    got++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or HttpRequestException)
                {
                    _log.LogWarning("Папка {Id}: версия {Path} с {Peer} не получена: {Error}", f.Id, rel, peer, ex.Message);
                }
            }
            if (got > 0) _log.LogInformation("Папка {Id}: с {Peer} забрано старых версий {Count}", f.Id, peer, got);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _log.LogWarning("Папка {Id}: историю с {Peer} забрать не удалось: {Error}", f.Id, peer, ex.Message);
        }
    }

    private static string VersionDest(FolderRuntime f, string rel, string id) =>
        Path.Combine(VersionStore.Root(f.Root), rel.Replace('/', Path.DirectorySeparatorChar), id);

    /// <summary>Скачивает версию с узла во временный файл и переносит в dest.</summary>
    private async Task DownloadVersionAsync(FolderRuntime f, Uri baseUri, string rel, FileVersionInfo v, string dest, CancellationToken ct)
    {
        var tmpDir = Path.Combine(f.Root, PathGuard.MetaDir, "tmp");
        Directory.CreateDirectory(tmpDir);
        var tmp = Path.Combine(tmpDir, Guid.NewGuid().ToString("N"));
        try
        {
            await DownloadBlocksAsync(offset => new Uri(baseUri,
                $"api/history/{f.Id}/file?path={Uri.EscapeDataString(rel)}&v={v.Id}&offset={offset}"), v.Size, v.Hash, tmp, ct);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Move(tmp, dest, overwrite: true);
            File.SetLastWriteTimeUtc(dest, DateTime.UtcNow);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    // ---------- API ----------

    /// <summary>Версии на этом узле. path пустой — все файлы папки.</summary>
    public IResult ListHistory(string id, string? path)
    {
        var f = Find(id);
        if (f is null) return Results.NotFound();
        string? rel = null;
        if (!string.IsNullOrEmpty(path) && (!PathGuard.TryNormalize(path, out rel) || rel != path)) return Results.BadRequest();
        var list = VersionStore.List(f.Root, rel)
            .Where(v => !FolderScanner.IsExcluded(v.Path, f.Self))
            .Select(v => v with { Node = _cfg.NodeName }).ToList();
        return Results.Json(list, RoyJsonContext.Default.ListFileVersionInfo);
    }

    /// <summary>Версии файла на всех узлах, которые на связи (этот узел тоже).</summary>
    public async Task<IResult> ListHistoryEverywhereAsync(string id, string path, CancellationToken ct)
    {
        var f = Find(id);
        if (f is null) return Results.NotFound();
        if (!PathGuard.TryNormalize(path, out var rel) || rel != path) return Results.BadRequest();

        var all = VersionStore.List(f.Root, rel).Select(v => v with { Node = _cfg.NodeName }).ToList();
        foreach (var (node, address) in _peers.Online())
        {
            try
            {
                using var req = Request(new Uri(address, $"api/history/{f.Id}?path={Uri.EscapeDataString(rel)}"));
                using var resp = await Http.SendAsync(req, ct);
                resp.EnsureSuccessStatusCode();
                var list = await resp.Content.ReadFromJsonAsync(RoyJsonContext.Default.ListFileVersionInfo, ct) ?? [];
                all.AddRange(list.Where(v => v.Path == rel).Select(v => v with { Node = node }));
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _log.LogWarning("История {Path}: узел {Node} не ответил: {Error}", rel, node, ex.Message);
            }
        }
        return Results.Json(all.OrderByDescending(v => v.Saved).ToList(), RoyJsonContext.Default.ListFileVersionInfo);
    }

    public async Task<IResult> ServeHistoryBlockAsync(HttpContext ctx, string id)
    {
        var f = Find(id);
        if (f is null) return Results.NotFound();
        var q = ctx.Request.Query;
        var path = q["path"].ToString();
        if (!PathGuard.TryNormalize(path, out var rel) || rel != path) return Results.BadRequest();
        if (FolderScanner.IsExcluded(rel, f.Self)) return Results.NotFound();
        if (!long.TryParse(q["offset"].ToString(), out var offset) || offset < 0) return Results.BadRequest();
        var file = VersionStore.Find(f.Root, rel, q["v"].ToString());
        if (file is null) return Results.NotFound();
        if (offset == 0) VersionStore.Touch(file);

        try
        {
            await using var fs = FolderScanner.OpenShared(file);
            if (offset > fs.Length) return Results.BadRequest();
            fs.Seek(offset, SeekOrigin.Begin);
            var buf = new byte[(int)Math.Min(BlockSize, fs.Length - offset)];
            var n = await fs.ReadAtLeastAsync(buf, buf.Length, throwOnEndOfStream: false, ctx.RequestAborted);
            if (n < buf.Length) Array.Resize(ref buf, n);
            return Results.Bytes(buf, "application/octet-stream");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
    }

    /// <summary>
    /// Восстанавливает версию файла на этом узле. Версия берётся отсюда или с узла node.
    /// Текущий файл сам уходит в историю, восстановленный становится новой версией и расходится по всем.
    /// </summary>
    public async Task<IResult> RestoreAsync(string id, string path, string v, string? node, CancellationToken ct)
    {
        var f = Find(id);
        if (f is null) return Results.NotFound();
        if (!PathGuard.TryNormalize(path, out var rel) || rel != path) return Results.BadRequest();
        if (!Directory.Exists(f.Root)) return Results.Json(new HistoryRestoreResult(false, "папка не найдена"), RoyJsonContext.Default.HistoryRestoreResult);

        var full = PathGuard.ToFull(f.Root, rel);
        if (PathGuard.HasReparsePoint(f.Root, full)) return Results.BadRequest();

        await f.Gate.WaitAsync(ct);
        var tmpDir = Path.Combine(f.Root, PathGuard.MetaDir, "tmp");
        Directory.CreateDirectory(tmpDir);
        var tmp = Path.Combine(tmpDir, Guid.NewGuid().ToString("N"));
        try
        {
            var local = node is null || string.Equals(node, _cfg.NodeName, StringComparison.OrdinalIgnoreCase);
            if (local)
            {
                var file = VersionStore.Find(f.Root, rel, v);
                if (file is null) return Fail("версия не найдена на этом узле");
                File.Copy(file, tmp);
                VersionStore.Touch(file);
                if (await FolderScanner.HashFileAsync(tmp, ct) != VersionStore.HashOf(v)) return Fail("копия версии повреждена");
            }
            else
            {
                var address = _peers.Online().FirstOrDefault(p => string.Equals(p.Node, node, StringComparison.OrdinalIgnoreCase)).Address;
                if (address is null) return Fail($"узел {node} не на связи");
                using var req = Request(new Uri(address, $"api/history/{f.Id}?path={Uri.EscapeDataString(rel)}"));
                using var resp = await Http.SendAsync(req, ct);
                resp.EnsureSuccessStatusCode();
                var list = await resp.Content.ReadFromJsonAsync(RoyJsonContext.Default.ListFileVersionInfo, ct) ?? [];
                var info = list.FirstOrDefault(x => x.Path == rel && x.Id == v);
                if (info is null) return Fail($"версия не найдена на узле {node}");
                await DownloadVersionAsync(f, address, rel, info, tmp, ct);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            if (File.Exists(full)) await BackupAsync(f, full, rel, f.Index.Get(rel), ct);
            File.Move(tmp, full);
            File.SetLastWriteTimeUtc(full, DateTime.UtcNow);
            _log.LogInformation("Папка {Id}: {Path} восстановлен из версии {Version} ({Node})", f.Id, rel, v, local ? _cfg.NodeName : node);
            try { if (f.Signal.CurrentCount == 0) f.Signal.Release(); } catch (SemaphoreFullException) { }
            return Results.Json(new HistoryRestoreResult(true, "восстановлено, разойдётся по узлам за минуту"), RoyJsonContext.Default.HistoryRestoreResult);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or HttpRequestException)
        {
            return Fail(ex.Message);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
            f.Gate.Release();
        }

        static IResult Fail(string msg) =>
            Results.Json(new HistoryRestoreResult(false, msg), RoyJsonContext.Default.HistoryRestoreResult, statusCode: 409);
    }
}
