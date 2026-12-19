using System.Net.Http.Json;
using System.Security.Cryptography;
using Roy.Core;
using Roy.Core.Config;
using Roy.Core.Discovery;
using Roy.Core.Sync;

namespace Roy.Agent;

/// <summary>
/// Синхронизация папок со всеми найденными узлами (этапы 1–4).
/// Каждый узел сканирует свою папку и забирает (pull) у других то, что у них новее.
/// Перед перезаписью или удалением старый файл уходит в историю &lt;папка&gt;/.roy/history (этап 4).
/// </summary>
public sealed partial class SyncService : BackgroundService
{
    public const int BlockSize = 4 * 1024 * 1024;

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(60) };

    private readonly NodeConfig _cfg;
    private readonly ILogger<SyncService> _log;
    private readonly Dictionary<string, FolderRuntime> _folders = new(StringComparer.OrdinalIgnoreCase);

    private readonly PeerDirectory _peers;

    public SyncService(NodeConfig cfg, ILogger<SyncService> log, StatePaths paths, ConfigPath configPath, PeerDirectory peers)
    {
        _cfg = cfg;
        _peers = peers;
        _log = log;
        var logDir = ConfigLoader.ResolveLogDirectory(cfg, configPath.Value);
        foreach (var f in cfg.Folders)
        {
            var root = ConfigLoader.ExpandPath(f.Path);
            var self = SelfPaths.Masks(root, configPath.Value, paths.StateDir, logDir, ConfigLoader.PortableRoot());
            if (self.Count > 0)
                log.LogInformation("Папка {Id}: собственные файлы Roy не синхронизирую: {Masks}", f.Id, string.Join(", ", self));
            _folders[f.Id] = new FolderRuntime(f.Id, root, FolderIndex.Load(f.Id, paths.StateDir), self, [.. cfg.Exclude, .. self], (long)f.HistoryLimitGb << 30);
        }
    }

    public FolderRuntime? Find(string id) => _folders.GetValueOrDefault(id);

    protected override Task ExecuteAsync(CancellationToken ct) =>
        Task.WhenAll(_folders.Values.Select(f => RunFolderAsync(f, ct)));

    // ---------- цикл папки ----------

    private async Task RunFolderAsync(FolderRuntime f, CancellationToken ct)
    {
        await Task.Yield();
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await f.Gate.WaitAsync(ct);
                try { await RoundAsync(f, ct); } finally { f.Gate.Release(); }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) { _log.LogError(ex, "Папка {Id}: ошибка цикла синхронизации", f.Id); }

            try
            {
                if (await f.Signal.WaitAsync(TimeSpan.FromSeconds(_cfg.SyncIntervalSeconds), ct))
                {
                    // Изменения на диске: ждём, пока программа допишет файл, и собираем пачку событий.
                    await Task.Delay(TimeSpan.FromSeconds(2), ct);
                    while (f.Signal.Wait(0)) { }
                }
            }
            catch (OperationCanceledException) { break; }
        }
        f.Watcher?.Dispose();
    }

    private async Task RoundAsync(FolderRuntime f, CancellationToken ct)
    {
        if (!Directory.Exists(f.Root))
        {
            if (!f.MissingLogged) _log.LogWarning("Папка {Id}: {Root} не найдена — жду", f.Id, f.Root);
            f.MissingLogged = true;
            return;
        }
        f.MissingLogged = false;
        EnsureWatcher(f);
        EnsureMetaDir(f);

        var stats = new ScanStats();
        var changes = await FolderScanner.ScanAsync(f.Root, f.Index, _cfg.NodeName, f.Exclude, _log, ct, stats);
        f.Busy = stats.Busy;
        if (ScanStats.IsMass(stats.Deleted, stats.LiveBefore))
            Warn(f, $"здесь разом пропало файлов: {stats.Deleted} из {stats.LiveBefore}. Удаление разослано на все устройства; если это ошибка — файлы можно вернуть из истории");
        CleanupParts(f);
        f.LastScan = DateTimeOffset.Now;
        if (changes > 0) _log.LogInformation("Папка {Id}: локальных изменений {Count}", f.Id, changes);
        f.Index.Save();

        foreach (var (node, address) in _peers.Online())
        {
            await PullAsync(f, node, address, ct);
            f.Index.Save();
        }

        await HistoryRoundAsync(f, ct);
    }

    // ---------- получение изменений с узла ----------

    private async Task PullAsync(FolderRuntime f, string peer, Uri baseUri, CancellationToken ct)
    {
        var st = f.PeerState(peer);
        try
        {
            using var req = Request(new Uri(baseUri, $"api/sync/{f.Id}/index"));
            using var resp = await Http.SendAsync(req, ct);
            resp.EnsureSuccessStatusCode();
            var remote = await resp.Content.ReadFromJsonAsync(RoyJsonContext.Default.FolderIndexData, ct)
                         ?? throw new InvalidDataException("пустой ответ");
            f.Index.Observe(remote.Clock);

            var applied = 0;
            var deleted = 0;
            var liveBefore = f.Index.LiveCount;
            foreach (var r in remote.Entries)
            {
                ct.ThrowIfCancellationRequested();
                if (!PathGuard.TryNormalize(r.Path, out var rel) || rel != r.Path)
                {
                    _log.LogWarning("Узел {Peer} прислал недопустимый путь {Path} — пропущен", peer, r.Path);
                    continue;
                }
                if (FolderScanner.IsExcluded(rel, f.Exclude)) continue;

                var local = f.Index.Get(rel);
                var order = local is null ? VvOrder.Newer : VersionVector.Compare(r, local);
                if (order is VvOrder.Equal or VvOrder.Older) continue;
                if (local is null && r.Deleted)
                {
                    f.Index.Put(r); // запоминаем удаление, файла у нас и не было
                    continue;
                }

                try
                {
                    if (order == VvOrder.Concurrent)
                    {
                        if (await ResolveConflictAsync(f, peer, baseUri, r, local!, ct)) applied++;
                    }
                    else if (await ApplyAsync(f, baseUri, r, local, ct))
                    {
                        applied++;
                        if (r.Deleted) deleted++;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or HttpRequestException)
                {
                    _log.LogWarning("Папка {Id}: {Path} от {Peer} не применён: {Error}", f.Id, rel, peer, ex.Message);
                }
            }

            if (ScanStats.IsMass(deleted, liveBefore))
                Warn(f, $"с устройства {peer} пришло удаление файлов: {deleted} из {liveBefore}. Если это ошибка — файлы можно вернуть из истории");
            if (applied > 0) _log.LogInformation("Папка {Id}: от {Peer} получено изменений {Count}", f.Id, peer, applied);
            if (!st.Ok) _log.LogInformation("Узел {Peer}: связь есть", peer);
            st.Ok = true;
            st.Error = null;
            st.LastSuccess = DateTimeOffset.Now;
            st.LastApplied = applied;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            if (st.Ok || st.Error is null) _log.LogWarning("Узел {Peer} недоступен для папки {Id}: {Error}", peer, f.Id, ex.Message);
            st.Ok = false;
            st.Error = ex.Message;
        }
    }

    private async Task<bool> ApplyAsync(FolderRuntime f, Uri baseUri, IndexEntry r, IndexEntry? local, CancellationToken ct)
    {
        var full = PathGuard.ToFull(f.Root, r.Path);
        if (PathGuard.HasReparsePoint(f.Root, full))
            throw new UnauthorizedAccessException("в пути есть символическая ссылка");

        if (r.Deleted)
        {
            if (File.Exists(full)) await BackupAsync(f, full, r.Path, local, ct);
            f.Index.Put(r);
            return true;
        }

        if (local is { Deleted: false } && local.Hash == r.Hash && File.Exists(full))
        {
            var same = r.Clone();
            same.Size = local.Size;
            same.MtimeMs = local.MtimeMs;
            f.Index.Put(same);
            return false;
        }

        var tmpDir = Path.Combine(f.Root, PathGuard.MetaDir, "tmp");
        Directory.CreateDirectory(tmpDir);
        // Имя недокачанного файла зависит от пути и содержимого — после обрыва связи продолжим с того же места.
        var tmp = Path.Combine(tmpDir, PartName(r));
        var done = false;
        try
        {
            EnsureSpace(f, r.Size - (File.Exists(tmp) ? new FileInfo(tmp).Length : 0));
            await DownloadAsync(f, baseUri, r, tmp, ct);

            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            if (File.Exists(full)) await BackupAsync(f, full, r.Path, local, ct);
            File.Move(tmp, full);
            File.SetLastWriteTimeUtc(full, DateTimeOffset.FromUnixTimeMilliseconds(r.MtimeMs).UtcDateTime);

            var fi = new FileInfo(full);
            var e = r.Clone();
            e.Size = fi.Length;
            e.MtimeMs = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeMilliseconds();
            f.Index.Put(e);
            done = true;
            return true;
        }
        catch (InvalidDataException) { done = true; throw; }
        finally
        {
            // Обрыв связи или занятый файл — часть оставляем для докачки; испорченную — удаляем.
            if (done && File.Exists(tmp)) File.Delete(tmp);
        }
    }

    /// <summary>
    /// Файл изменён параллельно на двух узлах. Победитель выбирается одинаково на всех узлах,
    /// проигравшая версия сохраняется рядом копией «имя (конфликт узел хеш).ext» — так её увидят все.
    /// </summary>
    private async Task<bool> ResolveConflictAsync(FolderRuntime f, string peer, Uri baseUri,
        IndexEntry r, IndexEntry local, CancellationToken ct)
    {
        var merged = VersionVector.Merge(VersionVector.Of(r), VersionVector.Of(local));
        var full = PathGuard.ToFull(f.Root, r.Path);
        if (PathGuard.HasReparsePoint(f.Root, full))
            throw new UnauthorizedAccessException("в пути есть символическая ссылка");

        // Одинаковый итог (оба удалили или правки совпали) — просто объединяем историю.
        if (r.Deleted == local.Deleted && (r.Deleted || r.Hash == local.Hash))
        {
            var same = local.Clone();
            same.Vv = merged;
            if (IndexEntry.IsNewer(r, local)) { same.Version = r.Version; same.Origin = r.Origin; }
            f.Index.Put(same);
            return false;
        }

        var remoteWins = VersionVector.Wins(r, local);
        var loser = remoteWins ? local : r;
        string? copy = loser.Deleted ? null : VersionVector.ConflictPath(loser);

        if (remoteWins)
        {
            if (copy is not null && File.Exists(full))
            {
                var copyFull = PathGuard.ToFull(f.Root, copy);
                if (!File.Exists(copyFull)) File.Move(full, copyFull);
            }
            var win = r.Clone();
            win.Vv = merged;
            await ApplyAsync(f, baseUri, win, null, ct);
        }
        else
        {
            if (copy is not null)
            {
                var copyFull = PathGuard.ToFull(f.Root, copy);
                if (!File.Exists(copyFull))
                {
                    var tmpDir = Path.Combine(f.Root, PathGuard.MetaDir, "tmp");
                    Directory.CreateDirectory(tmpDir);
                    var tmp = Path.Combine(tmpDir, Guid.NewGuid().ToString("N"));
                    try
                    {
                        await DownloadAsync(f, baseUri, r, tmp, ct);
                        File.SetLastWriteTimeUtc(tmp, DateTimeOffset.FromUnixTimeMilliseconds(r.MtimeMs).UtcDateTime);
                        File.Move(tmp, copyFull);
                    }
                    finally
                    {
                        if (File.Exists(tmp)) File.Delete(tmp);
                    }
                }
            }
            var keep = local.Clone();
            keep.Vv = merged;
            f.Index.Put(keep);
        }

        f.Conflicts++;
        _log.LogWarning("Папка {Id}: конфликт {Path} (изменён здесь и на {Peer}). Оставлена версия {Winner}{Copy}",
            f.Id, r.Path, peer, remoteWins ? r.Origin : local.Origin,
            copy is null ? "" : $", вторая сохранена как «{copy}»");
        return true;
    }

    private Task DownloadAsync(FolderRuntime f, Uri baseUri, IndexEntry r, string tmp, CancellationToken ct) =>
        DownloadBlocksAsync(offset => new Uri(baseUri,
            $"api/sync/{f.Id}/file?path={Uri.EscapeDataString(r.Path)}&offset={offset}&hash={r.Hash}"), r.Size, r.Hash, tmp, ct);

    /// <summary>Скачивает файл блоками по 4 МБ и сверяет SHA-256.</summary>
    private async Task DownloadBlocksAsync(Func<long, Uri> urlOf, long size, string hash, string tmp, CancellationToken ct)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using (var fs = new FileStream(tmp, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1 << 16, useAsync: true))
        {
            // Докачка: уже скачанное начало учитываем в хеше и продолжаем с конца.
            if (fs.Length > size) fs.SetLength(0);
            long offset = 0;
            var buf = new byte[1 << 20];
            int n;
            while ((n = await fs.ReadAsync(buf, ct)) > 0)
            {
                sha.AppendData(buf, 0, n);
                offset += n;
            }
            while (offset < size)
            {
                using var req = Request(urlOf(offset));
                using var resp = await Http.SendAsync(req, ct);
                resp.EnsureSuccessStatusCode();
                var block = await resp.Content.ReadAsByteArrayAsync(ct);
                if (block.Length == 0) throw new InvalidDataException("пустой блок");
                if (offset + block.Length > size) throw new InvalidDataException("файл длиннее заявленного");
                await fs.WriteAsync(block, ct);
                sha.AppendData(block);
                offset += block.Length;
            }
        }
        if (Convert.ToHexStringLower(sha.GetHashAndReset()) != hash)
            throw new InvalidDataException("файл изменился во время передачи, повторю позже");
    }

    /// <summary>Старую версию — в историю (.roy/history), см. VersionStore.</summary>
    private async Task BackupAsync(FolderRuntime f, string full, string rel, IndexEntry? known, CancellationToken ct)
    {
        // Хеш из индекса годится, только если файл не менялся после сканирования.
        string? hash = null;
        if (known is { Deleted: false })
        {
            var fi = new FileInfo(full);
            if (fi.Length == known.Size && new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeMilliseconds() == known.MtimeMs)
                hash = known.Hash;
        }
        await VersionStore.SaveAsync(f.Root, full, rel, hash, ct);
        f.HistoryDirty = true;
    }

    // ---------- отдача файлов другим узлам ----------

    /// <summary>Индекс для других узлов — без собственных файлов Roy (они могли попасть в него до версии 0.2.2).</summary>
    public static FolderIndexData SharedIndex(FolderRuntime f)
    {
        var data = f.Index.Snapshot();
        if (f.Self.Count > 0) data.Entries.RemoveAll(e => FolderScanner.IsExcluded(e.Path, f.Self));
        return data;
    }

    public async Task<IResult> ServeBlockAsync(HttpContext ctx, string id)
    {
        var f = Find(id);
        if (f is null) return Results.NotFound();

        var q = ctx.Request.Query;
        var path = q["path"].ToString();
        if (!PathGuard.TryNormalize(path, out var rel) || rel != path) return Results.BadRequest();
        if (FolderScanner.IsExcluded(rel, f.Self)) return Results.NotFound();
        if (!long.TryParse(q["offset"].ToString(), out var offset)) return Results.BadRequest();

        var e = f.Index.Get(rel);
        if (e is null || e.Deleted) return Results.NotFound();
        if (q["hash"].ToString() != e.Hash) return Results.Conflict();
        if (offset < 0 || offset > e.Size) return Results.BadRequest();

        var full = PathGuard.ToFull(f.Root, rel);
        if (PathGuard.HasReparsePoint(f.Root, full)) return Results.NotFound();

        try
        {
            await using var fs = FolderScanner.OpenShared(full);
            fs.Seek(offset, SeekOrigin.Begin);
            var buf = new byte[(int)Math.Min(BlockSize, e.Size - offset)];
            var n = await fs.ReadAtLeastAsync(buf, buf.Length, throwOnEndOfStream: false, ctx.RequestAborted);
            if (n < buf.Length) Array.Resize(ref buf, n);
            return Results.Bytes(buf, "application/octet-stream");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
    }

    public List<FolderSyncStatus> GetStatus() =>
        _folders.Values.Select(f => new FolderSyncStatus(
            f.Id, f.Root, Directory.Exists(f.Root), f.Index.LiveCount, f.LastScan, f.Conflicts, f.HistoryRole,
            f.PeerStates().Select(p =>
                new PeerSyncStatus(p.Peer, p.State.Ok, p.State.LastSuccess, p.State.LastApplied, p.State.Error)).ToList(),
            f.Busy, f.Warning, f.HistoryBytes))
        .ToList();

    // ---------- служебное ----------

    private HttpRequestMessage Request(Uri url, HttpMethod? method = null)
    {
        method ??= HttpMethod.Get;
        var req = new HttpRequestMessage(method, url);
        req.Headers.Add(RoyAuth.Header, RoyAuth.SignRequest(_cfg.NetworkKey, method.Method, url.PathAndQuery));
        return req;
    }

    private void EnsureWatcher(FolderRuntime f)
    {
        if (f.Watcher is not null) return;
        try
        {
            var w = new FileSystemWatcher(f.Root)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName |
                               NotifyFilters.LastWrite | NotifyFilters.Size,
                InternalBufferSize = 64 * 1024,
            };
            var meta = Path.Combine(f.Root, PathGuard.MetaDir);
            void Kick(string? path)
            {
                if (path is not null && path.StartsWith(meta, StringComparison.OrdinalIgnoreCase)) return;
                try { if (f.Signal.CurrentCount == 0) f.Signal.Release(); }
                catch (SemaphoreFullException) { }
            }
            w.Created += (_, e) => Kick(e.FullPath);
            w.Changed += (_, e) => Kick(e.FullPath);
            w.Deleted += (_, e) => Kick(e.FullPath);
            w.Renamed += (_, e) => Kick(e.FullPath);
            w.Error += (_, _) => Kick(null);
            w.EnableRaisingEvents = true;
            f.Watcher = w;
        }
        catch (Exception ex)
        {
            // Например, сетевой диск без уведомлений — останется периодическое сканирование.
            _log.LogWarning("Папка {Id}: слежение за изменениями недоступно ({Error}), только опрос", f.Id, ex.Message);
        }
    }

    // ---------- надёжность (этап 8) ----------

    private const long DiskReserve = 512L * 1024 * 1024;

    private void Warn(FolderRuntime f, string text)
    {
        f.Warning = $"{DateTimeOffset.Now:dd.MM HH:mm} — {text}";
        _log.LogWarning("Папка {Id}: {Warning}", f.Id, text);
    }

    private static string PartName(IndexEntry r)
    {
        var p = Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(r.Path)));
        return $"{p[..16]}-{r.Hash[..Math.Min(16, r.Hash.Length)]}.part";
    }

    /// <summary>Не начинаем скачивание, если после него на диске останется меньше 512 МБ.</summary>
    private void EnsureSpace(FolderRuntime f, long need)
    {
        long free;
        try { free = new DriveInfo(Path.GetFullPath(f.Root)).AvailableFreeSpace; }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { return; }
        if (free - Math.Max(need, 0) >= DiskReserve) return;
        var text = $"мало места на диске: свободно {free / 1048576} МБ, нужно {need / 1048576} МБ и ещё запас 512 МБ. Новые файлы не скачиваются";
        if (f.Warning?.Contains("мало места") != true) Warn(f, text);
        throw new IOException(text);
    }

    /// <summary>Недокачанные части старше недели удаляем (раз в час).</summary>
    private void CleanupParts(FolderRuntime f)
    {
        if (DateTimeOffset.Now - f.LastPartsCleanup < TimeSpan.FromHours(1)) return;
        f.LastPartsCleanup = DateTimeOffset.Now;
        if (f.Warning?.Contains("мало места") == true) f.Warning = null;
        var dir = Path.Combine(f.Root, PathGuard.MetaDir, "tmp");
        if (!Directory.Exists(dir)) return;
        foreach (var file in Directory.EnumerateFiles(dir))
        {
            try
            {
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(file) > TimeSpan.FromDays(7)) File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static void EnsureMetaDir(FolderRuntime f)
    {
        var meta = new DirectoryInfo(Path.Combine(f.Root, PathGuard.MetaDir));
        if (meta.Exists) return;
        meta.Create();
        if (OperatingSystem.IsWindows()) meta.Attributes |= FileAttributes.Hidden;
    }
}

public sealed record StatePaths(string StateDir);

public sealed class FolderRuntime(string id, string root, FolderIndex index,
    IReadOnlyList<string> self, IReadOnlyList<string> exclude, long historyLimit)
{
    /// <summary>Маски собственных файлов Roy внутри папки (SelfPaths).</summary>
    public IReadOnlyList<string> Self { get; } = self;
    /// <summary>Исключения из настроек и собственные файлы Roy.</summary>
    public IReadOnlyList<string> Exclude { get; } = exclude;
    public string Id { get; } = id;
    public string Root { get; } = root;
    public FolderIndex Index { get; } = index;
    public SemaphoreSlim Signal { get; } = new(0, 1);
    public FileSystemWatcher? Watcher { get; set; }
    public DateTimeOffset? LastScan { get; set; }
    public bool MissingLogged { get; set; }
    public int Conflicts { get; set; }
    public SemaphoreSlim Gate { get; } = new(1, 1);
    public string HistoryRole { get; set; } = "";
    public DateTimeOffset LastCleanup { get; set; }
    public DateTimeOffset LastCollect { get; set; }
    /// <summary>Лимит истории в байтах, 0 — без лимита.</summary>
    public long HistoryLimit { get; } = historyLimit;
    public long HistoryBytes { get; set; }
    public bool HistoryDirty { get; set; } = true;
    public DateTimeOffset LastTrim { get; set; }
    public List<string> Busy { get; set; } = [];
    public string? Warning { get; set; }
    public DateTimeOffset LastPartsCleanup { get; set; }

    private readonly Dictionary<string, PeerRuntime> _peers = new();
    public PeerRuntime PeerState(string peer)
    {
        lock (_peers)
        {
            if (!_peers.TryGetValue(peer, out var s)) _peers[peer] = s = new PeerRuntime();
            return s;
        }
    }

    public List<(string Peer, PeerRuntime State)> PeerStates()
    {
        lock (_peers) return _peers.OrderBy(p => p.Key).Select(p => (p.Key, p.Value)).ToList();
    }
}

public sealed class PeerRuntime
{
    public bool Ok { get; set; }
    public DateTimeOffset? LastSuccess { get; set; }
    public int LastApplied { get; set; }
    public string? Error { get; set; }
}
