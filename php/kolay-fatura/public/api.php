<?php
declare(strict_types=1);

/*
 * Tarayıcının çağırdığı uçlar (api.php?r=/...). Sözleşme .NET web arayüzünün /web/api uçlarıyla aynı; aynı app.js kullanır.
 *   Yerel (PHP):  GET /csrf · POST /login · POST /logout · GET /me (kullanıcı + geçidin çalışma ayarları)
 *   Geçide aktarılan: GET /customers · GET /stocks · GET /rate · POST /parse · POST /preview · POST /invoices · GET /invoices/recent
 *                     · GET /invoices?from=&to= (faturalar sayfası)
 *                     · GET /invoices/WEB-<id>/pdf (EDM'deki PDF, ikili içerik)
 */
require __DIR__ . '/_bootstrap.php';

use KolayFatura\Gateway;
use KolayFatura\GatewayUnavailable;
use KolayFatura\Http;
use KolayFatura\Session;

const MAX_BODY_BYTES = 256 * 1024;

$config = kf_config();
Http::securityHeaders($config, true);
if (Http::httpsRequiredButMissing($config)) {
    Http::error('HTTPS_REQUIRED', 'Bu sayfa yalnızca HTTPS ile kullanılabilir.', 403);
}
Session::start($config);
$users = kf_users();
$ip = Http::clientIp($config);
$method = $_SERVER['REQUEST_METHOD'] ?? 'GET';
$route = (string)($_GET['r'] ?? ($_SERVER['PATH_INFO'] ?? ''));
if (!in_array($method, ['GET', 'POST'], true)) {
    Http::error('METHOD_NOT_ALLOWED', 'Yöntem desteklenmiyor.', 405);
}

/** JSON gövde: boyut sınırı + geçerli nesne. @return array{0: array<string, mixed>, 1: string} */
function body(): array
{
    $raw = (string)file_get_contents('php://input', false, null, 0, MAX_BODY_BYTES + 1);
    if (strlen($raw) > MAX_BODY_BYTES) {
        Http::error('VALIDATION_ERROR', 'İstek çok büyük.', 413);
    }
    $data = json_decode($raw, true);
    if (!is_array($data)) {
        Http::error('VALIDATION_ERROR', 'Geçersiz JSON.', 400);
    }
    return [$data, $raw];
}

function requireCsrf(): void
{
    if (!Session::csrfValid()) {
        Http::error('CSRF', 'Oturum doğrulama belirteci geçersiz; sayfayı yenileyin.', 400);
    }
}

function limit(string $key, int $max, int $window): void
{
    if (!kf_users()->hit($key, $max, $window)) {
        Http::error('RATE_LIMITED', 'Çok fazla istek; biraz bekleyin.', 429);
    }
}

// ---------- oturumsuz uçlar ----------
if ($method === 'GET' && $route === '/csrf') {
    Http::json(['token' => Session::csrfToken()]);
}

if ($method === 'POST' && $route === '/login') {
    limit('login:' . $ip, 10, 300);
    requireCsrf();
    [$b] = body();
    $username = $b['username'] ?? null;
    $password = $b['password'] ?? null;
    $code = $b['code'] ?? null;
    if (!is_string($username) || !is_string($password) || !($code === null || is_string($code))
        || strlen($username) > 64 || strlen($password) > 256 || ($code !== null && strlen($code) > 16)) {
        Http::error('VALIDATION_ERROR', 'Kullanıcı adı, şifre ve doğrulama kodu metin olmalı.', 400);
    }
    $username = trim($username);
    $reason = null;
    $user = $users->login($username, $password, $code, $config->requireTotp, $reason);
    $users->audit(mb_substr($username, 0, 64), 'login', (string)$reason, null, $ip);
    if ($user === null) {
        Http::error('LOGIN_FAILED', 'Giriş başarısız: kullanıcı adı, şifre veya doğrulama kodu hatalı ya da hesap geçici olarak kilitli.', 401);
    }
    Session::login($user);
    Http::json(['username' => $user['username'], 'display_name' => $user['display_name']]);
}

// ---------- oturumlu uçlar ----------
$user = Session::user($config, $users);
if ($user === null) {
    Http::error('UNAUTHORIZED', 'Oturum kapandı; yeniden giriş yapın.', 401);
}
$username = (string)$user['username'];
limit('web:' . strtolower($username), 300, 60);
if ($method === 'POST') {
    requireCsrf();
}

if ($method === 'POST' && $route === '/logout') {
    $users->audit($username, 'logout', 'OK', null, $ip);
    Session::logout();
    Http::json(['ok' => true]);
}

$gateway = new Gateway($config);

/** Geçide aktar; geçidin 401/403'ü (anahtar/IP yapılandırması) tarayıcıya oturum hatası gibi görünmesin. */
function forward(Gateway $gateway, string $method, string $path, string $user, string $ip, ?array $query = null, ?string $body = null): never
{
    try {
        [$status, $raw] = $gateway->request($method, $path, $user, $ip, $query, $body);
    } catch (GatewayUnavailable $e) {
        Http::error('BACKEND_UNAVAILABLE', $e->getMessage(), 503);
    }
    if ($status === 401 || $status === 403 || ($status >= 300 && $status < 400)) {
        // 3xx: Cloudflare Access giriş sayfasına yönlendirdi (service token eksik/yanlış)
        error_log("Kolay Fatura: geçit isteği reddetti ($status). GATEWAY_API_KEY, GATEWAY_ALLOWED_IPS ya da CF_ACCESS_* değerlerini kontrol edin.");
        Http::error('BACKEND_CONFIG', 'Fatura servisi bu sunucuyu tanımadı (geçit anahtarı / IP izni). Yöneticinize bildirin.', 502);
    }
    if (json_decode($raw) === null && trim($raw) !== 'null') {
        error_log("Kolay Fatura: geçitten JSON olmayan yanıt ($status, $path).");
        Http::error('BACKEND_ERROR', 'Fatura servisinden beklenmeyen yanıt (' . $status . ').', 502);
    }
    Http::rawJson($raw, $status);
}

// EDM'deki fatura PDF'i (taslak dahil): geçitten PDF olarak aktarılır. Yalnızca siteden kesilen faturalar (WEB-<32 hex>).
if ($method === 'GET' && preg_match('#^/invoices/(WEB-[0-9a-f]{32})/pdf$#D', $route, $m)) {
    limit('ai:' . strtolower($username), 20, 60);
    try {
        [$status, $raw, $h] = $gateway->request('GET', '/invoices/' . $m[1] . '/pdf', $username, $ip);
    } catch (GatewayUnavailable $e) {
        Http::error('BACKEND_UNAVAILABLE', $e->getMessage(), 503);
    }
    if ($status === 200 && str_starts_with($raw, '%PDF')) {
        $name = preg_match('/filename\*?=(?:UTF-8\'\')?"?([^";]+)"?/i', $h['content-disposition'] ?? '', $f) ? rawurldecode($f[1]) : $m[1] . '.pdf';
        $name = preg_replace('/[^A-Za-z0-9._-]/', '_', $name) ?: 'fatura.pdf';
        header('Content-Type: application/pdf');
        header('Content-Disposition: attachment; filename="' . $name . '"');
        header('Content-Length: ' . strlen($raw));
        echo $raw;
        exit;
    }
    if ($status === 401 || $status === 403 || ($status >= 300 && $status < 400)) {
        Http::error('BACKEND_CONFIG', 'Fatura servisi bu sunucuyu tanımadı (geçit anahtarı / IP izni). Yöneticinize bildirin.', 502);
    }
    if (json_decode($raw) !== null) {
        Http::rawJson($raw, $status >= 400 ? $status : 502);
    }
    Http::error('BACKEND_ERROR', 'PDF alınamadı (' . $status . ').', 502);
}

switch ("$method $route") {
    case 'GET /me':
        try {
            [$status, $raw] = $gateway->request('GET', '/config', $username, $ip);
        } catch (GatewayUnavailable $e) {
            Http::error('BACKEND_UNAVAILABLE', $e->getMessage(), 503);
        }
        $cfg = $status === 200 ? json_decode($raw, true) : null;
        if (!is_array($cfg)) {
            error_log("Kolay Fatura: geçit /config yanıtı $status.");
            Http::error('BACKEND_CONFIG', 'Fatura servisi bu sunucuyu tanımadı ya da yanıt vermedi (' . $status . ').', 502);
        }
        Http::json(['username' => $username, 'display_name' => $user['display_name']] + $cfg);

    case 'GET /customers':
    case 'GET /stocks':
        forward($gateway, 'GET', $route, $username, $ip, ['q' => mb_substr((string)($_GET['q'] ?? ''), 0, 100)]);

    case 'GET /rate':
    case 'GET /invoices/recent':
        forward($gateway, 'GET', $route, $username, $ip);

    case 'GET /invoices':
        // Faturalar sayfası: tarih aralığı (yyyy-mm-dd; boşsa servis son 30 günü verir)
        $q = [];
        foreach (['from', 'to'] as $k) {
            $v = (string)($_GET[$k] ?? '');
            if ($v !== '' && !preg_match('/^\d{4}-\d{2}-\d{2}$/D', $v)) {
                Http::error('VALIDATION_ERROR', 'Tarih yyyy-aa-gg biçiminde olmalı.', 400);
            }
            if ($v !== '') {
                $q[$k] = $v;
            }
        }
        forward($gateway, 'GET', '/invoices', $username, $ip, $q ?: null);

    case 'POST /parse':
        limit('ai:' . strtolower($username), 20, 60);
        [, $raw] = body();
        forward($gateway, 'POST', $route, $username, $ip, null, $raw);

    case 'POST /preview':
    case 'POST /invoices':
        [, $raw] = body();
        forward($gateway, 'POST', $route, $username, $ip, null, $raw);

    default:
        Http::error('NOT_FOUND', 'Bulunamadı.', 404);
}
