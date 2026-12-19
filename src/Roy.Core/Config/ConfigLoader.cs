using System.Security.Cryptography;
using System.Text.Json;

namespace Roy.Core.Config;

public static class ConfigLoader
{
    /// <summary>
    /// Порядок: --config путь → переменная ROY_CONFIG →
    /// Windows: %ProgramData%\Roy\config.json, Linux: /config/config.json.
    /// </summary>
    public static string ResolveConfigPath(string[] args)
    {
        var i = Array.IndexOf(args, "--config");
        if (i >= 0 && i + 1 < args.Length) return args[i + 1];

        var env = Environment.GetEnvironmentVariable("ROY_CONFIG");
        if (!string.IsNullOrWhiteSpace(env)) return env;

        if (PortableRoot() is { } root) return Path.Combine(root, "data", "config.json");

        return OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Roy", "config.json")
            : "/config/config.json";
    }

    /// <summary>
    /// Переносная версия: рядом с exe или уровнем выше лежит файл portable.txt.
    /// Тогда все данные — в папке data рядом с ним, без службы и прав администратора.
    /// </summary>
    public static string? PortableRoot()
    {
        if (!OperatingSystem.IsWindows()) return null;
        var dir = Path.GetDirectoryName(Environment.ProcessPath ?? AppContext.BaseDirectory);
        for (var i = 0; i < 2 && dir is not null; i++, dir = Path.GetDirectoryName(dir))
            if (File.Exists(Path.Combine(dir, "portable.txt"))) return dir;
        return null;
    }

    /// <summary>Читает конфиг; если его нет — создаёт с новым ключом сети.</summary>
    public static NodeConfig LoadOrCreate(string path)
    {
        if (File.Exists(path))
        {
            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize(json, RoyJsonContext.Default.NodeConfig) ?? new NodeConfig();
        }

        var config = new NodeConfig
        {
            NetworkKey = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant(),
        };
        Save(path, config);
        return config;
    }

    /// <summary>
    /// Проверка безопасности конфига. Пустой/короткий/шаблонный ключ = открытый доступ к агенту,
    /// поэтому с таким ключом агент не стартует.
    /// </summary>
    public static List<string> Validate(NodeConfig c)
    {
        var errors = new List<string>();
        var key = c.NetworkKey ?? "";
        if (key.Length < 32 || !key.All(Uri.IsHexDigit))
            errors.Add("networkKey должен быть hex-строкой не короче 32 символов (скопируйте ключ с первого узла).");
        if (c.Port is < 1 or > 65535)
            errors.Add("port вне диапазона 1–65535.");
        if (c.NodeRole is not (NodeRoles.Worker or NodeRoles.Archive))
            errors.Add("nodeRole: worker или archive.");
        if (c.TransportMode is not (TransportModes.Agent or TransportModes.Taildrop or TransportModes.Mixed))
            errors.Add("transportMode: agent, taildrop или mixed.");
        if (c.AccountMode is not (AccountModes.ServiceAccount or AccountModes.Mapping))
            errors.Add("accountMode: service-account или mapping.");
        foreach (var f in c.Folders)
        {
            if (f.Id.Length is 0 or > 64 || !f.Id.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_'))
                errors.Add($"folders: id «{f.Id}» — только латиница, цифры, '-' и '_', до 64 символов.");
            if (string.IsNullOrWhiteSpace(f.Path))
                errors.Add($"folders: у папки «{f.Id}» не указан path.");
            if (f.HistoryLimitGb is < 0 or > 100_000)
                errors.Add($"Папка «{f.Id}»: лимит истории — от 0 до 100000 ГБ.");
        }
        if (c.Folders.Select(f => f.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != c.Folders.Count)
            errors.Add("folders: id папок повторяются.");
        foreach (var p in c.Peers)
            if (TryPeerUri(p) is null)
                errors.Add($"peers: не понимаю адрес «{p}» (пример: pc2:47800).");
        if (c.DiscoveryPort is < 1 or > 65535 || c.DiscoveryPort == c.Port)
            errors.Add("discoveryPort: 1–65535 и не равен port.");
        if (c.SyncIntervalSeconds is < 5 or > 3600)
            errors.Add("syncIntervalSeconds: от 5 до 3600.");
        if (!string.IsNullOrWhiteSpace(c.UpdateKey) && !Fleet.UpdatePackage.IsValidPublicKey(c.UpdateKey.Trim()))
            errors.Add("updateKey: это не открытый ключ обновлений Roy (скопируйте его с ПК администратора).");
        return errors;
    }

    public static void Save(string path, NodeConfig config)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        // В файле ключ сети: на Linux новый файл читает только владелец (права существующего не трогаем)
        if (!OperatingSystem.IsWindows() && !File.Exists(path))
            using (new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            })) { }
        File.WriteAllText(path, JsonSerializer.Serialize(config, RoyJsonContext.Default.NodeConfig));
    }

    /// <summary>Раскрывает переменные в пути: %USERPROFILE%, %DESKTOP% и т.п.</summary>
    public static string ExpandPath(string path)
    {
        if (OperatingSystem.IsWindows() && path.Contains("%DESKTOP%", StringComparison.OrdinalIgnoreCase))
        {
            path = path.Replace("%DESKTOP%",
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                StringComparison.OrdinalIgnoreCase);
        }
        return Environment.ExpandEnvironmentVariables(path);
    }

    /// <summary>"pc2:47800" → http://pc2:47800/. null, если адрес непонятный.</summary>
    public static Uri? TryPeerUri(string peer)
    {
        if (string.IsNullOrWhiteSpace(peer)) return null;
        var s = peer.Trim().TrimEnd('/');
        if (!s.Contains("://")) s = "http://" + s;
        return Uri.TryCreate(s + "/", UriKind.Absolute, out var u) && u.Scheme is "http" or "https" && u.AbsolutePath == "/"
            ? u : null;
    }

    public static string ResolveStateDirectory(string configPath) => Path.Combine(BaseDir(configPath), "state");

    private static string BaseDir(string configPath) => Path.GetDirectoryName(Path.GetFullPath(configPath))!;

    public static string ResolveLogDirectory(NodeConfig c, string configPath) =>
        string.IsNullOrWhiteSpace(c.LogDirectory) ? Path.Combine(BaseDir(configPath), "logs") : ExpandPath(c.LogDirectory);

    public static string ResolveTaildropInbox(NodeConfig c, string configPath) =>
        string.IsNullOrWhiteSpace(c.TaildropInbox) ? Path.Combine(BaseDir(configPath), "inbox") : ExpandPath(c.TaildropInbox);
}
