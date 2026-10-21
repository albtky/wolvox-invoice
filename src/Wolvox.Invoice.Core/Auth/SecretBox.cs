using System.Security.Cryptography;
using System.Text;

namespace Wolvox.Invoice.Core.Auth;

/// <summary>
/// Başka birinin (ör. mali müşavir) GİB parolası gibi, geri okunması gereken ama hiçbir yanıtta dönmemesi gereken sırları depoda şifreli tutar.
/// AES-256-GCM; anahtar rastgele üretilip veritabanından ayrı bir dosyada (<c>data\keys\secret.key</c>) saklanır, böylece yalnızca veritabanı
/// dosyasının sızması sırrı açmaz. Anahtar dosyası kaybolursa şifreli sırlar çözülemez: kullanıcı yeniden girer. Biçim: <c>v1:</c> + base64(nonce|tag|şifreli).
/// </summary>
public sealed class SecretBox
{
    private const string Prefix = "v1:";
    private readonly string? _keyPath;
    private byte[]? _key;
    private readonly object _gate = new();

    /// <param name="keyPath">Anahtar dosyası; null ise (bellek içi deneme/test) süreç ömrü boyunca bellekte rastgele anahtar kullanılır.</param>
    public SecretBox(string? keyPath) => _keyPath = keyPath;

    private byte[] Key()
    {
        lock (_gate)
        {
            if (_key is not null) return _key;
            if (_keyPath is null) return _key = RandomNumberGenerator.GetBytes(32);
            if (File.Exists(_keyPath) && File.ReadAllBytes(_keyPath) is { Length: 32 } existing) return _key = existing;
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_keyPath))!);
            var fresh = RandomNumberGenerator.GetBytes(32);
            File.WriteAllBytes(_keyPath, fresh);
            return _key = fresh;
        }
    }

    public string Encrypt(string plain)
    {
        var nonce = RandomNumberGenerator.GetBytes(12);
        var data = Encoding.UTF8.GetBytes(plain);
        var cipher = new byte[data.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(Key(), 16)) aes.Encrypt(nonce, data, cipher, tag);
        return Prefix + Convert.ToBase64String([.. nonce, .. tag, .. cipher]);
    }

    /// <summary>Çözülemezse (anahtar değişmiş, bozuk kayıt) null.</summary>
    public string? Decrypt(string? stored)
    {
        if (string.IsNullOrEmpty(stored) || !stored.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        try
        {
            var raw = Convert.FromBase64String(stored[Prefix.Length..]);
            if (raw.Length < 28) return null;
            var plain = new byte[raw.Length - 28];
            using var aes = new AesGcm(Key(), 16);
            aes.Decrypt(raw.AsSpan(0, 12), raw.AsSpan(28), raw.AsSpan(12, 16), plain);
            return Encoding.UTF8.GetString(plain);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException) { return null; }
    }
}
