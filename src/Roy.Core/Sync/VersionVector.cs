namespace Roy.Core.Sync;

public enum VvOrder { Equal, Newer, Older, Concurrent }

/// <summary>
/// Векторные часы версий: для каждого узла — номер его последней правки, которую видела эта версия.
/// Позволяют отличить «новее» от «изменено параллельно на двух узлах» (конфликт).
/// </summary>
public static class VersionVector
{
    /// <summary>Вектор записи. У записей старого формата (без вектора) — {Origin: Version}.</summary>
    public static Dictionary<string, long> Of(IndexEntry e) =>
        e.Vv.Count > 0 ? new(e.Vv, StringComparer.Ordinal)
        : e.Origin.Length > 0 ? new(StringComparer.Ordinal) { [e.Origin] = e.Version }
        : new(StringComparer.Ordinal);

    /// <summary>Как a относится к b.</summary>
    public static VvOrder Compare(IReadOnlyDictionary<string, long> a, IReadOnlyDictionary<string, long> b)
    {
        bool aBigger = false, bBigger = false;
        foreach (var (node, av) in a)
        {
            var bv = b.GetValueOrDefault(node);
            if (av > bv) aBigger = true;
            else if (av < bv) bBigger = true;
        }
        foreach (var (node, bv) in b)
            if (!a.ContainsKey(node) && bv > 0) bBigger = true;

        return (aBigger, bBigger) switch
        {
            (false, false) => VvOrder.Equal,
            (true, false) => VvOrder.Newer,
            (false, true) => VvOrder.Older,
            _ => VvOrder.Concurrent,
        };
    }

    public static VvOrder Compare(IndexEntry a, IndexEntry b) => Compare(Of(a), Of(b));

    /// <summary>Поэлементный максимум — версия, которая «видела» обе.</summary>
    public static Dictionary<string, long> Merge(IReadOnlyDictionary<string, long> a, IReadOnlyDictionary<string, long> b)
    {
        var m = new Dictionary<string, long>(a, StringComparer.Ordinal);
        foreach (var (node, v) in b)
            if (v > m.GetValueOrDefault(node)) m[node] = v;
        return m;
    }

    /// <summary>
    /// Кто побеждает в конфликте — одинаково на всех узлах.
    /// Правка важнее удаления; иначе — бо́льшая версия Лэмпорта, затем имя узла.
    /// </summary>
    public static bool Wins(IndexEntry a, IndexEntry b)
    {
        if (a.Deleted != b.Deleted) return !a.Deleted;
        return IndexEntry.IsNewer(a, b);
    }

    /// <summary>Имя копии проигравшей версии: «отчёт (конфликт ПК-2 1a2b3c4d).docx». Одинаково на всех узлах.</summary>
    public static string ConflictPath(IndexEntry loser)
    {
        var slash = loser.Path.LastIndexOf('/');
        var dir = slash >= 0 ? loser.Path[..(slash + 1)] : "";
        var name = loser.Path[(slash + 1)..];
        var dot = name.LastIndexOf('.');
        var (stem, ext) = dot > 0 ? (name[..dot], name[dot..]) : (name, "");
        var origin = new string(loser.Origin.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray());
        if (origin.Length == 0) origin = "узел";
        var hash = loser.Hash.Length >= 8 ? loser.Hash[..8] : loser.Hash;
        return $"{dir}{stem} (конфликт {origin} {hash}){ext}";
    }

    public static bool IsConflictCopy(string path) => path.Contains(" (конфликт ", StringComparison.Ordinal);
}
