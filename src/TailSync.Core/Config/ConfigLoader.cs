using System.Security.Cryptography;
using System.Text.Json;

namespace TailSync.Core.Config;

public static class ConfigLoader
{
    /// <summary>
    /// Порядок: --config путь → переменная TAILSYNC_CONFIG →
    /// Windows: %ProgramData%\TailSync\config.json, Linux: /config/config.json.
    /// </summary>
    public static string ResolveConfigPath(string[] args)
    {
        var i = Array.IndexOf(args, "--config");
        if (i >= 0 && i + 1 < args.Length) return args[i + 1];

        var env = Environment.GetEnvironmentVariable("TAILSYNC_CONFIG");
        if (!string.IsNullOrWhiteSpace(env)) return env;

        return OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "TailSync", "config.json")
            : "/config/config.json";
    }

    /// <summary>Читает конфиг; если его нет — создаёт с новым ключом сети.</summary>
    public static NodeConfig LoadOrCreate(string path)
    {
        if (File.Exists(path))
        {
            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize(json, TailSyncJsonContext.Default.NodeConfig) ?? new NodeConfig();
        }

        var config = new NodeConfig
        {
            NetworkKey = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant(),
        };
        Save(path, config);
        return config;
    }

    public static void Save(string path, NodeConfig config)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllText(path, JsonSerializer.Serialize(config, TailSyncJsonContext.Default.NodeConfig));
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

    private static string BaseDir(string configPath) => Path.GetDirectoryName(Path.GetFullPath(configPath))!;

    public static string ResolveLogDirectory(NodeConfig c, string configPath) =>
        string.IsNullOrWhiteSpace(c.LogDirectory) ? Path.Combine(BaseDir(configPath), "logs") : ExpandPath(c.LogDirectory);

    public static string ResolveTaildropInbox(NodeConfig c, string configPath) =>
        string.IsNullOrWhiteSpace(c.TaildropInbox) ? Path.Combine(BaseDir(configPath), "inbox") : ExpandPath(c.TaildropInbox);
}
