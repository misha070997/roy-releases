using System.Diagnostics;

namespace Roy.Core.Tailscale;

public sealed record TailscaleInfo(bool Installed, bool Running, string? Version, string? ExePath);

public sealed record TailscalePeer(string HostName, string Ip, bool Online);

/// <summary>Проверка, установлен ли Tailscale и отвечает ли он.</summary>
public static class TailscaleProbe
{
    public static string? FindExe()
    {
        string[] candidates = OperatingSystem.IsWindows()
            ? [
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Tailscale", "tailscale.exe"),
              ]
            : ["/usr/bin/tailscale", "/usr/local/bin/tailscale", "/usr/sbin/tailscale"];

        // Только фиксированные системные пути: поиск по PATH позволил бы подложить
        // «tailscale.exe» в папку, доступную пользователю, и служба запустила бы его.
        foreach (var c in candidates)
            if (File.Exists(c)) return c;
        return null;
    }

    public static async Task<TailscaleInfo> ProbeAsync(CancellationToken ct = default)
    {
        var exe = FindExe();
        if (exe is null)
            return OperatingSystem.IsWindows() ? new TailscaleInfo(false, false, null, null) : await ProbeSocketAsync(ct);

        var (code, output) = await RunAsync(exe, "version", ct);
        var version = code == 0 ? output.Split('\n').FirstOrDefault()?.Trim() : null;

        var (statusCode, _) = await RunAsync(exe, "status", ct);
        // Служба работает под своей учёткой, а Tailscale на Windows отвечает только пользователю,
        // который в нём вошёл (и администраторам). Поэтому «подключён» проверяем ещё и по адаптеру.
        return new TailscaleInfo(true, statusCode == 0 || HasTailscaleAddress(), version, exe);
    }

    /// <summary>Сокет службы Tailscale. В контейнере команды tailscale нет, но папку с сокетом можно подключить с сервера.</summary>
    public const string SocketPath = "/var/run/tailscale/tailscaled.sock";

    private static readonly HttpClient Local = new(new SocketsHttpHandler
    {
        ConnectCallback = async (_, ct) =>
        {
            var s = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified);
            try { await s.ConnectAsync(new System.Net.Sockets.UnixDomainSocketEndPoint(SocketPath), ct); }
            catch { s.Dispose(); throw; }
            return new System.Net.Sockets.NetworkStream(s, ownsSocket: true);
        },
    }) { Timeout = TimeSpan.FromSeconds(5) };

    private static async Task<string?> LocalStatusAsync(CancellationToken ct)
    {
        if (OperatingSystem.IsWindows() || !File.Exists(SocketPath)) return null;
        try { return await Local.GetStringAsync("http://local-tailscaled.sock/localapi/v0/status", ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException or IOException) { return null; }
    }

    private static async Task<TailscaleInfo> ProbeSocketAsync(CancellationToken ct)
    {
        var address = HasTailscaleAddress();
        if (await LocalStatusAsync(ct) is not { } json) return new TailscaleInfo(address, address, null, null);
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var version = doc.RootElement.TryGetProperty("Version", out var v) ? v.GetString() : null;
            var running = doc.RootElement.TryGetProperty("BackendState", out var s) && s.GetString() == "Running";
            return new TailscaleInfo(true, running, version, SocketPath);
        }
        catch (System.Text.Json.JsonException) { return new TailscaleInfo(address, address, null, null); }
    }

    /// <summary>Есть ли работающий адаптер Tailscale с адресом 100.64.0.0/10.</summary>
    public static bool HasTailscaleAddress()
    {
        try
        {
            foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                foreach (var a in ni.GetIPProperties().UnicastAddresses)
                {
                    var b = a.Address.GetAddressBytes();
                    if (b.Length == 4 && b[0] == 100 && (b[1] & 0xC0) == 64) return true;
                }
            }
        }
        catch (System.Net.NetworkInformation.NetworkInformationException) { }
        return false;
    }

    /// <summary>IPv4-адреса устройств Tailscale, которые сейчас в сети (из `tailscale status --json`).</summary>
    public static async Task<List<TailscalePeer>> ListPeersAsync(string exe, CancellationToken ct = default)
    {
        var result = new List<TailscalePeer>();
        if (exe == SocketPath) return await LocalStatusAsync(ct) is { } json ? ParsePeers(json) : result;
        var (code, output) = await RunAsync(exe, "status --json", ct);
        return code == 0 ? ParsePeers(output) : result;
    }

    /// <summary>Разбор вывода `tailscale status --json`.</summary>
    public static List<TailscalePeer> ParsePeers(string output)
    {
        var result = new List<TailscalePeer>();
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(output);
            if (!doc.RootElement.TryGetProperty("Peer", out var peers) ||
                peers.ValueKind != System.Text.Json.JsonValueKind.Object) return result;
            foreach (var p in peers.EnumerateObject())
            {
                var v = p.Value;
                var online = v.TryGetProperty("Online", out var o) && o.ValueKind == System.Text.Json.JsonValueKind.True;
                var host = v.TryGetProperty("HostName", out var h) ? h.GetString() ?? "" : "";
                if (!v.TryGetProperty("TailscaleIPs", out var ips) || ips.ValueKind != System.Text.Json.JsonValueKind.Array) continue;
                foreach (var ip in ips.EnumerateArray())
                {
                    var s = ip.GetString();
                    if (s is not null && System.Net.IPAddress.TryParse(s, out var a) &&
                        a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                        result.Add(new TailscalePeer(host, s, online));
                }
            }
        }
        catch (System.Text.Json.JsonException) { }
        return result;
    }

    public static async Task<(int Code, string Output)> RunAsync(string exe, string args, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo(exe, args)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi)!;
            var output = await p.StandardOutput.ReadToEndAsync(ct);
            await p.WaitForExitAsync(ct);
            return (p.ExitCode, output);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (-1, ex.Message);
        }
    }
}
