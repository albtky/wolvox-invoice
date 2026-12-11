<?php
declare(strict_types=1);

// Telefonla QR ile giriş: bilgisayardaki giriş ekranının QR kodu bu adrese (qr.php?t=…) götürür. Telefonda oturum açıksa onay
// ekranı (templates/qr.html) gösterilir; değilse önce giriş, sonra tekrar bu sayfa (login.php?qr=…). Onay api.php'dedir.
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
if (!$config->qrLogin) {
    Http::redirect('index.php');
}
Session::start($config);
$token = (string)($_GET['t'] ?? '');
if (preg_match(QrLogin::TOKEN_PATTERN, $token) !== 1) {
    $token = '';
}
if (Session::user($config, kf_users()) === null) {
    Http::redirect('login.php' . ($token !== '' ? '?qr=' . $token : ''));
}
Page::render('qr.html');
