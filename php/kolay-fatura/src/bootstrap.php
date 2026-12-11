<?php
declare(strict_types=1);

/*
 * Kolay Fatura (PHP sürümü) — ortak başlangıç.
 * PHP yalnızca ön yüzdür: giriş + 2FA + oturum + sayfalar. Cari/stok arama, mesajdan doldurma, önizleme ve kesme
 * WOLVOX sunucusundaki .NET servisinin PHP geçidinden (/gateway/v1) yapılır; WOLVOX'a ve EDM'ye PHP dokunmaz.
 */

if (PHP_VERSION_ID < 80100) {
    http_response_code(500);
    exit('Kolay Fatura PHP 8.1 veya üstü ister.');
}
foreach (['pdo_sqlite', 'curl', 'mbstring', 'hash'] as $ext) {
    if (!extension_loaded($ext)) {
        http_response_code(500);
        exit("Kolay Fatura için PHP eklentisi gerekli: $ext");
    }
}

const KF_ROOT = __DIR__ . '/..';

require __DIR__ . '/Env.php';
require __DIR__ . '/Config.php';
require __DIR__ . '/Password.php';
require __DIR__ . '/Totp.php';
require __DIR__ . '/UserStore.php';
require __DIR__ . '/QrLogin.php';
require __DIR__ . '/Http.php';
require __DIR__ . '/Session.php';
require __DIR__ . '/Gateway.php';
require __DIR__ . '/WhatsApp.php';
require __DIR__ . '/Mailer.php';
require __DIR__ . '/Secrets.php';
require __DIR__ . '/MailSettings.php';
require __DIR__ . '/Admin.php';
require __DIR__ . '/Page.php';

date_default_timezone_set('Europe/Istanbul');
ini_set('display_errors', '0');
ini_set('log_errors', '1');
mb_internal_encoding('UTF-8');

/** Uygulama ayarları (.env bir kez okunur). Eksik/güvensiz ayarda sayfa açılmaz; ayrıntı yalnızca sunucu günlüğüne. */
function kf_config(): KolayFatura\Config
{
    static $config = null;
    if ($config !== null) {
        return $config;
    }
    try {
        return $config = KolayFatura\Config::fromEnv(KolayFatura\Env::load(KF_ROOT . '/.env'), realpath(KF_ROOT) ?: KF_ROOT);
    } catch (RuntimeException $e) {
        if (PHP_SAPI === 'cli') {
            throw $e;
        }
        error_log('Kolay Fatura yapılandırma hatası: ' . $e->getMessage());
        http_response_code(503);
        header('Content-Type: text/plain; charset=utf-8');
        exit('Kolay Fatura kurulumu tamamlanmamış (kolay-fatura/.env ayarları). Ayrıntı sunucu hata günlüğünde.');
    }
}

function kf_users(): KolayFatura\UserStore
{
    static $store = null;
    return $store ??= KolayFatura\UserStore::open(kf_config()->usersDb);
}

/** .env ayarları + Ayarlar sayfasından kaydedilen posta bilgileri (varsa onlar geçerli): e-posta ile giriş kodu bunu kullanır. */
function kf_mail_config(): KolayFatura\Config
{
    static $config = null;
    return $config ??= KolayFatura\MailSettings::effective(kf_config(), kf_users());
}
