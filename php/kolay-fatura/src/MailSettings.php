<?php
declare(strict_types=1);

namespace KolayFatura;

/**
 * Posta sunucusu ayarları (giriş kodunu e-postayla göndermek için): .env'deki MAIL_* değerleri varsayılandır; Ayarlar sayfasından
 * kaydedilen değerler (app_settings, "mail." önekli; SMTP şifresi AES-256-GCM ile şifreli) .env'in yerine geçer. Ayarlar sayfasında
 * "etkin" anahtarı hiç kaydedilmediyse .env geçerlidir. Sayfadan kaydedilen ayar eksiksiz ve bağımsızdır (alan alan karışmaz).
 */
final class MailSettings
{
    public const PORTS = [465, 587];

    /** Etkin ayarlar: .env + (varsa) sayfadan kaydedilen değerler. Giriş ve test gönderimi bunu kullanır. */
    public static function effective(Config $base, UserStore $users): Config
    {
        $s = $users->settingsWithPrefix('mail.');
        if (!isset($s['mail.enabled'])) {
            return $base;
        }
        if ($s['mail.enabled'] !== '1') {
            return $base->with(['mailFrom' => '']);
        }
        $password = '';
        if (($s['mail.password'] ?? '') !== '') {
            try {
                $password = Secrets::decrypt($s['mail.password'], Secrets::key($base)) ?? '';
            } catch (\RuntimeException) {
                $password = '';   // anahtar dosyası yok/bozuk: gönderim "kimlik doğrulama" hatasıyla düşer, ayrıntı günlüğe yazılmaz
            }
        }
        $transport = ($s['mail.transport'] ?? 'smtp') === 'mail' ? 'mail' : 'smtp';
        $port = (int)($s['mail.port'] ?? 465);
        return $base->with([
            'mailFrom' => $s['mail.from'] ?? '',
            'mailFromName' => ($s['mail.from_name'] ?? '') !== '' ? $s['mail.from_name'] : 'Kolay Fatura',
            'mailTransport' => $transport,
            'mailSmtpHost' => $s['mail.host'] ?? '',
            'mailSmtpPort' => $port > 0 ? $port : 465,
            'mailSmtpSecure' => ($s['mail.secure'] ?? 'ssl') === 'tls' ? 'tls' : 'ssl',
            'mailSmtpUser' => $s['mail.user'] ?? '',
            'mailSmtpPassword' => $password,
        ]);
    }

    /**
     * Ayarlar sayfasında gösterilecek durum (şifre ASLA dönmez; yalnızca "tanımlı mı").
     * @return array<string, mixed>
     */
    public static function view(Config $base, UserStore $users): array
    {
        $s = $users->settingsWithPrefix('mail.');
        if (isset($s['mail.enabled'])) {
            return [
                'source' => 'db', 'enabled' => $s['mail.enabled'] === '1', 'transport' => ($s['mail.transport'] ?? 'smtp') === 'mail' ? 'mail' : 'smtp',
                'from' => $s['mail.from'] ?? '', 'from_name' => $s['mail.from_name'] ?? '', 'host' => $s['mail.host'] ?? '',
                'port' => (int)($s['mail.port'] ?? 465), 'secure' => ($s['mail.secure'] ?? 'ssl') === 'tls' ? 'tls' : 'ssl',
                'user' => $s['mail.user'] ?? '', 'password_set' => ($s['mail.password'] ?? '') !== '',
            ];
        }
        return [
            'source' => $base->emailEnabled() ? 'env' : 'none', 'enabled' => $base->emailEnabled(), 'transport' => $base->mailTransport,
            'from' => $base->mailFrom, 'from_name' => $base->mailFromName, 'host' => $base->mailSmtpHost,
            'port' => $base->mailSmtpPort, 'secure' => $base->mailSmtpSecure === 'tls' ? 'tls' : 'ssl',
            'user' => $base->mailSmtpUser, 'password_set' => $base->mailSmtpPassword !== '',
        ];
    }

    /**
     * Etkinleştirilirken alanların denetimi. Ayarlar sayfasından yalnızca 465 (ssl) / 587 (tls) ve ad (IP değil) kabul edilir:
     * yönetici oturumu ele geçirilse bile sunucunun rastgele adres/porta bağlanması engellenir.
     * @param array<string, mixed> $in
     * @return list<string> hata iletileri
     */
    public static function validate(array $in, bool $passwordAvailable): array
    {
        $e = [];
        $str = static fn(string $k): string => is_string($in[$k] ?? null) ? trim($in[$k]) : '';
        $from = $str('from');
        if ($from === '' || Mailer::normalizeEmail($from) === null) {
            $e[] = 'Gönderen adresi geçerli bir e-posta olmalı (ör. fatura@prodos.com.tr).';
        }
        $name = $str('from_name');
        if (strlen($name) > 60 || preg_match('/[\r\n<>"]/', $name)) {
            $e[] = 'Gönderen adı en fazla 60 karakter olmalı ve < > " içermemeli.';
        }
        $transport = $str('transport') ?: 'smtp';
        if (!in_array($transport, ['smtp', 'mail'], true)) {
            $e[] = 'Gönderim yöntemi smtp ya da mail olmalı.';
        }
        if ($transport === 'smtp') {
            $host = strtolower($str('host'));
            if ($host === '' || strlen($host) > 253 || !preg_match('/^[a-z0-9]([a-z0-9.-]*[a-z0-9])?$/D', $host) || !str_contains($host, '.')
                || filter_var($host, FILTER_VALIDATE_IP) !== false) {
                $e[] = 'SMTP sunucusu bir alan adı olmalı (ör. cp29.hostagen.com); IP adresi kabul edilmez.';
            }
            if (!in_array((int)($in['port'] ?? 0), self::PORTS, true)) {
                $e[] = 'SMTP portu 465 (SSL) ya da 587 (TLS) olmalı.';
            }
            if (!in_array($str('secure') ?: 'ssl', ['ssl', 'tls'], true)) {
                $e[] = 'Şifreleme ssl ya da tls olmalı.';
            }
            $user = $str('user');
            if ($user === '' || strlen($user) > 254 || preg_match('/[\r\n]/', $user)) {
                $e[] = 'SMTP kullanıcı adı gerekli (genellikle posta kutusunun tam adresi).';
            }
            $pw = is_string($in['password'] ?? null) ? $in['password'] : '';
            if ($pw !== '' && (strlen($pw) > 256 || preg_match('/[\r\n]/', $pw))) {
                $e[] = 'SMTP şifresi geçersiz.';
            }
            if ($pw === '' && !$passwordAvailable) {
                $e[] = 'SMTP şifresi gerekli.';
            }
        }
        return $e;
    }
}
