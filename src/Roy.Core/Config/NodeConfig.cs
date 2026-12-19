namespace Roy.Core.Config;

/// <summary>Настройки одного узла (config.json).</summary>
public sealed class NodeConfig
{
    /// <summary>Имя узла в сети. По умолчанию — имя компьютера.</summary>
    public string NodeName { get; set; } = Environment.MachineName;

    /// <summary>worker — ПК (актуальные файлы), archive — сервер (полная копия + .versions).</summary>
    public string NodeRole { get; set; } = NodeRoles.Worker;

    /// <summary>Общий ключ сети. Одинаковый на всех узлах.</summary>
    public string NetworkKey { get; set; } = "";

    /// <summary>Приоритет временного хранения истории, если архивов нет в сети (больше — важнее).</summary>
    public int Priority { get; set; } = 0;

    public string ListenAddress { get; set; } = "0.0.0.0";
    public int Port { get; set; } = 47800;

    /// <summary>agent | taildrop | mixed (Taildrop основной, агент запасной).</summary>
    public string TransportMode { get; set; } = TransportModes.Agent;

    /// <summary>Папка приёма Taildrop (inbox). Пусто — по умолчанию рядом с конфигом.</summary>
    public string TaildropInbox { get; set; } = "";

    /// <summary>service-account (скрытая учётка roy-svc) | mapping (сопоставление учёток).</summary>
    public string AccountMode { get; set; } = AccountModes.ServiceAccount;

    /// <summary>Сопоставление учёток для режима mapping: ключ — "узел\учётка" автора, значение — местная учётка.</summary>
    public Dictionary<string, string> AccountMap { get; set; } = new();

    /// <summary>Ставить Tailscale без вопроса, если его нет.</summary>
    public bool TailscaleAutoInstall { get; set; } = false;

    /// <summary>Папка логов. Пусто — рядом с конфигом.</summary>
    public string LogDirectory { get; set; } = "";

    public List<SyncFolder> Folders { get; set; } = new();

    /// <summary>Другие узлы: "pc2:47800", "100.64.0.2:47800" или "http://nas:47800". Необязательно: узлы находятся сами через Tailscale и локальную сеть.</summary>
    public List<string> Peers { get; set; } = new();

    /// <summary>Как часто опрашивать узлы и пересканировать папки (секунды). Изменения на диске ловятся сразу.</summary>
    public int SyncIntervalSeconds { get; set; } = 15;

    /// <summary>Искать узлы в локальной сети UDP-маяками (работает и без Tailscale).</summary>
    public bool LanDiscovery { get; set; } = true;

    /// <summary>UDP-порт маяков. Одинаковый на всех узлах.</summary>
    public int DiscoveryPort { get; set; } = 47801;

    /// <summary>Пробовать устройства из Tailscale (на них агент слушает тот же port).</summary>
    public bool TailscalePeers { get; set; } = true;

    /// <summary>Сколько дней хранить старую версию без обращения к ней (архив или ПК-хранитель истории).</summary>
    public int HistoryDays { get; set; } = 30;

    /// <summary>Сколько часов ПК держит историю, когда её хранит кто-то другой (архив забирает версии к себе).</summary>
    public int HistoryBufferHours { get; set; } = 24;

    /// <summary>Этап 5: пересылать запросы между узлами, которые не видят друг друга напрямую.</summary>
    public bool Relay { get; set; } = true;

    /// <summary>Этап 7: открытый ключ подписи обновлений (base64). Пусто — обновления по сети не принимаются.</summary>
    public string UpdateKey { get; set; } = "";

    /// <summary>Учётка Windows, под которой можно войти на этот ПК по SSH с других устройств Roy. Пусто — SSH выключен.</summary>
    public string SshUser { get; set; } = "";

    /// <summary>Веб-окно на сервере: логин и PBKDF2-хеш пароля (команда Roy.Agent setup). Пусто — окно только с этого компьютера.</summary>
    public string WebUser { get; set; } = "";
    public string WebPasswordHash { get; set; } = "";

    /// <summary>Маски исключений. По умолчанию пусто.</summary>
    public List<string> Exclude { get; set; } = new();
}

public sealed class SyncFolder
{
    /// <summary>Одинаковый Id на всех узлах = одна и та же папка.</summary>
    public string Id { get; set; } = "";

    /// <summary>Путь, можно с переменными: %USERPROFILE%\Documents, %DESKTOP%.</summary>
    public string Path { get; set; } = "";

    /// <summary>
    /// Сколько ГБ на этом устройстве могут занимать старые версии (.roy/history). 0 — без лимита.
    /// Ноль не пишется в JSON: папки входят в подписанные общие настройки, и лишнее поле сломало бы подпись у прежних версий.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int HistoryLimitGb { get; set; }
}

public static class NodeRoles
{
    public const string Worker = "worker";
    public const string Archive = "archive";
}

public static class TransportModes
{
    public const string Agent = "agent";
    public const string Taildrop = "taildrop";
    public const string Mixed = "mixed";
}

public static class AccountModes
{
    public const string ServiceAccount = "service-account";
    public const string Mapping = "mapping";
}
