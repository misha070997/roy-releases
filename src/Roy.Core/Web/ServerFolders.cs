using Roy.Core.Sync;

namespace Roy.Core.Web;

public sealed record ServerDirs(string Path, string? Parent, List<string> Dirs);

/// <summary>
/// Выбор папки в веб-окне сервера. Контейнер видит только подключённую папку (ROY_DATA, обычно /data):
/// показываем и создаём папки строго внутри неё.
/// </summary>
public static class ServerFolders
{
    /// <summary>Полный путь, если он внутри root (или сам root) и не проходит через ссылки; иначе null.</summary>
    public static string? Resolve(string root, string? path)
    {
        var top = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (string.IsNullOrWhiteSpace(path)) return top;
        if (!Path.IsPathRooted(path)) return null;
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (full == top) return top;
        if (!full.StartsWith(top + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return null;
        for (var d = new DirectoryInfo(full); d is not null && d.FullName.Length > top.Length; d = d.Parent)
            if (d.Exists && d.Attributes.HasFlag(FileAttributes.ReparsePoint)) return null;
        return full;
    }

    public static ServerDirs? List(string root, string? path)
    {
        if (Resolve(root, path) is not { } full || !Directory.Exists(full)) return null;
        var opts = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        var dirs = new DirectoryInfo(full).EnumerateDirectories("*", opts).Select(d => d.Name)
            .Where(n => !n.StartsWith('.') && n is not ("@eaDir" or "#recycle" or "lost+found"))
            .Order(StringComparer.OrdinalIgnoreCase).Take(1000).ToList();
        return new ServerDirs(full, full == Resolve(root, null) ? null : Path.GetDirectoryName(full), dirs);
    }

    /// <summary>Создаёт папку name внутри parent. Возвращает путь; null — недопустимое имя или место.</summary>
    public static string? Create(string root, string parent, string name)
    {
        name = name.Trim();
        if (name.Contains('/') || name.StartsWith('.') || !PathGuard.TryNormalize(name, out _)) return null;
        if (Resolve(root, parent) is not { } p || !Directory.Exists(p)) return null;
        var full = Path.Combine(p, name);
        Directory.CreateDirectory(full);
        return full;
    }
}
