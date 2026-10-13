<?php
declare(strict_types=1);

/*
 * Kolay Fatura (PHP) kullanıcıları — .NET `web-user` komutunun eşi (aynı veritabanı biçimi).
 *   php bin/kf-user.php list
 *   php bin/kf-user.php add muhasebe --name "Muhasebe" [--email ad@firma.com] [--admin] [--no-2fa] [--secret-file anahtar.txt]
 *   php bin/kf-user.php admin muhasebe [--remove]       (Ayarlar sayfası yetkisi)
 *   php bin/kf-user.php password|disable|enable|unlock|reset-2fa muhasebe
 *   php bin/kf-user.php whatsapp muhasebe 05321234567   (giriş kodu WhatsApp'a; --remove ile kaldırılır)
 *   php bin/kf-user.php email muhasebe muhasebe@firma.com (giriş kodu e-postaya; --remove ile kaldırılır)
 *   php bin/kf-user.php audit [--action login|logout] [--limit 20]
 * Şifre komut satırından alınmaz: ekrandan gizli (ya da yönlendirilmiş girdiden) okunur.
 * İki adımlı doğrulama anahtarı yalnızca bir kez gösterilir (--secret-file: ekrana değil dosyaya).
 */

if (PHP_SAPI !== 'cli') {
    http_response_code(404);
    exit;
}
require __DIR__ . '/../src/bootstrap.php';

use KolayFatura\Config;
use KolayFatura\Env;
use KolayFatura\Mailer;
use KolayFatura\Password;
use KolayFatura\Totp;
use KolayFatura\UserStore;
use KolayFatura\WhatsApp;

ini_set('display_errors', 'stderr');

/** Kullanıcı işlemleri geçit ayarı (GATEWAY_*) olmadan da yapılabilsin: .env denetimsiz okunur. */
function cli_config(): Config
{
    static $config = null;
    return $config ??= Config::fromEnv(Env::load(KF_ROOT . '/.env'), realpath(KF_ROOT) ?: KF_ROOT, validate: false);
}

function option(array $args, string $name): ?string
{
    $i = array_search($name, $args, true);
    return $i !== false && isset($args[$i + 1]) ? $args[$i + 1] : null;
}

function readHidden(string $prompt): string
{
    fwrite(STDOUT, $prompt);
    $tty = DIRECTORY_SEPARATOR === '/' && function_exists('shell_exec') && stream_isatty(STDIN);
    if ($tty) {
        shell_exec('stty -echo');
    }
    $line = fgets(STDIN);   // Windows'ta gizleme yok: şifre ekranda görünür (sunucudaki Linux terminalinde gizlidir)
    if ($tty) {
        shell_exec('stty echo');
    }
    fwrite(STDOUT, PHP_EOL);
    return rtrim((string)$line, "\r\n");
}

function readNewPassword(string $user): string
{
    if (!stream_isatty(STDIN)) {
        // Yönlendirilmiş girdi (betik): BOM atılır (yoksa şifrenin başına görünmez karakter girer)
        return preg_replace('/^\xEF\xBB\xBF/', '', rtrim((string)fgets(STDIN), "\r\n")) ?? '';
    }
    $first = readHidden("'$user' için yeni şifre (en az " . Password::MIN_LENGTH . ' karakter): ');
    if (readHidden('Şifre (tekrar): ') !== $first) {
        throw new InvalidArgumentException('Şifreler aynı değil.');
    }
    return $first;
}

function showTotp(array $args, string $user, string $secret): void
{
    $uri = Totp::provisioningUri(cli_config()->totpIssuer, $user, $secret);
    if (($file = option($args, '--secret-file')) !== null) {
        file_put_contents($file, $secret . PHP_EOL . $uri . PHP_EOL);
        @chmod($file, 0600);
        echo "İki adımlı doğrulama anahtarı dosyaya yazıldı: $file (Authenticator'a ekledikten sonra silin)." . PHP_EOL;
        return;
    }
    echo PHP_EOL, "İki adımlı doğrulama — Google/Microsoft Authenticator'da 'Kurulum anahtarı gir' ile ekleyin (yalnızca bir kez gösterilir):", PHP_EOL;
    echo "  Hesap  : $user", PHP_EOL;
    echo '  Anahtar: ', implode(' ', str_split($secret, 4)), PHP_EOL;
    echo '  Tür    : Zamana dayalı (TOTP), 6 hane, 30 sn', PHP_EOL;
    echo "  Adres  : $uri", PHP_EOL;
}

$args = array_slice($argv, 1);
$sub = $args[0] ?? 'list';
$name = isset($args[1]) && !str_starts_with($args[1], '--') ? $args[1] : null;
$operator = get_current_user() ?: 'cli';

try {
    $store = UserStore::open(cli_config()->usersDb);
    if ($sub === 'audit') {
        foreach ($store->recent(option($args, '--action') ?? 'login', (int)(option($args, '--limit') ?? 20)) as $a) {
            $at = date('d.m.Y H:i:s', UserStore::parseTime($a['ts']) ?? 0);
            printf("%s  %-20s %-20s %s %s%s", $at, $a['username'] ?? '', $a['result'], $a['ip'] ?? '', $a['detail'] ?? '', PHP_EOL);
        }
        exit(0);
    }
    if ($sub !== 'list' && $name === null) {
        fwrite(STDERR, "kf-user $sub <kullanıcı adı>" . PHP_EOL);
        exit(2);
    }
    switch ($sub) {
        case 'list':
            $users = $store->list();
            if (!$users) {
                echo 'Kullanıcı yok. Eklemek için: php bin/kf-user.php add muhasebe --name "Muhasebe"', PHP_EOL;
            }
            foreach ($users as $u) {
                $locked = UserStore::parseTime($u['locked_until']);
                $last = UserStore::parseTime($u['last_login_at']);
                $wa = $u['whatsapp_phone'] ?? null;
                $em = $u['email'] ?? null;
                printf("%-20s %-24s %-6s 2FA:%-4s WhatsApp:%-18s E-posta:%-22s kilit:%-6s son giriş:%s%s", $u['username'], $u['display_name'] ?? '',
                    (int)$u['active'] === 1 ? 'aktif' : 'PASİF', $u['totp_secret'] === null ? 'yok' : 'var',
                    $wa ? WhatsApp::mask((string)$wa) : 'yok', $em ? Mailer::mask((string)$em) : 'yok',
                    $locked !== null && $locked > time() ? date('H:i', $locked) : '-', $last !== null ? date('d.m.Y H:i', $last) : '-', PHP_EOL);
            }
            exit(0);
        case 'add':
            if (($problem = UserStore::usernameProblem($name)) !== null) {
                throw new InvalidArgumentException($problem);
            }
            if ($store->find($name) !== null) {
                throw new RuntimeException("'$name' zaten var.");
            }
            $secret = in_array('--no-2fa', $args, true) ? null : Totp::newSecret();
            $store->create($name, option($args, '--name'), readNewPassword($name), $secret, option($args, '--email'), in_array('--admin', $args, true));
            $store->audit($operator, 'user_add', 'OK', null, null, $name);
            echo "Kullanıcı eklendi: $name", PHP_EOL;
            if ($secret !== null) {
                showTotp($args, $name, $secret);
            } else {
                echo 'UYARI: iki adımlı doğrulama yok; REQUIRE_2FA=true iken bu kullanıcı giriş yapamaz.', PHP_EOL;
            }
            exit(0);
        case 'password':
            $store->setPassword($name, readNewPassword($name));
            $store->audit($operator, 'user_password', 'OK', null, null, $name);
            echo 'Şifre değişti; açık oturumlar kapandı.', PHP_EOL;
            exit(0);
        case 'disable':
        case 'enable':
            $store->setActive($name, $sub === 'enable');
            $store->audit($operator, 'user_' . $sub, 'OK', null, null, $name);
            echo $sub === 'enable' ? 'Kullanıcı aktif.' : 'Kullanıcı pasif; açık oturumları kapandı.', PHP_EOL;
            exit(0);
        case 'unlock':
            $store->unlock($name);
            echo 'Kilit kaldırıldı.', PHP_EOL;
            exit(0);
        case 'whatsapp':
            // php bin/kf-user.php whatsapp muhasebe 05321234567   |   ... whatsapp muhasebe --remove
            $raw = $args[2] ?? null;
            if ($raw === null) {
                throw new InvalidArgumentException('Numara ya da --remove gerekli: kf-user whatsapp ' . $name . ' 05321234567');
            }
            $store->setWhatsappPhone($name, $raw === '--remove' ? null : $raw);
            $store->audit($operator, 'user_whatsapp', 'OK', null, null, $name);
            echo $raw === '--remove' ? 'WhatsApp numarası kaldırıldı.' : 'WhatsApp numarası tanımlandı: ' . WhatsApp::mask((string)WhatsApp::normalizePhone($raw)),
                '; açık oturumlar kapandı.', PHP_EOL;
            exit(0);
        case 'email':
            // php bin/kf-user.php email muhasebe muhasebe@firma.com   |   ... email muhasebe --remove
            $raw = $args[2] ?? null;
            if ($raw === null) {
                throw new InvalidArgumentException('Adres ya da --remove gerekli: kf-user email ' . $name . ' muhasebe@firma.com');
            }
            $store->setEmail($name, $raw === '--remove' ? null : $raw);
            $store->audit($operator, 'user_email', 'OK', null, null, $name);
            echo $raw === '--remove' ? 'E-posta adresi kaldırıldı.' : 'E-posta adresi tanımlandı: ' . Mailer::mask((string)Mailer::normalizeEmail($raw)),
                '; açık oturumlar kapandı.', PHP_EOL;
            exit(0);
        case 'admin':
            // php bin/kf-user.php admin muhasebe   |   ... admin muhasebe --remove   (Ayarlar sayfası yetkisi; ADMIN_USERS .env'den de verilebilir)
            $store->setAdmin($name, !in_array('--remove', $args, true));
            $store->audit($operator, 'user_admin', 'OK', null, null, $name);
            echo in_array('--remove', $args, true) ? 'Yönetici yetkisi kaldırıldı.' : 'Yönetici yapıldı.', ' Açık oturumlar kapandı.', PHP_EOL;
            exit(0);
        case 'reset-2fa':
            $secret = Totp::newSecret();
            $store->setTotp($name, $secret);
            $store->audit($operator, 'user_reset_2fa', 'OK', null, null, $name);
            echo 'Yeni iki adımlı doğrulama anahtarı oluşturuldu; eskisi geçersiz.', PHP_EOL;
            showTotp($args, $name, $secret);
            exit(0);
        default:
            fwrite(STDERR, "Bilinmeyen alt komut: $sub" . PHP_EOL);
            exit(2);
    }
} catch (InvalidArgumentException | RuntimeException $e) {
    fwrite(STDERR, 'HATA: ' . $e->getMessage() . PHP_EOL);
    exit(1);
}
