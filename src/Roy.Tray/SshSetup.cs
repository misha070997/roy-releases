using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using Roy.Core.Config;
using Roy.Core.Discovery;

namespace Roy.Tray;

/// <summary>
/// Управление ПК по SSH через Tailscale. Сервер — встроенный в Windows OpenSSH Server
/// (Tailscale SSH на Windows сервером не бывает). Пускает только из сети Tailscale и только с ключом сети Roy.
/// Всё, кроме подключения, выполняется с правами администратора (из ConfigApply).
/// </summary>
public static class SshSetup
{
    public const string KeyArg = "--ssh-key";
    private static readonly string AdminKeys =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ssh", "administrators_authorized_keys");

    // ---------- этот ПК: включить / выключить ----------

    /// <summary>Ставит OpenSSH Server (если нет), пускает только из Tailscale, кладёт ключ сети пользователю.</summary>
    public static void Enable(string user, string networkKey)
    {
        var ps = """
            $ErrorActionPreference = 'Stop'
            $c = Get-WindowsCapability -Online -Name 'OpenSSH.Server*' | Select-Object -First 1
            if ($c -and $c.State -ne 'Installed') { Add-WindowsCapability -Online -Name $c.Name | Out-Null }
            Set-Service sshd -StartupType Automatic
            Start-Service sshd
            $ts = @('100.64.0.0/10', 'fd7a:115c:a1e0::/48')
            $r = Get-NetFirewallRule -Name 'OpenSSH-Server-In-TCP' -ErrorAction SilentlyContinue
            if ($r) { $r | Set-NetFirewallRule -RemoteAddress $ts -Profile Any -Enabled True }
            else { New-NetFirewallRule -Name 'OpenSSH-Server-In-TCP' -DisplayName 'OpenSSH Server (Roy, только Tailscale)' -Direction Inbound -Protocol TCP -LocalPort 22 -RemoteAddress $ts -Action Allow | Out-Null }
            """;
        RunPowerShell(ps, TimeSpan.FromMinutes(15));

        using var k = SshKeys.FromNetworkKey(networkKey);
        var line = SshKeys.PublicLine(k);
        // Администраторов sshd ищет в общем файле, остальных — в профиле
        WriteKeys(AdminKeys, line, adminFile: true);
        if (ProfileOf(user) is { } profile) WriteKeys(Path.Combine(profile, ".ssh", "authorized_keys"), line, adminFile: false, user);
    }

    /// <summary>Убирает ключ сети Roy и останавливает сервер SSH.</summary>
    public static void Disable(string user)
    {
        WriteKeys(AdminKeys, null, adminFile: true);
        if (ProfileOf(user) is { } profile) WriteKeys(Path.Combine(profile, ".ssh", "authorized_keys"), null, adminFile: false, user);
        RunPowerShell("Stop-Service sshd -ErrorAction SilentlyContinue; Set-Service sshd -StartupType Disabled -ErrorAction SilentlyContinue",
            TimeSpan.FromMinutes(1));
    }

    private static void WriteKeys(string path, string? line, bool adminFile, string? user = null)
    {
        var lines = File.Exists(path) ? File.ReadAllLines(path).ToList() : [];
        var had = lines.Count;
        lines.RemoveAll(l => l.TrimEnd().EndsWith(" " + SshKeys.Comment, StringComparison.Ordinal));
        if (line is null && lines.Count == had) return;
        if (line is not null) lines.Add(line);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, string.Join("\n", lines) + "\n");

        // sshd проверяет права: писать в файл могут только SYSTEM, администраторы (и сам пользователь)
        var sec = new FileSecurity();
        sec.SetAccessRuleProtection(true, false);
        sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            FileSystemRights.FullControl, AccessControlType.Allow));
        sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            FileSystemRights.FullControl, AccessControlType.Allow));
        if (!adminFile && user is not null)
            sec.AddAccessRule(new FileSystemAccessRule(new NTAccount(user), FileSystemRights.FullControl, AccessControlType.Allow));
        new FileInfo(path).SetAccessControl(sec);
    }

    private static string? ProfileOf(string user)
    {
        try
        {
            var sid = (SecurityIdentifier)new NTAccount(user).Translate(typeof(SecurityIdentifier));
            using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                $@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\{sid.Value}");
            return k?.GetValue("ProfileImagePath") is string p ? Environment.ExpandEnvironmentVariables(p) : null;
        }
        catch (IdentityNotMappedException) { return null; }
    }

    private static void RunPowerShell(string script, TimeSpan timeout)
    {
        var encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script));
        using var p = Process.Start(new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -EncodedCommand {encoded}")
        { CreateNoWindow = true, UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true })!;
        var err = p.StandardError.ReadToEndAsync();
        _ = p.StandardOutput.ReadToEndAsync();
        if (!p.WaitForExit(timeout)) { try { p.Kill(true); } catch { } throw new TimeoutException("установка OpenSSH Server не закончилась вовремя"); }
        if (p.ExitCode != 0) throw new InvalidOperationException("OpenSSH Server: " + err.Result.Trim());
    }

    // ---------- другой ПК: ключ для входа у текущего пользователя ----------

    public static string KeyPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "roy_network");

    /// <summary>Служебный запуск с правами администратора: записать закрытый ключ сети в профиль пользователя.</summary>
    public static int WriteUserKey(string path, string sid)
    {
        try
        {
            var cfg = ConfigLoader.LoadOrCreate(ConfigLoader.ResolveConfigPath([]));
            using var k = SshKeys.FromNetworkKey(cfg.NetworkKey);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, SshKeys.PrivatePem(k));
            File.WriteAllText(path + ".pub", SshKeys.PublicLine(k) + "\n");

            // ssh не возьмёт закрытый ключ, который могут читать другие
            var owner = new SecurityIdentifier(sid);
            var sec = new FileSecurity();
            sec.SetAccessRuleProtection(true, false);
            sec.SetOwner(owner);
            sec.AddAccessRule(new FileSystemAccessRule(owner, FileSystemRights.FullControl, AccessControlType.Allow));
            sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                FileSystemRights.FullControl, AccessControlType.Allow));
            new FileInfo(path).SetAccessControl(sec);
            return 0;
        }
        catch { return 1; }
    }

    // ---------- TailRemote (удалённый рабочий стол через Tailscale, tailremote.com) ----------

    public const string TailRemoteSite = "https://tailremote.com";
    private const string TailRemoteUrl =
        "https://github.com/LewisOrton/tailremote/releases/latest/download/TailRemote-windows-x64-setup.exe";

    /// <summary>Скачать и открыть установщик TailRemote на этом ПК.</summary>
    public static async Task InstallTailRemoteHereAsync()
    {
        var f = Path.Combine(Path.GetTempPath(), "TailRemote-windows-x64-setup.exe");
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        await File.WriteAllBytesAsync(f, await http.GetByteArrayAsync(TailRemoteUrl));
        Process.Start(new ProcessStartInfo(f) { UseShellExecute = true });
    }

    /// <summary>
    /// Через SSH скачать установщик TailRemote на удалённый ПК и открыть его на экране вошедшего там пользователя
    /// (тихая установка у TailRemote не описана, поэтому окно установщика появится на том ПК).
    /// </summary>
    public static Task<string?> InstallTailRemoteRemoteAsync(AgentClient agent, string user, string host)
    {
        var script = $$"""
            $ErrorActionPreference = 'Stop'
            $f = "$env:PUBLIC\Downloads\TailRemote-windows-x64-setup.exe"
            Write-Host 'Downloading TailRemote...'
            Invoke-WebRequest '{{TailRemoteUrl}}' -OutFile $f -UseBasicParsing
            schtasks /create /tn RoyTailRemote /tr "`"$f`"" /sc once /st 23:59 /it /rl highest /ru $env:USERNAME /f | Out-Null
            schtasks /run /tn RoyTailRemote | Out-Null
            Start-Sleep 5
            schtasks /delete /tn RoyTailRemote /f | Out-Null
            Write-Host 'Installer is open on the remote screen. Finish it there (or via TailRemote/RDP).'
            """;
        var encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script));
        return ConnectAsync(agent, user, host, $"powershell -NoProfile -ExecutionPolicy Bypass -EncodedCommand {encoded}");
    }

    /// <summary>Открывает терминал с SSH на устройство. Ключ при необходимости записывается (запрос прав администратора).</summary>
    public static async Task<string?> ConnectAsync(AgentClient agent, string user, string host, string? command = null)
    {
        var pub = await agent.SshPublicKeyAsync();
        var current = File.Exists(KeyPath + ".pub") ? (await File.ReadAllTextAsync(KeyPath + ".pub")).Trim() : "";
        if (!File.Exists(KeyPath) || current != pub)
        {
            var sid = WindowsIdentity.GetCurrent().User!.Value;
            var code = await ConfigApply.RunElevatedAsync($"{KeyArg} \"{KeyPath}\" {sid}");
            if (code != 0) return "Не удалось подготовить ключ SSH (нужны права администратора).";
        }

        var ssh = $"ssh -i \"{KeyPath}\" -o IdentitiesOnly=yes -o StrictHostKeyChecking=accept-new {user}@{host}" + (command is null ? "" : " " + command);
        try
        {
            Process.Start(new ProcessStartInfo("wt.exe", $"new-tab --title \"SSH {host}\" cmd /k {ssh}") { UseShellExecute = true });
        }
        catch (System.ComponentModel.Win32Exception)
        {
            Process.Start(new ProcessStartInfo("cmd.exe", $"/k {ssh}") { UseShellExecute = true });
        }
        return null;
    }
}
