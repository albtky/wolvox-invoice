<?php
declare(strict_types=1);

// Giriş sayfası (oturum açıksa sihirbaza).
require __DIR__ . '/_bootstrap.php';

use KolayFatura\Http;
use KolayFatura\Page;
use KolayFatura\QrLogin;
use KolayFatura\Session;

$config = kf_config();
if (Http::httpsRequiredButMissing($config)) {
    Http::redirect('https://' . Http::host() . ($_SERVER['REQUEST_URI'] ?? '/'));
}
Http::securityHeaders($config, false);
Session::start($config);
if (Session::user($config, kf_users()) !== null) {
    // Telefonla QR girişinden gelindiyse (login.php?qr=…) onay ekranına dön
    $qr = (string)($_GET['qr'] ?? '');
    Http::redirect($config->qrLogin && preg_match(QrLogin::TOKEN_PATTERN, $qr) === 1 ? 'qr.php?t=' . $qr : 'index.php');
}
Page::render('login.html');
