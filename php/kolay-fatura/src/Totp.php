<?php
declare(strict_types=1);

namespace KolayFatura;

/**
 * İki adımlı doğrulama: RFC 6238 TOTP (HMAC-SHA1, 6 hane, 30 sn) — Google/Microsoft Authenticator uyumlu.
 * Gizli anahtar Base32 (RFC 4648, dolgusuz). .NET sürümüyle (Wolvox.Invoice.Core.Auth.Totp) aynı.
 */
final class Totp
{
    public const DIGITS = 6;
    public const PERIOD = 30;
    private const ALPHABET = 'ABCDEFGHIJKLMNOPQRSTUVWXYZ234567';

    public static function newSecret(): string
    {
        return self::base32Encode(random_bytes(20));
    }

    public static function stepAt(int $unixTime): int
    {
        return intdiv($unixTime, self::PERIOD);
    }

    public static function code(string $key, int $step): string
    {
        $hash = hash_hmac('sha1', pack('J', $step), $key, true);
        $offset = ord($hash[19]) & 0x0f;
        $binary = ((ord($hash[$offset]) & 0x7f) << 24) | (ord($hash[$offset + 1]) << 16)
            | (ord($hash[$offset + 2]) << 8) | ord($hash[$offset + 3]);
        return str_pad((string)($binary % 1000000), self::DIGITS, '0', STR_PAD_LEFT);
    }

    /**
     * Kodu ±1 adım (saat kayması) içinde doğrular. Aynı kod iki kez kullanılamaz: eşleşen adım $lastUsedStep'ten büyük olmalı.
     * Dönen: eşleşen adım (saklanmalı) ya da null.
     */
    public static function verify(string $base32Secret, ?string $code, int $now, int $lastUsedStep): ?int
    {
        $code = trim(str_replace(' ', '', (string)$code));
        if (strlen($code) !== self::DIGITS || !ctype_digit($code)) {
            return null;
        }
        $key = self::base32Decode($base32Secret);
        $current = self::stepAt($now);
        for ($step = $current - 1; $step <= $current + 1; $step++) {
            if ($step > $lastUsedStep && hash_equals(self::code($key, $step), $code)) {
                return $step;
            }
        }
        return null;
    }

    /** Authenticator uygulamasına eklenecek adres (QR yerine anahtar elle de girilebilir). */
    public static function provisioningUri(string $issuer, string $account, string $secret): string
    {
        return 'otpauth://totp/' . rawurlencode($issuer) . ':' . rawurlencode($account) . '?secret=' . $secret
            . '&issuer=' . rawurlencode($issuer) . '&digits=' . self::DIGITS . '&period=' . self::PERIOD;
    }

    public static function base32Encode(string $data): string
    {
        $out = '';
        $buffer = 0;
        $bits = 0;
        foreach (str_split($data) as $c) {
            $buffer = (($buffer << 8) | ord($c)) & 0xffff;
            $bits += 8;
            while ($bits >= 5) {
                $out .= self::ALPHABET[($buffer >> ($bits - 5)) & 31];
                $bits -= 5;
            }
        }
        if ($bits > 0) {
            $out .= self::ALPHABET[($buffer << (5 - $bits)) & 31];
        }
        return $out;
    }

    public static function base32Decode(string $s): string
    {
        $s = strtoupper(rtrim(str_replace(' ', '', $s), '='));
        $out = '';
        $buffer = 0;
        $bits = 0;
        foreach (str_split($s) as $c) {
            $v = strpos(self::ALPHABET, $c);
            if ($v === false) {
                throw new \InvalidArgumentException('Geçersiz Base32 karakteri.');
            }
            $buffer = (($buffer << 5) | $v) & 0xffff;
            $bits += 5;
            if ($bits >= 8) {
                $out .= chr(($buffer >> ($bits - 8)) & 0xff);
                $bits -= 8;
            }
        }
        return $out;
    }
}
