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
use KolayFatura\Mailer;
use KolayFatura\WhatsApp;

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
// Ayarlar'dan Authenticator kurulumu (Admin::totp): doğrulayan kodun adımı saklanır → aynı kod girişte yeniden kullanılamaz, sonraki kod geçer
$enroll = UserStore::openInMemory();
$enroll->create('yenikullanici', null, 'Uzun-ve-guclu-sifre-42', null, 'yeni@ornek.com');
$newSecret = Totp::newSecret();
$enrollStep = Totp::verify($newSecret, Totp::code(Totp::base32Decode($newSecret), Totp::stepAt($now)), $now, 0);
$enroll->setTotp('yenikullanici', $newSecret, (int)$enrollStep);
$enrolled = $enroll->find('yenikullanici');
check('Kurulum: anahtar yazıldı, adım saklandı', $enrolled['totp_secret'] === $newSecret && (int)$enrolled['totp_last_step'] === Totp::stepAt($now));
check('Kurulum: doğrulayan kod girişte yeniden kullanılamaz',
    $enroll->login('yenikullanici', 'Uzun-ve-guclu-sifre-42', Totp::code(Totp::base32Decode($newSecret), Totp::stepAt($now)), true, $reason, $now) === null && $reason === 'BAD_CODE');
check('Kurulum: sonraki kod geçer',
    $enroll->login('yenikullanici', 'Uzun-ve-guclu-sifre-42', Totp::code(Totp::base32Decode($newSecret), Totp::stepAt($now) + 1), true, $reason, $now + 30) !== null);
$store->setActive('muhasebe', false);
check('Pasif kullanıcı giremez', $store->login('muhasebe', 'Baska-guclu-sifre-77', null, false, $reason, $now + 2000) === null && $reason === 'INACTIVE');
$store->audit('muhasebe', 'login', 'OK', null, '127.0.0.1');
check('İşlem kaydı', $store->recent('login', 5)[0]['result'] === 'OK');

// ---- Şirket başına ayar uçları (Admin::COMPANY_SCOPED): mali müşavir, şirket bilgileri + logo, modül ayarları ----
$scoped = (new ReflectionClassConstant(\KolayFatura\Admin::class, 'COMPANY_SCOPED'))->getValue();
foreach (['/settings/accountant', '/settings/accountant/delete', '/settings/company-profile', '/settings/company-profile/logo', '/settings/company-profile/logo/delete', '/settings/modules'] as $r) {
    check("Şirket başına ayar ucu tanımlı: $r", isset($scoped[$r]) && is_string($scoped[$r]['audit'] ?? null) && $scoped[$r]['audit'] !== '');
}
check('Okuma (GET) yalnızca bilgi uçlarında açık; logo yükleme / silme ve kaydetmeler POST', $scoped['/settings/modules']['get'] === true && $scoped['/settings/company-profile']['get'] === true
    && $scoped['/settings/company-profile/logo']['get'] === false && $scoped['/settings/company-profile/logo/delete']['get'] === false);
check('Yalnızca logo yükleme ucu büyük gövde ister', array_keys(array_filter($scoped, static fn ($sp) => !empty($sp['large']))) === ['/settings/company-profile/logo']);
check('Logo gövde sınırı 512 KB logonun base64 hâlini (~683 KB) kapsar ve genel sınırdan büyüktür', \KolayFatura\Admin::LARGE_BODY_BYTES >= 700 * 1024 && \KolayFatura\Admin::LARGE_BODY_BYTES > 256 * 1024);

// ---- WhatsApp ile giriş kodu ----
check('WA numara: 0532…', WhatsApp::normalizePhone('0532 123 45 67') === '905321234567');
check('WA numara: 532…', WhatsApp::normalizePhone('532-123-4567') === '905321234567');
check('WA numara: +90 / 0090', WhatsApp::normalizePhone('+90 (532) 123 45 67') === '905321234567' && WhatsApp::normalizePhone('0090 532 123 45 67') === '905321234567');
check('WA numara: eksik hane reddedilir', WhatsApp::normalizePhone('0532 123 45') === null && WhatsApp::normalizePhone('90532123456') === null);
check('WA numara: başka ülke', WhatsApp::normalizePhone('+49 151 23456789') === '4915123456789');
check('WA maske', WhatsApp::mask('905321234567') === '+90 *** *** ** 67');
check('WA mesajı kodu içerir', str_contains(WhatsApp::codeMessage('012345'), '012345'));
$wa = UserStore::openInMemory();
$wa->create('kasa', null, 'Uzun-ve-guclu-sifre-42', Totp::newSecret());
$t = 1_900_000_000;
check('WA: numara yoksa kod yok', $wa->startWhatsappLogin('kasa', 'Uzun-ve-guclu-sifre-42', $reason, $t) === null && $reason === 'NO_WHATSAPP');
check('WA: geçersiz numara tanımlanamaz', throws(fn() => $wa->setWhatsappPhone('kasa', '123')));
$wa->setWhatsappPhone('kasa', '0532 123 45 67');
check('WA: numara normalize saklanır', $wa->find('kasa')['whatsapp_phone'] === '905321234567');
check('WA: yanlış şifreyle kod gönderilmez', $wa->startWhatsappLogin('kasa', 'yanlis-sifre-1234', $reason, $t) === null && $reason === 'BAD_PASSWORD'
    && (int)$wa->find('kasa')['failed_count'] === 1);
check('WA: kullanıcı yoksa', $wa->startWhatsappLogin('yok', 'x', $reason, $t) === null && $reason === 'NO_USER');
$s = $wa->startWhatsappLogin('kasa', 'Uzun-ve-guclu-sifre-42', $reason, $t);
check('WA: kod üretildi (6 hane)', $s !== null && $reason === 'SENT' && preg_match('/^\d{6}$/', $s['code']) === 1 && $s['phone'] === '905321234567');
check('WA: 60 sn dolmadan yeni kod yok', $wa->startWhatsappLogin('kasa', 'Uzun-ve-guclu-sifre-42', $reason, $t + 30) === null && $reason === 'TOO_SOON');
$wrong = $s['code'] === '000000' ? '111111' : '000000';
check('WA: yanlış kod', $wa->login('kasa', 'Uzun-ve-guclu-sifre-42', $wrong, true, $reason, $t + 10, 'whatsapp') === null && $reason === 'BAD_WA_CODE');
check('WA: Authenticator kodu yerine WA kodu geçmez', $wa->login('kasa', 'Uzun-ve-guclu-sifre-42', $s['code'], true, $reason, $t + 10, 'totp') === null && $reason === 'BAD_CODE');
check('WA: yanlış şifre + doğru kod: kod tüketilmez', $wa->login('kasa', 'yanlis-sifre-1234', $s['code'], true, $reason, $t + 10, 'whatsapp') === null
    && $reason === 'BAD_PASSWORD');
$wa->unlock('kasa');
check('WA: doğru kodla giriş', $wa->login('kasa', 'Uzun-ve-guclu-sifre-42', $s['code'], true, $reason, $t + 20, 'whatsapp') !== null && $reason === 'OK');
check('WA: kod ikinci kez kullanılamaz', $wa->login('kasa', 'Uzun-ve-guclu-sifre-42', $s['code'], true, $reason, $t + 25, 'whatsapp') === null && $reason === 'NO_OTP');
$wa->unlock('kasa');
$s2 = $wa->startWhatsappLogin('kasa', 'Uzun-ve-guclu-sifre-42', $reason, $t + 100);
check('WA: 5 dk sonra süresi dolar', $wa->login('kasa', 'Uzun-ve-guclu-sifre-42', $s2['code'], true, $reason, $t + 100 + 301, 'whatsapp') === null && $reason === 'OTP_EXPIRED');
$wa->unlock('kasa');
$s3 = $wa->startWhatsappLogin('kasa', 'Uzun-ve-guclu-sifre-42', $reason, $t + 1000);
$bad = $s3['code'] === '000000' ? '111111' : '000000';
for ($i = 0; $i < UserStore::OTP_MAX_ATTEMPTS; $i++) {
    $wa->login('kasa', 'Uzun-ve-guclu-sifre-42', $bad, true, $reason, $t + 1001, 'whatsapp');
    $wa->unlock('kasa');   // hesap kilidinden bağımsız: kodun kendi deneme sınırı
}
check('WA: 5 yanlış denemeden sonra doğru kod da geçmez', $wa->login('kasa', 'Uzun-ve-guclu-sifre-42', $s3['code'], true, $reason, $t + 1002, 'whatsapp') === null
    && $reason === 'OTP_EXPIRED');
check('WA: yanlış kodlar hesap kilidini sayar', (function () use ($wa, $t) {
    $wa->unlock('kasa');
    $s = $wa->startWhatsappLogin('kasa', 'Uzun-ve-guclu-sifre-42', $r, $t + 2000);
    for ($i = 0; $i < UserStore::MAX_FAILURES; $i++) {
        $wa->login('kasa', 'Uzun-ve-guclu-sifre-42', '999999' === $s['code'] ? '888888' : '999999', true, $r, $t + 2001, 'whatsapp');
    }
    return str_ends_with((string)$r, '+LOCKED');
})());
$wa->setWhatsappPhone('kasa', null);
check('WA: numara kaldırılır', $wa->find('kasa')['whatsapp_phone'] === null);
check('Ayar: WhatsApp kapalı (varsayılan)', !Config::fromEnv(['GATEWAY_URL' => 'https://s.ornek.test', 'GATEWAY_API_KEY' => str_repeat('k', 40)], '/app')->whatsappEnabled());
$waEnv = ['GATEWAY_URL' => 'https://s.ornek.test', 'GATEWAY_API_KEY' => str_repeat('k', 40), 'WHATSAPP_API_URL' => 'https://wp.ornek.test/api/external/send',
    'WHATSAPP_API_TOKEN' => str_repeat('t', 20), 'WHATSAPP_DEVICE_ID' => '1'];
check('Ayar: WhatsApp açık', Config::fromEnv($waEnv, '/app')->whatsappEnabled() && Config::fromEnv($waEnv, '/app')->whatsappDeviceId === 1);
check('Ayar: WhatsApp http reddedilir', throws(fn() => Config::fromEnv(['WHATSAPP_API_URL' => 'http://wp.ornek.test/x'] + $waEnv, '/app')));
check('Ayar: WhatsApp token zorunlu', throws(fn() => Config::fromEnv(['WHATSAPP_API_TOKEN' => ''] + $waEnv, '/app')));
check('Ayar: WhatsApp cihaz zorunlu', throws(fn() => Config::fromEnv(['WHATSAPP_DEVICE_ID' => ''] + $waEnv, '/app')));

// ---- E-posta ile giriş kodu ----
check('E-posta: normalize', Mailer::normalizeEmail('  Ad.Soyad@Firma.COM ') === 'ad.soyad@firma.com');
check('E-posta: geçersiz reddedilir', Mailer::normalizeEmail('yok') === null && Mailer::normalizeEmail("a@b.com\r\nBcc: x@y.z") === null
    && Mailer::normalizeEmail('a b@c.com') === null);
check('E-posta: maske', Mailer::mask('emrullah@prodos.com.tr') === 'e***h@p***s.com.tr' && Mailer::mask('ab@x.io') === 'a*@x*.io');
[$subj, $txt] = Mailer::codeMessage('012345');
check('E-posta: mesaj kodu içerir', str_contains($subj, '012345') && str_contains($txt, '012345'));
check('E-posta: Türkçe konu kodlanır', Mailer::encodeHeader('Kolay Fatura giriş') === '=?UTF-8?B?' . base64_encode('Kolay Fatura giriş') . '?=' && Mailer::encodeHeader('ASCII') === 'ASCII');
$em = UserStore::openInMemory();
$em->create('kasa', null, 'Uzun-ve-guclu-sifre-42', Totp::newSecret());
check('E-posta: adres yoksa kod yok', $em->startOtpLogin('kasa', 'Uzun-ve-guclu-sifre-42', 'email', $reason, $t) === null && $reason === 'NO_EMAIL');
check('E-posta: geçersiz adres tanımlanamaz', throws(fn() => $em->setEmail('kasa', 'yok')));
$em->setEmail('kasa', 'Kasa@Firma.com');
check('E-posta: adres küçük harfle saklanır', $em->find('kasa')['email'] === 'kasa@firma.com');
check('E-posta: yanlış şifreyle kod gönderilmez', $em->startOtpLogin('kasa', 'yanlis-sifre-1234', 'email', $reason, $t) === null && $reason === 'BAD_PASSWORD');
$em->unlock('kasa');
$es = $em->startOtpLogin('kasa', 'Uzun-ve-guclu-sifre-42', 'email', $reason, $t);
check('E-posta: kod üretildi, hedef adres', $es !== null && $reason === 'SENT' && preg_match('/^\d{6}$/', $es['code']) === 1 && $es['target'] === 'kasa@firma.com');
check('E-posta: WhatsApp numarası yokken WA kodu istenemez', $em->startOtpLogin('kasa', 'Uzun-ve-guclu-sifre-42', 'whatsapp', $reason, $t + 100) === null && $reason === 'NO_WHATSAPP');
check('E-posta: Authenticator yerine e-posta kodu geçmez', $em->login('kasa', 'Uzun-ve-guclu-sifre-42', $es['code'], true, $reason, $t + 10, 'totp') === null);
$em->unlock('kasa');
check('E-posta: doğru kodla giriş', $em->login('kasa', 'Uzun-ve-guclu-sifre-42', $es['code'], true, $reason, $t + 20, 'email') !== null && $reason === 'OK');
check('E-posta: kod ikinci kez kullanılamaz', $em->login('kasa', 'Uzun-ve-guclu-sifre-42', $es['code'], true, $reason, $t + 25, 'email') === null && $reason === 'NO_OTP');
$em->setEmail('kasa', null);
check('E-posta: adres kaldırılır', $em->find('kasa')['email'] === null);
$mailEnv = ['GATEWAY_URL' => 'https://s.ornek.test', 'GATEWAY_API_KEY' => str_repeat('k', 40), 'MAIL_FROM' => 'fatura@prodos.com.tr',
    'MAIL_SMTP_HOST' => 'cp29.hostagen.com', 'MAIL_SMTP_USER' => 'fatura@prodos.com.tr', 'MAIL_SMTP_PASSWORD' => 'gizli-deneme'];
check('Ayar: e-posta kapalı (varsayılan)', !Config::fromEnv(['GATEWAY_URL' => 'https://s.ornek.test', 'GATEWAY_API_KEY' => str_repeat('k', 40)], '/app')->emailEnabled());
$mc = Config::fromEnv($mailEnv, '/app');
check('Ayar: e-posta açık, 465 → ssl', $mc->emailEnabled() && $mc->mailSmtpPort === 465 && $mc->mailSmtpSecure === 'ssl' && $mc->mailFromName === 'Kolay Fatura');
check('Ayar: 587 → tls', Config::fromEnv(['MAIL_SMTP_PORT' => '587'] + $mailEnv, '/app')->mailSmtpSecure === 'tls');
check('Ayar: SMTP şifresi zorunlu', throws(fn() => Config::fromEnv(['MAIL_SMTP_PASSWORD' => ''] + $mailEnv, '/app')));
check('Ayar: SMTP sunucusu zorunlu', throws(fn() => Config::fromEnv(['MAIL_SMTP_HOST' => ''] + $mailEnv, '/app')));
check('Ayar: mail() şifresiz', Config::fromEnv(['MAIL_TRANSPORT' => 'mail', 'MAIL_SMTP_HOST' => '', 'MAIL_SMTP_PASSWORD' => ''] + $mailEnv, '/app')->mailTransport === 'mail');
check('Ayar: geçersiz gönderen', throws(fn() => Config::fromEnv(['MAIL_FROM' => 'fatura'] + $mailEnv, '/app')));
check('Ayar: şifresiz SMTP yalnızca localhost', throws(fn() => Config::fromEnv(['MAIL_SMTP_SECURE' => 'none'] + $mailEnv, '/app'))
    && Config::fromEnv(['MAIL_SMTP_SECURE' => 'none', 'MAIL_SMTP_HOST' => 'localhost'] + $mailEnv, '/app')->mailSmtpSecure === 'none');
$msg = (new Mailer($mc))->buildMessage('kasa@firma.com', 'Kolay Fatura giriş kodu: 012345', "Kod: 012345\r\n");
check('E-posta: ileti başlıkları', str_contains($msg, "From: Kolay Fatura <fatura@prodos.com.tr>\r\n") && str_contains($msg, "To: <kasa@firma.com>\r\n")
    && str_contains($msg, "Content-Transfer-Encoding: base64\r\n") && str_contains($msg, base64_encode("Kod: 012345\r\n")));
// Yerel sahte SMTP sunucusuyla uçtan uca (KF_SMTP_TEST_PORT verildiyse; tests/fake_smtp.py)
if (($port = (int)(getenv('KF_SMTP_TEST_PORT') ?: 0)) > 0) {
    $lc = Config::fromEnv(['MAIL_SMTP_HOST' => '127.0.0.1', 'MAIL_SMTP_PORT' => (string)$port, 'MAIL_SMTP_SECURE' => 'none'] + $mailEnv, '/app');
    $err = (new Mailer($lc))->send('kasa@firma.com', 'Kolay Fatura giriş kodu: 654321', "Kolay Fatura giriş kodunuz: 654321\r\n");
    check('E-posta: sahte SMTP sunucusuna gönderildi', $err === null);
    check('E-posta: yanlış alıcı reddedilir', (new Mailer($lc))->send('kotu@reddet.test', 'x', 'y') === 'SMTP 550 (RCPT TO)');
}

// ---- Ayarlar sayfası: gizli değer şifreleme, posta ayarı birleştirme, yönetici, e-postalı kullanıcı (2026-10-14) ----
use KolayFatura\MailSettings;
use KolayFatura\Secrets;

$secretCfg = Config::fromEnv(['GATEWAY_URL' => 'https://s.ornek.test', 'GATEWAY_API_KEY' => str_repeat('k', 40), 'APP_SECRET' => str_repeat('s', 40),
    'ADMIN_USERS' => ' Ali , veli '], '/app');
$skey = Secrets::key($secretCfg);
check('Sır: anahtar 32 bayt', strlen($skey) === 32);
if (Secrets::available()) {
    $blob = Secrets::encrypt('smtp-sifresi-Ğ', $skey);
    check('Sır: gidiş-dönüş', Secrets::decrypt($blob, $skey) === 'smtp-sifresi-Ğ' && !str_contains($blob, 'smtp'));
    check('Sır: iki şifreleme farklı (rastgele IV)', $blob !== Secrets::encrypt('smtp-sifresi-Ğ', $skey));
    check('Sır: yanlış anahtar çözemez', Secrets::decrypt($blob, str_repeat("\x01", 32)) === null);
    $tampered = substr($blob, 0, -4) . (substr($blob, -4) === 'AAAA' ? 'BBBB' : 'AAAA');
    check('Sır: oynanmış veri çözülmez', Secrets::decrypt($tampered, $skey) === null && Secrets::decrypt('v1:xx', $skey) === null && Secrets::decrypt('düz', $skey) === null);
}
check('Ayar: ADMIN_USERS (boşluk/büyük harf)', $secretCfg->adminUsers === ['ali', 'veli'] && $secretCfg->isAdmin(['username' => 'ALI']) && !$secretCfg->isAdmin(['username' => 'ayse']));
check('Ayar: is_admin sütunu yönetici yapar', $secretCfg->isAdmin(['username' => 'ayse', 'is_admin' => 1]));
check('Ayar: APP_SECRET kısa olamaz', throws(fn() => Config::fromEnv(['GATEWAY_URL' => 'https://s.ornek.test', 'GATEWAY_API_KEY' => str_repeat('k', 40), 'APP_SECRET' => 'kisa'], '/app')));

$ms = UserStore::openInMemory();
check('Ayar sayfası: kayıt yokken .env geçerli', MailSettings::effective($mc, $ms) === $mc && MailSettings::view($mc, $ms)['source'] === 'env');
check('Ayar sayfası: .env de yoksa kaynak yok', MailSettings::view($secretCfg, $ms)['source'] === 'none' && MailSettings::effective($secretCfg, $ms)->emailEnabled() === false);
if (Secrets::available()) {
    $ms->saveSettings(['mail.enabled' => '1', 'mail.transport' => 'smtp', 'mail.from' => 'fatura@yeni.test', 'mail.from_name' => 'Yeni', 'mail.host' => 'mail.yeni.test',
        'mail.port' => '587', 'mail.secure' => 'tls', 'mail.user' => 'fatura@yeni.test', 'mail.password' => Secrets::encrypt('yeni-sifre', $skey)], 'ali');
    $eff = MailSettings::effective($secretCfg, $ms);
    check('Ayar sayfası: kayıtlı değerler .env\'in yerine geçer', $eff->emailEnabled() && $eff->mailFrom === 'fatura@yeni.test' && $eff->mailSmtpHost === 'mail.yeni.test'
        && $eff->mailSmtpPort === 587 && $eff->mailSmtpSecure === 'tls' && $eff->mailSmtpUser === 'fatura@yeni.test' && $eff->mailSmtpPassword === 'yeni-sifre' && $eff->mailFromName === 'Yeni');
    check('Ayar sayfası: geçit/diğer ayarlar korunur', $eff->gatewayUrl === $secretCfg->gatewayUrl && $eff->adminUsers === $secretCfg->adminUsers);
    $view = MailSettings::view($secretCfg, $ms);
    check('Ayar sayfası: görünümde şifre yok, "tanımlı" var', $view['password_set'] === true && !array_key_exists('password', $view) && !str_contains(json_encode($view), 'yeni-sifre'));
    $ms->saveSettings(['mail.enabled' => '0'], 'ali');
    check('Ayar sayfası: kapatınca e-posta kapanır, değerler saklı', !MailSettings::effective($mc, $ms)->emailEnabled() && MailSettings::view($mc, $ms)['host'] === 'mail.yeni.test');
    $ms->saveSettings(['mail.password' => null], 'ali');
    check('Ayar sayfası: null değer anahtarı siler', MailSettings::view($mc, $ms)['password_set'] === false);
}
$okIn = ['from' => 'fatura@prodos.com.tr', 'transport' => 'smtp', 'host' => 'cp29.hostagen.com', 'port' => 465, 'secure' => 'ssl', 'user' => 'fatura@prodos.com.tr', 'password' => 'x'];
check('Posta doğrulama: geçerli', MailSettings::validate($okIn, false) === []);
check('Posta doğrulama: IP adresi reddedilir', MailSettings::validate(['host' => '10.0.0.5'] + $okIn, false) !== []);
check('Posta doğrulama: localhost/noktasız ad reddedilir', MailSettings::validate(['host' => 'localhost'] + $okIn, false) !== []);
check('Posta doğrulama: yalnızca 465/587', MailSettings::validate(['port' => 25] + $okIn, false) !== [] && MailSettings::validate(['port' => 6379] + $okIn, false) !== []
    && MailSettings::validate(['port' => 587, 'secure' => 'tls'] + $okIn, false) === []);
check('Posta doğrulama: şifresiz (none) kabul edilmez', MailSettings::validate(['secure' => 'none'] + $okIn, false) !== []);
check('Posta doğrulama: şifre gerekli, kayıtlı varsa yeter', MailSettings::validate(['password' => ''] + $okIn, false) !== [] && MailSettings::validate(['password' => ''] + $okIn, true) === []);
check('Posta doğrulama: başlık enjeksiyonu', MailSettings::validate(['from_name' => "x\r\nBcc: a@b.c"] + $okIn, false) !== [] && MailSettings::validate(['user' => "a\r\nb"] + $okIn, false) !== []);
check('Posta doğrulama: mail() için sunucu/şifre gerekmez', MailSettings::validate(['transport' => 'mail', 'host' => '', 'user' => '', 'password' => ''] + $okIn, false) === []);

// Yönetici şifre doğrulaması (yanlış şifre kilit sayacına işler) ve e-postalı kullanıcı oluşturma
$au = UserStore::openInMemory();
$adm = $au->create('yonetici', 'Yönetici', 'Uzun-ve-guclu-sifre-42', null, 'Yonetici@Firma.COM', true);
check('Kullanıcı: e-posta küçük harfe, yönetici bayrağı', $adm['email'] === 'yonetici@firma.com' && (int)$adm['is_admin'] === 1);
check('Kullanıcı: geçersiz e-posta reddedilir', throws(fn() => $au->create('kasa', null, 'Uzun-ve-guclu-sifre-42', null, 'yanlis')));
$kasa = $au->create('kasa', 'Kasa', 'Uzun-ve-guclu-sifre-42', null, 'kasa@firma.com');
check('Kullanıcı: yönetici varsayılan değil, 2FA anahtarı yok', (int)$kasa['is_admin'] === 0 && $kasa['totp_secret'] === null);
$tt = 1_800_000_000;
$esx = $au->startOtpLogin('kasa', 'Uzun-ve-guclu-sifre-42', 'email', $reason, $tt);
check('Kullanıcı: Authenticator\'sız kullanıcıya e-posta kodu gider', $esx !== null && $esx['target'] === 'kasa@firma.com');
check('Kullanıcı: e-posta koduyla girer', $au->login('kasa', 'Uzun-ve-guclu-sifre-42', $esx['code'], true, $reason, $tt + 5, 'email') !== null);
check('Yönetici şifresi: doğru', $au->confirmPassword((int)$adm['id'], 'Uzun-ve-guclu-sifre-42', $tt));
check('Yönetici şifresi: yanlış', !$au->confirmPassword((int)$adm['id'], 'yanlis-sifre-12345', $tt));
for ($i = 0; $i < 4; $i++) {
    $au->confirmPassword((int)$adm['id'], 'yanlis-sifre-12345', $tt);
}
check('Yönetici şifresi: 5 yanlışta hesap kilitlenir', !$au->confirmPassword((int)$adm['id'], 'Uzun-ve-guclu-sifre-42', $tt + 1));
check('Yönetici şifresi: kilit süresi sonra açılır', $au->confirmPassword((int)$adm['id'], 'Uzun-ve-guclu-sifre-42', $tt + UserStore::LOCK_SECONDS + 5));
$au->setAdmin('kasa', true);
check('Kullanıcı: yönetici yapılır', (int)$au->find('kasa')['is_admin'] === 1);

// ---- Oturum: otomatik yoklama işlemsizlik süresini uzatmaz ----
$sc = Config::fromEnv(['GATEWAY_URL' => 'http://localhost:9090', 'GATEWAY_API_KEY' => str_repeat('k', 40)], '/app');
$row = $au->find('kasa');
$seen = time() - 100;
$_SESSION = ['uid' => (int)$row['id'], 'stamp' => (string)$row['security_stamp'], 'login_at' => time(), 'seen_at' => $seen];
check('Oturum: yoklama kullanıcıyı tanır, süreyi uzatmaz', \KolayFatura\Session::user($sc, $au, false) !== null && $_SESSION['seen_at'] === $seen);
check('Oturum: kullanıcı isteği süreyi uzatır', \KolayFatura\Session::user($sc, $au) !== null && $_SESSION['seen_at'] > $seen);
$_SESSION['seen_at'] = time() - $sc->sessionMinutes * 60 - 5;
check('Oturum: süresi dolmuşsa yoklama da reddedilir', \KolayFatura\Session::user($sc, $au, false) === null && $_SESSION === []);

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
for ($i = 0; $i < 5; $i++) {
    $store->hit('wa-user:9', 5, 3600, 1_800_000_100);
}
$store->refund('wa-user:9', 3600, 1_800_000_100);
check('Deneme sınırı: geri alınan hak yeniden kullanılır', $store->hit('wa-user:9', 5, 3600, 1_800_000_100)
    && !$store->hit('wa-user:9', 5, 3600, 1_800_000_100));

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

// ---- Çok şirketli çalışma: X-Company başlığı geçide aktarılır ----
check('Şirket kodu biçimi', preg_match(\KolayFatura\Gateway::COMPANY_PATTERN, '007') === 1 && preg_match(\KolayFatura\Gateway::COMPANY_PATTERN, '001') === 1
    && preg_match(\KolayFatura\Gateway::COMPANY_PATTERN, 'A1b2') === 1);
check('Şirket kodu: kural dışı reddedilir', preg_match(\KolayFatura\Gateway::COMPANY_PATTERN, '../x') === 0
    && preg_match(\KolayFatura\Gateway::COMPANY_PATTERN, 'abcdefghi') === 0 && preg_match(\KolayFatura\Gateway::COMPANY_PATTERN, "00\n7") === 0
    && preg_match(\KolayFatura\Gateway::COMPANY_PATTERN, '') === 0);
$port = random_int(20000, 29000);
$proc = proc_open([PHP_BINARY, '-S', "127.0.0.1:$port", __DIR__ . '/gateway_echo.php'], [['pipe', 'r'], ['pipe', 'w'], ['pipe', 'w']], $pipes);
if (is_resource($proc)) {
    for ($i = 0; $i < 30; $i++) {
        $s = @fsockopen('127.0.0.1', $port, $en, $es, 0.2);
        if ($s) { fclose($s); break; }
        usleep(100000);
    }
    $gwEnv = ['GATEWAY_URL' => "http://127.0.0.1:$port", 'GATEWAY_API_KEY' => str_repeat('k', 40)];
    $gcfg = Config::fromEnv($gwEnv, '/app');
    [$st007, $raw007] = (new \KolayFatura\Gateway($gcfg, '007'))->request('GET', '/companies', 'emrullahyz', '203.0.113.7');
    [$stDef, $rawDef] = (new \KolayFatura\Gateway($gcfg))->request('GET', '/config', 'emrullahyz', '203.0.113.7');
    $j007 = json_decode($raw007, true);
    $jDef = json_decode($rawDef, true);
    check('Geçit: X-Company aktarılır', $st007 === 200 && ($j007['company'] ?? null) === '007' && ($j007['gateway_key'] ?? false) === true
        && ($j007['path'] ?? '') === '/gateway/v1/companies');
    check('Geçit: şirket yoksa başlık gitmez (varsayılan şirket)', $stDef === 200 && array_key_exists('company', $jDef ?? []) && $jDef['company'] === null);
    proc_terminate($proc);
    foreach ($pipes as $p) { @fclose($p); }
    proc_close($proc);
} else {
    check('Geçit sınama sunucusu başlatılamadı', false);
}

// ---- kayıtlı fatura taslakları: şirket yalıtımı, yeni sürüm kazanır, silinen geri gelmez ----
$dr = UserStore::openInMemory();
$idA = str_repeat('a', 32);
$idB = str_repeat('b', 32);
$base = ['customer' => ['name' => 'ARCHI Ş'], 'lines' => [['quantity' => 1]], 'estTotal' => 100];
check('Taslak: yeni kayıt yazılır', $dr->saveDraft('default', ['id' => $idA, 'savedAt' => 1000] + $base, 'ali') === true);
check('Taslak: liste kimlik, zaman ve kaydedeni döndürür', ($l = $dr->listDrafts('default')) && count($l) === 1 && $l[0]['id'] === $idA
    && $l[0]['savedAt'] === 1000 && $l[0]['saved_by'] === 'ali' && $l[0]['customer']['name'] === 'ARCHI Ş');
check('Taslak: başka şirket görmez', $dr->listDrafts('007') === []);
check('Taslak: daha yeni sürüm üzerine yazar', $dr->saveDraft('default', ['id' => $idA, 'savedAt' => 2000, 'estTotal' => 250] + $base, 'veli') === true
    && $dr->listDrafts('default')[0]['estTotal'] === 250 && $dr->listDrafts('default')[0]['saved_by'] === 'veli');
check('Taslak: eski sürüm (başka cihazdan geç gelen) ezmez', $dr->saveDraft('default', ['id' => $idA, 'savedAt' => 1500, 'estTotal' => 1] + $base, 'ali') === false
    && $dr->listDrafts('default')[0]['estTotal'] === 250);
check('Taslak: aynı kimlik farklı şirkette ayrı kayıt', $dr->saveDraft('007', ['id' => $idA, 'savedAt' => 10] + $base, 'ali') === true && count($dr->listDrafts('007')) === 1);
$dr->deleteDraft('default', $idA, 'ali');
check('Taslak: silinen listede yok, diğer şirket etkilenmez', $dr->listDrafts('default') === [] && count($dr->listDrafts('007')) === 1);
check('Taslak: silinen kimlik tekrar yazılamaz (cihazdaki eski kopya geri getirmez)', $dr->saveDraft('default', ['id' => $idA, 'savedAt' => 9000] + $base, 'ali') === false
    && $dr->listDrafts('default') === []);
$dr->deleteDraft('default', $idB, 'ali');
check('Taslak: hiç yazılmamış kimlik silinince de engellenir', $dr->saveDraft('default', ['id' => $idB, 'savedAt' => 9000] + $base, 'ali') === false);
check('Taslak: geçersiz kimlik reddedilir', throws(fn () => $dr->saveDraft('default', ['id' => 'x'] + $base, 'ali')) && throws(fn () => $dr->deleteDraft('default', "a'--", 'ali')));
$lim = UserStore::openInMemory();
for ($i = 0; $i < UserStore::DRAFT_LIMIT; $i++) {
    $lim->saveDraft('default', ['id' => sprintf('%032x', $i + 1), 'savedAt' => 1000 + $i] + $base, 'ali');
}
check('Taslak: sınırda yeni kimlik reddedilir, mevcut güncellenir', throws(fn () => $lim->saveDraft('default', ['id' => sprintf('%032x', 99999), 'savedAt' => 5] + $base, 'ali'))
    && $lim->saveDraft('default', ['id' => sprintf('%032x', 1), 'savedAt' => 9999] + $base, 'ali') === true);

// ---- telefonla QR ile giriş: tek kullanımlık, süreli, yoklama sırrına bağlı, yanlış numara iptal eder ----
$qs = UserStore::openInMemory();
$qs->create('telefoncu', 'Telefon Kullanıcı', 'Uzun-ve-guclu-sifre-42', Totp::newSecret());
$qUser = $qs->find('telefoncu');
$q = $qs->qrLogins();
$t0 = 1_800_000_000;
$req = $q->start('10.0.0.5', 'Mozilla/5.0 (Windows NT 10.0) Chrome/130', $t0);
check('QR: belirteç biçimi ve 2 haneli numara', preg_match(\KolayFatura\QrLogin::TOKEN_PATTERN, $req['token']) === 1
    && preg_match('/^\d{2}$/D', $req['code']) === 1 && preg_match(\KolayFatura\QrLogin::ID_PATTERN, $req['id']) === 1);
check('QR: bekliyor', $q->poll($req['id'], $req['poll'], $t0 + 1) === ['status' => 'pending']);
check('QR: yanlış yoklama sırrı oturum alamaz', $q->poll($req['id'], \KolayFatura\QrLogin::randomToken(), $t0 + 1) === ['status' => 'expired']);
$info = $q->info($req['token'], $t0 + 10);
check('QR: bilgi üç farklı numara, biri doğru', $info !== null && count($info['choices']) === 3 && count(array_unique($info['choices'])) === 3
    && in_array($req['code'], $info['choices'], true) && $info['ip'] === '10.0.0.5' && $info['expires_in'] === 110);
check('QR: bilinmeyen / bozuk belirteç', $q->info(\KolayFatura\QrLogin::randomToken(), $t0) === null && $q->info("x' OR 1=1", $t0) === null);
check('QR: süresi dolan istek onaylanamaz', $q->approve($req['token'], $req['code'], $qUser, '10.0.0.9', $t0 + \KolayFatura\QrLogin::QR_TTL_SECONDS + 1) === 'NOT_FOUND');
check('QR: doğru numara onaylar', $q->approve($req['token'], $req['code'], $qUser, '10.0.0.9', $t0 + 20) === 'OK');
check('QR: onaylanan istek ikinci kez onaylanamaz', $q->approve($req['token'], $req['code'], $qUser, '10.0.0.9', $t0 + 21) === 'NOT_FOUND'
    && $q->info($req['token'], $t0 + 21) === null);
$p1 = $q->poll($req['id'], $req['poll'], $t0 + 22);
check('QR: yoklama onayı tüketir (kullanıcı + damga)', $p1['status'] === 'approved' && $p1['user_id'] === (int)$qUser['id'] && $p1['stamp'] === $qUser['security_stamp']);
check('QR: tek kullanımlık (ikinci yoklama oturum açmaz)', $q->poll($req['id'], $req['poll'], $t0 + 23)['status'] === 'expired');
$bad = $q->start('10.0.0.5', 'ua', $t0);
$wrong = (string)(((int)$bad['code'] - 10 + 1) % 90 + 10);
check('QR: yanlış numara isteği iptal eder', $q->approve($bad['token'], $wrong, $qUser, '10.0.0.9', $t0 + 5) === 'BAD_CODE'
    && $q->approve($bad['token'], $bad['code'], $qUser, '10.0.0.9', $t0 + 6) === 'NOT_FOUND'
    && $q->poll($bad['id'], $bad['poll'], $t0 + 7) === ['status' => 'rejected']);
$rej = $q->start('10.0.0.5', 'ua', $t0);
check('QR: telefondan reddedilir', $q->reject($rej['token'], $t0 + 3) && $q->poll($rej['id'], $rej['poll'], $t0 + 4) === ['status' => 'rejected']);
$late = $q->start('10.0.0.5', 'ua', $t0);
$q->approve($late['token'], $late['code'], $qUser, '10.0.0.9', $t0 + 100);
check('QR: onaylanıp geç yoklanan istek oturum açmaz', $q->poll($late['id'], $late['poll'], $t0 + \KolayFatura\QrLogin::QR_TTL_SECONDS
    + \KolayFatura\QrLogin::CONSUME_GRACE_SECONDS + 1)['status'] === 'expired');
$exp = $q->start('10.0.0.5', 'ua', $t0);
check('QR: süresi dolan bekleyen istek', $q->poll($exp['id'], $exp['poll'], $t0 + \KolayFatura\QrLogin::QR_TTL_SECONDS + 1)['status'] === 'expired');
$old = $q->start('10.0.0.5', 'ua', $t0);
$q->start('10.0.0.5', 'ua', $t0 + 2 * 3600);
check('QR: eski istekler temizlenir', $q->poll($old['id'], $old['poll'], $t0 + 2 * 3600)['status'] === 'expired');
check('Ayar: QR ile giriş varsayılan açık, QR_LOGIN=false kapatır',
    Config::fromEnv(['GATEWAY_URL' => 'https://s.ornek.test', 'GATEWAY_API_KEY' => str_repeat('k', 40)], '/app')->qrLogin === true
    && Config::fromEnv(['GATEWAY_URL' => 'https://s.ornek.test', 'GATEWAY_API_KEY' => str_repeat('k', 40), 'QR_LOGIN' => 'false'], '/app')->qrLogin === false);
check('Sayfa adresleri: QR onay sayfası', Page::withAddresses('<meta name="kf-qr" content="">') === '<meta name="kf-qr" content="qr.php">');

echo "Başarılı: $passed, Başarısız: $failed", PHP_EOL;
exit($failed === 0 ? 0 : 1);
