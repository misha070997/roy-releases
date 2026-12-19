using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Roy.Core.Web;

/// <summary>
/// Вход в веб-окно сервера по логину и паролю. Пароль хранится только как PBKDF2-хеш.
/// Сессия — подписанная метка времени: переживает перезапуск агента (он перезапускается после каждого сохранения),
/// а смена пароля делает все прежние сессии недействительными.
/// </summary>
public static class WebAuth
{
    public const int MinPassword = 8;
    public const int MaxPassword = 256;
    public static readonly TimeSpan SessionLife = TimeSpan.FromDays(7);
    private const int Iterations = 210_000;

    public static string HashPassword(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        return $"pbkdf2-sha512:{Iterations}:{Convert.ToHexStringLower(salt)}:{Convert.ToHexStringLower(Derive(password, salt, Iterations))}";
    }

    public static bool VerifyPassword(string password, string stored)
    {
        var p = stored.Split(':');
        if (p.Length != 4 || p[0] != "pbkdf2-sha512" || password.Length > MaxPassword ||
            !int.TryParse(p[1], NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n is < 1000 or > 10_000_000) return false;
        try { return CryptographicOperations.FixedTimeEquals(Derive(password, Convert.FromHexString(p[2]), n), Convert.FromHexString(p[3])); }
        catch (FormatException) { return false; }
    }

    private static byte[] Derive(string password, byte[] salt, int n) =>
        Rfc2898DeriveBytes.Pbkdf2(password, salt, n, HashAlgorithmName.SHA512, 32);

    public static string NewSession(string user, string passwordHash, DateTimeOffset now)
    {
        var until = (now + SessionLife).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        return until + "." + Mac(user, passwordHash, until);
    }

    public static bool CheckSession(string? token, string user, string passwordHash, DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(passwordHash) || token is not { Length: > 10 and < 200 }) return false;
        var i = token.IndexOf('.');
        if (i <= 0 || !long.TryParse(token[..i], NumberStyles.None, CultureInfo.InvariantCulture, out var until)) return false;
        if (until < now.ToUnixTimeSeconds()) return false;
        return CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(Mac(user, passwordHash, token[..i])), Encoding.ASCII.GetBytes(token[(i + 1)..]));
    }

    private static string Mac(string user, string passwordHash, string until) => Convert.ToHexStringLower(
        HMACSHA256.HashData(Encoding.UTF8.GetBytes(passwordHash), Encoding.UTF8.GetBytes($"roy-web1\n{user}\n{until}")));

    /// <summary>
    /// Адрес из своей сети: этот компьютер, локальная сеть или Tailscale. Из открытого интернета веб-окно не отвечает:
    /// страница идёт по HTTP, и пароль можно было бы перехватить (через Tailscale трафик зашифрован).
    /// </summary>
    public static bool IsPrivateAddress(IPAddress? ip)
    {
        if (ip is null) return false;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip)) return true;
        var b = ip.GetAddressBytes();
        if (ip.AddressFamily == AddressFamily.InterNetwork)
            return b[0] == 10 || (b[0] == 172 && (b[1] & 0xF0) == 16) || (b[0] == 192 && b[1] == 168) ||
                   (b[0] == 169 && b[1] == 254) || (b[0] == 100 && (b[1] & 0xC0) == 64);
        return ip.IsIPv6LinkLocal || (b[0] & 0xFE) == 0xFC; // fc00::/7, сюда же входит Tailscale IPv6
    }
}

/// <summary>Защита от подбора: после 5 ошибок с адреса — пауза, с каждой следующей ошибкой вдвое дольше (до часа).</summary>
public sealed class LoginLimiter
{
    private const int Free = 5;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, (int Fails, DateTimeOffset Until)> _map = new(StringComparer.Ordinal);

    public TimeSpan Wait(string address, DateTimeOffset now)
    {
        lock (_lock) return _map.TryGetValue(address, out var s) && s.Until > now ? s.Until - now : TimeSpan.Zero;
    }

    public void Fail(string address, DateTimeOffset now)
    {
        lock (_lock)
        {
            if (_map.Count > 1000)
                foreach (var k in _map.Where(x => x.Value.Until < now).Select(x => x.Key).ToList()) _map.Remove(k);
            var n = (_map.TryGetValue(address, out var s) ? s.Fails : 0) + 1;
            var pause = n < Free ? TimeSpan.Zero : TimeSpan.FromSeconds(Math.Min(3600, 30 * Math.Pow(2, Math.Min(n - Free, 10))));
            _map[address] = (n, now + pause);
        }
    }

    public void Success(string address) { lock (_lock) _map.Remove(address); }
}
