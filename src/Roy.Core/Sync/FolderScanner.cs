using System.IO.Enumeration;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;

namespace Roy.Core.Sync;

/// <summary>Сканирует папку и обновляет индекс: новые, изменённые и удалённые файлы.</summary>
public static class FolderScanner
{
    public static async Task<int> ScanAsync(string root, FolderIndex index, string nodeName,
        IReadOnlyList<string> exclude, ILogger log, CancellationToken ct, ScanStats? stats = null)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var changes = 0;
        var opts = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            // Ссылки не обходим: иначе можно выйти за пределы папки.
            AttributesToSkip = FileAttributes.ReparsePoint,
        };

        foreach (var file in new DirectoryInfo(root).EnumerateFiles("*", opts))
        {
            ct.ThrowIfCancellationRequested();
            var raw = Path.GetRelativePath(root, file.FullName);
            if (!PathGuard.TryNormalize(raw, out var rel)) continue;
            if (IsExcluded(rel, exclude)) continue;
            seen.Add(rel);

            long size, mtime;
            try
            {
                size = file.Length;
                mtime = new DateTimeOffset(file.LastWriteTimeUtc).ToUnixTimeMilliseconds();
            }
            catch (IOException) { continue; }

            var cur = index.Get(rel);
            if (cur is { Deleted: false } && cur.Size == size && cur.MtimeMs == mtime) continue;

            string hash;
            try { hash = await HashFileAsync(file.FullName, ct); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log.LogDebug("Пропуск {Path}: {Error}", rel, ex.Message);
                stats?.Busy.Add(rel);
                continue;
            }

            if (cur is { Deleted: false } && cur.Hash == hash)
            {
                cur.Size = size;
                cur.MtimeMs = mtime;
                index.Put(cur);
                continue;
            }

            var ver = index.NextVersion();
            index.Put(new IndexEntry
            {
                Path = rel, Size = size, MtimeMs = mtime, Hash = hash,
                Version = ver, Origin = nodeName,
                Vv = Bump(cur, nodeName, ver),
            });
            changes++;
        }

        var live = index.LiveEntries();
        if (stats is not null) stats.LiveBefore = live.Count;
        if (seen.Count == 0 && live.Count > 0)
        {
            // Папка внезапно пуста (диск отключён?) — не рассылаем массовое удаление.
            log.LogWarning("Папка {Root} пуста, а в индексе {Count} файлов — удаление не распространяю", root, live.Count);
            return changes;
        }

        foreach (var e in live)
        {
            if (seen.Contains(e.Path) || IsExcluded(e.Path, exclude)) continue;
            e.Deleted = true;
            e.Hash = "";
            e.Size = 0;
            var dv = index.NextVersion();
            e.Vv = Bump(e, nodeName, dv);
            e.Version = dv;
            e.Origin = nodeName;
            index.Put(e);
            changes++;
            if (stats is not null) stats.Deleted++;
        }
        return changes;
    }

    /// <summary>Вектор новой локальной правки: всё, что видела прежняя версия, плюс наш номер.</summary>
    private static Dictionary<string, long> Bump(IndexEntry? prev, string node, long ver)
    {
        var vv = prev is null ? new Dictionary<string, long>() : VersionVector.Of(prev);
        vv[node] = ver;
        return vv;
    }

    public static bool IsExcluded(string rel, IReadOnlyList<string> exclude)
    {
        if (exclude.Count == 0) return false;
        var name = Path.GetFileName(rel);
        foreach (var mask in exclude)
        {
            if (FileSystemName.MatchesSimpleExpression(mask, rel, ignoreCase: true) ||
                FileSystemName.MatchesSimpleExpression(mask, name, ignoreCase: true))
                return true;
        }
        return false;
    }

    /// <summary>Открытые другими программами файлы читаем с общим доступом.</summary>
    public static FileStream OpenShared(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, useAsync: true);

    public static async Task<string> HashFileAsync(string path, CancellationToken ct)
    {
        await using var fs = OpenShared(path);
        var hash = await SHA256.HashDataAsync(fs, ct);
        return Convert.ToHexStringLower(hash);
    }
}

/// <summary>Подробности сканирования: занятые файлы и число удалений (этап 8).</summary>
public sealed class ScanStats
{
    public List<string> Busy { get; } = [];
    public int Deleted { get; set; }
    public int LiveBefore { get; set; }

    /// <summary>Пропало сразу много файлов: не меньше 20 и больше половины папки.</summary>
    public static bool IsMass(int deleted, int liveBefore) => deleted >= 20 && deleted * 2 > liveBefore;
}
