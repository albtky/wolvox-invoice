# Kolay Fatura (PHP) paketleme.
#   Varsayilan : publish\kolay-fatura-php\ (kolay-fatura = uygulama, web kokunun DISINA; public_html = web koku) + .zip
#   -Dev       : sablon ve statik dosyalari php\kolay-fatura altina kopyalar (yerel deneme: php -S localhost:8080 -t public)
# Arayuz (HTML/CSS/JS/logo) tek kaynaktan: src\Wolvox.Invoice.Api\wwwroot (.NET web arayuzuyle ortak).
# Paket .env, kullanici veritabani ya da oturum dosyasi icermez.
param([switch]$Dev)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$app = Join-Path $repo 'php\kolay-fatura'
$www = Join-Path $repo 'src\Wolvox.Invoice.Api\wwwroot'

function Copy-Ui([string]$templates, [string]$public) {
    New-Item -ItemType Directory -Force $templates | Out-Null
    Copy-Item (Join-Path $www 'index.html'), (Join-Path $www 'login.html') $templates -Force
    foreach ($d in 'css', 'js', 'img') {
        $target = Join-Path $public $d
        if (Test-Path $target) { Remove-Item $target -Recurse -Force }
        Copy-Item (Join-Path $www $d) $target -Recurse
    }
}

if ($Dev) {
    Copy-Ui (Join-Path $app 'templates') (Join-Path $app 'public')
    Write-Host "Yerel kopya hazir: php\kolay-fatura\templates ve public\{css,js,img} (git disi)."
    return
}

$out = Join-Path $repo 'publish\kolay-fatura-php'
$zip = "$out.zip"
if (Test-Path $out) { Remove-Item $out -Recurse -Force }
if (Test-Path $zip) { Remove-Item $zip -Force }
$appOut = Join-Path $out 'kolay-fatura'
$pubOut = Join-Path $out 'public_html'
New-Item -ItemType Directory -Force $appOut, $pubOut, (Join-Path $appOut 'data') | Out-Null

Copy-Item (Join-Path $app 'src'), (Join-Path $app 'bin') $appOut -Recurse
Copy-Item (Join-Path $app '.env.example'), (Join-Path $app '.htaccess'), (Join-Path $app 'README.md') $appOut
Set-Content (Join-Path $appOut 'data\.htaccess') 'Require all denied' -Encoding Ascii
# Web koku: yalnizca giris dosyalari (+ .htaccess); gelistirme kopyalari (css/js/img) asagida wwwroot'tan
Get-ChildItem (Join-Path $app 'public') -File -Force | Copy-Item -Destination $pubOut
Copy-Ui (Join-Path $appOut 'templates') $pubOut

# Gizli dosya paketlenmesin
$leak = Get-ChildItem $out -Recurse -Force -File | Where-Object { $_.Name -eq '.env' -or $_.Extension -in '.db', '.sqlite' -or $_.Name -like 'sess_*' }
if ($leak) { throw "Pakette olmamasi gereken dosya: $($leak.FullName -join ', ')" }

Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory($out, $zip)   # gizli dosyalar (.htaccess) dahil
Write-Host "Paket: $out"
Write-Host "Zip  : $zip"
Write-Host "Kurulum: php\kolay-fatura\README.md"
