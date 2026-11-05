<?php
declare(strict_types=1);

namespace KolayFatura;

/**
 * Ayarlar sayfasının uçları (/settings…): herkes kendi hesabını görür; yönetici ayrıca posta sunucusunu ve kullanıcıları yönetir.
 * Değiştiren her işlem: yönetici + CSRF (api.php) + yöneticinin şifresinin yeniden girilmesi (çalınmış oturum tek başına posta
 * ayarını/kullanıcıyı değiştiremesin; yanlış şifre giriş denemesi gibi sayılır) + işlem kaydı (değerler yazılmaz).
 * PHP'ye özgüdür; .NET geçidine gitmez.
 */
final class Admin
{
    /**
     * @param array<string, mixed> $user oturumdaki kullanıcı
     * @param callable(): array{0: array<string, mixed>, 1: string} $body JSON gövde okuyucu
     * @param callable(string, int, int): void $limit deneme sınırı
     */
    public static function handle(string $method, string $route, array $user, Config $config, UserStore $users, string $ip,
        callable $body, callable $limit, ?callable $forward = null): never
    {
        $isAdmin = $config->isAdmin($user);
        if ($method === 'GET' && $route === '/settings') {
            Http::json(self::overview($user, $isAdmin, $config, $users));
        }
        // Şirket başına ayarlar (mali müşavir, şirket bilgileri + logo, modül ayarları): .NET servisinde tutulur; PHP yalnızca yönetici + şifre doğrulamasıyla aktarır
        if (isset(self::COMPANY_SCOPED[$route]) && $forward !== null) {
            self::companyScoped($method, $route, $user, $isAdmin, $users, $ip, $body, $limit, $forward);
        }
        if ($method !== 'POST') {
            Http::error('NOT_FOUND', 'Bulunamadı.', 404);
        }
        // Authenticator kurulumu: herkes yalnızca KENDİ hesabı için (yönetici yetkisi gerekmez)
        if ($route === '/settings/totp/start' || $route === '/settings/totp/confirm') {
            self::totp($route, $user, $config, $users, $ip, $body, $limit);
        }
        if (!$isAdmin) {
            Http::error('FORBIDDEN', 'Bu işlem için yönetici yetkisi gerekir.', 403);
        }
        $name = (string)$user['username'];
        $limit('admin:' . strtolower($name), 60, 3600);
        [$b] = $body();
        $pw = $b['current_password'] ?? null;
        if (!is_string($pw) || $pw === '' || !$users->confirmPassword((int)$user['id'], $pw)) {
            $users->audit($name, 'settings_auth', 'BAD_PASSWORD', null, $ip, $route);
            Http::error('BAD_PASSWORD', 'Yönetici şifresi hatalı.', 403);
        }

        if ($route === '/settings/mail') {
            self::saveMail($b, $name, $config, $users, $ip);
        }
        if ($route === '/settings/mail/test') {
            $limit('mailtest:' . strtolower($name), 5, 3600);
            self::testMail($user, $config, $users, $ip);
        }
        if ($route === '/settings/users') {
            self::createUser($b, $name, $config, $users, $ip);
        }
        if (preg_match('#^/settings/users/(\d{1,9})$#D', $route, $m)) {
            self::updateUser((int)$m[1], $b, $user, $config, $users, $ip);
        }
        Http::error('NOT_FOUND', 'Bulunamadı.', 404);
    }

    /**
     * Şirket başına ayar uçları (X-Company ile 001 / 007 ayrı kayıt); hepsi YALNIZCA yönetici içindir. Okuma (GET) yönetici oturumuyla; DEĞİŞTİREN her işlem yöneticinin şifresini
     * yeniden ister (GİB parolası, logo, modül aç/kapa gibi sonuçları büyük ayarlar; çalınmış oturum tek başına değiştiremesin; yanlış şifre kilit sayacına işler); şifre geçide gitmez.
     *   GET /settings/accountant · POST /settings/accountant · POST /settings/accountant/delete                       (mali müşavir; parola yanıtta dönmez)
     *   GET /settings/company-profile · POST /settings/company-profile · POST …/logo · POST …/logo/delete            (belge çıktısındaki firma bilgileri + logo)
     *   GET /settings/modules · POST /settings/modules                                                               (modül aktif / pasif; pasif modülün verisi silinmez)
     * @param callable(string, string, ?string): never $forward
     */
    private const COMPANY_SCOPED = [
        '/settings/accountant' => ['get' => true, 'audit' => 'settings_accountant'],
        '/settings/accountant/delete' => ['get' => false, 'audit' => 'settings_accountant_delete'],
        '/settings/company-profile' => ['get' => true, 'audit' => 'settings_company_profile'],
        '/settings/company-profile/logo' => ['get' => false, 'audit' => 'settings_company_logo', 'large' => true],
        '/settings/company-profile/logo/delete' => ['get' => false, 'audit' => 'settings_company_logo_delete'],
        '/settings/modules' => ['get' => true, 'audit' => 'settings_modules'],
    ];

    /** Logo (base64 PNG / JPEG, en çok 512 KB → ~700 KB) taşıyan istek gövdesi sınırı. */
    public const LARGE_BODY_BYTES = 2 * 1024 * 1024;

    private static function companyScoped(string $method, string $route, array $user, bool $isAdmin, UserStore $users, string $ip,
        callable $body, callable $limit, callable $forward): never
    {
        if (!$isAdmin) {
            Http::error('FORBIDDEN', 'Bu işlem için yönetici yetkisi gerekir.', 403);
        }
        $spec = self::COMPANY_SCOPED[$route];
        $name = (string)$user['username'];
        $limit('settingsco:' . strtolower($name), 120, 3600);
        if ($method === 'GET' && $spec['get']) {
            $forward('GET', $route, null);
        }
        if ($method !== 'POST') {
            Http::error('NOT_FOUND', 'Bulunamadı.', 404);
        }
        [$b] = ($spec['large'] ?? false) ? $body(self::LARGE_BODY_BYTES) : $body();
        $pw = $b['current_password'] ?? null;
        if (!is_string($pw) || $pw === '' || !$users->confirmPassword((int)$user['id'], $pw)) {
            $users->audit($name, 'settings_auth', 'BAD_PASSWORD', null, $ip, $route);
            Http::error('BAD_PASSWORD', 'Yönetici şifresi hatalı.', 403);
        }
        unset($b['current_password']);   // .NET bilinmeyen alanı reddeder; şifre geçide gitmez
        $users->audit($name, $spec['audit'], 'FORWARDED', null, $ip);
        $forward('POST', $route, json_encode($b === [] ? new \stdClass() : $b, JSON_UNESCAPED_UNICODE | JSON_UNESCAPED_SLASHES) ?: '{}');
    }

    /** Authenticator'ın geçici kurulum anahtarının oturumda tutulma süresi ve izin verilen yanlış kod sayısı. */
    public const TOTP_PENDING_SECONDS = 600;
    public const TOTP_PENDING_TRIES = 5;

    /**
     * Kendi hesabına Authenticator ekleme (ya da yeniden tanıtma), iki adım:
     *  1) start: şifre yeniden doğrulanır, sunucu yeni anahtar üretir ve OTURUMDA bekletir (henüz hesaba yazılmaz) → anahtar + otpauth adresi (QR için).
     *  2) confirm: kullanıcı telefondaki 6 haneli kodu girer; doğruysa anahtar hesaba yazılır (aynı kod girişte yeniden kullanılamaz). Yanlış kodlar sınırlıdır.
     * Anahtarı istemci seçemez; yarım kalan kurulum eski Authenticator'ı bozmaz.
     */
    private static function totp(string $route, array $user, Config $config, UserStore $users, string $ip, callable $body, callable $limit): never
    {
        $name = (string)$user['username'];
        $limit('totp:' . strtolower($name), 30, 3600);
        [$b] = $body();
        if ($route === '/settings/totp/start') {
            $pw = $b['current_password'] ?? null;
            if (!is_string($pw) || $pw === '' || !$users->confirmPassword((int)$user['id'], $pw)) {
                $users->audit($name, 'totp_enroll', 'BAD_PASSWORD', null, $ip);
                Http::error('BAD_PASSWORD', 'Şifreniz hatalı.', 403);
            }
            $secret = Totp::newSecret();
            $_SESSION['totp_pending'] = ['secret' => $secret, 'user' => (int)$user['id'], 'at' => time(), 'tries' => 0];
            $users->audit($name, 'totp_enroll', 'STARTED', null, $ip);
            Http::json(['secret' => $secret, 'uri' => Totp::provisioningUri($config->totpIssuer, $name, $secret),
                'issuer' => $config->totpIssuer, 'account' => $name, 'expires_in' => self::TOTP_PENDING_SECONDS]);
        }
        $pending = $_SESSION['totp_pending'] ?? null;
        if (!is_array($pending) || (int)($pending['user'] ?? 0) !== (int)$user['id'] || time() - (int)($pending['at'] ?? 0) > self::TOTP_PENDING_SECONDS) {
            unset($_SESSION['totp_pending']);
            Http::json(['error_code' => 'TOTP_EXPIRED', 'errors' => ['Kurulum süresi doldu ya da başlatılmadı; QR kodunu yeniden oluşturun.']], 400);
        }
        if ((int)($pending['tries'] ?? 0) >= self::TOTP_PENDING_TRIES) {
            unset($_SESSION['totp_pending']);
            $users->audit($name, 'totp_enroll', 'TOO_MANY_TRIES', null, $ip);
            Http::json(['error_code' => 'TOTP_EXPIRED', 'errors' => ['Çok fazla yanlış kod girildi; QR kodunu yeniden oluşturun.']], 400);
        }
        $code = is_string($b['code'] ?? null) ? $b['code'] : null;
        $step = Totp::verify((string)$pending['secret'], $code, time(), 0);
        if ($step === null) {
            $_SESSION['totp_pending']['tries'] = (int)$pending['tries'] + 1;
            $users->audit($name, 'totp_enroll', 'BAD_CODE', null, $ip);
            Http::json(['error_code' => 'BAD_CODE', 'errors' => ['Kod hatalı. Telefondaki uygulamada bu hesabın güncel 6 haneli kodunu girin.']], 400);
        }
        $users->setTotp($name, (string)$pending['secret'], $step);   // güvenlik damgası yenilenir: diğer oturumlar kapanır
        if (($fresh = $users->findById((int)$user['id'])) !== null) {
            $_SESSION['stamp'] = $fresh['security_stamp'];                // bu oturum açık kalır
        }
        unset($_SESSION['totp_pending']);
        $users->audit($name, 'totp_enroll', 'OK', null, $ip);
        Http::json(['enabled' => true]);
    }

    /** @return array<string, mixed> */
    private static function userView(array $u, Config $config): array
    {
        $last = UserStore::parseTime($u['last_login_at'] ?? null);
        $locked = UserStore::parseTime($u['locked_until'] ?? null);
        return [
            'id' => (int)$u['id'], 'username' => $u['username'], 'display_name' => $u['display_name'], 'email' => $u['email'] ?: null,
            'active' => (int)$u['active'] === 1, 'is_admin' => $config->isAdmin($u),
            'totp' => $u['totp_secret'] !== null, 'whatsapp' => ($u['whatsapp_phone'] ?? null) !== null,
            'locked' => $locked !== null && $locked > time(), 'last_login_at' => $last === null ? null : date('c', $last),
        ];
    }

    /** @return array<string, mixed> */
    private static function overview(array $user, bool $isAdmin, Config $config, UserStore $users): array
    {
        $mailCfg = MailSettings::effective($config, $users);
        $out = [
            'me' => [
                'username' => $user['username'], 'display_name' => $user['display_name'], 'is_admin' => $isAdmin,
                'email' => ($user['email'] ?? '') !== '' ? Mailer::mask((string)$user['email']) : null,
                'methods' => ['totp' => $user['totp_secret'] !== null, 'whatsapp' => ($user['whatsapp_phone'] ?? null) !== null,
                    'email' => ($user['email'] ?? '') !== ''],
            ],
            'mail_active' => $mailCfg->emailEnabled(),   // giriş ekranında "E-posta ile kod" seçeneği görünüyor mu
            'secrets_available' => Secrets::available(),
            'mail' => null,
            'users' => null,
        ];
        if ($isAdmin) {
            $out['mail'] = MailSettings::view($config, $users);
            $out['users'] = array_map(static fn(array $u): array => self::userView($u, $config), $users->list());
        }
        return $out;
    }

    private static function saveMail(array $b, string $by, Config $config, UserStore $users, string $ip): never
    {
        $enabled = ($b['enabled'] ?? false) === true;
        if (!$enabled) {
            // Kapatma: yalnızca bayrak; diğer değerler (şifre dahil) saklı kalır
            $users->saveSettings(['mail.enabled' => '0'], $by);
            $users->audit($by, 'settings_mail', 'DISABLED', null, $ip);
            Http::json(['saved' => true, 'enabled' => false]);
        }
        $existing = $users->settingsWithPrefix('mail.');
        $newPassword = is_string($b['password'] ?? null) ? $b['password'] : '';
        $transport = (is_string($b['transport'] ?? null) ? $b['transport'] : 'smtp') === 'mail' ? 'mail' : 'smtp';
        // Şifre: yenisi yazıldıysa o; yazılmadıysa ayarlar sayfasından daha önce kaydedilmiş olan (.env'deki şifre kopyalanmaz)
        $errors = MailSettings::validate($b, ($existing['mail.password'] ?? '') !== '');
        if ($errors) {
            Http::json(['error_code' => 'VALIDATION_ERROR', 'errors' => $errors], 400);
        }
        $kv = [
            'mail.enabled' => '1', 'mail.transport' => $transport, 'mail.from' => Mailer::normalizeEmail((string)$b['from']),
            'mail.from_name' => trim((string)($b['from_name'] ?? '')), 'mail.host' => strtolower(trim((string)($b['host'] ?? ''))),
            'mail.port' => (string)(int)($b['port'] ?? 465), 'mail.secure' => ($b['secure'] ?? 'ssl') === 'tls' ? 'tls' : 'ssl',
            'mail.user' => trim((string)($b['user'] ?? '')),
        ];
        if ($transport === 'mail') {
            // PHP mail(): kimlik bilgisi gerekmez
            $kv['mail.host'] = ''; $kv['mail.user'] = ''; $kv['mail.password'] = null;
        } elseif ($newPassword !== '') {
            if (!Secrets::available()) {
                Http::error('SECRETS_UNAVAILABLE', 'Sunucuda PHP openssl (AES-256-GCM) yok; şifre güvenli saklanamaz. Barındırma sağlayıcınıza bildirin.', 500);
            }
            try {
                $kv['mail.password'] = Secrets::encrypt($newPassword, Secrets::key($config));
            } catch (\RuntimeException $e) {
                error_log('Kolay Fatura: SMTP şifresi saklanamadı: ' . $e->getMessage());
                Http::error('SECRETS_UNAVAILABLE', 'SMTP şifresi saklanamadı (data/ klasörüne yazılamıyor olabilir).', 500);
            }
        }
        $users->saveSettings($kv, $by);
        $users->audit($by, 'settings_mail', 'SAVED', null, $ip, 'alanlar: ' . implode(',', array_map(static fn(string $k): string => substr($k, 5), array_keys($kv)))
            . ($newPassword !== '' ? ' (şifre yenilendi)' : ''));
        Http::json(['saved' => true, 'enabled' => true]);
    }

    private static function testMail(array $user, Config $config, UserStore $users, string $ip): never
    {
        $mailCfg = MailSettings::effective($config, $users);
        if (!$mailCfg->emailEnabled()) {
            Http::json(['error_code' => 'MAIL_DISABLED', 'errors' => ['Önce posta ayarlarını kaydedip etkinleştirin.']], 400);
        }
        $to = (string)($user['email'] ?? '');
        if ($to === '' || Mailer::normalizeEmail($to) === null) {
            Http::json(['error_code' => 'NO_EMAIL', 'errors' => ['Test e-postası kendi adresinize gider; hesabınızda e-posta adresi tanımlı değil (kullanıcılar listesinden ekleyin).']], 400);
        }
        $err = (new Mailer($mailCfg))->send($to, 'Kolay Fatura test e-postası', "Bu bir test e-postasıdır.\r\nPosta sunucusu ayarları çalışıyor; giriş kodları bu adresten gönderilecek.\r\n");
        $users->audit((string)$user['username'], 'settings_mail_test', $err === null ? 'SENT' : 'FAILED', null, $ip, $err);
        if ($err !== null) {
            Http::json(['error_code' => 'MAIL_FAILED', 'errors' => ["Gönderilemedi (sağlayıcı: $err)."]], 502);
        }
        Http::json(['sent' => true, 'to' => Mailer::mask($to)]);
    }

    private static function createUser(array $b, string $by, Config $config, UserStore $users, string $ip): never
    {
        $username = is_string($b['username'] ?? null) ? trim($b['username']) : '';
        $display = is_string($b['display_name'] ?? null) ? trim($b['display_name']) : '';
        $email = is_string($b['email'] ?? null) ? trim($b['email']) : '';
        $password = is_string($b['password'] ?? null) ? $b['password'] : '';
        if ($email === '' || strlen($display) > 80) {
            Http::json(['error_code' => 'VALIDATION_ERROR', 'errors' => [$email === '' ? 'E-posta adresi gerekli (giriş kodu bu adrese gider).' : 'Görünen ad en fazla 80 karakter.']], 400);
        }
        try {
            $new = $users->create($username, $display !== '' ? $display : null, $password, null, $email, ($b['is_admin'] ?? false) === true);
        } catch (\InvalidArgumentException | \RuntimeException $e) {
            Http::json(['error_code' => 'VALIDATION_ERROR', 'errors' => [$e->getMessage()]], 400);
        }
        $users->audit($by, 'user_add', 'OK', null, $ip, $username);
        Http::json(['user' => self::userView($new, $config), 'mail_active' => MailSettings::effective($config, $users)->emailEnabled()]);
    }

    private static function updateUser(int $id, array $b, array $me, Config $config, UserStore $users, string $ip): never
    {
        $target = $users->findById($id);
        if ($target === null) {
            Http::error('NOT_FOUND', 'Kullanıcı bulunamadı.', 404);
        }
        $name = (string)$target['username'];
        $self = (int)$me['id'] === $id;
        $action = is_string($b['action'] ?? null) ? $b['action'] : '';
        try {
            switch ($action) {
                case 'email':
                    $raw = is_string($b['email'] ?? null) ? trim($b['email']) : '';
                    if ($raw === '') {
                        Http::json(['error_code' => 'VALIDATION_ERROR', 'errors' => ['E-posta adresi gerekli.']], 400);
                    }
                    $users->setEmail($name, $raw);
                    break;
                case 'active':
                    if ($self) {
                        Http::json(['error_code' => 'VALIDATION_ERROR', 'errors' => ['Kendi hesabınızı pasifleştiremezsiniz.']], 400);
                    }
                    $users->setActive($name, ($b['active'] ?? false) === true);
                    break;
                case 'admin':
                    if ($self) {
                        Http::json(['error_code' => 'VALIDATION_ERROR', 'errors' => ['Kendi yönetici yetkinizi değiştiremezsiniz.']], 400);
                    }
                    $users->setAdmin($name, ($b['admin'] ?? false) === true);
                    break;
                case 'unlock':
                    $users->unlock($name);
                    break;
                default:
                    Http::json(['error_code' => 'VALIDATION_ERROR', 'errors' => ['İşlem geçersiz.']], 400);
            }
        } catch (\InvalidArgumentException | \RuntimeException $e) {
            Http::json(['error_code' => 'VALIDATION_ERROR', 'errors' => [$e->getMessage()]], 400);
        }
        $users->audit((string)$me['username'], 'user_' . $action, 'OK', null, $ip, $name);
        Http::json(['user' => self::userView($users->findById($id) ?? $target, $config)]);
    }
}
