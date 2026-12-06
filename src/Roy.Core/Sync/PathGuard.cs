namespace Roy.Core.Sync;

/// <summary>
/// Защита путей, пришедших от других узлов: никаких "..", абсолютных путей, ':' (ADS),
/// имён устройств Windows, служебной папки .roy и выхода за корень через ссылки.
/// </summary>
public static class PathGuard
{
    public const string MetaDir = ".roy";

    private static readonly char[] Invalid = ['<', '>', ':', '"', '|', '?', '*', '\\'];

    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>Проверяет и приводит путь к виду "a/b/c.txt".</summary>
    public static bool TryNormalize(string? input, out string result)
    {
        result = "";
        if (string.IsNullOrEmpty(input) || input.Length > 1024) return false;

        var parts = input.Replace('\\', '/').Split('/');
        foreach (var part in parts)
        {
            if (part.Length == 0 || part == "." || part == "..") return false;
            if (part.IndexOfAny(Invalid) >= 0 || part.Any(char.IsControl)) return false;
            if (part.EndsWith(' ') || part.EndsWith('.')) return false;
            var stem = part.Split('.')[0];
            if (Reserved.Contains(stem)) return false;
        }
        if (parts[0].Equals(MetaDir, StringComparison.OrdinalIgnoreCase)) return false;

        result = string.Join('/', parts);
        return true;
    }

    /// <summary>Полный путь внутри корня. Бросает исключение, если путь выходит за корень.</summary>
    public static string ToFull(string root, string rel)
    {
        var rootFull = RootWithSep(root);
        var full = Path.GetFullPath(Path.Combine(rootFull, rel.Replace('/', Path.DirectorySeparatorChar)));
        if (!full.StartsWith(rootFull, Comparison))
            throw new UnauthorizedAccessException($"Путь вне папки синхронизации: {rel}");
        return full;
    }

    /// <summary>Есть ли между корнем и файлом символическая ссылка / точка соединения.</summary>
    public static bool HasReparsePoint(string root, string full)
    {
        var rootFull = RootWithSep(root);
        var dir = Path.GetDirectoryName(full);
        // Проверяем только папки строго внутри корня (сам корень может быть ссылкой — это выбор владельца).
        while (dir is not null && dir.StartsWith(rootFull, Comparison))
        {
            if (Directory.Exists(dir) && new DirectoryInfo(dir).Attributes.HasFlag(FileAttributes.ReparsePoint)) return true;
            dir = Path.GetDirectoryName(dir);
        }
        return File.Exists(full) && new FileInfo(full).Attributes.HasFlag(FileAttributes.ReparsePoint);
    }

    private static string RootWithSep(string root) =>
        Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

    private static StringComparison Comparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
}
