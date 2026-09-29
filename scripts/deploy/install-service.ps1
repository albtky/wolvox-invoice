<#
  WOLVOX Fatura Entegrasyon API'sini Windows servisi olarak kurar. SUNUCUDA, YONETICI olarak calistirin.
  Paket klasorunun (publish ciktisi) icindeki scripts\ klasorunden calistirilir.

  Yapilanlar:
    1) On kontroller: yonetici, ASP.NET Core Runtime 8, hedef .env (API_KEY, yazma bayraklari)
    2) Dosyalari kurulum klasorune kopyalar (mevcut .env / data / logs ASLA ezilmez)
    3) Servisi olusturur: gecikmeli otomatik baslatma, hata olursa yeniden baslatma,
       sanal hesap "NT SERVICE\<servis>" (yonetici yetkisi yok)
    4) Izinler: kurulum klasoru okuma, data\ ve logs\ yazma; .env yalnizca servis + yoneticiler
    5) Servisi baslatir ve /api/health kontrol eder

  Kullanim:
    powershell -ExecutionPolicy Bypass -File scripts\install-service.ps1 [-InstallDir C:\WolvoxInvoiceApi] [-ServiceName WolvoxInvoiceApi]
#>
param(
    [string]$InstallDir = 'C:\WolvoxInvoiceApi',
    [string]$ServiceName = 'WolvoxInvoiceApi'
)
$ErrorActionPreference = 'Stop'
$pkg = Resolve-Path (Join-Path $PSScriptRoot '..')
$exeName = 'Wolvox.Invoice.Api.exe'

function Step($m) { Write-Host "`n== $m" -ForegroundColor Cyan }
function Env-Value($file, $key) {
    $line = Get-Content -LiteralPath $file | Where-Object { $_ -cmatch "^$key=" } | Select-Object -First 1
    if ($line) { ($line -split '=', 2)[1].Trim() } else { $null }
}

Step "On kontroller"
$admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $admin) { throw "Bu betik yonetici olarak calistirilmali." }
if (-not (Test-Path (Join-Path $pkg $exeName))) { throw "Paket klasorunde $exeName yok: $pkg" }
if (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue) { throw "Servis zaten kurulu: $ServiceName (guncelleme icin update-service.ps1)" }
if (Test-Path (Join-Path $pkg 'SELF_CONTAINED.txt')) {
    Write-Host "Paket runtime gomulu (self-contained): .NET kurulumu gerekmiyor."
} else {
    $runtimes = & dotnet --list-runtimes 2>$null
    if (-not ($runtimes -match '^Microsoft\.AspNetCore\.App 8\.')) {
        throw "ASP.NET Core Runtime 8 bulunamadi. Kilavuzdaki 'On kosullar' bolumune bakin (veya runtime gomulu paket kullanin)."
    }
}

Step "Dosyalar kopyalaniyor -> $InstallDir"
New-Item -ItemType Directory -Force $InstallDir, (Join-Path $InstallDir 'data'), (Join-Path $InstallDir 'logs') | Out-Null
Get-ChildItem -LiteralPath $pkg -Force | Where-Object { $_.Name -notin '.env', 'data', 'logs' } |
    ForEach-Object { Copy-Item -LiteralPath $_.FullName -Destination $InstallDir -Recurse -Force }

$envFile = Join-Path $InstallDir '.env'
if (-not (Test-Path $envFile)) {
    Copy-Item (Join-Path $InstallDir '.env.example') $envFile
    Write-Host "`n.env olusturuldu: $envFile" -ForegroundColor Yellow
    Write-Host "Kilavuzdaki '.env ayarlari' bolumune gore doldurun ve betigi TEKRAR calistirin (servis henuz kurulmadi)." -ForegroundColor Yellow
    exit 1
}
$key = Env-Value $envFile 'API_KEY'
if (-not $key -or $key.Length -lt 24) { throw ".env API_KEY bos veya 24 karakterden kisa." }
if ((Env-Value $envFile 'ALLOW_DIRECT_DB_WRITE') -eq 'true' -or (Env-Value $envFile 'DRY_RUN') -eq 'false') {
    Write-Warning ".env yazmaya ACIK (ALLOW_DIRECT_DB_WRITE=true / DRY_RUN=false). Production yazimi henuz onaylanmadi; emin degilseniz kapatin."
}

Step "Servis olusturuluyor: $ServiceName"
$bin = Join-Path $InstallDir $exeName
& sc.exe create $ServiceName binPath= "`"$bin`"" start= delayed-auto DisplayName= "WOLVOX Fatura Entegrasyon API" | Out-Host
if ($LASTEXITCODE -ne 0) { throw "sc create basarisiz ($LASTEXITCODE)." }
& sc.exe description $ServiceName "Kaynak sistemlerden gelen faturalari dogrular ve WOLVOX 9'a yazar (docs\deployment-windows-service.md)." | Out-Null
# Hata olursa: 1 dk, 1 dk, 5 dk sonra yeniden baslat; sayac 1 gunde sifirlanir
& sc.exe failure $ServiceName reset= 86400 actions= restart/60000/restart/60000/restart/300000 | Out-Null
# Sanal servis hesabi (yonetici degil)
& sc.exe config $ServiceName obj= "NT SERVICE\$ServiceName" | Out-Host
if ($LASTEXITCODE -ne 0) { throw "Servis hesabi ayarlanamadi ($LASTEXITCODE)." }

Step "Izinler"
$acct = "NT SERVICE\$ServiceName"
& icacls $InstallDir /grant "${acct}:(OI)(CI)RX" /T /Q | Out-Null
& icacls (Join-Path $InstallDir 'data') /grant "${acct}:(OI)(CI)M" /T /Q | Out-Null
& icacls (Join-Path $InstallDir 'logs') /grant "${acct}:(OI)(CI)M" /T /Q | Out-Null
# .env: devralma kapali; yalnizca SYSTEM, Yoneticiler ve servis hesabi
& icacls $envFile /inheritance:r /grant:r "SYSTEM:F" "*S-1-5-32-544:F" "${acct}:R" /Q | Out-Null

Step "Servis baslatiliyor"
Start-Service -Name $ServiceName
$url = (Env-Value $envFile 'API_URLS'); if (-not $url) { $url = 'http://localhost:5080' }
$url = ($url -split ';')[0].TrimEnd('/')
$ok = $false
for ($i = 0; $i -lt 30; $i++) {
    try { $r = Invoke-WebRequest "$url/api/health" -UseBasicParsing -TimeoutSec 3; Write-Host "health: HTTP $($r.StatusCode) $($r.Content)"; $ok = $true; break }
    catch { if ($_.Exception.Response) { Write-Host "health: HTTP $([int]$_.Exception.Response.StatusCode) (WOLVOX veya depo erisilemiyor olabilir)"; $ok = $true; break } }
    Start-Sleep -Seconds 2
}
if (-not $ok) { Write-Warning "Servis yanit vermedi. Loglar: $(Join-Path $InstallDir 'logs')  Olay Goruntuleyicisi > Uygulama" }
Get-Service -Name $ServiceName | Format-Table Name, Status, StartType -AutoSize
Write-Host "Kurulum tamam. Loglar: $(Join-Path $InstallDir 'logs')"
