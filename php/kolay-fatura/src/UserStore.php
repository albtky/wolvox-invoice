<?php
declare(strict_types=1);

namespace KolayFatura;

/**
 * Kullanıcılar, giriş kaydı ve deneme sınırı (SQLite, varsayılan data/users.db; web kökünün dışında).
 * Tablo yapısı .NET web arayüzünün data/web.db'siyle aynı (users, web_audit): .NET'in `web-user` komutuyla
 * oluşturulan bir dosya burada da kullanılabilir. Giriş: şifre (PBKDF2) + kod (TOTP); 5 hatada hesap 15 dk kilitlenir.
 * Hata nedeni dışarıya söylenmez (yalnızca kayıtta: NO_USER, INACTIVE, LOCKED, BAD_PASSWORD, BAD_CODE, NO_TOTP).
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
            SQL);
    }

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

    public static function usernameProblem(string $username): ?string
    {
        return preg_match('/^[A-Za-z0-9._-]{3,32}$/D', $username) ? null : 'Kullanıcı adı 3-32 karakter: harf, rakam, . _ -';
    }

    /** @return array<string, mixed> */
    public function create(string $username, ?string $displayName, string $password, ?string $totpSecret): array
    {
        if (($p = self::usernameProblem($username)) !== null) {
            throw new \InvalidArgumentException($p);
        }
        if (($w = Password::weakness($password, $username)) !== null) {
            throw new \InvalidArgumentException($w);
        }
        if ($this->find($username) !== null) {
            throw new \RuntimeException("'$username' zaten var.");
        }
        $this->exec(
            'INSERT INTO users (username, display_name, password_hash, totp_secret, security_stamp, created_at) VALUES (?, ?, ?, ?, ?, ?)',
            [$username, $displayName, Password::hash($password), $totpSecret, self::newStamp(), self::now()],
        );
        return $this->find($username);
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
    public function setTotp(string $username, ?string $secret): void
    {
        $this->update($username, 'totp_secret = ?, totp_last_step = 0', [$secret]);
    }

    public function unlock(string $username): void
    {
        $this->update($username, 'failed_count = 0, locked_until = NULL', []);
    }

    /**
     * Şifre + (gerekiyorsa) kod doğrulaması. Dönen kullanıcı yalnızca başarıda; neden $reason'da (yalnızca kayıt için).
     * @return array<string, mixed>|null
     */
    public function login(string $username, string $password, ?string $code, bool $requireTotp, ?string &$reason, ?int $now = null): ?array
    {
        $now ??= time();
        $this->db->exec('BEGIN IMMEDIATE');
        try {
            $user = self::usernameProblem($username) === null ? $this->find($username) : null;
            if ($user === null) {
                Password::verify($password, Password::dummy());
                $reason = 'NO_USER';
                $this->db->exec('COMMIT');
                return null;
            }
            $lockedUntil = self::parseTime($user['locked_until']);
            if ((int)$user['active'] !== 1 || ($lockedUntil !== null && $lockedUntil > $now)) {
                Password::verify($password, Password::dummy());
                $reason = (int)$user['active'] !== 1 ? 'INACTIVE' : 'LOCKED';
                $this->db->exec('COMMIT');
                return null;
            }

            $passwordOk = Password::verify($password, (string)$user['password_hash']);
            $step = null;
            $codeOk = !$requireTotp
                || ($user['totp_secret'] !== null
                    && ($step = Totp::verify((string)$user['totp_secret'], $code, $now, (int)$user['totp_last_step'])) !== null);
            if (!$passwordOk || !$codeOk) {
                $reason = !$passwordOk ? 'BAD_PASSWORD' : ($user['totp_secret'] === null ? 'NO_TOTP' : 'BAD_CODE');
                $failures = (int)$user['failed_count'] + 1;
                if ($failures >= self::MAX_FAILURES) {
                    $this->exec('UPDATE users SET failed_count = 0, locked_until = ? WHERE id = ?',
                        [self::formatTime($now + self::LOCK_SECONDS), $user['id']]);
                    $reason .= '+LOCKED';
                } else {
                    $this->exec('UPDATE users SET failed_count = ? WHERE id = ?', [$failures, $user['id']]);
                }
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
