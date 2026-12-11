<?php
declare(strict_types=1);

namespace KolayFatura;

/**
 * Telefonla QR okutarak giriş (users.db, tablo qr_logins).
 *
 * Akış: 1) Bilgisayardaki giriş ekranı bir istek açar (start): sunucu rastgele bir QR belirteci, yalnızca o tarayıcının oturumunda
 * duran bir yoklama sırrı ve 2 haneli eşleşme numarası üretir; ikisi de veritabanında yalnızca SHA-256 özetiyle durur.
 * 2) Oturumu açık telefon QR'daki adresi açar (qr.php?t=…): bilgisayarın IP'si / tarayıcısı ve üç numara görünür; kullanıcı
 * bilgisayardaki numarayı seçerse istek onaylanır (approve). Yanlış numara isteği iptal eder (tahminle onay yok).
 * 3) Bilgisayar yoklar (poll): onaylandıysa istek TEK KEZ tüketilir ve o tarayıcıda telefonun kullanıcısıyla oturum açılır.
 *
 * Güvenlik: istek QR_TTL_SECONDS (2 dk) geçerli, tek kullanımlık; yoklama sırrı yalnızca isteği açan oturumda (QR'ı gören başka
 * bir tarayıcı oturum alamaz); onay anındaki güvenlik damgası saklanır, tüketimde değişmişse (şifre / 2FA değişti, hesap pasif)
 * oturum açılmaz. Bitmiş istekler bir saat sonra silinir.
 */
final class QrLogin
{
    public const QR_TTL_SECONDS = 120;
    /** Onaydan sonra bilgisayarın isteği tüketmesi için ek süre (yoklama aralığı + ağ gecikmesi). */
    public const CONSUME_GRACE_SECONDS = 30;
    public const TOKEN_PATTERN = '/^[A-Za-z0-9_-]{43}$/D';
    public const ID_PATTERN = '/^[0-9a-f]{32}$/D';

    public function __construct(private readonly \PDO $db)
    {
        $db->exec(<<<'SQL'
            CREATE TABLE IF NOT EXISTS qr_logins (
                id          TEXT PRIMARY KEY,
                token_hash  TEXT NOT NULL UNIQUE,
                poll_hash   TEXT NOT NULL,
                code        TEXT NOT NULL,
                status      TEXT NOT NULL,
                created_at  INTEGER NOT NULL,
                expires_at  INTEGER NOT NULL,
                ip          TEXT,
                user_agent  TEXT,
                user_id     INTEGER,
                stamp       TEXT,
                approved_at INTEGER,
                approved_ip TEXT
            );
            SQL);
    }

    /** base64url, dolgu yok (32 bayt → 43 karakter). */
    public static function randomToken(): string
    {
        return rtrim(strtr(base64_encode(random_bytes(32)), '+/', '-_'), '=');
    }

    private static function hash(string $value): string
    {
        return hash('sha256', $value);
    }

    /**
     * Yeni istek (bilgisayar). Belirteç ve yoklama sırrı yalnızca burada düz döner.
     * @return array{id: string, token: string, poll: string, code: string, expires_at: int}
     */
    public function start(string $ip, string $userAgent, ?int $now = null): array
    {
        $now ??= time();
        $this->db->prepare('DELETE FROM qr_logins WHERE expires_at < ?')->execute([$now - 3600]);
        $id = bin2hex(random_bytes(16));
        $token = self::randomToken();
        $poll = self::randomToken();
        $code = (string)random_int(10, 99);
        $this->db->prepare('INSERT INTO qr_logins (id, token_hash, poll_hash, code, status, created_at, expires_at, ip, user_agent)
                            VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?)')
            ->execute([$id, self::hash($token), self::hash($poll), $code, 'pending', $now, $now + self::QR_TTL_SECONDS,
                mb_substr($ip, 0, 64), mb_substr($userAgent, 0, 300)]);
        return ['id' => $id, 'token' => $token, 'poll' => $poll, 'code' => $code, 'expires_at' => $now + self::QR_TTL_SECONDS];
    }

    /** @return array<string, mixed>|null bekleyen ve süresi dolmamış istek */
    private function pendingByToken(string $token, int $now): ?array
    {
        if (preg_match(self::TOKEN_PATTERN, $token) !== 1) {
            return null;
        }
        $st = $this->db->prepare("SELECT * FROM qr_logins WHERE token_hash = ? AND status = 'pending' AND expires_at >= ?");
        $st->execute([self::hash($token), $now]);
        $row = $st->fetch();
        return $row === false ? null : $row;
    }

    /**
     * Telefonda gösterilecek bilgi: bilgisayarın IP'si, tarayıcısı, kalan süre ve karışık sırada üç numara (biri doğru).
     * @return array{ip: string, user_agent: string, expires_in: int, choices: list<string>}|null
     */
    public function info(string $token, ?int $now = null): ?array
    {
        $now ??= time();
        $row = $this->pendingByToken($token, $now);
        if ($row === null) {
            return null;
        }
        $choices = [(string)$row['code']];
        while (count($choices) < 3) {
            $c = (string)random_int(10, 99);
            if (!in_array($c, $choices, true)) {
                $choices[] = $c;
            }
        }
        shuffle($choices);
        return ['ip' => (string)$row['ip'], 'user_agent' => (string)$row['user_agent'], 'expires_in' => (int)$row['expires_at'] - $now,
            'choices' => $choices];
    }

    /**
     * Telefondaki kullanıcının onayı. Sonuç: OK | NOT_FOUND (yok / süresi doldu / zaten sonuçlandı) | BAD_CODE (istek iptal edildi).
     * @param array<string, mixed> $user onaylayan (oturumu açık) kullanıcı
     */
    public function approve(string $token, string $code, array $user, string $ip, ?int $now = null): string
    {
        $now ??= time();
        $this->db->exec('BEGIN IMMEDIATE');
        try {
            $row = $this->pendingByToken($token, $now);
            if ($row === null) {
                $this->db->exec('COMMIT');
                return 'NOT_FOUND';
            }
            if (!hash_equals((string)$row['code'], $code)) {
                $this->db->prepare("UPDATE qr_logins SET status = 'rejected' WHERE id = ?")->execute([$row['id']]);
                $this->db->exec('COMMIT');
                return 'BAD_CODE';
            }
            $this->db->prepare("UPDATE qr_logins SET status = 'approved', user_id = ?, stamp = ?, approved_at = ?, approved_ip = ? WHERE id = ? AND status = 'pending'")
                ->execute([(int)$user['id'], (string)$user['security_stamp'], $now, mb_substr($ip, 0, 64), $row['id']]);
            $this->db->exec('COMMIT');
            return 'OK';
        } catch (\Throwable $e) {
            $this->db->exec('ROLLBACK');
            throw $e;
        }
    }

    /** Telefondan "Bu ben değilim / reddet": bekleyen istek iptal edilir. */
    public function reject(string $token, ?int $now = null): bool
    {
        $now ??= time();
        $row = $this->pendingByToken($token, $now);
        if ($row === null) {
            return false;
        }
        $st = $this->db->prepare("UPDATE qr_logins SET status = 'rejected' WHERE id = ? AND status = 'pending'");
        $st->execute([$row['id']]);
        return $st->rowCount() === 1;
    }

    /**
     * Bilgisayarın yoklaması. Onaylandıysa istek burada TEK KEZ tüketilir (status consumed) ve kullanıcı kimliği + onay anındaki
     * güvenlik damgası döner; çağıran damgayı kullanıcının güncel damgasıyla karşılaştırıp oturumu açar.
     * @return array{status: string, user_id?: int, stamp?: string}  status: pending | approved | rejected | expired
     */
    public function poll(string $id, string $pollSecret, ?int $now = null): array
    {
        $now ??= time();
        if (preg_match(self::ID_PATTERN, $id) !== 1) {
            return ['status' => 'expired'];
        }
        $st = $this->db->prepare('SELECT * FROM qr_logins WHERE id = ?');
        $st->execute([$id]);
        $row = $st->fetch();
        if ($row === false || !hash_equals((string)$row['poll_hash'], self::hash($pollSecret))) {
            return ['status' => 'expired'];
        }
        switch ((string)$row['status']) {
            case 'pending':
                return ['status' => (int)$row['expires_at'] >= $now ? 'pending' : 'expired'];
            case 'rejected':
                return ['status' => 'rejected'];
            case 'approved':
                if ((int)$row['expires_at'] + self::CONSUME_GRACE_SECONDS < $now) {
                    return ['status' => 'expired'];
                }
                $up = $this->db->prepare("UPDATE qr_logins SET status = 'consumed' WHERE id = ? AND status = 'approved'");
                $up->execute([$id]);
                if ($up->rowCount() !== 1) {
                    return ['status' => 'expired'];   // eşzamanlı ikinci yoklama: yalnızca biri oturum açar
                }
                return ['status' => 'approved', 'user_id' => (int)$row['user_id'], 'stamp' => (string)$row['stamp']];
            default:
                return ['status' => 'expired'];
        }
    }
}
