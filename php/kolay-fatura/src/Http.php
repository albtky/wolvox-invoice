<?php
declare(strict_types=1);

namespace KolayFatura;

/** Yanıt yardımcıları, güvenlik başlıkları, HTTPS ve istemci IP'si. */
final class Http
{
    public const CSP = "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data:; connect-src 'self' https: wss:; "
        . "font-src 'self'; frame-src blob: https://portal.edmbilisim.com.tr https://*.edmbilisim.com.tr; object-src 'none'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'";

    public static function securityHeaders(Config $c, bool $api): void
    {
        header_remove('X-Powered-By');
        header('Content-Security-Policy: ' . self::CSP);
        header('X-Content-Type-Options: nosniff');
        header('X-Frame-Options: DENY');
        header('Referrer-Policy: no-referrer');
        header('Permissions-Policy: camera=(self), microphone=(self), geolocation=(), payment=()');
        header('Cross-Origin-Opener-Policy: same-origin');
        header('X-Robots-Tag: noindex, nofollow');
        if (self::isHttps($c)) {
            header('Strict-Transport-Security: max-age=31536000');
        }
        header('Cache-Control: ' . ($api ? 'no-store' : 'no-cache'));
    }

    public static function isHttps(Config $c): bool
    {
        if (!empty($_SERVER['HTTPS']) && strtolower((string)$_SERVER['HTTPS']) !== 'off') {
            return true;
        }
        return $c->trustForwardedProto && strtolower((string)($_SERVER['HTTP_X_FORWARDED_PROTO'] ?? '')) === 'https';
    }

    /** Yerel deneme (localhost) dışında düz HTTP'ye izin verilmez. */
    public static function httpsRequiredButMissing(Config $c): bool
    {
        return $c->requireHttps && !self::isHttps($c) && !Config::isLoopback(self::host());
    }

    public static function host(): string
    {
        $host = (string)($_SERVER['HTTP_HOST'] ?? $_SERVER['SERVER_NAME'] ?? '');
        return preg_replace('/:\d+$/', '', $host) ?? $host;
    }

    /** İstemci IP'si (yalnızca kayıt ve deneme sınırı için). CDN arkasında CLIENT_IP_HEADER ile (örn. CF-Connecting-IP). */
    public static function clientIp(Config $c): string
    {
        if ($c->clientIpHeader !== null && isset($_SERVER[$c->clientIpHeader])) {
            $first = trim(explode(',', (string)$_SERVER[$c->clientIpHeader])[0]);
            if (filter_var($first, FILTER_VALIDATE_IP)) {
                return $first;
            }
        }
        return (string)($_SERVER['REMOTE_ADDR'] ?? '?');
    }

    /** @param mixed $data */
    public static function json($data, int $status = 200): never
    {
        http_response_code($status);
        header('Content-Type: application/json; charset=utf-8');
        echo json_encode($data, JSON_UNESCAPED_UNICODE | JSON_UNESCAPED_SLASHES | JSON_PRESERVE_ZERO_FRACTION);
        exit;
    }

    /** Hata gövdesi .NET arayüzüyle aynı: { error_code, errors: [...] }. */
    public static function error(string $code, string $message, int $status): never
    {
        self::json(['error_code' => $code, 'errors' => [$message]], $status);
    }

    /** Ham JSON gövdesini olduğu gibi döndürür (geçitten gelen; sayılar yeniden biçimlenmesin). */
    public static function rawJson(string $body, int $status): never
    {
        http_response_code($status);
        header('Content-Type: application/json; charset=utf-8');
        echo $body;
        exit;
    }

    public static function redirect(string $location): never
    {
        header('Location: ' . $location, true, 302);
        exit;
    }
}
