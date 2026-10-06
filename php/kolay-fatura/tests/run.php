<?php
declare(strict_types=1);

/*
 * Kolay Fatura (PHP) testleri — bağımlılıksız: php tests/run.php
 * .NET ile uyum (şifre biçimi, TOTP, tablo yapısı), giriş/kilit akışı, deneme sınırı, ayar denetimi, sayfa adresleri.
 */

require __DIR__ . '/../src/bootstrap.php';

use KolayFatura\Config;
use KolayFatura\Env;
use KolayFatura\Page;
use KolayFatura\Password;
use KolayFatura\Totp;
use KolayFatura\UserStore;

$passed = 0;
$failed = 0;

function check(string $name, bool $ok): void
{
    global $passed, $failed;
    if ($ok) {
        $passed++;
    } else {
        $failed++;
        fwrite(STDERR, "BAŞARISIZ: $name" . PHP_EOL);
    }
}

function throws(callable $fn): bool
{
    try {
        $fn();
        return false;
    } catch (Throwable) {
        return true;
    }
}

// ---- TOTP (RFC 6238 Ek B, SHA1, 8 hanenin son 6'sı) — .NET testleriyle aynı vektörler ----
$rfcKey = '12345678901234567890';
foreach ([59 => '287082', 1111111109 => '081804', 1234567890 => '005924', 2000000000 => '279037'] as $t => $expected) {
    check("TOTP RFC $t", Totp::code($rfcKey, Totp::stepAt($t)) === $expected);
}
$secret = Totp::base32Encode($rfcKey);
check('Base32 gidiş-dönüş', Totp::base32Decode($secret) === $rfcKey);
check('Base32 bilinen değer', $secret === 'GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ');
$step = Totp::verify($secret, '081804', 1111111109, 0);
check('TOTP doğrulama', $step === intdiv(1111111109, 30));
check('TOTP aynı kod ikinci kez geçmez', Totp::verify($secret, '081804', 1111111109, (int)$step) === null);
check('TOTP yanlış kod', Totp::verify($secret, '000000', 1111111109, 0) === null);
check('TOTP kısa kod', Totp::verify($secret, '12345', 1111111109, 0) === null);
check('TOTP ±1 adım', Totp::verify($secret, '081804', 1111111109 + 30, 0) !== null && Totp::verify($secret, '081804', 1111111109 + 60, 0) === null);
check('otpauth adresi', str_starts_with(Totp::provisioningUri('PRODOS Kolay Fatura', 'ali', 'ABC'), 'otpauth://totp/PRODOS%20Kolay%20Fatura:ali?secret=ABC&issuer=PRODOS%20Kolay%20Fatura'));

// ---- Şifre: .NET PasswordHasher ile aynı biçim (sabit vektör .NET testinde de var) ----
check('Şifre: .NET özeti doğrulanır', Password::verify('Deneme-Sifre-2026!',
    'pbkdf2-sha256$10000$AQIDBAUGBwgJCgsMDQ4PEA==$XPr+SNLCXfvMD5TccqrGiIS5s1VLbWRBwf5ADLQZcQI='));
check('Şifre: büyük/küçük harf', !Password::verify('deneme-Sifre-2026!',
    'pbkdf2-sha256$10000$AQIDBAUGBwgJCgsMDQ4PEA==$XPr+SNLCXfvMD5TccqrGiIS5s1VLbWRBwf5ADLQZcQI='));
check('Şifre: düşük iterasyon reddedilir', !Password::verify('x', 'pbkdf2-sha256$1000$AQID$AQID'));
check('Şifre: bozuk biçim', !Password::verify('x', 'bcrypt$abc'));
$h = Password::hash('Uzun-ve-guclu-sifre-42');
check('Şifre: yeni özet 600000 iterasyon', str_starts_with($h, 'pbkdf2-sha256$600000$'));
check('Şifre: yeni özet doğrulanır', Password::verify('Uzun-ve-guclu-sifre-42', $h));
check('Şifre: tuzlu', $h !== Password::hash('Uzun-ve-guclu-sifre-42'));
check('Şifre kuralı: kısa', Password::weakness('kisa', 'ali') !== null);
check('Şifre kuralı: kullanıcı adı', Password::weakness('ali-uzun-sifre-123', 'ali') !== null);
check('Şifre kuralı: tekrarlı', Password::weakness('aaaaaaaaaaaaab', 'ali') !== null);
check('Şifre kuralı: uygun (Türkçe harf)', Password::weakness('Güçlü-şifre-İstanbul-9', 'ali') === null);

// ---- Kullanıcı deposu: giriş, kilit, damga ----
$store = UserStore::openInMemory();
$totpSecret = Totp::newSecret();
$store->create('muhasebe', 'Muhasebe', 'Uzun-ve-guclu-sifre-42', $totpSecret);
check('Kullanıcı adı kuralı', UserStore::usernameProblem('a b') !== null && UserStore::usernameProblem('ali.veli') === null);
check('Aynı ad (büyük harf) eklenemez', throws(fn() => $store->create('MUHASEBE', null, 'Uzun-ve-guclu-sifre-42', null)));
$now = 1_800_000_000;
$code = Totp::code(Totp::base32Decode($totpSecret), Totp::stepAt($now));
$reason = null;
check('Giriş: kullanıcı yok', $store->login('yok', 'x', null, true, $reason, $now) === null && $reason === 'NO_USER');
check('Giriş: yanlış şifre', $store->login('muhasebe', 'yanlis-sifre-1234', $code, true, $reason, $now) === null && $reason === 'BAD_PASSWORD');
check('Giriş: kod yok', $store->login('muhasebe', 'Uzun-ve-guclu-sifre-42', null, true, $reason, $now) === null && $reason === 'BAD_CODE');
$stampBefore = $store->find('muhasebe')['security_stamp'];
$u = $store->login('Muhasebe', 'Uzun-ve-guclu-sifre-42', $code, true, $reason, $now);
check('Giriş: başarılı (büyük/küçük harf duyarsız ad)', $u !== null && $reason === 'OK' && (int)$u['failed_count'] === 0);
check('Giriş: aynı kod tekrar kullanılamaz', $store->login('muhasebe', 'Uzun-ve-guclu-sifre-42', $code, true, $reason, $now) === null && $reason === 'BAD_CODE');
for ($i = 0; $i < 4; $i++) {
    $store->login('muhasebe', 'yanlis-sifre-1234', null, true, $reason, $now);
}
check('5 hatada kilit', str_ends_with((string)$reason, '+LOCKED'));
$nextCode = Totp::code(Totp::base32Decode($totpSecret), Totp::stepAt($now) + 1);
check('Kilitliyken doğru bilgiyle de giremez', $store->login('muhasebe', 'Uzun-ve-guclu-sifre-42', $nextCode, true, $reason, $now + 30) === null && $reason === 'LOCKED');
check('Kilit 15 dk sonra açılır', $store->login('muhasebe', 'Uzun-ve-guclu-sifre-42',
    Totp::code(Totp::base32Decode($totpSecret), Totp::stepAt($now + 901)), true, $reason, $now + 901) !== null);
$store->setPassword('muhasebe', 'Baska-guclu-sifre-77');
check('Şifre değişince damga yenilenir', $store->find('muhasebe')['security_stamp'] !== $stampBefore);
$store->setActive('muhasebe', false);
check('Pasif kullanıcı giremez', $store->login('muhasebe', 'Baska-guclu-sifre-77', null, false, $reason, $now + 2000) === null && $reason === 'INACTIVE');
$store->audit('muhasebe', 'login', 'OK', null, '127.0.0.1');
check('İşlem kaydı', $store->recent('login', 5)[0]['result'] === 'OK');

// ---- .NET zaman biçimi ----
check('Zaman: .NET 7 hane kesir okunur', UserStore::parseTime('2026-10-03T14:22:11.1234567+03:00') === 1791026531);
check('Zaman: yazılan biçim geri okunur', UserStore::parseTime(UserStore::formatTime(1791026531)) === 1791026531);

// ---- Deneme sınırı ----
$ok = 0;
for ($i = 0; $i < 12; $i++) {
    $ok += $store->hit('login:1.2.3.4', 10, 300, 1_800_000_100) ? 1 : 0;
}
check('Deneme sınırı: pencerede 10', $ok === 10);
check('Deneme sınırı: yeni pencere', $store->hit('login:1.2.3.4', 10, 300, 1_800_000_100 + 300));
check('Deneme sınırı: anahtar ayrı', $store->hit('login:5.6.7.8', 10, 300, 1_800_000_100));

// ---- .env ve ayar denetimi ----
$env = Env::parse("\xEF\xBB\xBF# yorum\nGATEWAY_URL=\"https://servis.ornek.test:9443/\"\nGATEWAY_API_KEY=" . str_repeat('k', 40) . "\nlower=1\nBOS=\n");
check('.env: BOM, tırnak, yorum', $env['GATEWAY_URL'] === 'https://servis.ornek.test:9443/' && !isset($env['lower']) && $env['BOS'] === '');
$cfg = Config::fromEnv($env, '/app');
check('Ayar: sondaki / atılır', $cfg->gatewayUrl === 'https://servis.ornek.test:9443');
check('Ayar: varsayılanlar', $cfg->requireTotp && $cfg->requireHttps && $cfg->sessionMinutes === 30 && $cfg->usersDb === '/app/data/users.db');
check('Ayar: dışarıya http reddedilir', throws(fn() => Config::fromEnv(['GATEWAY_URL' => 'http://servis.ornek.test:9090', 'GATEWAY_API_KEY' => str_repeat('k', 40)], '/app')));
check('Ayar: localhost http olur', !throws(fn() => Config::fromEnv(['GATEWAY_URL' => 'http://localhost:9090', 'GATEWAY_API_KEY' => str_repeat('k', 40)], '/app')));
check('Ayar: kısa anahtar', throws(fn() => Config::fromEnv(['GATEWAY_URL' => 'https://servis.ornek.test', 'GATEWAY_API_KEY' => 'kisa'], '/app')));
check('Ayar: adreste kimlik bilgisi', throws(fn() => Config::fromEnv(['GATEWAY_URL' => 'https://u:p@servis.ornek.test', 'GATEWAY_API_KEY' => str_repeat('k', 40)], '/app')));
check('Ayar: CDN IP başlığı', Config::fromEnv($env + ['CLIENT_IP_HEADER' => 'CF-Connecting-IP'], '/app')->clientIpHeader === 'HTTP_CF_CONNECTING_IP');
check('Ayar: Cloudflare service token ikisi birlikte', throws(fn() => Config::fromEnv($env + ['CF_ACCESS_CLIENT_ID' => 'abc.access'], '/app')));
$cf = Config::fromEnv($env + ['CF_ACCESS_CLIENT_ID' => 'abc.access', 'CF_ACCESS_CLIENT_SECRET' => 'gizli'], '/app');
check('Ayar: Cloudflare service token', $cf->cfAccessClientId === 'abc.access' && $cf->cfAccessClientSecret === 'gizli' && $cfg->cfAccessClientId === null);
check('Ayar: CLI için denetimsiz', Config::fromEnv([], '/app', validate: false)->usersDb === '/app/data/users.db');

// ---- Sayfa adresleri (.NET HTML'i → PHP) ----
$html = '<meta name="kf-api" content="web/api"><meta name="kf-login" content="login.html"><meta name="kf-home" content="./">';
check('Sayfa adresleri değişir', Page::withAddresses($html)
    === '<meta name="kf-api" content="api.php?r="><meta name="kf-login" content="login.php"><meta name="kf-home" content="index.php">');
$tpl = KF_ROOT . '/templates/index.html';
if (is_file($tpl)) {
    $page = Page::withAddresses((string)file_get_contents($tpl));
    check('Şablon: PHP adresleri', str_contains($page, 'content="api.php?r="') && str_contains($page, 'content="login.php"'));
    check('Şablon: mutlak yol yok', !preg_match('/(href|src)="\//', $page));
}

echo "Başarılı: $passed, Başarısız: $failed", PHP_EOL;
exit($failed === 0 ? 0 : 1);
