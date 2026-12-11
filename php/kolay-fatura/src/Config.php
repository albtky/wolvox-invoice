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
        // WhatsApp ile giriş kodu (isteğe bağlı; adres boşsa kapalı, yalnızca Authenticator)
        public readonly string $whatsappUrl = '',
        public readonly string $whatsappToken = '',
        public readonly int $whatsappDeviceId = 0,
        // E-posta ile giriş kodu (isteğe bağlı; MAIL_FROM boşsa kapalı). smtp: kimlik doğrulamalı SMTP, mail: PHP mail()
        public readonly string $mailFrom = '',
        public readonly string $mailFromName = '',
        public readonly string $mailTransport = 'smtp',
        public readonly string $mailSmtpHost = '',
        public readonly int $mailSmtpPort = 465,
        public readonly string $mailSmtpSecure = 'ssl',
        public readonly string $mailSmtpUser = '',
        public readonly string $mailSmtpPassword = '',
        // Ayarlar sayfası: yönetici kullanıcılar (.env ADMIN_USERS, virgülle) ve sırların şifreleme anahtarı (APP_SECRET, isteğe bağlı)
        /** @var list<string> */
        public readonly array $adminUsers = [],
        public readonly string $appSecret = '',
        // Telefonla QR okutarak giriş (varsayılan açık; QR_LOGIN=false ile kapanır)
        public readonly bool $qrLogin = true,
    ) {
    }

    /** Yönetici: users.is_admin = 1 ya da kullanıcı adı .env ADMIN_USERS'ta (ilk yönetici için; komut satırı gerekmez). */
    public function isAdmin(array $user): bool
    {
        return (int)($user['is_admin'] ?? 0) === 1 || in_array(strtolower((string)$user['username']), $this->adminUsers, true);
    }

    /** Bu ayarların bazı alanları değiştirilmiş kopyası (ör. ayarlar sayfasındaki posta bilgileri). */
    public function with(array $overrides): self
    {
        return new self(...array_merge(get_object_vars($this), $overrides));
    }

    public function whatsappEnabled(): bool
    {
        return $this->whatsappUrl !== '';
    }

    public function emailEnabled(): bool
    {
        return $this->mailFrom !== '';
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
            trim($env['WHATSAPP_API_URL'] ?? ''),
            trim($env['WHATSAPP_API_TOKEN'] ?? ''),
            (int)($env['WHATSAPP_DEVICE_ID'] ?? 0),
            trim($env['MAIL_FROM'] ?? ''),
            trim($env['MAIL_FROM_NAME'] ?? '') !== '' ? trim($env['MAIL_FROM_NAME']) : 'Kolay Fatura',
            strtolower(trim($env['MAIL_TRANSPORT'] ?? '')) === 'mail' ? 'mail' : 'smtp',
            trim($env['MAIL_SMTP_HOST'] ?? ''),
            (int)($env['MAIL_SMTP_PORT'] ?? 465) ?: 465,
            // 465 → doğrudan TLS (ssl), 587 → STARTTLS (tls); açıkça verilmezse porttan
            match (strtolower(trim($env['MAIL_SMTP_SECURE'] ?? ''))) {
                'ssl' => 'ssl', 'tls', 'starttls' => 'tls', 'none' => 'none',
                default => ((int)($env['MAIL_SMTP_PORT'] ?? 465) ?: 465) === 465 ? 'ssl' : 'tls',
            },
            trim($env['MAIL_SMTP_USER'] ?? ''),
            $env['MAIL_SMTP_PASSWORD'] ?? '',
            array_values(array_filter(array_map(static fn(string $u): string => strtolower(trim($u)), explode(',', $env['ADMIN_USERS'] ?? '')))),
            trim($env['APP_SECRET'] ?? ''),
            $bool('QR_LOGIN', true),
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
        if ($this->whatsappEnabled()) {
            $wa = parse_url($this->whatsappUrl);
            if ($wa === false || !isset($wa['scheme'], $wa['host'])
                || ($wa['scheme'] !== 'https' && !($wa['scheme'] === 'http' && self::isLoopback($wa['host'])))) {
                throw new \RuntimeException('WHATSAPP_API_URL yalnızca https olabilir (ör. https://wp.ornek.com/api/external/send).');
            }
            if (strlen($this->whatsappToken) < 8) {
                throw new \RuntimeException('WHATSAPP_API_TOKEN tanımlı değil (WHATSAPP_API_URL verildiyse zorunlu).');
            }
            if ($this->whatsappDeviceId < 1) {
                throw new \RuntimeException('WHATSAPP_DEVICE_ID tanımlı değil (sağlayıcıdaki cihaz numarası, ör. 1).');
            }
        }
        if ($this->appSecret !== '' && strlen($this->appSecret) < 32) {
            throw new \RuntimeException('APP_SECRET en az 32 karakter olmalı (boş bırakılırsa data/app.key kullanılır).');
        }
        if ($this->emailEnabled()) {
            if (Mailer::normalizeEmail($this->mailFrom) === null) {
                throw new \RuntimeException('MAIL_FROM geçerli bir e-posta adresi değil (ör. fatura@prodos.com.tr).');
            }
            if ($this->mailTransport === 'smtp') {
                if ($this->mailSmtpHost === '' || !preg_match('/^[A-Za-z0-9.-]+$/D', $this->mailSmtpHost)) {
                    throw new \RuntimeException('MAIL_SMTP_HOST tanımlı değil ya da geçersiz (ör. cp29.hostagen.com); şifresiz gönderim için MAIL_TRANSPORT=mail.');
                }
                if ($this->mailSmtpSecure === 'none' && !self::isLoopback($this->mailSmtpHost)) {
                    throw new \RuntimeException('MAIL_SMTP_SECURE=none yalnızca localhost denemesinde; gerçek sunucuda 465 (ssl) ya da 587 (tls).');
                }
                if ($this->mailSmtpPort < 1 || $this->mailSmtpPort > 65535) {
                    throw new \RuntimeException('MAIL_SMTP_PORT geçersiz (465 ya da 587).');
                }
                if ($this->mailSmtpUser === '' || $this->mailSmtpPassword === '') {
                    throw new \RuntimeException('MAIL_SMTP_USER ve MAIL_SMTP_PASSWORD gerekli (posta kutusu: ör. fatura@prodos.com.tr).');
                }
            }
        }
    }

    public static function isLoopback(string $host): bool
    {
        return in_array(strtolower(trim($host, '[]')), ['localhost', '127.0.0.1', '::1'], true);
    }
}
