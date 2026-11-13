<?php
declare(strict_types=1);

// Web kökündeki sayfaların ortak girişi. Uygulama klasörü (kolay-fatura: src, .env, data) web kökünün DIŞINDA olmalı.
// Aranan yerler: depo düzeni (kolay-fatura/public), cPanel düzeni (~/public_html + ~/kolay-fatura),
// alt klasör (~/public_html/fatura + ~/kolay-fatura).
if (count(get_included_files()) === 1) {
    http_response_code(404);
    exit;
}

(static function (): void {
    $candidates = [
        __DIR__ . '/kolay-fatura',
        dirname(__DIR__),
        dirname(__DIR__) . '/kolay-fatura',
        dirname(__DIR__, 2) . '/kolay-fatura'
    ];
    foreach ($candidates as $dir) {
        if (is_file($dir . '/src/bootstrap.php')) {
            $root = realpath($dir);
            $docRoot = realpath((string)($_SERVER['DOCUMENT_ROOT'] ?? ''));
            // Web kökü içindeyse en azından .htaccess ile dış erişime kapalı olduğunu doğrula
            if ($root !== false && $docRoot !== false && $docRoot !== '' && str_starts_with($root . DIRECTORY_SEPARATOR, $docRoot . DIRECTORY_SEPARATOR)) {
                if (!is_file($root . '/.htaccess')) {
                    http_response_code(500);
                    exit('Güvenlik: kolay-fatura klasörü web kökü içinde ve korumasız. .htaccess ekleyin ya da web kökünün dışına taşıyın.');
                }
            }
            require $dir . '/src/bootstrap.php';
            return;
        }
    }
    http_response_code(500);
    exit('Kolay Fatura uygulama klasörü bulunamadı (kolay-fatura/src/bootstrap.php).');
})();
