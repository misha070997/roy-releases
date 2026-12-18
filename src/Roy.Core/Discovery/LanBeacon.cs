using System.Text;

namespace Roy.Core.Discovery;

/// <summary>
/// UDP-маяк для поиска узлов в локальной сети без Tailscale.
/// Формат: ROY2\nимя\nпорт\nвремя\nподпись. Подпись — HMAC ключом сети, поэтому
/// чужие устройства не могут подсунуть свой адрес (а пустить их дальше не даст проверка /api/hello).
/// </summary>
public static class LanBeacon
{
    private const string Magic = "ROY2";

    public static byte[] Build(string networkKey, string node, int port)
    {
        var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return Encoding.UTF8.GetBytes($"{Magic}\n{node}\n{port}\n{ts}\n{RoyAuth.BeaconMac(networkKey, node, port, ts)}");
    }

    /// <summary>Похоже на маяк Roy (подпись не проверяется: ключ сети может быть чужой). Отдаёт порт агента отправителя.</summary>
    public static bool LooksLike(ReadOnlySpan<byte> data, out int port)
    {
        port = 0;
        if (data.Length is < 10 or > 512) return false;
        var p = Encoding.UTF8.GetString(data).Split('\n');
        return p.Length == 5 && p[0] == Magic && int.TryParse(p[2], out port) && port is >= 1 and <= 65535;
    }

    public static bool TryParse(string networkKey, ReadOnlySpan<byte> data, out string node, out int port)
    {
        node = "";
        port = 0;
        if (data.Length is < 10 or > 512) return false;
        var p = Encoding.UTF8.GetString(data).Split('\n');
        if (p.Length != 5 || p[0] != Magic) return false;
        if (!int.TryParse(p[2], out port) || port is < 1 or > 65535) return false;
        if (!long.TryParse(p[3], out var ts) ||
            Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - ts) > RoyAuth.MaxSkewSeconds) return false;
        if (p[1].Length is 0 or > 64) return false;
        if (!RoyAuth.FixedEquals(RoyAuth.BeaconMac(networkKey, p[1], port, ts), p[4])) return false;
        node = p[1];
        return true;
    }
}

/// <summary>Ответ /api/hello.</summary>
public sealed record NodeHello(string Node, string Role, string Version, string Proof, int Priority = 0,
    List<NodeReach>? Reach = null, string? Fleet = null, string? Ssh = null);

/// <summary>Этап 5: кого узел видит (напрямую — Via = null, или через Via) и за сколько.</summary>
public sealed record NodeReach(string Node, int Ms, int Hops, string Role, int Priority, string? Via);

/// <summary>Состояние узла для окна и /api/status/peers.</summary>
public sealed record PeerNodeStatus(string Node, bool Online, string? Address, string? Via, int? LatencyMs,
    DateTimeOffset? LastSeen, List<PeerRouteStatus> Routes, string? RelayVia = null, string? Version = null,
    string? SshUser = null);

public sealed record PeerRouteStatus(string Address, string Via, bool Ok, int? LatencyMs, string? Error);
