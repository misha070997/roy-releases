using System.Security.Cryptography;
using System.Text;

namespace Roy.Core.Discovery;

/// <summary>Запрос нового устройства: его временный открытый ключ и подпись кодом приглашения.</summary>
public sealed record PairJoinRequest(string Node, string Pub, string Mac);

/// <summary>Ответ приглашающего: его временный ключ, подпись кодом и зашифрованные ключи сети.</summary>
public sealed record PairJoinResponse(string Node, string Pub, string Mac, string Nonce, string Data);

/// <summary>Что получает новое устройство (внутри шифра).</summary>
public sealed record PairSecret(string NetworkKey, string UpdateKey);

/// <summary>Результат для окна.</summary>
public sealed record PairResult(bool Ok, string Message, string? Code = null, DateTimeOffset? Expires = null);

/// <summary>
/// Подключение устройства по коду. Ключ сети по сети в открытую не идёт:
/// стороны обмениваются временными ключами ECDH (P-256), каждую сторону подтверждает HMAC от кода,
/// ключ сети шифруется AES-GCM общим секретом. Подслушавший не узнает ключ; угадать код онлайн
/// мешает лимит попыток, а код живёт 15 минут.
/// </summary>
public static class Pairing
{
    // Без похожих символов (0/O, 1/I/L): 31^8 ≈ 8.5·10^11 вариантов
    private const string Alphabet = "23456789ABCDEFGHJKMNPQRSTUVWXYZ";
    public const int CodeLength = 8;

    public static string NewCode()
    {
        var sb = new StringBuilder(CodeLength);
        for (var i = 0; i < CodeLength; i++) sb.Append(Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)]);
        return sb.ToString();
    }

    /// <summary>«abcd-efgh», «ABCD EFGH» → «ABCDEFGH». null, если это не код.</summary>
    public static string? Normalize(string? code)
    {
        if (code is null) return null;
        var s = new string(code.ToUpperInvariant().Where(ch => !char.IsWhiteSpace(ch) && ch != '-')
            .Select(ch => ch switch { 'O' => '0', 'I' or 'L' => '1', _ => ch }).ToArray());
        return s.Length == CodeLength && s.All(Alphabet.Contains) ? s : null;
    }

    public static string Display(string code) => code.Length == CodeLength ? $"{code[..4]}-{code[4..]}" : code;

    /// <summary>Ключ из кода (медленный, чтобы перебор кода по перехваченному запросу был дорогим).</summary>
    public static byte[] CodeKey(string code) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(code), Encoding.UTF8.GetBytes("roy-pair-v1"), 200_000,
            HashAlgorithmName.SHA256, 32);

    public static string Mac(byte[] codeKey, params string[] parts) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(codeKey, Encoding.UTF8.GetBytes("roy-pair\n" + string.Join('\n', parts))));

    public static ECDiffieHellman NewEcdh() => ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);

    public static string PublicKey(ECDiffieHellman e) => Convert.ToBase64String(e.ExportSubjectPublicKeyInfo());

    /// <summary>Общий ключ шифрования: ECDH + код + оба открытых ключа.</summary>
    public static byte[] SharedKey(ECDiffieHellman mine, string otherPub, byte[] codeKey, string joinPub, string hostPub)
    {
        using var other = ECDiffieHellman.Create();
        other.ImportSubjectPublicKeyInfo(Convert.FromBase64String(otherPub), out _);
        var secret = mine.DeriveRawSecretAgreement(other.PublicKey);
        return HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, 32, codeKey,
            Encoding.UTF8.GetBytes("roy-pair-key\n" + joinPub + "\n" + hostPub));
    }

    public static (string Nonce, string Data) Encrypt(byte[] key, byte[] plain)
    {
        var nonce = RandomNumberGenerator.GetBytes(12);
        var cipher = new byte[plain.Length];
        var tag = new byte[16];
        using (var g = new AesGcm(key, 16)) g.Encrypt(nonce, plain, cipher, tag);
        return (Convert.ToBase64String(nonce), Convert.ToBase64String([.. cipher, .. tag]));
    }

    public static byte[] Decrypt(byte[] key, string nonce, string data)
    {
        var all = Convert.FromBase64String(data);
        if (all.Length < 16) throw new CryptographicException("короткие данные");
        var plain = new byte[all.Length - 16];
        using var g = new AesGcm(key, 16);
        g.Decrypt(Convert.FromBase64String(nonce), all.AsSpan(0, plain.Length), all.AsSpan(plain.Length), plain);
        return plain;
    }
}
