namespace Roy.Core.Status;

/// <summary>
/// Веб-окно не может само открыть выбор папки, запросить права администратора или запустить терминал.
/// Оно ставит задачу службе, а значок в трее (Roy.exe, работает под пользователем) забирает её и выполняет.
/// </summary>
public sealed record TrayTask(string Id, string Kind, string Arg);

public sealed record TrayTaskState(bool Done, bool Ok, string Result);

public sealed record SaveResult(bool Ok, string Message);

/// <summary>Вход в веб-окно сервера.</summary>
public sealed record LoginRequest(string User, string Password);

/// <summary>Server — окно сервера (без значка в трее), Login — вход по паролю, Root — папка, внутри которой выбирают папки.</summary>
public sealed record WebInfo(bool Server, bool Login, string Root);

public static class TrayTaskKinds
{
    public const string PickFolder = "pick-folder";      // → путь (и права служебной учётке на папку)
    public const string OpenPath = "open-path";          // arg: путь к файлу или папке
    public const string Ssh = "ssh";                     // arg: имя пользователя (включить) или "" (выключить)
    public const string SshConnect = "ssh-connect";      // arg: user@host
    public const string TailRemoteHere = "tailremote-here";
    public const string TailRemoteRemote = "tailremote-remote"; // arg: user@host
    public const string Tools = "tools";                 // окно обслуживания (диагностика, обновление, удаление)
    public const string SigningKey = "signing-key";      // → открытый ключ подписи (создаётся при необходимости)
    public const string PublishUpdate = "publish-update"; // arg: устройства через запятую → итог
    public const string OpenUrl = "open-url";            // arg: адрес сайта
}
