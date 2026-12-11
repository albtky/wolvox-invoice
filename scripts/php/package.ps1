# Kolay Fatura (PHP) paketleme.
#   Varsayılan : publish\kolay-fatura-php.zip (/home/pdgrup'ta doğrudan 'unzip -o' ile açılır)
#                Hiyerarşi: public_html/fatura.prodos.com.tr/ (web arayüzü) + kolay-fatura/ (çekirdek)
#   -Dev       : Şablon ve statik dosyaları php\kolay-fatura altına kopyalar (yerel deneme)
# Arayüz (HTML/CSS/JS/logo) tek kaynaktan: src\Wolvox.Invoice.Api\wwwroot (.NET web arayüzüyle ortak).
# Yollar Linux/cPanel uyumu için kesinlikle '/' (forward slash) ile arşivlenir.
param([switch]$Dev)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$app = Join-Path $repo 'php\kolay-fatura'
$www = Join-Path $repo 'src\Wolvox.Invoice.Api\wwwroot'

function Copy-Ui([string]$templates, [string]$public) {
    New-Item -ItemType Directory -Force $templates | Out-Null
    Copy-Item (Join-Path $www 'index.html'), (Join-Path $www 'login.html'), (Join-Path $www 'qr.html') $templates -Force
    foreach ($d in 'css', 'js', 'img') {
        $target = Join-Path $public $d
        if (Test-Path $target) { Remove-Item $target -Recurse -Force }
        Copy-Item (Join-Path $www $d) $target -Recurse
    }
}

if ($Dev) {
    Copy-Ui (Join-Path $app 'templates') (Join-Path $app 'public')
    Write-Host "Yerel kopya hazır: php\kolay-fatura\templates ve public\{css,js,img} (git dışı)."
    return
}

# Linux uyumlu zip oluşturucu ('/' ayraçlı)
function New-LinuxZip([string]$folder, [string]$zipPath) {
    if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [System.IO.Compression.ZipFile]::Open($zipPath, [System.IO.Compression.ZipArchiveMode]::Create)
    try {
        $files = Get-ChildItem -LiteralPath $folder -Recurse -File -Force
        foreach ($file in $files) {
            $rel = $file.FullName.Substring($folder.Length).TrimStart('\', '/') -replace '\\', '/'
            [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $file.FullName, $rel) | Out-Null
        }
    } finally {
        $archive.Dispose()
    }
}

# 1. Aşama: Temel uygulama ve web dosyalarını hazırla
$stage = Join-Path $repo 'publish\stage-kolay-fatura'
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
$appOut = Join-Path $stage 'kolay-fatura'
$webOut = Join-Path $stage 'web'
New-Item -ItemType Directory -Force $appOut, $webOut, (Join-Path $appOut 'data') | Out-Null

Copy-Item (Join-Path $app 'src'), (Join-Path $app 'bin') $appOut -Recurse
Copy-Item (Join-Path $app '.env.example'), (Join-Path $app '.htaccess'), (Join-Path $app 'README.md') $appOut
Set-Content (Join-Path $appOut 'data\.htaccess') 'Require all denied' -Encoding Ascii
Get-ChildItem (Join-Path $app 'public') -File -Force | Copy-Item -Destination $webOut
Copy-Ui (Join-Path $appOut 'templates') $webOut

# Güvenlik: Gizli/gerçek veri pakete girmemeli
$leak = Get-ChildItem $stage -Recurse -Force -File | Where-Object { $_.Name -eq '.env' -or $_.Extension -in '.db', '.sqlite' -or $_.Name -like 'sess_*' }
if ($leak) { throw "Pakette olmaması gereken dosya: $($leak.FullName -join ', ')" }

# 2. Aşama: /home/pdgrup için ana paket (public_html/fatura.prodos.com.tr yapısı)
$deployOut = Join-Path $repo 'publish\kolay-fatura-deploy'
$deployZip = Join-Path $repo 'publish\kolay-fatura-php.zip'
if (Test-Path $deployOut) { Remove-Item $deployOut -Recurse -Force }
$subdomainWebPath = Join-Path $deployOut 'public_html\fatura.prodos.com.tr'
New-Item -ItemType Directory -Force $subdomainWebPath | Out-Null
Copy-Item (Join-Path $webOut '*') $subdomainWebPath -Recurse
Copy-Item $appOut (Join-Path $deployOut 'kolay-fatura') -Recurse
New-LinuxZip $deployOut $deployZip

# 3. Aşama: Doğrudan subdomain klasörünün içine açmak isteyenler için alternatif zip
$subOut = Join-Path $repo 'publish\kolay-fatura-subdomain'
$subZip = Join-Path $repo 'publish\kolay-fatura-subdomain-only.zip'
if (Test-Path $subOut) { Remove-Item $subOut -Recurse -Force }
Copy-Item $webOut $subOut -Recurse
Copy-Item $appOut (Join-Path $subOut 'kolay-fatura') -Recurse
New-LinuxZip $subOut $subZip

# Geçici derleme klasörlerini temizle
Remove-Item $stage, $deployOut, $subOut -Recurse -Force -ErrorAction SilentlyContinue

Write-Host "=========================================================================="
Write-Host "ANA PAKET: $deployZip"
Write-Host "  -> /home/pdgrup dizininde doğrudan 'unzip -o kolay-fatura-php.zip' ile açılır."
Write-Host "  -> public_html/fatura.prodos.com.tr/ ve kolay-fatura/ tam yerlerine yazılır."
Write-Host "ALTERNATİF: $subZip (Doğrudan subdomain klasörü içine açılan)"
Write-Host "=========================================================================="
