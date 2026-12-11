<?php
declare(strict_types=1);

namespace KolayFatura;

/**
 * Kullanıcılar, giriş kaydı ve deneme sınırı (SQLite, varsayılan data/users.db; web kökünün dışında).
 * Tablo yapısı .NET web arayüzünün data/web.db'siyle aynı (users, web_audit): .NET'in `web-user` komutuyla
 * oluşturulan bir dosya burada da kullanılabilir. Giriş: şifre (PBKDF2) + kod (TOTP ya da WhatsApp'a gönderilen tek
 * kullanımlık kod); 5 hatada hesap 15 dk kilitlenir. Ek: users.whatsapp_phone, users.email, login_otps (kodun özeti, 5 dk,
 * 5 deneme; WhatsApp ve e-posta kodu aynı tabloda, son istenen geçerli).
 * Hata nedeni dışarıya söylenmez (yalnızca kayıtta: NO_USER, INACTIVE, LOCKED, BAD_PASSWORD, BAD_CODE, NO_TOTP,
 * NO_WHATSAPP, NO_EMAIL, TOO_SOON, NO_OTP, OTP_EXPIRED, BAD_WA_CODE).
 */
final class UserStore
{
    public const MAX_FAILURES = 5;
    public const LOCK_SECONDS = 15 * 60;

    private function __construct(private readonly \PDO $db)
    {
        $db->exec('PRAGMA busy_timeout = 5000');
        $db->exec(<<<'SQL'
            CREATE TABLE IF NOT EXISTS users (
                id             INTEGER PRIMARY KEY AUTOINCREMENT,
                username       TEXT NOT NULL UNIQUE COLLATE NOCASE,
                display_name   TEXT,
                password_hash  TEXT NOT NULL,
                totp_secret    TEXT,
                totp_last_step INTEGER NOT NULL DEFAULT 0,
                active         INTEGER NOT NULL DEFAULT 1,
                failed_count   INTEGER NOT NULL DEFAULT 0,
                locked_until   TEXT,
                security_stamp TEXT NOT NULL,
                created_at     TEXT NOT NULL,
                last_login_at  TEXT
            );
            CREATE TABLE IF NOT EXISTS web_audit (
                id          INTEGER PRIMARY KEY AUTOINCREMENT,
                ts          TEXT NOT NULL,
                username    TEXT,
                action      TEXT NOT NULL,
                result      TEXT NOT NULL,
                external_id TEXT,
                ip          TEXT,
                detail      TEXT
            );
            CREATE INDEX IF NOT EXISTS ix_web_audit_action ON web_audit(action, id);
            CREATE TABLE IF NOT EXISTS rate_limits (
                k            TEXT PRIMARY KEY,
                window_start INTEGER NOT NULL,
                hits         INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS login_otps (
                user_id    INTEGER PRIMARY KEY,
                code_hash  TEXT NOT NULL,
                salt       TEXT NOT NULL,
                expires_at INTEGER NOT NULL,
                attempts   INTEGER NOT NULL DEFAULT 0,
                created_at INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS app_settings (
                k          TEXT PRIMARY KEY,
                v          TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                updated_by TEXT
            );
            CREATE TABLE IF NOT EXISTS invoice_drafts (
                company    TEXT NOT NULL,
                id         TEXT NOT NULL,
                body       TEXT NOT NULL,
                saved_at   INTEGER NOT NULL,
                saved_by   TEXT,
                deleted_at INTEGER,
                PRIMARY KEY (company, id)
            );
            SQL);
        // Geçiş: WhatsApp numarası (.NET web-user de aynı sütunu ekler; .NET sütunları adla okur)
        $cols = array_column($db->query('PRAGMA table_info(users)')->fetchAll(), 'name');
        if (!in_array('whatsapp_phone', $cols, true)) {
            $db->exec('ALTER TABLE users ADD COLUMN whatsapp_phone TEXT');
        }
        // Geçiş: e-posta adresi (giriş kodu e-postayla; .NET web-user email de aynı sütunu ekler)
        if (!in_array('email', $cols, true)) {
            $db->exec('ALTER TABLE users ADD COLUMN email TEXT');
        }
        // Geçiş: yönetici (Ayarlar sayfası: posta sunucusu ve kullanıcı yönetimi)
        if (!in_array('is_admin', $cols, true)) {
            $db->exec('ALTER TABLE users ADD COLUMN is_admin INTEGER NOT NULL DEFAULT 0');
        }
    }

    /** WhatsApp kodu: en fazla bu kadar yanlış deneme (sonra kod geçersiz), yeniden gönderim için bekleme. */
    public const OTP_MAX_ATTEMPTS = 5;
    public const OTP_RESEND_SECONDS = 60;

    public static function open(string $path): self
    {
        $dir = dirname($path);
        if (!is_dir($dir) && !mkdir($dir, 0700, true) && !is_dir($dir)) {
            throw new \RuntimeException('Veri klasörü oluşturulamadı.');
        }
        if (!is_file($dir . '/.htaccess')) {
            @file_put_contents($dir . '/.htaccess', "Require all denied\n");   // yanlışlıkla web köküne düşerse
        }
        $pdo = new \PDO('sqlite:' . $path, null, null, [
            \PDO::ATTR_ERRMODE => \PDO::ERRMODE_EXCEPTION,
            \PDO::ATTR_DEFAULT_FETCH_MODE => \PDO::FETCH_ASSOC,
        ]);
        return new self($pdo);
    }

    public static function openInMemory(): self
    {
        return new self(new \PDO('sqlite::memory:', null, null, [
            \PDO::ATTR_ERRMODE => \PDO::ERRMODE_EXCEPTION,
            \PDO::ATTR_DEFAULT_FETCH_MODE => \PDO::FETCH_ASSOC,
        ]));
    }

    private ?QrLogin $qr = null;

    /** Telefonla QR okutarak giriş istekleri (aynı veritabanı). */
    public function qrLogins(): QrLogin
    {
        return $this->qr ??= new QrLogin($this->db);
    }

    public static function usernameProblem(string $username): ?string
    {
        return preg_match('/^[A-Za-z0-9._-]{3,32}$/D', $username) ? null : 'Kullanıcı adı 3-32 karakter: harf, rakam, . _ -';
    }

    /** @return array<string, mixed> */
    public function create(string $username, ?string $displayName, string $password, ?string $totpSecret, ?string $email = null,
        bool $isAdmin = false): array
    {
        if (($p = self::usernameProblem($username)) !== null) {
            throw new \InvalidArgumentException($p);
        }
        if (($w = Password::weakness($password, $username)) !== null) {
            throw new \InvalidArgumentException($w);
        }
        if ($email !== null && ($email = Mailer::normalizeEmail($email)) === null) {
            throw new \InvalidArgumentException('E-posta adresi geçersiz (ör. ad.soyad@firma.com).');
        }
        if ($this->find($username) !== null) {
            throw new \RuntimeException("'$username' zaten var.");
        }
        $this->exec(
            'INSERT INTO users (username, display_name, password_hash, totp_secret, security_stamp, created_at, email, is_admin) VALUES (?, ?, ?, ?, ?, ?, ?, ?)',
            [$username, $displayName, Password::hash($password), $totpSecret, self::newStamp(), self::now(), $email, $isAdmin ? 1 : 0],
        );
        return $this->find($username);
    }

    public function setAdmin(string $username, bool $admin): void
    {
        $this->update($username, 'is_admin = ?', [$admin ? 1 : 0]);
    }

    /**
     * Yönetici işlemlerinde şifre yeniden doğrulaması. Yanlış şifre giriş denemesi gibi sayılır (5 hatada hesap kilitlenir).
     * Aktif olmayan/kilitli hesapta ya da yanlış şifrede false.
     */
    public function confirmPassword(int $userId, string $password, ?int $now = null): bool
    {
        $now ??= time();
        $this->db->exec('BEGIN IMMEDIATE');
        try {
            $user = $this->findById($userId);
            $lockedUntil = $user === null ? null : self::parseTime($user['locked_until']);
            if ($user === null || (int)$user['active'] !== 1 || ($lockedUntil !== null && $lockedUntil > $now)) {
                Password::verify($password, Password::dummy());
                $this->db->exec('COMMIT');
                return false;
            }
            if (Password::verify($password, (string)$user['password_hash'])) {
                $this->exec('UPDATE users SET failed_count = 0 WHERE id = ?', [$userId]);
                $this->db->exec('COMMIT');
                return true;
            }
            $reason = 'BAD_PASSWORD';
            $this->recordFailure($user, $now, $reason);
            $this->db->exec('COMMIT');
            return false;
        } catch (\Throwable $e) {
            $this->db->exec('ROLLBACK');
            throw $e;
        }
    }

    // ---- kayıtlı fatura taslakları ("Taslak olarak kaydet"): şirket başına, her cihazdan görünür; silme = yumuşak (silinen kimlik geri gelmez) ----

    public const DRAFT_ID_PATTERN = '/^[0-9a-f]{32}$/D';
    public const DRAFT_LIMIT = 200;

    /** Silinmemiş taslaklar, en yenisi önce. @return list<array<string, mixed>> (taslak gövdesi + saved_by) */
    public function listDrafts(string $company): array
    {
        $st = $this->db->prepare('SELECT id, body, saved_at, saved_by FROM invoice_drafts WHERE company = ? AND deleted_at IS NULL ORDER BY saved_at DESC LIMIT ' . self::DRAFT_LIMIT);
        $st->execute([$company]);
        $out = [];
        foreach ($st->fetchAll() as $r) {
            $d = json_decode((string)$r['body'], true);
            if (!is_array($d)) {
                continue;
            }
            $d['id'] = (string)$r['id'];
            $d['savedAt'] = (int)$r['saved_at'];
            $d['saved_by'] = $r['saved_by'] === null ? null : (string)$r['saved_by'];
            $out[] = $d;
        }
        return $out;
    }

    /**
     * Taslağı yazar. Yazılmaz (false): kimlik silinmiş ya da kayıtlı sürüm daha yeni (başka cihaz sonradan kaydetmiş).
     * @param array<string, mixed> $draft
     */
    public function saveDraft(string $company, array $draft, ?string $by): bool
    {
        $id = (string)($draft['id'] ?? '');
        if (preg_match(self::DRAFT_ID_PATTERN, $id) !== 1) {
            throw new \InvalidArgumentException('Taslak kimliği geçersiz.');
        }
        $savedAt = (int)($draft['savedAt'] ?? 0);
        if ($savedAt <= 0) {
            $savedAt = time() * 1000;
        }
        unset($draft['id'], $draft['savedAt'], $draft['saved_by']);
        $body = json_encode($draft, JSON_UNESCAPED_UNICODE | JSON_INVALID_UTF8_SUBSTITUTE);
        if ($body === false) {
            throw new \InvalidArgumentException('Taslak yazılamadı.');
        }
        $this->db->exec('BEGIN IMMEDIATE');
        try {
            $row = $this->one('SELECT saved_at, deleted_at FROM invoice_drafts WHERE company = ? AND id = ?', [$company, $id]);
            if ($row !== null && ($row['deleted_at'] !== null || (int)$row['saved_at'] > $savedAt)) {
                $this->db->exec('COMMIT');
                return false;
            }
            if ($row === null) {
                $n = $this->one('SELECT COUNT(*) AS n FROM invoice_drafts WHERE company = ? AND deleted_at IS NULL', [$company]);
                if ((int)($n['n'] ?? 0) >= self::DRAFT_LIMIT) {
                    throw new \LengthException('En fazla ' . self::DRAFT_LIMIT . ' taslak saklanır; eskilerini silin.');
                }
            }
            $this->exec('INSERT OR REPLACE INTO invoice_drafts (company, id, body, saved_at, saved_by, deleted_at) VALUES (?, ?, ?, ?, ?, NULL)',
                [$company, $id, $body, $savedAt, $by]);
            $this->db->exec('COMMIT');
            return true;
        } catch (\Throwable $e) {
            try { $this->db->exec('ROLLBACK'); } catch (\Throwable) { /* işlem zaten kapandı */ }
            throw $e;
        }
    }

    /** Taslağı siler (yumuşak: kaydı kalır, listede görünmez, aynı kimlik tekrar yazılamaz). Kayıt yoksa da silinmiş işaretlenir. */
    public function deleteDraft(string $company, string $id, ?string $by): void
    {
        if (preg_match(self::DRAFT_ID_PATTERN, $id) !== 1) {
            throw new \InvalidArgumentException('Taslak kimliği geçersiz.');
        }
        $now = time() * 1000;
        $this->exec('INSERT OR IGNORE INTO invoice_drafts (company, id, body, saved_at, saved_by, deleted_at) VALUES (?, ?, \'{}\', ?, ?, NULL)', [$company, $id, $now, $by]);
        $this->exec('UPDATE invoice_drafts SET deleted_at = ?, saved_by = ? WHERE company = ? AND id = ?', [$now, $by, $company, $id]);
    }

    // ---- ayarlar (Ayarlar sayfası: posta sunucusu); gizli değerler Secrets ile şifreli saklanır ----

    public function setting(string $key): ?string
    {
        $row = $this->one('SELECT v FROM app_settings WHERE k = ?', [$key]);
        return $row === null ? null : (string)$row['v'];
    }

    /** @return array<string, string> anahtar öneki ile (ör. "mail.") */
    public function settingsWithPrefix(string $prefix): array
    {
        $st = $this->db->prepare('SELECT k, v FROM app_settings WHERE substr(k, 1, ?) = ? ORDER BY k');
        $st->execute([strlen($prefix), $prefix]);
        $out = [];
        foreach ($st->fetchAll() as $r) {
            $out[(string)$r['k']] = (string)$r['v'];
        }
        return $out;
    }

    /** Ayarları tek işlemde yazar; değeri null olan anahtar silinir. @param array<string, string|null> $kv */
    public function saveSettings(array $kv, ?string $by): void
    {
        $this->db->exec('BEGIN IMMEDIATE');
        try {
            foreach ($kv as $k => $v) {
                if ($v === null) {
                    $this->exec('DELETE FROM app_settings WHERE k = ?', [$k]);
                } else {
                    $this->exec('INSERT OR REPLACE INTO app_settings (k, v, updated_at, updated_by) VALUES (?, ?, ?, ?)', [$k, $v, self::now(), $by]);
                }
            }
            $this->db->exec('COMMIT');
        } catch (\Throwable $e) {
            $this->db->exec('ROLLBACK');
            throw $e;
        }
    }

    /** @return array<string, mixed>|null */
    public function find(string $username): ?array
    {
        return $this->one('SELECT * FROM users WHERE username = ?', [$username]);
    }

    /** @return array<string, mixed>|null */
    public function findById(int $id): ?array
    {
        return $this->one('SELECT * FROM users WHERE id = ?', [$id]);
    }

    /** @return list<array<string, mixed>> */
    public function list(): array
    {
        return $this->db->query('SELECT * FROM users ORDER BY username')->fetchAll();
    }

    public function setPassword(string $username, string $password): void
    {
        if (($w = Password::weakness($password, $username)) !== null) {
            throw new \InvalidArgumentException($w);
        }
        $this->update($username, 'password_hash = ?, failed_count = 0, locked_until = NULL', [Password::hash($password)]);
    }

    public function setActive(string $username, bool $active): void
    {
        $this->update($username, 'active = ?', [$active ? 1 : 0]);
    }

    /** İki adımlı doğrulama anahtarını değiştirir (null: kaldırır). */
    public function setTotp(string $username, ?string $secret, int $lastStep = 0): void
    {
        // $lastStep: kurulumu doğrulayan kodun adımı; aynı kod girişte yeniden kullanılamasın
        $this->update($username, 'totp_secret = ?, totp_last_step = ?', [$secret, $lastStep]);
    }

    public function unlock(string $username): void
    {
        $this->update($username, 'failed_count = 0, locked_until = NULL', []);
    }

    /** WhatsApp numarasını tanımlar (null: kaldırır). Numara yalnızca yönetici komutuyla değişir. */
    public function setWhatsappPhone(string $username, ?string $phone): void
    {
        if ($phone !== null && ($phone = WhatsApp::normalizePhone($phone)) === null) {
            throw new \InvalidArgumentException('Telefon numarası geçersiz (ör. 0532 123 45 67 ya da 905321234567).');
        }
        $this->update($username, 'whatsapp_phone = ?', [$phone]);
        $user = $this->find($username);
        $this->exec('DELETE FROM login_otps WHERE user_id = ?', [$user['id']]);
    }

    /** E-posta adresini tanımlar (null: kaldırır). Adres yalnızca yönetici komutuyla değişir. */
    public function setEmail(string $username, ?string $email): void
    {
        if ($email !== null && ($email = Mailer::normalizeEmail($email)) === null) {
            throw new \InvalidArgumentException('E-posta adresi geçersiz (ör. ad.soyad@firma.com).');
        }
        $this->update($username, 'email = ?', [$email]);
        $user = $this->find($username);
        $this->exec('DELETE FROM login_otps WHERE user_id = ?', [$user['id']]);
    }

    /**
     * WhatsApp ile giriş, 1. adım (eski ad; startOtpLogin('whatsapp')). Dönüşte 'phone' anahtarı da var.
     * @return array{user: array<string, mixed>, code: string, phone: string, target: string}|null
     */
    public function startWhatsappLogin(string $username, string $password, ?string &$reason, ?int $now = null): ?array
    {
        $r = $this->startOtpLogin($username, $password, 'whatsapp', $reason, $now);
        return $r === null ? null : $r + ['phone' => $r['target']];
    }

    /**
     * Tek kullanımlık kodla giriş, 1. adım: şifre doğrulanır, 6 haneli kod üretilip (özeti) saklanır. $channel: 'whatsapp'
     * (users.whatsapp_phone) ya da 'email' (users.email). Başarıda ['user' => …, 'code' => …, 'target' => numara/adres]
     * (kodu çağıran gönderir); değilse null ve $reason (NO_USER, INACTIVE, LOCKED, BAD_PASSWORD[+LOCKED], NO_WHATSAPP,
     * NO_EMAIL, TOO_SOON). Yanlış şifre kilit sayacını artırır.
     * @return array{user: array<string, mixed>, code: string, target: string}|null
     */
    public function startOtpLogin(string $username, string $password, string $channel, ?string &$reason, ?int $now = null): ?array
    {
        $now ??= time();
        $this->db->exec('BEGIN IMMEDIATE');
        try {
            $user = $this->checkAccount($username, $password, $now, $reason);
            if ($user === null) {
                $this->db->exec('COMMIT');
                return null;
            }
            if (!Password::verify($password, (string)$user['password_hash'])) {
                $reason = 'BAD_PASSWORD';
                $this->recordFailure($user, $now, $reason);
                $this->db->exec('COMMIT');
                return null;
            }
            $target = $channel === 'email' ? ($user['email'] ?? null) : ($user['whatsapp_phone'] ?? null);
            if ($target === null || $target === '') {
                $reason = $channel === 'email' ? 'NO_EMAIL' : 'NO_WHATSAPP';
                $this->db->exec('COMMIT');
                return null;
            }
            $previous = $this->one('SELECT created_at FROM login_otps WHERE user_id = ?', [$user['id']]);
            if ($previous !== null && (int)$previous['created_at'] > $now - self::OTP_RESEND_SECONDS) {
                $reason = 'TOO_SOON';
                $this->db->exec('COMMIT');
                return null;
            }
            $code = str_pad((string)random_int(0, 999999), 6, '0', STR_PAD_LEFT);
            $salt = bin2hex(random_bytes(16));
            $this->exec('INSERT OR REPLACE INTO login_otps (user_id, code_hash, salt, expires_at, attempts, created_at) VALUES (?, ?, ?, ?, 0, ?)',
                [$user['id'], hash_hmac('sha256', $code, $salt), $salt, $now + WhatsApp::CODE_TTL_SECONDS, $now]);
            $this->db->exec('COMMIT');
            $reason = 'SENT';
            return ['user' => $user, 'code' => $code, 'target' => (string)$target];
        } catch (\Throwable $e) {
            $this->db->exec('ROLLBACK');
            throw $e;
        }
    }

    /** Gönderilemeyen ya da sınırı aşan kodu siler. */
    public function clearOtp(int $userId): void
    {
        $this->exec('DELETE FROM login_otps WHERE user_id = ?', [$userId]);
    }

    /** WhatsApp kodu doğrulaması (giriş transaction'ı içinde). Doğruysa kod tüketilir. */
    private function checkOtp(int $userId, ?string $code, int $now, ?string &$reason): bool
    {
        $row = $this->one('SELECT * FROM login_otps WHERE user_id = ?', [$userId]);
        if ($row === null) {
            $reason = 'NO_OTP';
            return false;
        }
        if ((int)$row['expires_at'] < $now || (int)$row['attempts'] >= self::OTP_MAX_ATTEMPTS) {
            $this->clearOtp($userId);
            $reason = 'OTP_EXPIRED';
            return false;
        }
        if ($code === null || !preg_match('/^\d{6}$/D', $code)
            || !hash_equals((string)$row['code_hash'], hash_hmac('sha256', $code, (string)$row['salt']))) {
            $this->exec('UPDATE login_otps SET attempts = attempts + 1 WHERE user_id = ?', [$userId]);
            $reason = 'BAD_WA_CODE';
            return false;
        }
        $this->clearOtp($userId);
        return true;
    }

    /**
     * Şifre + (gerekiyorsa) kod doğrulaması. Dönen kullanıcı yalnızca başarıda; neden $reason'da (yalnızca kayıt için).
     * $method: 'totp' (Authenticator), 'whatsapp' ya da 'email' (startOtpLogin ile gönderilen tek kullanımlık kod).
     * @return array<string, mixed>|null
     */
    public function login(string $username, string $password, ?string $code, bool $requireTotp, ?string &$reason, ?int $now = null,
        string $method = 'totp'): ?array
    {
        $now ??= time();
        $this->db->exec('BEGIN IMMEDIATE');
        try {
            $user = $this->checkAccount($username, $password, $now, $reason);
            if ($user === null) {
                $this->db->exec('COMMIT');
                return null;
            }

            $passwordOk = Password::verify($password, (string)$user['password_hash']);
            $step = null;
            $codeReason = null;
            if ($method === 'whatsapp' || $method === 'email') {
                // Kod yalnızca şifre doğruysa tüketilir/sayılır
                $codeOk = $passwordOk && $this->checkOtp((int)$user['id'], $code, $now, $codeReason);
            } else {
                $codeOk = !$requireTotp
                    || ($user['totp_secret'] !== null
                        && ($step = Totp::verify((string)$user['totp_secret'], $code, $now, (int)$user['totp_last_step'])) !== null);
                $codeReason = $user['totp_secret'] === null ? 'NO_TOTP' : 'BAD_CODE';
            }
            if (!$passwordOk || !$codeOk) {
                $reason = !$passwordOk ? 'BAD_PASSWORD' : (string)$codeReason;
                $this->recordFailure($user, $now, $reason);
                $this->db->exec('COMMIT');
                return null;
            }

            $this->exec('UPDATE users SET failed_count = 0, locked_until = NULL, last_login_at = ?, totp_last_step = ? WHERE id = ?',
                [self::formatTime($now), $step ?? (int)$user['totp_last_step'], $user['id']]);
            $this->db->exec('COMMIT');
            $reason = 'OK';
            return $this->findById((int)$user['id']);
        } catch (\Throwable $e) {
            $this->db->exec('ROLLBACK');
            throw $e;
        }
    }

    public function audit(?string $username, string $action, string $result, ?string $externalId = null, ?string $ip = null, ?string $detail = null): void
    {
        $this->exec('INSERT INTO web_audit (ts, username, action, result, external_id, ip, detail) VALUES (?, ?, ?, ?, ?, ?, ?)',
            [self::now(), $username, $action, $result, $externalId, $ip, $detail]);
    }

    /** @return list<array<string, mixed>> */
    public function recent(string $action, int $limit): array
    {
        $st = $this->db->prepare('SELECT ts, username, action, result, external_id, ip, detail FROM web_audit WHERE action = ? ORDER BY id DESC LIMIT ?');
        $st->bindValue(1, $action);
        $st->bindValue(2, $limit, \PDO::PARAM_INT);
        $st->execute();
        return $st->fetchAll();
    }

    /**
     * Sabit pencereli deneme sınırı: pencere içinde $limit'i aşan istek reddedilir (false).
     * Anahtar örn. "login:<ip>", "ai:<kullanıcı>".
     */
    public function hit(string $key, int $limit, int $windowSeconds, ?int $now = null): bool
    {
        $now ??= time();
        $window = $now - ($now % $windowSeconds);
        $this->db->exec('BEGIN IMMEDIATE');
        try {
            $row = $this->one('SELECT window_start, hits FROM rate_limits WHERE k = ?', [$key]);
            $hits = $row !== null && (int)$row['window_start'] === $window ? (int)$row['hits'] + 1 : 1;
            $this->exec('INSERT OR REPLACE INTO rate_limits (k, window_start, hits) VALUES (?, ?, ?)', [$key, $window, $hits]);
            if (random_int(1, 200) === 1) {
                $this->exec('DELETE FROM rate_limits WHERE window_start < ?', [$now - 86400]);
            }
            $this->db->exec('COMMIT');
            return $hits <= $limit;
        } catch (\Throwable $e) {
            $this->db->exec('ROLLBACK');
            throw $e;
        }
    }

    /** hit() sayacını bir geri alır (ör. WhatsApp kodu gönderilemediyse kullanıcının hakkı yanmasın). */
    public function refund(string $key, int $windowSeconds, ?int $now = null): void
    {
        $now ??= time();
        $this->exec('UPDATE rate_limits SET hits = hits - 1 WHERE k = ? AND window_start = ? AND hits > 0',
            [$key, $now - ($now % $windowSeconds)]);
    }

    // ---- zaman: .NET "O" biçimiyle uyumlu (2026-10-03T14:22:11.1234567+03:00) ----

    public static function formatTime(int $unix): string
    {
        return (new \DateTimeImmutable('@' . $unix))->setTimezone(new \DateTimeZone(date_default_timezone_get()))->format('Y-m-d\TH:i:s.uP');
    }

    public static function parseTime(mixed $value): ?int
    {
        if ($value === null || $value === '') {
            return null;
        }
        $s = preg_replace('/\.(\d{6})\d+/', '.$1', (string)$value) ?? (string)$value;   // .NET 7 hane kesir → 6
        try {
            return (new \DateTimeImmutable($s))->getTimestamp();
        } catch (\Exception) {
            return null;
        }
    }

    // ---- iç ----

    /** Kullanıcı var, aktif ve kilitli değil mi; değilse sahte şifre doğrulamasıyla (zamanlama eşit) null + neden. */
    private function checkAccount(string $username, string $password, int $now, ?string &$reason): ?array
    {
        $user = self::usernameProblem($username) === null ? $this->find($username) : null;
        if ($user === null) {
            Password::verify($password, Password::dummy());
            $reason = 'NO_USER';
            return null;
        }
        $lockedUntil = self::parseTime($user['locked_until']);
        if ((int)$user['active'] !== 1 || ($lockedUntil !== null && $lockedUntil > $now)) {
            Password::verify($password, Password::dummy());
            $reason = (int)$user['active'] !== 1 ? 'INACTIVE' : 'LOCKED';
            return null;
        }
        return $user;
    }

    /** Başarısız deneme: MAX_FAILURES'ta hesap LOCK_SECONDS kilitlenir. */
    private function recordFailure(array $user, int $now, ?string &$reason): void
    {
        $failures = (int)$user['failed_count'] + 1;
        if ($failures >= self::MAX_FAILURES) {
            $this->exec('UPDATE users SET failed_count = 0, locked_until = ? WHERE id = ?',
                [self::formatTime($now + self::LOCK_SECONDS), $user['id']]);
            $reason .= '+LOCKED';
        } else {
            $this->exec('UPDATE users SET failed_count = ? WHERE id = ?', [$failures, $user['id']]);
        }
    }

    /** Her güvenlik değişikliğinde damga yenilenir: açık oturumlar bir sonraki istekte düşer. */
    private function update(string $username, string $set, array $values): void
    {
        $user = $this->find($username) ?? throw new \RuntimeException("'$username' bulunamadı.");
        $this->exec("UPDATE users SET $set, security_stamp = ? WHERE id = ?", [...$values, self::newStamp(), $user['id']]);
    }

    private static function newStamp(): string
    {
        return bin2hex(random_bytes(16));
    }

    private static function now(): string
    {
        return self::formatTime(time());
    }

    /** @return array<string, mixed>|null */
    private function one(string $sql, array $args): ?array
    {
        $st = $this->db->prepare($sql);
        $st->execute($args);
        $row = $st->fetch();
        return $row === false ? null : $row;
    }

    private function exec(string $sql, array $args): void
    {
        $this->db->prepare($sql)->execute($args);
    }
}
