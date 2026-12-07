using System.Security.Cryptography;
using System.Text;

namespace Roy.Core.Fleet;

/// <summary>
/// Этап 7: обновления агента. Пакет — Roy.Agent.exe для Windows, подписанный ECDSA P-256.
/// Закрытый ключ хранится только на ПК администратора; узлы знают открытый (config.json → updateKey).
/// Ключ сети для установки обновления недостаточен.
/// </summary>
public static class UpdatePackage
{
    public const string PlatformWindows = "win-x64";
    public const long MaxSize = 300L * 1024 * 1024;

    private static byte[] Manifest(string version, string platform, string sha256, long size) =>
        Encoding.UTF8.GetBytes($"roy-update1\n{version}\n{platform}\n{sha256.ToLowerInvariant()}\n{size}");

    public static string Sign(ECDsa key, string version, string platform, string sha256, long size) =>
        Convert.ToBase64String(key.SignData(Manifest(version, platform, sha256, size), HashAlgorithmName.SHA256));

    public static bool Verify(string publicKey, string version, string platform, string sha256, long size, string signature)
    {
        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKey), out _);
            return key.VerifyData(Manifest(version, platform, sha256, size), Convert.FromBase64String(signature),
                HashAlgorithmName.SHA256);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException) { return false; }
    }

    public static bool IsValidPublicKey(string publicKey)
    {
        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKey), out _);
            return key.KeySize == 256;
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException) { return false; }
    }

    public static bool IsSha256(string s) => s.Length == 64 && s.All(Uri.IsHexDigit);

    /// <summary>a новее b (версии вида 0.0.8).</summary>
    public static bool IsNewer(string a, string b) =>
        Version.TryParse(a, out var va) && Version.TryParse(b, out var vb) && va > vb;
}

/// <summary>Результат отправки обновления одному узлу.</summary>
public sealed record UpdateResult(string Node, bool Ok, string Message);
