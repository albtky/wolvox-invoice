<?php
declare(strict_types=1);

namespace KolayFatura;

/**
 * Oturum: __Host-kf çerezi (HttpOnly, Secure, SameSite=Strict); oturum dosyaları uygulamanın kendi data/sessions
 * klasöründe (paylaşımlı hosting'in ortak /tmp'si değil). İşlemsiz SESSION_MINUTES (varsayılan 30), mutlak 12 saat;
 * her istekte kullanıcı aktif mi ve güvenlik damgası değişti mi kontrol edilir (şifre/2FA değişimi ve pasifleştirme
 * açık oturumları düşürür). CSRF: oturuma bağlı belirteç, X-CSRF-TOKEN başlığı + Origin / Sec-Fetch-Site denetimi.
 */
final class Session
{
    public static function start(Config $c): void
    {
        if (session_status() === PHP_SESSION_ACTIVE) {
            return;
        }
        $secure = Http::isHttps($c);
        $dir = $c->root . '/data/sessions';
        if (!is_dir($dir)) {
            @mkdir($dir, 0700, true);
        }
        ini_set('session.use_strict_mode', '1');
        ini_set('session.use_only_cookies', '1');
        ini_set('session.use_trans_sid', '0');
        ini_set('session.cookie_httponly', '1');
        ini_set('session.gc_maxlifetime', (string)Config::ABSOLUTE_SESSION_SECONDS);
        ini_set('session.gc_probability', '1');
        ini_set('session.gc_divisor', '100');
        if (is_dir($dir) && is_writable($dir)) {
            session_save_path($dir);
        }
        // __Host- öneki: yalnızca Secure + Path=/ + alan adı yok. Yerel HTTP denemesinde öneksiz.
        session_name($secure ? '__Host-kf' : 'kf');
        session_set_cookie_params(['lifetime' => 0, 'path' => '/', 'secure' => $secure, 'httponly' => true, 'samesite' => 'Strict']);
        session_start();
    }

    public static function csrfToken(): string
    {
        return $_SESSION['csrf'] ??= bin2hex(random_bytes(32));
    }

    /** Değiştiren istekler: belirteç + aynı köken. */
    public static function csrfValid(): bool
    {
        $given = (string)($_SERVER['HTTP_X_CSRF_TOKEN'] ?? '');
        if (!isset($_SESSION['csrf']) || $given === '' || !hash_equals((string)$_SESSION['csrf'], $given)) {
            return false;
        }
        $site = $_SERVER['HTTP_SEC_FETCH_SITE'] ?? null;
        if ($site !== null && $site !== 'same-origin') {
            return false;
        }
        $origin = $_SERVER['HTTP_ORIGIN'] ?? null;
        if ($origin !== null && strtolower((string)parse_url((string)$origin, PHP_URL_HOST)) !== strtolower(Http::host())) {
            return false;
        }
        return true;
    }

    /** Girişten sonra oturum kimliği ve CSRF belirteci yenilenir (oturum sabitleme saldırısına karşı). */
    public static function login(array $user): void
    {
        session_regenerate_id(true);
        $_SESSION = [
            'uid' => (int)$user['id'],
            'stamp' => (string)$user['security_stamp'],
            'login_at' => time(),
            'seen_at' => time(),
            'csrf' => bin2hex(random_bytes(32)),
        ];
    }

    public static function logout(): void
    {
        $_SESSION = [];
        if (session_status() === PHP_SESSION_ACTIVE) {
            $p = session_get_cookie_params();
            setcookie(session_name(), '', ['expires' => time() - 3600, 'path' => $p['path'], 'secure' => $p['secure'],
                'httponly' => true, 'samesite' => 'Strict']);
            session_destroy();
        }
    }

    /**
     * Geçerli oturumun kullanıcısı; yoksa null (oturum da kapanır). $touch=false: ekranın kendi kendine yaptığı yoklama;
     * oturum denetlenir ama işlemsizlik süresi uzatılmaz.
     * @return array<string, mixed>|null
     */
    public static function user(Config $c, UserStore $users, bool $touch = true): ?array
    {
        if (!isset($_SESSION['uid'])) {
            return null;
        }
        $now = time();
        $user = $users->findById((int)$_SESSION['uid']);
        $expired = $now - (int)($_SESSION['login_at'] ?? 0) > Config::ABSOLUTE_SESSION_SECONDS
            || $now - (int)($_SESSION['seen_at'] ?? 0) > $c->sessionMinutes * 60;
        if ($user === null || (int)$user['active'] !== 1 || !hash_equals((string)$user['security_stamp'], (string)($_SESSION['stamp'] ?? '')) || $expired) {
            self::logout();
            return null;
        }
        if ($touch) {
            $_SESSION['seen_at'] = $now;
        }
        return $user;
    }
}
