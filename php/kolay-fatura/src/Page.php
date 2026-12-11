<?php
declare(strict_types=1);

namespace KolayFatura;

/**
 * Sayfalar .NET web arayüzüyle ortak HTML'den (src/Wolvox.Invoice.Api/wwwroot → templates/, paketleme betiği kopyalar).
 * Yalnızca sunucu adresleri (<meta name="kf-*">) PHP'ye göre değiştirilir; tasarım ve JS tek kaynaktan gelir.
 */
final class Page
{
    /** @var array<string, string> */
    public const ADDRESSES = ['kf-api' => 'api.php?r=', 'kf-login' => 'login.php', 'kf-home' => 'index.php', 'kf-qr' => 'qr.php'];

    public static function render(string $template): never
    {
        $path = KF_ROOT . '/templates/' . $template;
        if (!is_file($path)) {
            http_response_code(500);
            exit('Sayfa şablonu yok: templates/' . $template . ' (scripts/php/package.ps1 ile paketleyin).');
        }
        header('Content-Type: text/html; charset=utf-8');
        echo self::withAddresses((string)file_get_contents($path));
        exit;
    }

    public static function withAddresses(string $html): string
    {
        foreach (self::ADDRESSES as $name => $value) {
            $html = preg_replace(
                '/(<meta\s+name="' . preg_quote($name, '/') . '"\s+content=")[^"]*(")/',
                '${1}' . htmlspecialchars($value, ENT_QUOTES) . '${2}',
                $html,
            ) ?? $html;
        }
        return $html;
    }
}
