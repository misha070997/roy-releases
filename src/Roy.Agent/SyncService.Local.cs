using Roy.Core;
using Roy.Core.Status;

namespace Roy.Agent;

/// <summary>Этап 6: данные для окна на этом же компьютере (/api/local).</summary>
public sealed partial class SyncService
{
    public const string ConflictMarker = " (конфликт ";

    /// <summary>Файлы папки, в имени которых есть q (без q — последние изменённые). Не больше 200.</summary>
    public IResult LocalFiles(string id, string? q)
    {
        var f = Find(id);
        if (f is null) return Results.NotFound();
        var items = f.Index.LiveEntries()
            .Where(e => string.IsNullOrWhiteSpace(q) || e.Path.Contains(q.Trim(), StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(e => e.MtimeMs)
            .Take(200)
            .Select(e => Item(f.Id, e))
            .ToList();
        return Results.Json(items, RoyJsonContext.Default.ListLocalFileItem);
    }

    /// <summary>Копии конфликтов во всех папках: «имя (конфликт узел хеш).ext».</summary>
    public List<LocalFileItem> LocalConflicts() =>
        _folders.Values
            .SelectMany(f => f.Index.LiveEntries()
                .Where(e => e.Path.Contains(ConflictMarker, StringComparison.Ordinal) &&
                            !Roy.Core.Sync.FolderScanner.IsExcluded(e.Path, f.Self))
                .Select(e => Item(f.Id, e)))
            .OrderByDescending(i => i.Modified)
            .ToList();

    private static LocalFileItem Item(string folder, Roy.Core.Sync.IndexEntry e) =>
        new(folder, e.Path, e.Size, DateTimeOffset.FromUnixTimeMilliseconds(e.MtimeMs));
}
