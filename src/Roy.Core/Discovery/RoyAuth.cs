using System.Security.Cryptography;
using System.Text;

namespace Roy.Core.Discovery;

/// <summary>
/// Подписи на основе ключа сети. Сам ключ по сети не передаётся: в LAN без Tailscale
/// трафик не шифруется, и подслушавший не должен узнать ключ.
/// </summary>
public static class RoyAuth
{
    public const string Header = "X-Roy-Auth";
    public const int MaxSkewSeconds = 300;

    /// <summary>Заголовок запроса: «время.случайное.подпись» от метода и пути с параметрами.</summary>
    public static string SignRequest(string networkKey, string method, string pathAndQuery)
    {
        var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        var nonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        return $"{ts}.{nonce}.{Mac(networkKey, "req", ts, nonce, method.ToUpperInvariant(), pathAndQuery)}";
    }

    public static bool VerifyRequest(string networkKey, string header, string method, string pathAndQuery)
    {
        var parts = header.Split('.');
        if (parts.Length != 3 || !long.TryParse(parts[0], out var ts)) return false;
        if (Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - ts) > MaxSkewSeconds) return false;
        var expected = Mac(networkKey, "req", parts[0], parts[1], method.ToUpperInvariant(), pathAndQuery);
        return FixedEquals(expected, parts[2]);
    }

    /// <summary>Ответ узла на /api/hello: доказывает, что отвечает узел с тем же ключом.</summary>
    public static string HelloProof(string networkKey, string nonce, string node) => Mac(networkKey, "hello", nonce, node);

    public static string BeaconMac(string networkKey, string node, int port, long ts) =>
        Mac(networkKey, "beacon", node, port.ToString(), ts.ToString());

    public static bool FixedEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    private static string Mac(string key, params string[] parts) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(key),
            Encoding.UTF8.GetBytes("roy1\n" + string.Join('\n', parts))));
}
