<?php
declare(strict_types=1);

/*
 * Tarayıcının çağırdığı uçlar (api.php?r=/...). Sözleşme .NET web arayüzünün /web/api uçlarıyla aynı; aynı app.js kullanır.
 *   Yerel (PHP):  GET /csrf · POST /login/whatsapp · POST /login/email (kod gönder) · POST /login · POST /logout · GET /me (kullanıcı + geçidin çalışma ayarları)
 *                 · POST /login/qr/start|poll (bilgisayar: telefonla QR ile giriş) · GET /qr/info · POST /qr/approve|reject (telefon: onay)
 *   Geçide aktarılan: GET /customers · GET /stocks · GET /rate · POST /parse · POST /preview · POST /invoices · GET /invoices/recent
 *                     · GET /invoices?from=&to=[&include=wolvox] (faturalar sayfası; include=wolvox WOLVOX'tan gönderilenler)
 *                     · GET /invoices/WEB-<id>/pdf ya da WX-<BLKODU>/pdf (EDM'deki PDF, ikili içerik)
 *                     · GET /incoming?from=&to= (gelen faturalar, EDM) · GET /incoming/<UUID>/pdf
 *                     · POST /incoming/pdfs (toplu PDF, ≤10) · POST /incoming/purchase-preview (gelen e-fatura → alış önizlemesi) · POST /incoming/purchase (alışa işle)
 *                     · GET /reports/invoices?from=&to=&kind= (rapor) · GET /reports/invoices/zirve?… (Zirve Excel, ikili içerik)
 *                     · GET/POST /drafts · POST /drafts/<id>/delete (kayıtlı fatura taslakları; yalnızca PHP sitesi, geçide gitmez)
 *                     · GET /recurring · GET /recurring/summary · POST /recurring · POST /recurring/<id>[/delete|/skip] (periyodik faturalar)
 *                     · GET /stockcount/depots · GET|POST /stockcount · GET /stockcount/<id>[/preview] · POST /stockcount/<id>/scan|cancel|import · GET /stockcount/<id>/export (Excel)
 *                       · POST /stockcount/<id>/items/<stokId>[/delete] (stok sayımı: oturum + barkod + önizleme; WOLVOX salt okunur)
 *                     · GET /production/requests|work-orders[/<id>] · POST /production/requests[/<id>/<eylem>] · POST /production/work-orders/<id>/<eylem> (Üretim modülü; WOLVOX'a yazılmaz)
 *                     · GET /documents/<id>/pdf (teklif / sipariş çıktısı; Yazdır + PDF İndir aynı dosya, ikili içerik) · GET /documents/price?type=&code= (satır fiyatı)
 *                     · GET|POST /settings/modules · /settings/company-profile[/logo[/delete]] (şirket başına; yalnızca yönetici + şifre; Admin.php)
 *                     · GET /collections · POST /collections[/preview] (cari tahsilat / tediye: önizleme salt okunur, işle .NET'te yazar)
 *                     · POST /cards/customers[/preview] · POST /cards/stocks[/preview] (Cari ekle / Stok ekle: önizleme salt okunur,
 *                       kayıt WOLVOX'a .NET servisinde yazılır; PHP WOLVOX'a bağlanmaz)
 */
require __DIR__ . '/_bootstrap.php';

use KolayFatura\Admin;
use KolayFatura\Gateway;
use KolayFatura\GatewayUnavailable;
use KolayFatura\Http;
use KolayFatura\Session;
use KolayFatura\UserStore;
use KolayFatura\Mailer;
use KolayFatura\QrLogin;
use KolayFatura\WhatsApp;

const MAX_BODY_BYTES = 256 * 1024;
const MAX_IMAGE_BODY_BYTES = 5 * 1024 * 1024;   // etiket / stok resmi (base64 JPEG) taşıyan istekler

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
function body(int $max = MAX_BODY_BYTES): array
{
    $raw = (string)file_get_contents('php://input', false, null, 0, $max + 1);
    if (strlen($raw) > $max) {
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
    // whatsapp: giriş ekranında "WhatsApp ile kod" seçeneği gösterilsin mi (yapılandırıldıysa)
    // totp: doğrulama kodu adımı gösterilsin mi (2FA zorunluysa)
    Http::json(['token' => Session::csrfToken(), 'whatsapp' => $config->whatsappEnabled(), 'email' => kf_mail_config()->emailEnabled(),
        'totp' => $config->requireTotp, 'qr' => $config->qrLogin]);
}

/** Giriş gövdesi: kullanıcı adı + şifre metin ve sınırlı uzunlukta. @return array{0: string, 1: string, 2: array<string, mixed>} */
function credentials(): array
{
    [$b] = body();
    $username = $b['username'] ?? null;
    $password = $b['password'] ?? null;
    if (!is_string($username) || !is_string($password) || strlen($username) > 64 || strlen($password) > 256) {
        Http::error('VALIDATION_ERROR', 'Kullanıcı adı ve şifre metin olmalı.', 400);
    }
    return [trim($username), $password, $b];
}

// WhatsApp ile giriş, 1. adım: şifre doğruysa kayıtlı numaraya 6 haneli kod gönderilir (numara yönetici komutuyla tanımlanır)
if ($method === 'POST' && $route === '/login/whatsapp') {
    limit('login:' . $ip, 10, 300);
    limit('wa-ip:' . $ip, 10, 3600);
    requireCsrf();
    if (!$config->whatsappEnabled()) {
        Http::error('NOT_FOUND', 'WhatsApp doğrulaması açık değil.', 404);
    }
    [$username, $password] = credentials();
    $reason = null;
    $start = $users->startWhatsappLogin($username, $password, $reason);
    $auditUser = mb_substr($username, 0, 64);
    if ($start === null) {
        $users->audit($auditUser, 'login_whatsapp', (string)$reason, null, $ip);
        match ($reason) {
            // Şifre doğrulandıktan sonraki durumlar açıkça söylenebilir
            'NO_WHATSAPP' => Http::error('NO_WHATSAPP', 'Bu hesap için WhatsApp numarası tanımlı değil; Authenticator kodunu kullanın.', 400),
            'TOO_SOON' => Http::error('RATE_LIMITED', 'Yeni kod istemek için ' . UserStore::OTP_RESEND_SECONDS . ' saniye bekleyin.', 429),
            default => Http::error('LOGIN_FAILED', 'Giriş başarısız: kullanıcı adı veya şifre hatalı ya da hesap geçici olarak kilitli.', 401),
        };
    }
    $userId = (int)$start['user']['id'];
    if (!$users->hit('wa-user:' . $userId, 5, 3600)) {
        $users->clearOtp($userId);
        $users->audit($auditUser, 'login_whatsapp', 'USER_LIMIT', null, $ip);
        Http::error('RATE_LIMITED', 'Bu hesap için bir saatte en fazla 5 kod gönderilebilir; Authenticator kodunu kullanın.', 429);
    }
    $sendError = (new WhatsApp($config))->send($start['phone'], WhatsApp::codeMessage($start['code']));
    if ($sendError !== null) {
        $users->clearOtp($userId);
        $users->refund('wa-user:' . $userId, 3600);   // gitmeyen mesaj saatlik hakkı yemesin
        $users->audit($auditUser, 'login_whatsapp', 'SEND_FAILED', null, $ip, $sendError);
        Http::error('WHATSAPP_UNAVAILABLE', "WhatsApp mesajı gönderilemedi (sağlayıcı: $sendError). Authenticator kodunu kullanabilirsiniz.", 502);
    }
    $users->audit($auditUser, 'login_whatsapp', 'SENT', null, $ip);
    Http::json(['sent' => true, 'phone' => WhatsApp::mask($start['phone']), 'expires_in' => WhatsApp::CODE_TTL_SECONDS,
        'resend_in' => UserStore::OTP_RESEND_SECONDS]);
}

// E-posta ile giriş kodu (gönderen MAIL_FROM, ör. fatura@prodos.com.tr): WhatsApp ile aynı kurallar
if ($method === 'POST' && $route === '/login/email') {
    limit('login:' . $ip, 10, 300);
    limit('mail-ip:' . $ip, 10, 3600);
    requireCsrf();
    $mailConfig = kf_mail_config();   // .env + Ayarlar sayfasındaki posta bilgileri
    if (!$mailConfig->emailEnabled()) {
        Http::error('NOT_FOUND', 'E-posta doğrulaması açık değil.', 404);
    }
    [$username, $password] = credentials();
    $reason = null;
    $start = $users->startOtpLogin($username, $password, 'email', $reason);
    $auditUser = mb_substr($username, 0, 64);
    if ($start === null) {
        $users->audit($auditUser, 'login_email', (string)$reason, null, $ip);
        match ($reason) {
            'NO_EMAIL' => Http::error('NO_EMAIL', 'Bu hesap için e-posta adresi tanımlı değil; Authenticator kodunu kullanın.', 400),
            'TOO_SOON' => Http::error('RATE_LIMITED', 'Yeni kod istemek için ' . UserStore::OTP_RESEND_SECONDS . ' saniye bekleyin.', 429),
            default => Http::error('LOGIN_FAILED', 'Giriş başarısız: kullanıcı adı veya şifre hatalı ya da hesap geçici olarak kilitli.', 401),
        };
    }
    $userId = (int)$start['user']['id'];
    if (!$users->hit('mail-user:' . $userId, 5, 3600)) {
        $users->clearOtp($userId);
        $users->audit($auditUser, 'login_email', 'USER_LIMIT', null, $ip);
        Http::error('RATE_LIMITED', 'Bu hesap için bir saatte en fazla 5 kod gönderilebilir; Authenticator kodunu kullanın.', 429);
    }
    [$subject, $text] = Mailer::codeMessage($start['code']);
    $sendError = (new Mailer($mailConfig))->send($start['target'], $subject, $text);
    if ($sendError !== null) {
        $users->clearOtp($userId);
        $users->refund('mail-user:' . $userId, 3600);   // gitmeyen e-posta saatlik hakkı yemesin
        $users->audit($auditUser, 'login_email', 'SEND_FAILED', null, $ip, $sendError);
        Http::error('EMAIL_UNAVAILABLE', "E-posta gönderilemedi ($sendError). Authenticator kodunu kullanabilirsiniz.", 502);
    }
    $users->audit($auditUser, 'login_email', 'SENT', null, $ip);
    Http::json(['sent' => true, 'email' => Mailer::mask($start['target']), 'expires_in' => Mailer::CODE_TTL_SECONDS,
        'resend_in' => UserStore::OTP_RESEND_SECONDS]);
}

if ($method === 'POST' && $route === '/login') {
    limit('login:' . $ip, 10, 300);
    requireCsrf();
    [$username, $password, $b] = credentials();
    $code = $b['code'] ?? null;
    $loginMethod = $b['method'] ?? 'totp';
    if (!($code === null || is_string($code)) || ($code !== null && strlen($code) > 16)
        || !in_array($loginMethod, ['totp', 'whatsapp', 'email'], true)) {
        Http::error('VALIDATION_ERROR', 'Doğrulama kodu ve yöntemi geçersiz.', 400);
    }
    if ($loginMethod === 'whatsapp' && !$config->whatsappEnabled()) {
        Http::error('VALIDATION_ERROR', 'WhatsApp doğrulaması açık değil.', 400);
    }
    if ($loginMethod === 'email' && !kf_mail_config()->emailEnabled()) {
        Http::error('VALIDATION_ERROR', 'E-posta doğrulaması açık değil.', 400);
    }
    $reason = null;
    $user = $users->login($username, $password, $code === null ? null : trim($code), $config->requireTotp, $reason, null, $loginMethod);
    $users->audit(mb_substr($username, 0, 64), 'login', (string)$reason . ($loginMethod !== 'totp' ? " ($loginMethod)" : ''), null, $ip);
    if ($user === null) {
        Http::error('LOGIN_FAILED', 'Giriş başarısız: kullanıcı adı, şifre veya doğrulama kodu hatalı ya da hesap geçici olarak kilitli.', 401);
    }
    Session::login($user);
    Http::json(['username' => $user['username'], 'display_name' => $user['display_name']]);
}

// ---------- telefonla QR okutarak giriş: bilgisayar tarafı (oturumsuz) ----------
// 1) POST /login/qr/start: yeni istek (QR adresi + 2 haneli eşleşme numarası). Yoklama sırrı yalnızca bu tarayıcının oturumunda durur.
// 2) POST /login/qr/poll: telefon onayladıysa istek tek kez tüketilir ve bu tarayıcıda oturum açılır.
if ($method === 'POST' && ($route === '/login/qr/start' || $route === '/login/qr/poll')) {
    if (!$config->qrLogin) {
        Http::error('NOT_FOUND', 'QR ile giriş açık değil.', 404);
    }
    requireCsrf();
    $qr = $users->qrLogins();
    if ($route === '/login/qr/start') {
        limit('qr-start:' . $ip, 20, 300);
        $req = $qr->start($ip, (string)($_SERVER['HTTP_USER_AGENT'] ?? ''));
        $_SESSION['qr'] = ['id' => $req['id'], 'poll' => $req['poll']];
        $base = rtrim(str_replace('\\', '/', dirname((string)($_SERVER['SCRIPT_NAME'] ?? '/api.php'))), '/');
        $url = (Http::isHttps($config) ? 'https' : 'http') . '://' . ($_SERVER['HTTP_HOST'] ?? Http::host()) . $base . '/qr.php?t=' . $req['token'];
        $users->audit(null, 'login_qr', 'START', $req['id'], $ip);
        Http::json(['url' => $url, 'code' => $req['code'], 'expires_in' => QrLogin::QR_TTL_SECONDS, 'poll_every' => 2]);
    }
    limit('qr-poll:' . $ip, 240, 300);
    $pending = $_SESSION['qr'] ?? null;
    if (!is_array($pending) || !is_string($pending['id'] ?? null) || !is_string($pending['poll'] ?? null)) {
        Http::json(['status' => 'expired']);
    }
    $res = $qr->poll($pending['id'], $pending['poll']);
    if ($res['status'] === 'pending') {
        Http::json(['status' => 'pending']);
    }
    unset($_SESSION['qr']);
    if ($res['status'] !== 'approved') {
        Http::json(['status' => $res['status']]);
    }
    $qrUser = $users->findById($res['user_id']);
    // Onaydan sonra şifre / 2FA değiştiyse ya da hesap pasifleştiyse oturum açılmaz
    if ($qrUser === null || (int)$qrUser['active'] !== 1 || !hash_equals((string)$qrUser['security_stamp'], $res['stamp'])) {
        $users->audit($qrUser['username'] ?? null, 'login_qr', 'STALE', $pending['id'], $ip);
        Http::json(['status' => 'expired']);
    }
    Session::login($qrUser);
    $users->audit((string)$qrUser['username'], 'login', 'OK (qr)', $pending['id'], $ip);
    Http::json(['status' => 'approved', 'username' => $qrUser['username'], 'display_name' => $qrUser['display_name']]);
}

// ---------- oturumlu uçlar ----------
// Ekranın kendi kendine yaptığı yoklama (yalnız GET): işlemsizlik süresini uzatmaz, oturum kilidini tutmaz
$auto = $method === 'GET' && (($_SERVER['HTTP_X_KF_AUTO'] ?? '') === '1' || $route === '/uzd/changes');
$user = Session::user($config, $users, !$auto);
if ($user === null) {
    Http::error('UNAUTHORIZED', 'Oturum kapandı; yeniden giriş yapın.', 401);
}
if ($auto) {
    session_write_close();   // yavaş bir yoklama kullanıcının diğer isteklerini bekletmesin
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

// ---------- telefonla QR okutarak giriş: telefon tarafı (oturumu açık kullanıcı onaylar) ----------
// GET /qr/info?t=… (bilgisayarın IP'si / tarayıcısı + üç numara) · POST /qr/approve {t, code} · POST /qr/reject {t}
if (($method === 'GET' && $route === '/qr/info') || ($method === 'POST' && ($route === '/qr/approve' || $route === '/qr/reject'))) {
    if (!$config->qrLogin) {
        Http::error('NOT_FOUND', 'QR ile giriş açık değil.', 404);
    }
    limit('qr-phone:' . (int)$user['id'], 30, 300);
    $qr = $users->qrLogins();
    $gone = static fn() => Http::error('QR_EXPIRED', 'Bu QR kodunun süresi dolmuş ya da kullanılmış. Bilgisayarda yeni QR kodu açıp tekrar okutun.', 410);
    if ($method === 'GET') {
        $info = $qr->info((string)($_GET['t'] ?? ''));
        if ($info === null) {
            $gone();
        }
        Http::json($info + ['username' => $username, 'display_name' => $user['display_name']]);
    }
    [$b] = body();
    $t = $b['t'] ?? null;
    if (!is_string($t) || preg_match(QrLogin::TOKEN_PATTERN, $t) !== 1) {
        Http::error('VALIDATION_ERROR', 'QR kodu geçersiz.', 400);
    }
    if ($route === '/qr/reject') {
        $qr->reject($t);
        $users->audit($username, 'login_qr', 'REJECTED', null, $ip);
        Http::json(['ok' => true]);
    }
    $code = $b['code'] ?? null;
    if (!is_string($code) || preg_match('/^\d{2}$/D', $code) !== 1) {
        Http::error('VALIDATION_ERROR', 'Numara geçersiz.', 400);
    }
    $result = $qr->approve($t, $code, $user, $ip);
    $users->audit($username, 'login_qr', $result === 'OK' ? 'APPROVED' : $result, null, $ip);
    match ($result) {
        'OK' => Http::json(['ok' => true]),
        'BAD_CODE' => Http::error('QR_BAD_CODE', 'Seçtiğiniz numara bilgisayardakiyle aynı değil; giriş isteği iptal edildi. Bilgisayarda yeni QR kodu açın.', 400),
        default => $gone(),
    };
}

// Şirket seçimi: tarayıcı X-Company gönderir (001, 007 …); yalnızca biçimi doğrulanır, geçerli şirketleri geçit bilir (bilinmeyen → 400)
$company = trim((string)($_SERVER['HTTP_X_COMPANY'] ?? ''));
if ($company !== '' && !preg_match(Gateway::COMPANY_PATTERN, $company)) {
    Http::error('UNKNOWN_COMPANY', 'Bilinmeyen şirket.', 400);
}
$gateway = new Gateway($config, $company === '' ? null : $company);

// Hızlı Satış (POS) kalıcı durumu (eklenen hızlı ürünler, renk/sıra tasarımı, POS ayarları, bekleyen satışlar): şirket başına SQLite app_settings tablosunda saklanır
if ($route === '/pos/state') {
    $coKey = $company !== '' ? strtolower($company) : 'default';
    if ($method === 'GET') {
        $decode = static function (?string $raw) {
            if ($raw === null || $raw === '') {
                return null;
            }
            $v = json_decode($raw, true);
            return is_array($v) ? $v : null;
        };
        Http::json([
            'pinned' => $decode($users->setting('pos.pinned.' . $coKey)),
            'settings' => $decode($users->setting('pos.settings.' . $coKey)),
            'held' => $decode($users->setting('pos.held.' . $coKey)),
        ]);
    }
    requireCsrf();
    limit('pos:' . strtolower($username), 120, 60);
    [$b] = body();
    $kv = [];
    if (array_key_exists('pinned', $b) && is_array($b['pinned'])) {
        $kv['pos.pinned.' . $coKey] = (string)json_encode(array_values($b['pinned']), JSON_UNESCAPED_UNICODE);
    }
    if (array_key_exists('settings', $b) && is_array($b['settings'])) {
        $kv['pos.settings.' . $coKey] = (string)json_encode($b['settings'], JSON_UNESCAPED_UNICODE);
    }
    if (array_key_exists('held', $b) && is_array($b['held'])) {
        $kv['pos.held.' . $coKey] = (string)json_encode(array_values($b['held']), JSON_UNESCAPED_UNICODE);
    }
    if ($kv !== []) {
        $users->saveSettings($kv, $username);
    }
    Http::json(['ok' => true]);
}

// Kayıtlı fatura taslakları ("Taslak olarak kaydet"): şirket başına sitenin SQLite'ında; her cihazdan / tarayıcıdan aynı liste. WOLVOX'a ve EDM'ye gitmez.
//   GET /drafts · POST /drafts {draft:{id,savedAt,…}} (yalnızca daha yeni sürüm yazılır; silinmiş kimlik geri gelmez) · POST /drafts/<id>/delete
if ($route === '/drafts' || preg_match('#^/drafts/([0-9a-f]{32})/delete$#D', $route, $dm) === 1) {
    $coKey = $company !== '' ? strtolower($company) : 'default';
    limit('drafts:' . strtolower($username), 1200, 3600);
    if ($method === 'GET' && $route === '/drafts') {
        Http::json(['items' => $users->listDrafts($coKey)]);
    }
    if ($method !== 'POST') {
        Http::error('METHOD_NOT_ALLOWED', 'Yöntem desteklenmiyor.', 405);
    }
    if ($route !== '/drafts') {
        $users->deleteDraft($coKey, $dm[1], $username);
        Http::json(['ok' => true]);
    }
    [$b] = body();
    $draft = $b['draft'] ?? null;
    if (!is_array($draft) || !is_string($draft['id'] ?? null) || preg_match(UserStore::DRAFT_ID_PATTERN, $draft['id']) !== 1
        || !is_array($draft['lines'] ?? null)) {
        Http::error('VALIDATION_ERROR', 'Taslak geçersiz.', 400);
    }
    try {
        $stored = $users->saveDraft($coKey, $draft, $username);
    } catch (\LengthException $e) {
        Http::error('DRAFT_LIMIT', $e->getMessage(), 409);
    }
    Http::json(['ok' => true, 'stored' => $stored]);
}

// Periyodik plan yedekleme (şirket başına SQLite app_settings): .NET data/ taşınsa veya sıfırlansa da silinmedikçe planlar kaybolmaz
if ($route === '/recurring/backup') {
    $coKey = $company !== '' ? strtolower($company) : 'default';
    $key = 'recurring.backup.' . $coKey;
    if ($method === 'GET') {
        $raw = $users->setting($key);
        $items = $raw !== null && $raw !== '' ? json_decode($raw, true) : null;
        Http::json(['items' => is_array($items) ? $items : []]);
    }
    requireCsrf();
    limit('rec-bak:' . strtolower($username), 60, 60);
    [$b] = body();
    $items = is_array($b['items'] ?? null) ? array_values($b['items']) : [];
    $users->saveSettings([$key => (string)json_encode($items, JSON_UNESCAPED_UNICODE)], $username);
    Http::json(['ok' => true, 'count' => count($items)]);
}

// Ayarlar sayfası (hesabım, posta sunucusu, kullanıcılar): PHP'ye özgü; yalnızca mali müşavir ayarı (/settings/accountant) şirket başına geçide aktarılır
if ($route === '/settings' || str_starts_with($route, '/settings/')) {
    // Sade işlev (arrow fn + never dönüş tipi PHP sürümüne göre derleme hatası verebilir; hosting sürümü bilinmiyor)
    $accountantForward = static function (string $m, string $path, ?string $raw) use ($gateway, $username, $ip) {
        forward($gateway, $m, $path, $username, $ip, null, $raw);
    };
    Admin::handle($method, $route, $user, $config, $users, $ip, 'body', 'limit', $accountantForward);
}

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
// PDF: kesilen (WEB-…), WOLVOX'tan gönderilen (WX-<BLKODU>) ya da gelen fatura (incoming/<UUID>)
if ($method === 'GET' && preg_match('#^/((?:invoices/(?:WEB-[0-9a-f]{32}|WX-[1-9][0-9]{0,11}|API-UZD-[0-9A-Za-z-]{1,56}))|(?:incoming/[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}))/pdf$#D', $route, $m)) {
    limit('ai:' . strtolower($username), 20, 60);
    try {
        [$status, $raw, $h] = $gateway->request('GET', '/' . $m[1] . '/pdf', $username, $ip);
    } catch (GatewayUnavailable $e) {
        Http::error('BACKEND_UNAVAILABLE', $e->getMessage(), 503);
    }
    if ($status === 200 && str_starts_with($raw, '%PDF')) {
        $name = preg_match('/filename\*?=(?:UTF-8\'\')?"?([^";]+)"?/i', $h['content-disposition'] ?? '', $f) ? rawurldecode($f[1]) : basename($m[1]) . '.pdf';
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

// Rapor: Zirve uyumlu Excel (.xlsx) geçitten ikili olarak aktarılır
if ($method === 'GET' && $route === '/reports/invoices/zirve') {
    limit('ai:' . strtolower($username), 20, 60);
    $q = reportQuery();
    try {
        [$status, $raw, $h] = $gateway->request('GET', '/reports/invoices/zirve', $username, $ip, $q ?: null);
    } catch (GatewayUnavailable $e) {
        Http::error('BACKEND_UNAVAILABLE', $e->getMessage(), 503);
    }
    if ($status === 200 && str_starts_with($raw, "PK")) {
        $name = preg_match('/filename\*?=(?:UTF-8\'\')?"?([^";]+)"?/i', $h['content-disposition'] ?? '', $f) ? rawurldecode($f[1]) : 'zirve-fatura.xlsx';
        $name = preg_replace('/[^A-Za-z0-9._-]/', '_', $name) ?: 'zirve-fatura.xlsx';
        header('Content-Type: application/vnd.openxmlformats-officedocument.spreadsheetml.sheet');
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
    Http::error('BACKEND_ERROR', 'Excel alınamadı (' . $status . ').', 502);
}

// Kolay Fatura'dan kesilip EDM adımı başarısız kalmış fatura (WEB-<32 hex> ya da API-…): aynı UUID ile EDM'ye yeniden yükle. EDM oturumu açar → yapay zekâ sınırı.
if ($method === 'POST' && preg_match('#^/invoices/((?:WEB-[0-9a-f]{32})|(?:API-[A-Za-z0-9._-]{1,59}))/edm-retry$#D', $route, $m)) {
    limit('ai:' . strtolower($username), 20, 60);
    forward($gateway, 'POST', '/invoices/' . $m[1] . '/edm-retry', $username, $ip, null, '{}');
}

// Çöp kutusu: WOLVOX'ta silinmiş/iptal edilmiş faturanın Kolay Fatura kaydını listelerden kaldır (CSRF yukarıda POST için zorunlu; .NET WOLVOX'ta yeniden doğrular)
if ($method === 'POST' && preg_match('#^/invoices/((?:WEB-[0-9a-f]{32})|(?:API-[A-Za-z0-9._-]{1,59}))/delete$#D', $route, $m)) {
    limit('invdel:' . strtolower($username), 60, 3600);
    forward($gateway, 'POST', '/invoices/' . $m[1] . '/delete', $username, $ip, null, '{}');
}

// Uzaktan Destek (panelden gelen taslaklar): ayrıntı ve onay / ret (CSRF yukarıda POST için zorunlu). Onay WOLVOX'a yazar → sıkı sınır.
// Gövde olduğu gibi aktarılır; .NET doğrular. Kimlik: API-UZD-<yıl-ay>-<firma>-S<sıra>-R<revizyon>.
if ($method === 'GET' && ($route === '/uzd/summary' || $route === '/uzd/changes')) {
    forward($gateway, 'GET', $route, $username, $ip);
}
if (preg_match('#^/uzd/invoices(?:/(API-UZD-[0-9A-Za-z-]{1,56})(?:/(approve|reject|lines|recheck|customer))?)?$#D', $route, $m)) {
    $action = $m[2] ?? null;
    if ($method === 'GET' && $action === null) {
        limit('uzd:' . strtolower($username), 600, 3600);
        forward($gateway, 'GET', '/uzd/invoices' . (isset($m[1]) ? '/' . $m[1] : ''), $username, $ip);
    }
    if ($method === 'POST' && $action !== null) {
        limit('ai:' . strtolower($username), 20, 60);
        [, $raw] = body($action === 'lines' ? 1024 * 1024 : MAX_BODY_BYTES);   // 500 kaleme kadar
        forward($gateway, 'POST', '/uzd/invoices/' . $m[1] . '/' . $action, $username, $ip, null, $raw);
    }
}

// Satış kapısı (yönetim panelinden gelen satışlar): liste, ayrıntı, onay / ret, cari seçimi / açma ve ürün eşlemesi (CSRF yukarıda POST için zorunlu).
// Gövde olduğu gibi aktarılır; .NET doğrular (ürün eşlemesinde yetki SALES_ADMINS ile .NET'te). Kimlik: API-SAT-<KAYNAK>-...-R<revizyon>.
if ($method === 'GET' && $route === '/sales/summary') {
    forward($gateway, 'GET', $route, $username, $ip);
}
if (preg_match('#^/sales/records(?:/(API-SAT-[A-Z]{3}-[A-Z0-9-]{1,48}-R[1-9][0-9]{0,3})(?:/(approve|reject|recheck|choose-customer|customer))?)?$#D', $route, $m)) {
    $action = $m[2] ?? null;
    if ($method === 'GET' && $action === null) {
        limit('sales:' . strtolower($username), 600, 3600);
        forward($gateway, 'GET', '/sales/records' . (isset($m[1]) ? '/' . $m[1] : ''), $username, $ip);
    }
    if ($method === 'POST' && $action !== null && isset($m[1])) {
        limit('ai:' . strtolower($username), 20, 60);
        [, $raw] = body(MAX_BODY_BYTES);
        forward($gateway, 'POST', '/sales/records/' . $m[1] . '/' . $action, $username, $ip, null, $raw);
    }
}
if ($route === '/sales/products' || $route === '/sales/products/remove') {
    if ($method === 'GET' && $route === '/sales/products') {
        forward($gateway, 'GET', $route, $username, $ip);
    }
    if ($method === 'POST') {
        limit('salesmap:' . strtolower($username), 120, 3600);
        [, $raw] = body(MAX_BODY_BYTES);
        forward($gateway, 'POST', $route, $username, $ip, null, $raw);
    }
}

// e-İrsaliye: dosya uçları (PDF / XML / Excel) ikili aktarılır; diğerleri JSON (CSRF yukarıda POST için zorunlu). Doğrulama .NET'te; WOLVOX'a yazılmaz.
if ($method === 'GET' && preg_match('#^/despatches/([DE]\d{1,9})/(pdf|xml|xlsx)$#D', $route, $m)) {
    limit('despatchfile:' . strtolower($username), 600, 3600);
    try {
        [$status, $raw, $h] = $gateway->request('GET', '/despatches/' . $m[1] . '/' . $m[2], $username, $ip);
    } catch (GatewayUnavailable $e) {
        Http::error('BACKEND_UNAVAILABLE', $e->getMessage(), 503);
    }
    if ($status === 401 || $status === 403 || ($status >= 300 && $status < 400)) {
        Http::error('BACKEND_CONFIG', 'Fatura servisi bu sunucuyu tanımadı (geçit anahtarı / IP izni). Yöneticinize bildirin.', 502);
    }
    if ($status === 200) {
        $name = preg_match('/filename\*?=(?:UTF-8\'\')?"?([^";]+)"?/i', $h['content-disposition'] ?? '', $f) ? rawurldecode($f[1]) : 'irsaliye.' . $m[2];
        $name = preg_replace('/[^A-Za-z0-9._-]/', '_', $name) ?: 'irsaliye.' . $m[2];
        header('Content-Type: ' . ['pdf' => 'application/pdf', 'xml' => 'application/xml', 'xlsx' => 'application/vnd.openxmlformats-officedocument.spreadsheetml.sheet'][$m[2]]);
        header('Content-Disposition: attachment; filename="' . $name . '"');
        header('Content-Length: ' . strlen($raw));
        echo $raw;
        exit;
    }
    if (json_decode($raw) !== null) {
        Http::rawJson($raw, $status);
    }
    Http::error('BACKEND_ERROR', 'Fatura servisinden beklenmeyen yanıt (' . $status . ').', 502);
}
if ($method === 'GET' && preg_match('#^/despatches(?:/(defaults|open|\d{1,9}))?$#D', $route, $m)) {
    limit('despatch:' . strtolower($username), 3000, 3600);
    $query = match ($m[1] ?? '') {
        '' => ['direction' => mb_substr((string)($_GET['direction'] ?? ''), 0, 3), 'from' => mb_substr((string)($_GET['from'] ?? ''), 0, 10), 'to' => mb_substr((string)($_GET['to'] ?? ''), 0, 10)],
        'open' => ['customer' => mb_substr((string)($_GET['customer'] ?? ''), 0, 60)],
        default => null,
    };
    forward($gateway, 'GET', $route, $username, $ip, $query);
}
if ($method === 'POST' && preg_match('#^/despatches(?:/(defaults|preview|import|sync|\d{1,9}/(?:update|cancel|edm-retry)|[DE]\d{1,9}/delete))?$#D', $route, $m)) {
    limit('despatchwrite:' . strtolower($username), 600, 3600);
    $raw = '{}';
    if (preg_match('#(cancel|edm-retry|delete)$#D', $route) !== 1) {
        [, $raw] = body(($m[1] ?? '') === 'import' ? 2 * 1024 * 1024 : MAX_BODY_BYTES);
    }
    forward($gateway, 'POST', $route, $username, $ip, null, $raw);
}

// Periyodik faturalar: güncelle / sil / dönemi atla (plan kimliği 32 hex; CSRF yukarıda POST için zorunlu). Gövde olduğu gibi aktarılır, .NET doğrular.
if ($method === 'POST' && preg_match('#^/recurring/([0-9a-f]{32})(?:/(delete|skip))?$#D', $route, $m)) {
    limit('recurring:' . strtolower($username), 120, 3600);
    $raw = '{}';
    if (!isset($m[2])) {
        [, $raw] = body();   // güncelleme: plan tanımı
    }
    forward($gateway, 'POST', '/recurring/' . $m[1] . (isset($m[2]) ? '/' . $m[2] : ''), $username, $ip, null, $raw);
}

// Tahsilat/tediye silme: kayıt kimliği 16-64 harf/rakam/tire (CSRF yukarıda POST için zorunlu); .NET'te işlenmiş + silinmemiş kayıt, yazma bayrağı ve WriteGuard denetlenir
if ($method === 'POST' && preg_match('#^/collections/([0-9A-Za-z-]{16,64})/delete$#D', $route, $m)) {
    limit('ai:' . strtolower($username), 20, 60);
    limit('collectdelete:' . strtolower($username), 30, 3600);
    [, $raw] = body();
    forward($gateway, 'POST', '/collections/' . $m[1] . '/delete', $username, $ip, null, $raw);
}

// Üretim modülü (talep, iş emri, malzeme, kalite, sevkiyat…): kimlikler 32 hex, eylem adı küçük harf/tire (CSRF yukarıda POST için zorunlu); gövde .NET'te doğrulanır; WOLVOX'a yazılmaz
if (preg_match('#^/production/(requests|work-orders)(?:/([0-9a-f]{32})(?:/([a-z]+(?:-[a-z]+)*))?)?/?$#D', $route, $m)) {
    limit('production:' . strtolower($username), 3000, 3600);
    $path = '/production/' . $m[1] . (!empty($m[2]) ? '/' . $m[2] : '') . (!empty($m[3]) ? '/' . $m[3] : '');
    if ($method === 'GET' && empty($m[3])) {
        forward($gateway, 'GET', $path, $username, $ip, empty($m[2]) ? [
            'status' => mb_substr((string)($_GET['status'] ?? ''), 0, 20),
            'q' => mb_substr((string)($_GET['q'] ?? ''), 0, 100),
        ] : null);
    }
    if ($method === 'POST' && (!empty($m[3]) || empty($m[2]))) {
        [, $raw] = body();
        forward($gateway, 'POST', $path, $username, $ip, null, $raw);
    }
}

// Atölye (iş emri, operasyon, barkodlu saha girişi, Excel içe aktarma): emir kimliği 32 hex ya da numara (UE-2026-0001); eylem adı küçük harf/tire; gövde .NET'te doğrulanır; WOLVOX'a yazılmaz
if (preg_match('#^/production/shop/(setup|orders|resolve|work-centers|op-types|op-types/defaults|imports/preview|imports/commit)(?:/([0-9a-f]{32}|UE-[0-9]{4}-[0-9]{4})(?:/([a-z]+(?:-[a-z]+)*))?)?$#D', $route, $m)) {
    limit('production:' . strtolower($username), 3000, 3600);
    $path = '/production/shop/' . $m[1] . (!empty($m[2]) ? '/' . $m[2] : '') . (!empty($m[3]) ? '/' . $m[3] : '');
    if ($method === 'GET' && ($m[3] ?? '') === 'pdf') {
        limit('ai:' . strtolower($username), 20, 60);
        try {
            [$status, $raw, $h] = $gateway->request('GET', $path, $username, $ip);
        } catch (GatewayUnavailable $e) {
            Http::error('BACKEND_UNAVAILABLE', $e->getMessage(), 503);
        }
        if ($status === 200 && str_starts_with($raw, '%PDF')) {
            $name = preg_match('/filename\*?=(?:UTF-8\'\')?"?([^";]+)"?/i', $h['content-disposition'] ?? '', $f) ? rawurldecode($f[1]) : 'is-emri.pdf';
            $name = preg_replace('/[^A-Za-z0-9._-]/', '_', $name) ?: 'is-emri.pdf';
            header('Content-Type: application/pdf');
            header('X-Content-Type-Options: nosniff');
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
    if ($method === 'GET' && empty($m[3])) {
        $query = null;
        if ($m[1] === 'orders' && empty($m[2])) {
            $query = ['state' => mb_substr((string)($_GET['state'] ?? ''), 0, 20), 'q' => mb_substr((string)($_GET['q'] ?? ''), 0, 100),
                'limit' => (string)(int)($_GET['limit'] ?? 200), 'offset' => (string)(int)($_GET['offset'] ?? 0)];
        } elseif ($m[1] === 'resolve') {
            $query = ['code' => mb_substr((string)($_GET['code'] ?? ''), 0, 60)];
        }
        forward($gateway, 'GET', $path, $username, $ip, $query);
    }
    if ($method === 'POST' && (!empty($m[3]) || empty($m[2]))) {
        [, $raw] = body(2 * 1024 * 1024);   // Excel sayfası (en çok ~5000 satır) için büyütülmüş sınır; yalnızca içe aktarma uçları
        forward($gateway, 'POST', $path, $username, $ip, null, $raw);
    }
}

// Teklif / sipariş çıktısı (PDF): Yazdır önizlemesi ve PDF İndir AYNI dosyayı kullanır. Dosya adı .NET'te güvenli ASCII üretilir (Teklif_<No>_<Müşteri>.pdf); burada yalnızca yeniden temizlenir.
if ($method === 'GET' && preg_match('#^/documents/([0-9a-f]{32})/pdf$#D', $route, $m)) {
    limit('ai:' . strtolower($username), 20, 60);
    try {
        [$status, $raw, $h] = $gateway->request('GET', '/documents/' . $m[1] . '/pdf', $username, $ip);
    } catch (GatewayUnavailable $e) {
        Http::error('BACKEND_UNAVAILABLE', $e->getMessage(), 503);
    }
    if ($status === 200 && str_starts_with($raw, '%PDF')) {
        $name = preg_match('/filename\*?=(?:UTF-8\'\')?"?([^";]+)"?/i', $h['content-disposition'] ?? '', $f) ? rawurldecode($f[1]) : 'belge.pdf';
        $name = preg_replace('/[^A-Za-z0-9._-]/', '_', $name) ?: 'belge.pdf';
        header('Content-Type: application/pdf');
        header('Content-Disposition: attachment; filename="' . $name . '"');
        header('Content-Length: ' . strlen($raw));
        echo $raw;
        exit;
    }
    // 423 (modül pasif) ve diğer .NET hataları JSON olarak aktarılır; yalnızca geçit kimlik / IP sorunu (401/403/3xx) yapılandırma hatası sayılır
    if ($status === 401 || $status === 403 || ($status >= 300 && $status < 400)) {
        Http::error('BACKEND_CONFIG', 'Fatura servisi bu sunucuyu tanımadı (geçit anahtarı / IP izni). Yöneticinize bildirin.', 502);
    }
    if (json_decode($raw) !== null) {
        Http::rawJson($raw, $status >= 400 ? $status : 502);
    }
    Http::error('BACKEND_ERROR', 'PDF alınamadı (' . $status . ').', 502);
}

// Sipariş / teklif: belge kimliği 32 hex (CSRF yukarıda POST için zorunlu); gövde .NET'te doğrulanır; WOLVOX'a yazılmaz
if ($method === 'GET' && preg_match('#^/documents/([0-9a-f]{32})$#D', $route, $m)) {
    limit('documents:' . strtolower($username), 3000, 3600);
    forward($gateway, 'GET', $route, $username, $ip);
}
if ($method === 'POST' && preg_match('#^/documents/([0-9a-f]{32})/(status|to-order)$#D', $route, $m)) {
    limit('documents:' . strtolower($username), 3000, 3600);
    $raw = '{}';
    if ($m[2] === 'status') {
        [, $raw] = body();
    }
    forward($gateway, 'POST', $route, $username, $ip, null, $raw);
}

// Banka modülü (Faz 1; WOLVOX'a yazmaz): hareket kimliği 32 hex (CSRF yukarıda POST için zorunlu); gövde .NET'te doğrulanır
if ($method === 'POST' && preg_match('#^/bank/([0-9a-f]{32})/(assign|skip|post|reset)$#D', $route, $m)) {
    limit('bank:' . strtolower($username), 2000, 3600);
    $raw = '{}';
    if ($m[2] !== 'reset') {
        [, $raw] = body();
    }
    forward($gateway, 'POST', '/bank/' . $m[1] . '/' . $m[2], $username, $ip, null, $raw);
}

// Sayım → Stok ara: stok kimliği rakam; WOLVOX salt okunur (depo bazında adet + sayımlar)
if ($method === 'GET' && preg_match('#^/stockcount/find/(\d{1,9})$#D', $route, $m)) {
    limit('stockfind:' . strtolower($username), 3000, 3600);
    forward($gateway, 'GET', $route, $username, $ip);
}

// Stok sayımı: oturum kimliği 32 hex, stok BLKODU rakam (CSRF yukarıda POST için zorunlu). WOLVOX salt okunur; stok güncelleme yok. Gövde .NET'te doğrulanır.
if ($method === 'GET' && preg_match('#^/stockcount/([0-9a-f]{32})(/preview)?$#D', $route, $m)) {
    limit('stockcount:' . strtolower($username), 3000, 3600);
    forward($gateway, 'GET', '/stockcount/' . $m[1] . ($m[2] ?? ''), $username, $ip);
}
// Sayım Excel'i: indir (ikili aktarılır; salt okunur)
if ($method === 'GET' && preg_match('#^/stockcount/([0-9a-f]{32})/export$#D', $route, $m)) {
    limit('ai:' . strtolower($username), 20, 60);
    try {
        [$status, $raw, $h] = $gateway->request('GET', '/stockcount/' . $m[1] . '/export', $username, $ip);
    } catch (GatewayUnavailable $e) {
        Http::error('BACKEND_UNAVAILABLE', $e->getMessage(), 503);
    }
    if ($status === 200 && str_starts_with($raw, 'PK')) {
        $name = preg_match('/filename\*?=(?:UTF-8\'\')?"?([^";]+)"?/i', $h['content-disposition'] ?? '', $f) ? rawurldecode($f[1]) : 'sayim.xlsx';
        $name = preg_replace('/[^A-Za-z0-9._-]/', '_', $name) ?: 'sayim.xlsx';
        header('Content-Type: application/vnd.openxmlformats-officedocument.spreadsheetml.sheet');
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
    Http::error('BACKEND_ERROR', 'Excel alınamadı (' . $status . ').', 502);
}
// Cari listesi → Düzenle (WOLVOX_ALLOW_CUSTOMER_UPDATE) aynı iki yolu kullanır.
// Stok sayımı → ürün adı → "Stok kartını düzenle": kartın güncel hali (salt okunur) ve mevcut kartı güncelleme (yazım .NET'te:
// WriteGuard + WOLVOX_ALLOW_STOCK_UPDATE, varsayılan kapalı; PHP WOLVOX'a bağlanmaz). Kart kimliği rakam; gövde .NET'te doğrulanır.
if ($method === 'GET' && preg_match('#^/cards/(?:stocks|customers)/(\d{1,9})$#D', $route, $m)) {
    limit('card-read:' . strtolower($username), 600, 3600);
    forward($gateway, 'GET', $route, $username, $ip);
}
// Cari pasife alma / geri alma: durum ve bakiye okuma + yazım (.NET yazar; PHP WOLVOX'a bağlanmaz)
if (($method === 'GET' || $method === 'POST') && preg_match('#^/cards/customers/(\d{1,9})/status$#D', $route)) {
    if ($method === 'GET') {
        limit('card-read:' . strtolower($username), 600, 3600);
        forward($gateway, 'GET', $route, $username, $ip);
    }
    limit('card-status:' . strtolower($username), 600, 3600);
    [, $raw] = body();
    forward($gateway, 'POST', $route, $username, $ip, null, $raw);
}
if ($method === 'POST' && preg_match('#^/cards/(?:stocks|customers)/(\d{1,9})/update$#D', $route, $m)) {
    limit('ai:' . strtolower($username), 20, 60);
    limit('card:' . strtolower($username), 120, 3600);
    [, $raw] = body();
    forward($gateway, 'POST', $route, $username, $ip, null, $raw);
}
// Sayıma Excel'den içeri alma: dosya base64 (en çok 5 MB → ~6,7 MB JSON); yalnızca açık sayıma, WOLVOX'a yazmaz
if ($method === 'POST' && preg_match('#^/stockcount/([0-9a-f]{32})/import$#D', $route, $m)) {
    limit('ai:' . strtolower($username), 20, 60);
    limit('stockimport:' . strtolower($username), 60, 3600);
    [, $raw] = body(7 * 1024 * 1024);
    forward($gateway, 'POST', '/stockcount/' . $m[1] . '/import', $username, $ip, null, $raw);
}
if ($method === 'POST' && preg_match('#^/stockcount/([0-9a-f]{32})/(scan|cancel|commit|reverse|delete|restore)$#D', $route, $m)) {
    limit('stockcount:' . strtolower($username), 3000, 3600);   // el terminali/okuyucu saniyede birkaç okutma yapabilir
    if ($m[2] === 'commit' || $m[2] === 'reverse') {   // reverse: WOLVOX fişini + bakiyeleri okur; commit: yazar
        limit('ai:' . strtolower($username), 20, 60);              // WOLVOX'a işle: ağır okuma + yazma
        limit('stockcommit:' . strtolower($username), 30, 3600);   // kullanıcı başına saatte 30 işleme
    }
    [, $raw] = body();
    forward($gateway, 'POST', '/stockcount/' . $m[1] . '/' . $m[2], $username, $ip, null, $raw);
}
if ($method === 'POST' && preg_match('#^/stockcount/([0-9a-f]{32})/items/([1-9][0-9]{0,11})(/delete)?$#D', $route, $m)) {
    limit('stockcount:' . strtolower($username), 3000, 3600);
    [, $raw] = body();
    forward($gateway, 'POST', '/stockcount/' . $m[1] . '/items/' . $m[2] . ($m[3] ?? ''), $username, $ip, null, $raw);
}

// WOLVOX'ta kesilmiş, gönderilmemiş faturayı EDM'ye taslak yükle (WX-<BLKODU>; CSRF yukarıda POST için zorunlu). EDM oturumu açtığı için yapay zekâ sınırıyla aynı.
if ($method === 'POST' && preg_match('#^/invoices/(WX-[1-9][0-9]{0,11})/edm-draft$#D', $route, $m)) {
    limit('ai:' . strtolower($username), 20, 60);
    forward($gateway, 'POST', '/invoices/' . $m[1] . '/edm-draft', $username, $ip, null, '{}');
}

/** Rapor sorgusu: from/to yyyy-mm-dd (boşsa servis bu ayı alır), kind giden|gelen. */
function reportQuery(): array
{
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
    $kind = (string)($_GET['kind'] ?? '');
    if (in_array($kind, ['giden', 'gelen'], true)) {
        $q['kind'] = $kind;
    }
    return $q;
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
        // settings: bu sunucuda Ayarlar sayfası var (.NET geçidinde yok → arayüz kullanıcı menüsünü bağlantı yapmaz)
    Http::json(['username' => $username, 'display_name' => $user['display_name'], 'settings' => true, 'is_admin' => $config->isAdmin($user)] + $cfg);

    case 'GET /companies':
        // Şirket listesi (şirket seçici); geçit şirketten bağımsız yanıtlar
        forward($gateway, 'GET', '/companies', $username, $ip);

    case 'GET /customers/list':
    case 'GET /stocks/list':
        // Cari / Stok listesi: arama + sayfa (20/50/100); WOLVOX salt okunur
        limit('cardlist:' . strtolower($username), 3000, 3600);
        $query = [
            'q' => mb_substr((string)($_GET['q'] ?? ''), 0, 100),
            'page' => (string)max(1, min(100000, (int)($_GET['page'] ?? 1))),
            'size' => (string)(in_array((int)($_GET['size'] ?? 20), [20, 50, 100], true) ? (int)$_GET['size'] : 20),
        ];
        // Cari veri temizliği süzgeçleri (yalnız küçük harf anahtarlar; .NET tanımadığını yok sayar)
        foreach (['number' => '/^[a-z]{1,16}$/D', 'missing' => '/^[a-z]{1,16}(,[a-z]{1,16}){0,9}$/D'] as $name => $pattern) {
            if ($route === '/customers/list' && preg_match($pattern, (string)($_GET[$name] ?? ''))) {
                $query[$name] = (string)$_GET[$name];
            }
        }
        forward($gateway, 'GET', $route, $username, $ip, $query);

    case 'GET /customers':
    case 'GET /stocks':
        forward($gateway, 'GET', $route, $username, $ip, ['q' => mb_substr((string)($_GET['q'] ?? ''), 0, 100)]);

    case 'GET /prices/lookup':
        // Fiyat gör: barkod/stok kodu (el terminali/okuyucu hızlı okutabilir); WOLVOX salt okunur
        limit('pricelookup:' . strtolower($username), 3000, 3600);
        forward($gateway, 'GET', $route, $username, $ip, ['code' => mb_substr((string)($_GET['code'] ?? ''), 0, 100)]);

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
        if (($_GET['include'] ?? '') === 'wolvox') {
            $q['include'] = 'wolvox';   // WOLVOX'tan EDM'ye gönderilen faturalar da
        }
        forward($gateway, 'GET', '/invoices', $username, $ip, $q ?: null);

    case 'GET /incoming':
        // Gelen faturalar (EDM gelen kutusu): her istek EDM oturumu açar → yapay zekâ ile aynı kullanıcı sınırı
        limit('ai:' . strtolower($username), 20, 60);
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
        forward($gateway, 'GET', '/incoming', $username, $ip, $q ?: null);

    case 'GET /reports/invoices':
        // Rapor ekranı (WOLVOX satış/alış faturaları, salt okunur)
        limit('ai:' . strtolower($username), 20, 60);
        $q = reportQuery();
        forward($gateway, 'GET', '/reports/invoices', $username, $ip, $q ?: null);

    case 'GET /recurring':
    case 'GET /recurring/summary':
        // Periyodik faturalar: plan listesi + hatırlatma sayısı (entegrasyonun kendi deposu; EDM'ye gitmez)
        forward($gateway, 'GET', $route, $username, $ip);

    case 'GET /stockcount/deleted':
        limit('stockcount:' . strtolower($username), 3000, 3600);
        forward($gateway, 'GET', $route, $username, $ip);

    case 'GET /stockcount/find':
        limit('stockfind:' . strtolower($username), 3000, 3600);
        forward($gateway, 'GET', $route, $username, $ip, ['q' => mb_substr((string)($_GET['q'] ?? ''), 0, 100)]);

    case 'GET /stockcount/depots':
    case 'GET /stockcount':
        // Stok sayımı: depolar ve oturum listesi (entegrasyonun kendi deposu + WOLVOX salt okunur)
        forward($gateway, 'GET', $route, $username, $ip);

    case 'POST /stockcount':
        // Yeni sayım oturumu (gövde .NET'te doğrulanır)
        limit('stockcount:' . strtolower($username), 3000, 3600);
        [, $raw] = body();
        forward($gateway, 'POST', $route, $username, $ip, null, $raw);

    case 'POST /recurring':
        // Yeni plan (gövde .NET'te doğrulanır)
        limit('recurring:' . strtolower($username), 120, 3600);
        [, $raw] = body();
        forward($gateway, 'POST', $route, $username, $ip, null, $raw);

    case 'POST /parse':
        limit('ai:' . strtolower($username), 20, 60);
        [, $raw] = body();
        forward($gateway, 'POST', $route, $username, $ip, null, $raw);

    case 'POST /incoming/pdfs':
        // Toplu PDF: seçilen gelen faturaların PDF'leri (istek başına en çok 10; tarayıcı parçalara bölüp tek ZIP yapar; yalnızca okuma).
        // Tek PDF ucundan (dakikada 20) ayrı sınır: 143 fatura ≈ 15 istek. Gövde (kimlik listesi) .NET'te doğrulanır.
        limit('pdfbatch:' . strtolower($username), 40, 60);
        [, $raw] = body();
        forward($gateway, 'POST', $route, $username, $ip, null, $raw);

    case 'POST /incoming/purchase-preview':
        // Gelen e-fatura → alış faturası önizlemesi (EDM'den okur; yazım yok)
        limit('ai:' . strtolower($username), 20, 60);
        [, $raw] = body();
        forward($gateway, 'POST', $route, $username, $ip, null, $raw);

    case 'POST /incoming/purchase':
        // "İşle": WOLVOX'a alış faturası (.NET servisinde yazılır; PHP WOLVOX'a bağlanmaz)
        limit('ai:' . strtolower($username), 20, 60);
        limit('purchase:' . strtolower($username), 60, 3600);   // kullanıcı başına saatte 60 alış
        [, $raw] = body();
        forward($gateway, 'POST', $route, $username, $ip, null, $raw);

    case 'POST /preview':
    case 'POST /invoices':
        [, $raw] = body();
        forward($gateway, 'POST', $route, $username, $ip, null, $raw);

    case 'POST /bank/clear':
        // Eşlenmemiş hareket dökümünü temizle (yalnızca Kolay Fatura deposu; WOLVOX'a dokunmaz)
        limit('bank:' . strtolower($username), 2000, 3600);
        forward($gateway, 'POST', $route, $username, $ip, null, '{}');

    case 'GET /documents/price':
        // Teklif / sipariş satırı: stok kartının satış fiyatı 1 (salt okunur). Hangi modülün ucu olduğu `type` ile belli olur
        limit('pricelookup:' . strtolower($username), 3000, 3600);
        forward($gateway, 'GET', $route, $username, $ip, [
            'type' => mb_substr((string)($_GET['type'] ?? ''), 0, 10),
            'code' => mb_substr((string)($_GET['code'] ?? ''), 0, 100),
        ]);

    case 'GET /documents':
        limit('documents:' . strtolower($username), 3000, 3600);
        forward($gateway, 'GET', $route, $username, $ip, [
            'type' => mb_substr((string)($_GET['type'] ?? ''), 0, 10),
            'status' => mb_substr((string)($_GET['status'] ?? ''), 0, 20),
            'q' => mb_substr((string)($_GET['q'] ?? ''), 0, 100),
        ]);

    case 'POST /documents':
        limit('ai:' . strtolower($username), 20, 60);
        limit('documents:' . strtolower($username), 3000, 3600);
        [, $raw] = body();
        forward($gateway, 'POST', $route, $username, $ip, null, $raw);

    case 'GET /bank/accounts':
        // Banka hesapları (WOLVOX, salt okunur) + ekstre IBAN eşlemeleri
        forward($gateway, 'GET', $route, $username, $ip);

    case 'POST /bank/accounts/map':
        limit('bank:' . strtolower($username), 2000, 3600);
        [, $raw] = body();
        forward($gateway, 'POST', $route, $username, $ip, null, $raw);

    case 'GET /bank':
        // Banka modülü: içeri alınmış hareketler ve durum sayıları
        forward($gateway, 'GET', $route, $username, $ip);

    case 'POST /bank/import':
        // Ekstre satırları (en çok 2000; tarayıcıda okunur): içeri al, yinelenenleri atla; WOLVOX'a yazmaz
        limit('ai:' . strtolower($username), 20, 60);
        limit('bankimport:' . strtolower($username), 60, 3600);
        [, $raw] = body(MAX_IMAGE_BODY_BYTES);
        forward($gateway, 'POST', $route, $username, $ip, null, $raw);

    case 'GET /collections':
        // Cari tahsilat / tediye: yazma durumu, kasa adı, son kayıtlar
        forward($gateway, 'GET', $route, $username, $ip);

    case 'POST /collections/preview':
        [, $raw] = body();
        forward($gateway, 'POST', $route, $username, $ip, null, $raw);

    case 'POST /collections':
        // WOLVOX'a işle: yazma; .NET'te istemci kimliği başına bir kez, WriteGuard + WOLVOX_ALLOW_COLLECTION_WRITE
        limit('ai:' . strtolower($username), 20, 60);
        limit('collectcommit:' . strtolower($username), 60, 3600);
        [, $raw] = body();
        forward($gateway, 'POST', $route, $username, $ip, null, $raw);

    case 'POST /cards/customers/preview':
    case 'POST /cards/stocks/preview':
        [, $raw] = body(MAX_IMAGE_BODY_BYTES);   // stok kartı resim (base64) taşıyabilir; .NET tarafı 3 MB'ı doğrular
        forward($gateway, 'POST', $route, $username, $ip, null, $raw);

    case 'POST /cards/stocks/market-paste':
        // Sanal pazar fiyatı: yapıştırılan sayfa metni (en fazla 300.000 karakter) .NET'te ayrıştırılır; dışarıya istek yok
        limit('market:' . strtolower($username), 120, 3600);
        [, $raw] = body(MAX_IMAGE_BODY_BYTES);
        forward($gateway, 'POST', $route, $username, $ip, null, $raw);

    case 'POST /cards/stocks/market-search':
        // Sanal pazar otomatik arama: .NET sunucusu pazar yerini okur; PHP yalnızca aktarır
        limit('market:' . strtolower($username), 200, 3600);
        [, $raw] = body();
        forward($gateway, 'POST', $route, $username, $ip, null, $raw);

    case 'POST /cards/stocks/label':
        // Etiket fotoğrafı (base64 JSON, en fazla ~4 MB): yapay zekâ ile ürün adı/barkod önerisi; WOLVOX'a yazmaz
        limit('ai:' . strtolower($username), 20, 60);
        limit('label:' . strtolower($username), 60, 3600);
        [, $raw] = body(MAX_IMAGE_BODY_BYTES);
        forward($gateway, 'POST', $route, $username, $ip, null, $raw);

    case 'POST /cards/customers':
    case 'POST /cards/stocks':
        limit('card:' . strtolower($username), 30, 3600);   // kart açma: kullanıcı başına saatte 30
        [, $raw] = body(MAX_IMAGE_BODY_BYTES);
        forward($gateway, 'POST', $route, $username, $ip, null, $raw);

    default:
        Http::error('NOT_FOUND', 'Bulunamadı.', 404);
}
