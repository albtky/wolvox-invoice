using System.Security.Cryptography;

namespace Wolvox.Invoice.Core.Auth;

/// <summary>Web arayüzü şifreleri: PBKDF2-HMAC-SHA256, "pbkdf2-sha256$iterasyon$tuz$özet" (Base64).</summary>
public static class PasswordHasher
{
    public const int Iterations = 600_000;   // OWASP (2023) PBKDF2-HMAC-SHA256 önerisi
    public const int MinLength = 12;
    private const int SaltSize = 16, HashSize = 32;

    public static string Hash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, HashSize);
        return $"pbkdf2-sha256${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    public static bool Verify(string password, string stored)
    {
        var parts = stored.Split('$');
        if (parts.Length != 4 || parts[0] != "pbkdf2-sha256" || !int.TryParse(parts[1], out var iterations) || iterations < 10_000) return false;
        byte[] salt, expected;
        try { salt = Convert.FromBase64String(parts[2]); expected = Convert.FromBase64String(parts[3]); }
        catch (FormatException) { return false; }
        var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, expected.Length);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    /// <summary>Kullanıcı bulunamadığında da aynı süre harcansın diye doğrulanan sahte özet (kullanıcı adı tahmini zorlaşır).</summary>
    public static readonly Lazy<string> Dummy = new(() => Hash(Convert.ToBase64String(RandomNumberGenerator.GetBytes(18))));

    /// <summary>Şifre kuralı ihlali (null = uygun).</summary>
    public static string? Weakness(string password, string username)
    {
        if (password.Length < MinLength) return $"Şifre en az {MinLength} karakter olmalı.";
        if (password.Contains(username, StringComparison.OrdinalIgnoreCase)) return "Şifre kullanıcı adını içeremez.";
        if (password.Distinct().Count() < 6) return "Şifre çok tekrarlı.";
        return null;
    }
}
