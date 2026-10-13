<?php
declare(strict_types=1);

namespace KolayFatura;

/**
 * Ayarlar sayfasından girilen gizli değerler (SMTP şifresi) veritabanında AES-256-GCM ile şifreli durur.
 * Anahtar: .env APP_SECRET (en az 32 karakter; önerilen) yoksa data/app.key (otomatik üretilir, 0600, web kökü dışı).
 * Not: anahtar dosyası veritabanıyla aynı sunucuda olduğundan bu, yalnızca veritabanı kopyası/yedeği sızmasına karşı korur;
 * sunucunun tamamen ele geçirilmesine karşı değil (APP_SECRET'ı .env'de tutmak bu farkı korur: .env yedeğe girmez).
 */
final class Secrets
{
    private const PREFIX = 'v1:';

    public static function available(): bool
    {
        return function_exists('openssl_encrypt') && in_array('aes-256-gcm', openssl_get_cipher_methods(), true);
    }

    /** 32 baytlık anahtar. */
    public static function key(Config $c): string
    {
        if (strlen($c->appSecret) >= 32) {
            return hash('sha256', $c->appSecret, true);
        }
        $file = $c->root . '/data/app.key';
        if (!is_file($file)) {
            $dir = dirname($file);
            if (!is_dir($dir) && !@mkdir($dir, 0700, true) && !is_dir($dir)) {
                throw new \RuntimeException('Veri klasörü oluşturulamadı.');
            }
            if (@file_put_contents($file, bin2hex(random_bytes(32)), LOCK_EX) === false) {
                throw new \RuntimeException('data/app.key yazılamadı.');
            }
            @chmod($file, 0600);
        }
        $hex = trim((string)@file_get_contents($file));
        if (!preg_match('/^[0-9a-f]{64}$/D', $hex)) {
            throw new \RuntimeException('data/app.key bozuk.');
        }
        return (string)hex2bin($hex);
    }

    public static function encrypt(string $plain, string $key): string
    {
        if (!self::available()) {
            throw new \RuntimeException('PHP openssl (AES-256-GCM) yok; şifre saklanamaz.');
        }
        $iv = random_bytes(12);
        $tag = '';
        $ct = openssl_encrypt($plain, 'aes-256-gcm', $key, OPENSSL_RAW_DATA, $iv, $tag);
        if ($ct === false) {
            throw new \RuntimeException('Şifreleme başarısız.');
        }
        return self::PREFIX . base64_encode($iv . $tag . $ct);
    }

    /** Çözer; bozuk/yanlış anahtar/oynanmış veri → null. */
    public static function decrypt(string $blob, string $key): ?string
    {
        if (!str_starts_with($blob, self::PREFIX) || !self::available()) {
            return null;
        }
        $raw = base64_decode(substr($blob, strlen(self::PREFIX)), true);
        if ($raw === false || strlen($raw) < 12 + 16 + 1) {
            return null;
        }
        $plain = openssl_decrypt(substr($raw, 28), 'aes-256-gcm', $key, OPENSSL_RAW_DATA, substr($raw, 0, 12), substr($raw, 12, 16));
        return $plain === false ? null : $plain;
    }
}
