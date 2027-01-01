using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Ferry.Core;

/// <summary>This device's permanent key pair. Its certificate fingerprint is the device ID, so an ID can't be faked.</summary>
public sealed class Identity
{
    public X509Certificate2 Certificate { get; }
    public string Id { get; }

    Identity(X509Certificate2 certificate) { Certificate = certificate; Id = IdOf(certificate); }

    public static Identity Load(string folder)
    {
        var path = Path.Combine(folder, "identity.pfx");
        if (!File.Exists(path))
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest("CN=Ferry device", key, HashAlgorithmName.SHA256);
            using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(50));
            File.WriteAllBytes(path, created.Export(X509ContentType.Pkcs12));
        }
        return new Identity(X509CertificateLoader.LoadPkcs12FromFile(path, null, X509KeyStorageFlags.UserKeySet));
    }

    public static string IdOf(X509Certificate certificate) =>
        Convert.ToHexStringLower(SHA256.HashData(certificate.GetRawCertData()));

    /// <summary>The same nine digits on both devices, so two people can confirm nobody sits between them.</summary>
    public static string PairCode(string a, string b)
    {
        var joined = string.CompareOrdinal(a, b) < 0 ? a + b : b + a;
        var number = BitConverter.ToUInt64(SHA256.HashData(Encoding.ASCII.GetBytes(joined))) % 1_000_000_000;
        var digits = number.ToString("D9");
        return $"{digits[..3]} {digits[3..6]} {digits[6..]}";
    }
}
