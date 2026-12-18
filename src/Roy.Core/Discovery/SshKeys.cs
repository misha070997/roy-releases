using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Roy.Core.Discovery;

/// <summary>
/// SSH-ключ сети Roy (ECDSA P-256), выводится из ключа сети: у всех устройств одной сети он одинаковый.
/// Значит, войти по SSH на ПК с включённой галочкой может любое устройство этой сети — и только оно.
/// </summary>
public static class SshKeys
{
    public const string Comment = "roy-network";

    public static ECDsa FromNetworkKey(string networkKey)
    {
        var curve = ECCurve.NamedCurves.nistP256;
        // Порядок группы P-256: закрытый ключ должен быть в [1, n-1]
        var n = Convert.FromHexString("FFFFFFFF00000000FFFFFFFFFFFFFFFFBCE6FAADA7179E84F3B9CAC2FC632551");
        for (var i = 0; ; i++)
        {
            var d = HKDF.DeriveKey(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(networkKey.Trim().ToLowerInvariant()), 32,
                Encoding.UTF8.GetBytes("roy-ssh-v1"), Encoding.UTF8.GetBytes("key " + i));
            if (d.All(b => b == 0) || d.AsSpan().SequenceCompareTo(n) >= 0) continue;
            var key = ECDsa.Create();
            key.ImportParameters(new ECParameters { Curve = curve, D = d });
            return key;
        }
    }

    /// <summary>Строка для authorized_keys: «ecdsa-sha2-nistp256 AAAA… roy-network».</summary>
    public static string PublicLine(ECDsa key)
    {
        var p = key.ExportParameters(false);
        var point = new byte[65];
        point[0] = 4;
        p.Q.X!.CopyTo(point, 1);
        p.Q.Y!.CopyTo(point, 33);
        using var ms = new MemoryStream();
        void Put(byte[] b)
        {
            Span<byte> len = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(len, b.Length);
            ms.Write(len);
            ms.Write(b);
        }
        Put(Encoding.ASCII.GetBytes("ecdsa-sha2-nistp256"));
        Put(Encoding.ASCII.GetBytes("nistp256"));
        Put(point);
        return $"ecdsa-sha2-nistp256 {Convert.ToBase64String(ms.ToArray())} {Comment}";
    }

    /// <summary>Закрытый ключ в PEM («BEGIN EC PRIVATE KEY») — его понимает ssh из Windows.</summary>
    public static string PrivatePem(ECDsa key) => key.ExportECPrivateKeyPem() + "\n";
}
