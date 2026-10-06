<?php
declare(strict_types=1);

namespace KolayFatura;

/**
 * Ayarlar (.env). Güvensiz yapılandırmada açık hata: geçit adresi dışarıya yalnızca HTTPS, anahtar en az 32 karakter.
 */
final class Config
{
    public const MIN_GATEWAY_KEY_LENGTH = 32;
    public const ABSOLUTE_SESSION_SECONDS = 12 * 3600;

    public function __construct(
        public readonly string $root,
        public readonly string $gatewayUrl,
        public readonly string $gatewayKey,
        public readonly ?string $gatewayCaFile,
        public readonly int $gatewayTimeout,
        public readonly string $usersDb,
        public readonly bool $requireTotp,
        public readonly int $sessionMinutes,
        public readonly string $totpIssuer,
        public readonly bool $requireHttps,
        public readonly bool $trustForwardedProto,
        public readonly ?string $clientIpHeader,
        public readonly ?string $cfAccessClientId = null,
        public readonly ?string $cfAccessClientSecret = null,
    ) {
    }

    /** @param array<string, string> $env */
    public static function fromEnv(array $env, string $root, bool $validate = true): self
    {
        $bool = static fn(string $k, bool $d): bool => match (strtolower(trim($env[$k] ?? ''))) {
            'true', '1' => true,
            'false', '0' => false,
            default => $d,
        };
        $path = static function (?string $v) use ($root): ?string {
            if ($v === null || $v === '') {
                return null;
            }
            return preg_match('#^([A-Za-z]:[\\\\/]|/)#', $v) ? $v : $root . '/' . $v;
        };

        $url = rtrim(trim($env['GATEWAY_URL'] ?? ''), '/');
        $key = $env['GATEWAY_API_KEY'] ?? '';
        $minutes = (int)($env['SESSION_MINUTES'] ?? 30);
        $timeout = (int)($env['GATEWAY_TIMEOUT_SECONDS'] ?? 120);
        $header = strtoupper(trim($env['CLIENT_IP_HEADER'] ?? ''));

        $config = new self(
            $root,
            $url,
            $key,
            $path($env['GATEWAY_CA_FILE'] ?? null),
            $timeout >= 10 && $timeout <= 300 ? $timeout : 120,
            $path(($env['USERS_DB'] ?? '') !== '' ? $env['USERS_DB'] : 'data/users.db') ?? $root . '/data/users.db',
            $bool('REQUIRE_2FA', true),
            $minutes >= 5 && $minutes <= 480 ? $minutes : 30,
            ($env['TOTP_ISSUER'] ?? '') !== '' ? $env['TOTP_ISSUER'] : 'PRODOS Kolay Fatura',
            $bool('REQUIRE_HTTPS', true),
            $bool('TRUST_FORWARDED_PROTO', false),
            $header !== '' ? 'HTTP_' . str_replace('-', '_', $header) : null,
            trim($env['CF_ACCESS_CLIENT_ID'] ?? '') !== '' ? trim($env['CF_ACCESS_CLIENT_ID']) : null,
            trim($env['CF_ACCESS_CLIENT_SECRET'] ?? '') !== '' ? trim($env['CF_ACCESS_CLIENT_SECRET']) : null,
        );
        if ($validate) {
            $config->validate();
        }
        return $config;
    }

    public function validate(): void
    {
        $parts = parse_url($this->gatewayUrl);
        if ($this->gatewayUrl === '' || $parts === false || !isset($parts['scheme'], $parts['host'])) {
            throw new \RuntimeException('GATEWAY_URL tanımlı değil ya da geçersiz (ör. https://fatura-servis.ornek.com:9443).');
        }
        if ($parts['scheme'] !== 'https' && !($parts['scheme'] === 'http' && self::isLoopback($parts['host']))) {
            throw new \RuntimeException('GATEWAY_URL yalnızca https olabilir (düz http yalnızca localhost denemesinde).');
        }
        if (isset($parts['user']) || isset($parts['pass']) || isset($parts['query'])) {
            throw new \RuntimeException('GATEWAY_URL kullanıcı/şifre ya da sorgu içeremez; anahtar GATEWAY_API_KEY\'de.');
        }
        if (strlen($this->gatewayKey) < self::MIN_GATEWAY_KEY_LENGTH) {
            throw new \RuntimeException('GATEWAY_API_KEY tanımlı değil ya da çok kısa (en az ' . self::MIN_GATEWAY_KEY_LENGTH . ' karakter).');
        }
        if (($this->cfAccessClientId === null) !== ($this->cfAccessClientSecret === null)) {
            throw new \RuntimeException('CF_ACCESS_CLIENT_ID ve CF_ACCESS_CLIENT_SECRET birlikte verilmeli (Cloudflare Access service token).');
        }
        if ($this->gatewayCaFile !== null && !is_file($this->gatewayCaFile)) {
            throw new \RuntimeException('GATEWAY_CA_FILE dosyası bulunamadı.');
        }
    }

    public static function isLoopback(string $host): bool
    {
        return in_array(strtolower(trim($host, '[]')), ['localhost', '127.0.0.1', '::1'], true);
    }
}
