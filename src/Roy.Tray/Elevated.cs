using System.ComponentModel;
using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using Roy.Core.Config;

namespace Roy.Tray;

/// <summary>
/// Действия с правами администратора: значок запускает сам себя через запрос Windows (UAC) с ключом.
/// Ошибка пишется в файл рядом с временным файлом результата.
/// </summary>
public static class ConfigApply
{
    public const string SshOnArg = "--ssh-on", SshOffArg = "--ssh-off", GrantArg = "--grant";
    private const string SvcUser = "roy-svc";

    /// <summary>Обработка служебных ключей. null — обычный запуск значка.</summary>
    public static int? HandleArgs(string[] args)
    {
        string? Arg(string name, int k = 1) { var i = Array.IndexOf(args, name); return i >= 0 && i + k < args.Length ? args[i + k] : null; }

        if (Arg(SshSetup.KeyArg) is { } keyPath && Arg(SshSetup.KeyArg, 2) is { } sid) return SshSetup.WriteUserKey(keyPath, sid);
        if (Arg(SshOnArg) is { } user && Arg(SshOnArg, 2) is { } err1) return Guard(err1, () => SetSsh(user));
        if (Arg(SshOffArg) is { } err2) return Guard(err2, () => SetSsh(""));
        if (Arg(GrantArg) is { } dir) return GrantServiceAccount(dir) ? 0 : 1;
        return null;
    }

    private static int Guard(string errFile, Action a)
    {
        try { a(); return 0; }
        catch (Exception ex) { try { File.WriteAllText(errFile, ex.Message); } catch { } return 1; }
    }

    private static void SetSsh(string user)
    {
        var path = ConfigLoader.ResolveConfigPath([]);
        var cfg = ConfigLoader.LoadOrCreate(path);
        if (user.Length > 0) SshSetup.Enable(user, cfg.NetworkKey);
        else if (cfg.SshUser.Length > 0) SshSetup.Disable(cfg.SshUser);
        cfg.SshUser = user;
        ConfigLoader.Save(path, cfg);
    }

    /// <summary>Запускает это же приложение с правами администратора. null — пользователь отказался.</summary>
    public static async Task<int?> RunElevatedAsync(string args)
    {
        var psi = new ProcessStartInfo(Environment.ProcessPath!, args) { UseShellExecute = true, Verb = "runas" };
        try
        {
            using var p = Process.Start(psi);
            if (p is null) return null;
            await p.WaitForExitAsync();
            return p.ExitCode;
        }
        catch (Win32Exception) { return null; }
    }

    /// <summary>Включить или выключить SSH (с запросом прав). Возвращает текст ошибки или null.</summary>
    public static async Task<string?> SshAsync(bool on)
    {
        var err = Path.Combine(Path.GetTempPath(), $"roy-ssh-{Guid.NewGuid():N}.err");
        try
        {
            var args = on ? $"{SshOnArg} \"{Environment.UserName}\" \"{err}\"" : $"{SshOffArg} \"{err}\"";
            var code = await RunElevatedAsync(args);
            if (code is null) return "Отменено: нужны права администратора.";
            if (code == 0) return null;
            return File.Exists(err) ? await File.ReadAllTextAsync(err) : $"Не получилось (код {code}).";
        }
        finally { try { File.Delete(err); } catch { } }
    }

    /// <summary>
    /// Служба работает под скрытой учёткой roy-svc: даём ей право менять файлы в выбранной папке.
    /// Сначала от имени пользователя (владелец папки может), если нельзя — с запросом прав администратора.
    /// </summary>
    public static async Task EnsureAccessAsync(string dir)
    {
        if (Portable.On || !ServiceAccountExists()) return;
        if (GrantServiceAccount(dir)) return;
        await RunElevatedAsync($"{GrantArg} \"{dir}\"");
    }

    private static bool ServiceAccountExists()
    {
        try { _ = new NTAccount(SvcUser).Translate(typeof(SecurityIdentifier)); return true; }
        catch (IdentityNotMappedException) { return false; }
    }

    private static bool GrantServiceAccount(string dir)
    {
        try
        {
            var sid = (SecurityIdentifier)new NTAccount(SvcUser).Translate(typeof(SecurityIdentifier));
            var di = Directory.CreateDirectory(dir);
            var sec = di.GetAccessControl();
            sec.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.Modify,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            di.SetAccessControl(sec);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or IdentityNotMappedException
                                       or InvalidOperationException or PrivilegeNotHeldException) { return false; }
    }
}
