using System.Security.Cryptography.X509Certificates;

namespace Wolvox.Invoice.Api.Web;

/// <summary>
/// Web arayüzü TLS sertifikası. .pfx/.p12 ya da Let's Encrypt tipi PEM dosyaları (ör. encryptssl.com çıktısı:
/// certificate.crt + private.key + ca_bundle.crt). Let's Encrypt 90 gün geçerli: bitişe 21 günden az kalınca uyarılır,
/// süresi dolmuşsa servis başlamaz.
/// </summary>
public static class WebCertificate
{
    public const int WarnDaysBeforeExpiry = 21;

    public sealed record Loaded(X509Certificate2 Certificate, X509Certificate2Collection Chain)
    {
        public DateTime NotAfter => Certificate.NotAfter;
        public int DaysLeft(DateTime now) => (int)Math.Floor((NotAfter - now).TotalDays);
        public string Subject => Certificate.GetNameInfo(X509NameType.DnsName, false);
    }

    public static bool IsPkcs12(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".pfx" or ".p12";

    public static Loaded Load(string certPath, string? keyPath, string? password, string? chainPath, DateTime now)
    {
        X509Certificate2 cert;
        var chain = new X509Certificate2Collection();
        if (IsPkcs12(certPath))
        {
            cert = new X509Certificate2(certPath, password);
            var all = new X509Certificate2Collection();
            all.Import(certPath, password, X509KeyStorageFlags.DefaultKeySet);
            chain.AddRange(all.Where(c => !c.HasPrivateKey).ToArray());
        }
        else
        {
            if (keyPath is null) throw new InvalidOperationException("PEM sertifika için WEB_CERT_KEY_PATH gerekli.");
            using var pem = string.IsNullOrEmpty(password)
                ? X509Certificate2.CreateFromPemFile(certPath, keyPath)
                : X509Certificate2.CreateFromEncryptedPemFile(certPath, password, keyPath);
            // Windows (SChannel) bellekteki geçici anahtarla TLS yapamaz: PKCS#12'ye çevirip yeniden yüklenir
            cert = new X509Certificate2(pem.Export(X509ContentType.Pkcs12));
            chain.ImportFromPemFile(certPath);              // fullchain.pem ise ara sertifikalar da gelir
            if (chainPath is not null) chain.ImportFromPemFile(chainPath);
        }

        if (!cert.HasPrivateKey) throw new InvalidOperationException("Sertifikada özel anahtar yok.");
        if (cert.NotAfter < now)
            throw new InvalidOperationException($"Web sertifikasının süresi {cert.NotAfter:dd.MM.yyyy} tarihinde doldu; yenileyin (Let's Encrypt 90 gün).");

        // Zincirde yalnızca ara sertifikalar (sunucu sertifikası ve tekrarlar hariç)
        var intermediates = new X509Certificate2Collection();
        foreach (var c in chain)
            if (c.Thumbprint != cert.Thumbprint && intermediates.Cast<X509Certificate2>().All(x => x.Thumbprint != c.Thumbprint))
                intermediates.Add(c);
        return new Loaded(cert, intermediates);
    }
}
