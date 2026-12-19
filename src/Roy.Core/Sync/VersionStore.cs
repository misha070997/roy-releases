using System.Globalization;
using System.Text.RegularExpressions;

namespace Roy.Core.Sync;

/// <summary>Одна сохранённая старая версия файла.</summary>
public sealed record FileVersionInfo(string Path, string Id, DateTimeOffset Saved, long Size, string Hash, string? Node = null);

/// <summary>Результат восстановления версии.</summary>
public sealed record HistoryRestoreResult(bool Ok, string Message);

/// <summary>
/// История файлов (этап 4): &lt;папка&gt;/.roy/history/&lt;путь файла&gt;/&lt;время&gt;_&lt;sha256&gt;.
/// Время изменения копии = время последнего обращения (сохранение, отдача, восстановление):
/// по нему идёт автоочистка версий, к которым давно не обращались.
/// </summary>
public static partial class VersionStore
{
    public const string HistoryDir = "history";
    private const string TimeFormat = "yyyyMMdd'T'HHmmssfff'Z'";

    [GeneratedRegex("^(?<t>\\d{8}T\\d{9}Z)_(?<h>[0-9a-f]{64})$")]
    private static partial Regex IdRx();

    public static string Root(string folderRoot) => System.IO.Path.Combine(folderRoot, PathGuard.MetaDir, HistoryDir);

    private static string Dir(string folderRoot, string rel) =>
        System.IO.Path.Combine(Root(folderRoot), rel.Replace('/', System.IO.Path.DirectorySeparatorChar));

    /// <summary>Переносит файл в историю. Возвращает id версии.</summary>
    public static async Task<string> SaveAsync(string folderRoot, string full, string rel, string? hash, CancellationToken ct)
    {
        hash ??= await FolderScanner.HashFileAsync(full, ct);
        var dir = Dir(folderRoot, rel);
        Directory.CreateDirectory(dir);
        var id = $"{DateTime.UtcNow.ToString(TimeFormat, CultureInfo.InvariantCulture)}_{hash}";
        var dest = System.IO.Path.Combine(dir, id);
        if (File.Exists(dest)) File.Delete(dest); // та же секунда и то же содержимое — дубликат
        File.Move(full, dest);
        File.SetLastWriteTimeUtc(dest, DateTime.UtcNow);
        return id;
    }

    /// <summary>Версии одного файла, новые сверху. Путь пустой — все файлы папки.</summary>
    public static List<FileVersionInfo> List(string folderRoot, string? rel)
    {
        var result = new List<FileVersionInfo>();
        var root = Root(folderRoot);
        if (!Directory.Exists(root)) return result;

        IEnumerable<string> files;
        if (string.IsNullOrEmpty(rel))
            files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories);
        else
        {
            var dir = Dir(folderRoot, rel);
            files = Directory.Exists(dir) ? Directory.EnumerateFiles(dir) : [];
        }

        foreach (var file in files)
        {
            var m = IdRx().Match(System.IO.Path.GetFileName(file));
            if (!m.Success) continue;
            var path = System.IO.Path.GetRelativePath(root, System.IO.Path.GetDirectoryName(file)!).Replace('\\', '/');
            var saved = DateTimeOffset.ParseExact(m.Groups["t"].Value, TimeFormat, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal);
            result.Add(new FileVersionInfo(path, m.Value, saved, new FileInfo(file).Length, m.Groups["h"].Value));
        }
        return result.OrderBy(v => v.Path, StringComparer.Ordinal).ThenByDescending(v => v.Saved).ToList();
    }

    /// <summary>Полный путь к копии версии или null, если id/путь недопустимы или версии нет.</summary>
    public static string? Find(string folderRoot, string rel, string id)
    {
        if (!IdRx().IsMatch(id)) return null;
        var file = System.IO.Path.Combine(Dir(folderRoot, rel), id);
        return File.Exists(file) ? file : null;
    }

    public static string HashOf(string id) => id[(id.IndexOf('_') + 1)..];

    /// <summary>Отмечает обращение к версии — продлевает её срок хранения.</summary>
    public static void Touch(string file)
    {
        try { File.SetLastWriteTimeUtc(file, DateTime.UtcNow); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>
    /// Удаляет версии, к которым не обращались дольше keep. Старые копии этапов 1–3
    /// (.roy/versions) не трогаются: у них нет отметки обращения. Возвращает число удалённых файлов.
    /// </summary>
    public static int Cleanup(string folderRoot, TimeSpan keep)
    {
        var limit = DateTime.UtcNow - keep;
        var removed = 0;
        var root = Root(folderRoot);
        if (Directory.Exists(root))
        {
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).ToList())
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) >= limit) continue;
                    File.Delete(file);
                    removed++;
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            RemoveEmptyDirs(root);
        }
        return removed;
    }

    /// <summary>
    /// Укладывает историю в limit байт (0 — без лимита): новые версии остаются, самые старые удаляются.
    /// Версия, которая одна больше остатка, пропускается и не вытесняет остальные.
    /// </summary>
    public static (int Removed, long Bytes) Trim(string folderRoot, long limit)
    {
        var removed = 0;
        long total = 0;
        foreach (var v in List(folderRoot, null).OrderByDescending(v => v.Saved).ThenBy(v => v.Path, StringComparer.Ordinal))
        {
            if (limit <= 0 || total + v.Size <= limit) { total += v.Size; continue; }
            try
            {
                File.Delete(System.IO.Path.Combine(Dir(folderRoot, v.Path), v.Id));
                removed++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { total += v.Size; }
        }
        if (removed > 0) RemoveEmptyDirs(Root(folderRoot));
        return (removed, total);
    }

    /// <summary>
    /// Останется ли версия v после Trim. Иначе её не скачиваем: вытесненную лимитом версию
    /// архив забирал бы с других узлов снова и снова.
    /// </summary>
    public static bool Fits(IEnumerable<FileVersionInfo> mine, FileVersionInfo v, long limit) =>
        limit <= 0 || mine.Where(m => m.Saved > v.Saved).Sum(m => m.Size) + v.Size <= limit;

    private static void RemoveEmptyDirs(string dir)
    {
        foreach (var sub in Directory.EnumerateDirectories(dir).ToList())
        {
            RemoveEmptyDirs(sub);
            try { if (!Directory.EnumerateFileSystemEntries(sub).Any()) Directory.Delete(sub); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
