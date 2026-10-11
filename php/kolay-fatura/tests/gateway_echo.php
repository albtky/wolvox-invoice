<?php
// Test yardımcısı (php -S yönlendiricisi): gelen istekteki geçit başlıklarını JSON olarak yansıtır. Gerçek servise bağlanmaz.
header('Content-Type: application/json');
echo json_encode([
    'company' => $_SERVER['HTTP_X_COMPANY'] ?? null,
    'gateway_key' => isset($_SERVER['HTTP_X_GATEWAY_KEY']),
    'web_user' => $_SERVER['HTTP_X_WEB_USER'] ?? null,
    'path' => parse_url($_SERVER['REQUEST_URI'] ?? '', PHP_URL_PATH),
]);
