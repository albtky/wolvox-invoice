<?php
declare(strict_types=1);

namespace KolayFatura;

/**
 * Şifreler: PBKDF2-HMAC-SHA256, "pbkdf2-sha256$iterasyon$tuz$özet" (Base64).
 * .NET web arayüzüyle (Wolvox.Invoice.Core.Auth.PasswordHasher) aynı biçim: kullanıcı veritabanı iki yönde taşınabilir.
 */
final class Password
{
    public const ITERATIONS = 600000;   // OWASP (2023) PBKDF2-HMAC-SHA256 önerisi
    public const MIN_LENGTH = 12;
    private const SALT_SIZE = 16;
    private const HASH_SIZE = 32;

    private static ?string $dummy = null;

    public static function hash(string $password): string
    {
        $salt = random_bytes(self::SALT_SIZE);
        $hash = hash_pbkdf2('sha256', $password, $salt, self::ITERATIONS, self::HASH_SIZE, true);
        return 'pbkdf2-sha256$' . self::ITERATIONS . '$' . base64_encode($salt) . '$' . base64_encode($hash);
    }

    public static function verify(string $password, string $stored): bool
    {
        $parts = explode('$', $stored);
        if (count($parts) !== 4 || $parts[0] !== 'pbkdf2-sha256' || !ctype_digit($parts[1]) || (int)$parts[1] < 10000) {
            return false;
        }
        $salt = base64_decode($parts[2], true);
        $expected = base64_decode($parts[3], true);
        if ($salt === false || $expected === false || $expected === '') {
            return false;
        }
        $actual = hash_pbkdf2('sha256', $password, $salt, (int)$parts[1], strlen($expected), true);
        return hash_equals($expected, $actual);
    }

    /** Kullanıcı bulunamadığında da aynı süre harcansın diye doğrulanan sahte özet (kullanıcı adı tahmini zorlaşır). */
    public static function dummy(): string
    {
        return self::$dummy ??= self::hash(base64_encode(random_bytes(18)));
    }

    /** Şifre kuralı ihlali (null = uygun). */
    public static function weakness(string $password, string $username): ?string
    {
        if (mb_strlen($password) < self::MIN_LENGTH) {
            return 'Şifre en az ' . self::MIN_LENGTH . ' karakter olmalı.';
        }
        if ($username !== '' && mb_stripos($password, $username) !== false) {
            return 'Şifre kullanıcı adını içeremez.';
        }
        if (count(array_unique(mb_str_split($password))) < 6) {
            return 'Şifre çok tekrarlı.';
        }
        return null;
    }
}
