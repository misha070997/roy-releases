namespace Roy.Core.Sync;

/// <summary>
/// Собственные файлы Roy (переносная версия, config.json с ключом сети, state, logs) внутри синхронизируемой папки.
/// Их нельзя ни рассылать, ни принимать: у каждого узла они свои.
/// </summary>
public static class SelfPaths
{
    /// <summary>Маски исключений относительно корня папки (в формате FolderScanner.IsExcluded).</summary>
    public static List<string> Masks(string root, string configPath, string stateDir, string logDir, string? portableRoot)
    {
        var masks = new List<string>();
        var config = Path.GetFullPath(configPath);

        foreach (var dir in new[] { portableRoot, Path.GetDirectoryName(config), stateDir, logDir })
            if (!string.IsNullOrEmpty(dir) && Inside(root, dir) is { } rel)
                Add(rel + "/*");

        // Папка синхронизации может совпадать с папкой настроек — тогда исключаем сам файл.
        if (Inside(root, config) is { } file) Add(file);
        return masks;

        void Add(string m)
        {
            if (!masks.Contains(m, StringComparer.OrdinalIgnoreCase)) masks.Add(m);
        }
    }

    /// <summary>Путь относительно корня, если он строго внутри корня; иначе null.</summary>
    private static string? Inside(string root, string path)
    {
        var rel = Path.GetRelativePath(Path.GetFullPath(root), Path.GetFullPath(path));
        if (rel == "." || Path.IsPathRooted(rel)) return null;
        rel = rel.Replace(Path.DirectorySeparatorChar, '/');
        return rel == ".." || rel.StartsWith("../", StringComparison.Ordinal) ? null : rel;
    }
}
