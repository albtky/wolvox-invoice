<#
  Kurulu servisi yeni paketle gunceller. SUNUCUDA, YONETICI olarak, YENI paketin scripts\ klasorunden calistirin.

  Yapilanlar: servisi durdur -> mevcut surumu yedekle (_backup\<zaman>) -> yeni dosyalari kopyala
  (.env, data\, logs\ ASLA ezilmez) -> baslat -> /api/health; basarisizsa yedekten GERI DONER.
  Guncellemeden once data\submissions.db de yedeklenir.

  Kullanim:
    powershell -ExecutionPolicy Bypass -File scripts\update-service.ps1 [-InstallDir C:\WolvoxInvoiceApi] [-ServiceName WolvoxInvoiceApi]
#>
param(
    [string]$InstallDir = 'C:\WolvoxInvoiceApi',
    [string]$ServiceName = 'WolvoxInvoiceApi'
)
$ErrorActionPreference = 'Stop'
$pkg = Resolve-Path (Join-Path $PSScriptRoot '..')
$keep = '.env', 'data', 'logs', '_backup'

function Health($envFile) {
    $line = Get-Content -LiteralPath $envFile | Where-Object { $_ -cmatch '^API_URLS=' } | Select-Object -First 1
    $url = if ($line) { (($line -split '=', 2)[1] -split ';')[0].Trim().TrimEnd('/') } else { 'http://localhost:5080' }
    # 0.0.0.0 / + / * / [::] dinleme adresidir, baglanilacak adres degil: saglik denetimi localhost'a gider (yanlis "yanit vermedi" ve eski surume donusu onler)
    $url = $url -replace '//(0\.0\.0\.0|\+|\*|\[::\])(?=[:/]|$)', '//localhost'
    for ($i = 0; $i -lt 30; $i++) {
        try { $r = Invoke-WebRequest "$url/api/health" -UseBasicParsing -TimeoutSec 3; return "HTTP $($r.StatusCode) $($r.Content)" }
        catch { if ($_.Exception.Response) { return "HTTP $([int]$_.Exception.Response.StatusCode)" } }
        Start-Sleep -Seconds 2
    }
    return $null
}

$admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $admin) { throw "Bu betik yonetici olarak calistirilmali." }
if (-not (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue)) { throw "Servis kurulu degil: $ServiceName (install-service.ps1)" }

$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$backup = Join-Path $InstallDir "_backup\$stamp"
Write-Host "== Servis durduruluyor"
# Servis durdurma istegine zamaninda yanit vermezse (Stop-Service "stop failed") bekle, olmazsa sureci kapat
try { Stop-Service -Name $ServiceName -Force -ErrorAction Stop } catch { Write-Warning "Stop-Service: $($_.Exception.Message)" }
for ($i = 0; $i -lt 15 -and (Get-Service -Name $ServiceName).Status -ne 'Stopped'; $i++) { Start-Sleep -Seconds 2 }
if ((Get-Service -Name $ServiceName).Status -ne 'Stopped') {
    $svcPid = (Get-CimInstance Win32_Service -Filter "Name='$ServiceName'").ProcessId
    if ($svcPid -gt 0) { Write-Warning "Servis durmadi; surec kapatiliyor (PID $svcPid)"; Stop-Process -Id $svcPid -Force }
    Start-Sleep -Seconds 3
}
if ((Get-Service -Name $ServiceName).Status -ne 'Stopped') { throw "Servis durdurulamadi; dosyalara dokunulmadi." }
# Servis disinda kurulum klasorunden calisan surec (elle acilmis exe, kapanmakta olan eski surec) exe'yi kilitler (2026-10-10)
$stray = Get-Process -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith($InstallDir + '\', [StringComparison]::OrdinalIgnoreCase) }
foreach ($p in $stray) { Write-Warning "Kurulum klasorunden calisan surec kapatiliyor: $($p.ProcessName) (PID $($p.Id))"; Stop-Process -Id $p.Id -Force }
Start-Sleep -Seconds 2

Write-Host "== Yedek: $backup"
New-Item -ItemType Directory -Force $backup | Out-Null
Get-ChildItem -LiteralPath $InstallDir -Force | Where-Object { $_.Name -notin $keep } |
    ForEach-Object { Copy-Item -LiteralPath $_.FullName -Destination $backup -Recurse -Force }
$db = Join-Path $InstallDir 'data\submissions.db'
if (Test-Path $db) { Copy-Item $db (Join-Path $backup 'submissions.db') }

Write-Host "== Yeni surum kopyalaniyor"
# Gecici kilit (antivirus taramasi, kapanan surecin acik tutamaci) icin tekrar dene (2026-10-12: exe "baska bir islem tarafindan kullaniliyor" hatasi)
function Copy-Retry([string]$Source, [string]$Destination) {
    for ($a = 1; $a -le 10; $a++) {
        try { Copy-Item -LiteralPath $Source -Destination $Destination -Recurse -Force -ErrorAction Stop; return }
        catch {
            if ($a -eq 10) { throw }
            Write-Warning "Kopyalama denemesi $a/10 basarisiz ($(($_.Exception.Message -split "`n")[0])); 5 sn sonra tekrar"
            Start-Sleep -Seconds 5
        }
    }
}
# Kopyalama hatasi (kilitli dosya vb.) betigi durdurursa servis kapali ve surumler karisik kalir → yakala, geri don (2026-10-10)
$copied = $true
try {
    Get-ChildItem -LiteralPath $pkg -Force | Where-Object { $_.Name -notin $keep } |
        ForEach-Object { Copy-Retry $_.FullName $InstallDir }
} catch { Write-Warning "Kopyalama: $($_.Exception.Message)"; $copied = $false }

$h = $null
if ($copied) {
    Write-Host "== Baslatiliyor"
    # Baslamazsa Start-Service hata firlatir: yakalanmazsa asagidaki geri donus hic calismaz
    try { Start-Service -Name $ServiceName -ErrorAction Stop; $h = Health (Join-Path $InstallDir '.env') }
    catch { Write-Warning "Start-Service: $($_.Exception.Message)"; $h = $null }
}
if ($h) {
    Write-Host "health: $h"
    $ver = Join-Path $InstallDir 'VERSION.txt'
    if (Test-Path -LiteralPath $ver) { Write-Host ("Kurulu surum: " + (Get-Content -LiteralPath $ver -TotalCount 1)) }
    Write-Host "Guncelleme tamam. Yedek: $backup"
    exit 0
}

Write-Warning "Servis yanit vermedi -> ESKI SURUME DONULUYOR"
Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
Start-Sleep -Seconds 2
Get-ChildItem -LiteralPath $backup -Force | Where-Object { $_.Name -ne 'submissions.db' } |
    ForEach-Object { Copy-Retry $_.FullName $InstallDir }
try { Start-Service -Name $ServiceName -ErrorAction Stop; $h2 = Health (Join-Path $InstallDir '.env') }
catch { $h2 = "baslamadi: $($_.Exception.Message) (Olay Goruntuleyicisi / .\Wolvox.Invoice.Api.exe ile hatayi gorun)" }
Write-Host "Geri donus sonrasi health: $h2"
throw "Guncelleme basarisiz; eski surume donuldu. Loglar: $(Join-Path $InstallDir 'logs')"
