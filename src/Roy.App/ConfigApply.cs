using System.ComponentModel;
using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text.Json;
using Roy.Core;
using Roy.Core.Config;
using Roy.Core.Fleet;

namespace Roy.App;

/// <summary>
/// Этап 6: сохранение настроек из окна. Конфиг (с ключом сети) доступен только администраторам,
/// поэтому окно запускает само себя с правами администратора (запрос UAC) и ключом --apply-config.
/// </summary>
public static class ConfigApply
{
    public const string ApplyArg = "--apply-config";
    public const string CopyKeyArg = "--copy-key";
    private const string ServiceName = "Roy";
    private const string SvcUser = "roy-svc";

    /// <summary>Обработка ключей запуска. null — обычный запуск окна.</summary>
    public static int? HandleArgs(string[] args)
    {
        var i = Array.IndexOf(args, ApplyArg);
        if (i >= 0 && i + 1 < args.Length) return Apply(args[i + 1]);
        if (args.Contains(CopyKeyArg)) return CopyKey();
        var s = Array.IndexOf(args, SshSetup.KeyArg);
        if (s >= 0 && s + 2 < args.Length) return SshSetup.WriteUserKey(args[s + 1], args[s + 2]);
        return null;
    }

    /// <summary>Запускает это же приложение с правами администратора. null — пользователь отказался.</summary>
    public static async Task<int?> RunElevatedAsync(string args, bool admin = true)
    {
        var psi = new ProcessStartInfo(Environment.ProcessPath!, args) { UseShellExecute = true, Verb = admin ? "runas" : "" };
        try
        {
            using var p = Process.Start(psi);
            if (p is null) return null;
            await p.WaitForExitAsync();
            return p.ExitCode;
        }
        catch (Win32Exception) { return null; }
    }

    /// <summary>Сохраняет настройки из окна. Возвращает текст ошибки или null.</summary>
    public static async Task<string?> SaveAsync(NodeConfig edited)
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"roy-config-{Guid.NewGuid():N}.json");
        try
        {
            await File.WriteAllTextAsync(tmp, JsonSerializer.Serialize(edited, RoyJsonContext.Default.NodeConfig));
            // Переносная версия: данные в своей папке, права администратора нужны только для SSH
            var admin = !Portable.On || SshChanges(edited);
            var code = await RunElevatedAsync($"{ApplyArg} \"{tmp}\"", admin);
            if (code == 0 && Portable.On) Portable.RestartAgent();
            if (code is null) return "Сохранение отменено (нужны права администратора).";
            if (code == 0) return null;
            var err = tmp + ".err";
            return File.Exists(err) ? await File.ReadAllTextAsync(err) : $"Не удалось сохранить (код {code}).";
        }
        finally
        {
            try { File.Delete(tmp); File.Delete(tmp + ".err"); } catch { }
        }
    }

    private static bool SshChanges(NodeConfig edited)
    {
        try
        {
            var cur = ConfigLoader.LoadOrCreate(ConfigLoader.ResolveConfigPath([]));
            return (edited.SshUser ?? "").Trim() != cur.SshUser ||
                   (cur.SshUser.Length > 0 && !string.IsNullOrWhiteSpace(edited.NetworkKey));
        }
        catch { return true; }
    }

    private static int Apply(string tmp)
    {
        try
        {
            var path = ConfigLoader.ResolveConfigPath([]);
            var cur = ConfigLoader.LoadOrCreate(path);
            var e = JsonSerializer.Deserialize(File.ReadAllText(tmp), RoyJsonContext.Default.NodeConfig)
                    ?? throw new InvalidDataException("пустые настройки");

            // Этап 7: как узел работал до правки (config.json + общие настройки сети).
            var stateDir = ConfigLoader.ResolveStateDirectory(path);
            var fleet = FleetStore.Load(stateDir);
            if (fleet is not null && !FleetStore.Verify(fleet, cur.NetworkKey)) fleet = null;
            var before = JsonSerializer.Deserialize(JsonSerializer.Serialize(cur, RoyJsonContext.Default.NodeConfig),
                RoyJsonContext.Default.NodeConfig)!;
            if (fleet is not null) FleetStore.ApplyTo(fleet, before);
            var keyChanged = !string.IsNullOrWhiteSpace(e.NetworkKey) &&
                             !string.Equals(e.NetworkKey.Trim(), cur.NetworkKey, StringComparison.OrdinalIgnoreCase);

            // Меняются только поля, которые есть в окне. Остальное (порт, режимы, учётки) — как было.
            cur.NodeName = e.NodeName.Trim();
            cur.NodeRole = e.NodeRole;
            cur.Priority = e.Priority;
            cur.Folders = e.Folders.Select(f => new SyncFolder { Id = f.Id.Trim(), Path = f.Path.Trim() }).ToList();
            cur.Exclude = e.Exclude.Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
            cur.Peers = e.Peers.Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
            cur.Relay = e.Relay;
            cur.LanDiscovery = e.LanDiscovery;
            cur.TailscalePeers = e.TailscalePeers;
            cur.SyncIntervalSeconds = e.SyncIntervalSeconds;
            cur.HistoryDays = e.HistoryDays;
            cur.HistoryBufferHours = e.HistoryBufferHours;
            cur.UpdateKey = e.UpdateKey.Trim();
            if (!string.IsNullOrWhiteSpace(e.NetworkKey)) cur.NetworkKey = e.NetworkKey.Trim().ToLowerInvariant();

            var errors = ConfigLoader.Validate(cur);
            if (cur.NodeName.Length == 0) errors.Add("Имя узла не может быть пустым.");
            if (errors.Count > 0)
            {
                File.WriteAllText(tmp + ".err", string.Join(Environment.NewLine, errors));
                return 2;
            }

            // Общие настройки расходятся на все узлы. При переходе в другую сеть берём её настройки, свои не рассылаем.
            if (keyChanged)
            {
                try { File.Delete(FleetStore.PathIn(stateDir)); } catch (IOException) { }
            }
            else if (FleetStore.Next(fleet, before, cur, cur.NodeName) is { } next)
            {
                FleetStore.Sign(next, cur.NetworkKey);
                FleetStore.Save(stateDir, next);
            }

            // SSH на этот ПК (не общая настройка: у каждого устройства своя)
            var sshBefore = cur.SshUser;
            var sshAfter = (e.SshUser ?? "").Trim();
            if (sshAfter.Length > 0 && (sshAfter != sshBefore || keyChanged)) SshSetup.Enable(sshAfter, cur.NetworkKey);
            else if (sshAfter.Length == 0 && sshBefore.Length > 0) SshSetup.Disable(sshBefore);
            cur.SshUser = sshAfter;

            ConfigLoader.Save(path, cur);
            GrantFolders(cur);
            if (!Portable.On)
            {
                PrepareSelfUpdate();
                RestartService();
            }
            return 0;
        }
        catch (Exception ex)
        {
            try { File.WriteAllText(tmp + ".err", ex.Message); } catch { }
            return 1;
        }
    }

    /// <summary>Новые папки: создать, если нет, и дать доступ скрытой служебной учётке (если служба работает под ней).</summary>
    private static void GrantFolders(NodeConfig c)
    {
        SecurityIdentifier? sid;
        try { sid = (SecurityIdentifier)new NTAccount(SvcUser).Translate(typeof(SecurityIdentifier)); }
        catch (IdentityNotMappedException) { sid = null; }

        foreach (var f in c.Folders)
        {
            var p = ConfigLoader.ExpandPath(f.Path);
            try
            {
                var di = Directory.CreateDirectory(p);
                if (sid is null) continue;
                var sec = di.GetAccessControl();
                sec.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.Modify,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None, AccessControlType.Allow));
                di.SetAccessControl(sec);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// Этап 7 для уже установленных служб: перезапуск при выходе с кодом ошибки (sc failureflag)
    /// и право служебной учётки заменить свой exe при обновлении.
    /// </summary>
    private static void PrepareSelfUpdate()
    {
        try
        {
            using (var p = Process.Start(new ProcessStartInfo("sc.exe", $"failureflag {ServiceName} 1")
                   { CreateNoWindow = true, UseShellExecute = false }))
                p?.WaitForExit(10_000);

            using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{ServiceName}");
            var image = (k?.GetValue("ImagePath") as string)?.Trim();
            var obj = k?.GetValue("ObjectName") as string;
            if (image is null || obj is null || !obj.EndsWith(SvcUser, StringComparison.OrdinalIgnoreCase)) return;
            var exe = image.StartsWith('"') ? image[1..image.IndexOf('"', 1)] : image.Split(' ')[0];
            var dir = Path.GetDirectoryName(Environment.ExpandEnvironmentVariables(exe));
            if (dir is null || !Directory.Exists(dir)) return;

            var sid = (SecurityIdentifier)new NTAccount(SvcUser).Translate(typeof(SecurityIdentifier));
            var di = new DirectoryInfo(dir);
            var sec = di.GetAccessControl();
            sec.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.Modify,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            di.SetAccessControl(sec);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or IdentityNotMappedException
                                       or InvalidOperationException or Win32Exception) { }
    }

    private static void RestartService()
    {
        try
        {
            using var sc = new ServiceController(ServiceName);
            if (sc.Status != ServiceControllerStatus.Stopped)
            {
                sc.Stop();
                sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
            }
            sc.Start();
            sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
        }
        catch (InvalidOperationException) { } // службы нет — агент запущен вручную, перезапустить его нужно самому
    }

    /// <summary>Копирует ключ сети в буфер обмена (запускается с правами администратора).</summary>
    private static int CopyKey()
    {
        try
        {
            var c = ConfigLoader.LoadOrCreate(ConfigLoader.ResolveConfigPath([]));
            var data = new Windows.ApplicationModel.DataTransfer.DataPackage();
            data.SetText(c.NetworkKey);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(data);
            Windows.ApplicationModel.DataTransfer.Clipboard.Flush();
            return 0;
        }
        catch { return 1; }
    }
}
