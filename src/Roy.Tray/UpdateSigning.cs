using System.IO.Compression;
using System.Security.Cryptography;
using Roy.Core.Fleet;

namespace Roy.Tray;

/// <summary>
/// Этап 7: ключ подписи обновлений на ПК администратора.
/// Закрытый ключ лежит в %LOCALAPPDATA%\Roy и зашифрован Windows (DPAPI) для текущей учётной записи.
/// </summary>
public static class UpdateSigning
{
    private static string KeyPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Roy", "update-signing.key");

    public static bool HasKey => File.Exists(KeyPath);

    /// <summary>Создаёт ключ (если его нет) и возвращает открытую часть (base64).</summary>
    public static string CreateOrGetPublicKey()
    {
        if (HasKey) return PublicKey()!;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var priv = key.ExportPkcs8PrivateKey();
        Directory.CreateDirectory(Path.GetDirectoryName(KeyPath)!);
        File.WriteAllBytes(KeyPath, ProtectedData.Protect(priv, null, DataProtectionScope.CurrentUser));
        CryptographicOperations.ZeroMemory(priv);
        return Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
    }

    public static string? PublicKey()
    {
        using var key = Load();
        return key is null ? null : Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
    }

    private static ECDsa? Load()
    {
        if (!HasKey) return null;
        var priv = ProtectedData.Unprotect(File.ReadAllBytes(KeyPath), null, DataProtectionScope.CurrentUser);
        var key = ECDsa.Create();
        key.ImportPkcs8PrivateKey(priv, out _);
        CryptographicOperations.ZeroMemory(priv);
        return key;
    }

    /// <summary>Готовый к отправке пакет: Roy.Agent.exe из архива сборки roy-windows.zip.</summary>
    public sealed record Package(string Version, string Sha256, long Size, string Signature, byte[] Data);

    public static Package Prepare(string zipPath)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        var exe = zip.Entries.FirstOrDefault(e => e.FullName.Replace('\\', '/').Equals("agent/Roy.Agent.exe", StringComparison.OrdinalIgnoreCase))
                  ?? throw new InvalidDataException("в архиве нет agent/Roy.Agent.exe — нужен roy-windows.zip из сборки");
        var verEntry = zip.Entries.FirstOrDefault(e => e.FullName.Equals("version.txt", StringComparison.OrdinalIgnoreCase))
                       ?? throw new InvalidDataException("в архиве нет version.txt (архив собран до версии 0.0.8?)");
        string version;
        using (var r = new StreamReader(verEntry.Open())) version = r.ReadToEnd().Trim();
        if (!Version.TryParse(version, out _)) throw new InvalidDataException($"непонятная версия «{version}»");

        byte[] data;
        using (var s = exe.Open())
        using (var ms = new MemoryStream())
        {
            s.CopyTo(ms);
            data = ms.ToArray();
        }
        if (data.Length > UpdatePackage.MaxSize) throw new InvalidDataException("файл слишком большой");

        using var key = Load() ?? throw new InvalidOperationException("на этом ПК нет ключа подписи обновлений");
        var sha = Convert.ToHexStringLower(SHA256.HashData(data));
        var sig = UpdatePackage.Sign(key, version, UpdatePackage.PlatformWindows, sha, data.Length);
        return new Package(version, sha, data.Length, sig, data);
    }
}
