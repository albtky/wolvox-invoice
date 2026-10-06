<?php
declare(strict_types=1);

// Kolay Fatura: 4 adımlı sihirbaz (oturum yoksa giriş sayfası).
require __DIR__ . '/_bootstrap.php';

use KolayFatura\Http;
use KolayFatura\Page;
use KolayFatura\Session;

$config = kf_config();
if (Http::httpsRequiredButMissing($config)) {
    Http::redirect('https://' . Http::host() . ($_SERVER['REQUEST_URI'] ?? '/'));
}
Http::securityHeaders($config, false);
Session::start($config);
if (Session::user($config, kf_users()) === null) {
    Http::redirect('login.php');
}
Page::render('index.html');
