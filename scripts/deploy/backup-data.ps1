<#
  Gunluk veri yedegi (SUNUCUDA, YONETICI / SYSTEM olarak).

  Neden: data\submissions.db ayni faturanin iki kez kesilmesini engelleyen esas kaynak (EDM UUID'leri, Faturalar sayfasi)
  ve yeniden uretilemez; data\web.db "kim kesti" denetim kaydi. SQLite WAL modunda calisiyor: servis acikken duz kopya
  tutarsiz olabilir -> servis kisa sure durdurulur, dosyalar kopyalanir, servis baslatilip /api/health denetlenir.

  Yedeklenen: data\submissions*.db* (her sirket: 001 submissions.db, 007 submissions-007.db), data\web.db*, data\keys\, config\ (firma, XSLT, KAMU IBAN)
  Yedeklenmeyen: .env (gizli degerler; asil kopyalari parola yoneticisinde - docs\git-disi-dosyalar.md)
  Hedef: <BackupDir>\<yyyyMMdd-HHmm>\ ; KeepDays gunden eski yedek klasorleri silinir (yalnizca bu adla olusturulanlar).
  Istege bagli -CopyTo: ikinci bir yere (baska disk / ag paylasimi) de kopyalanir; ayni diskteki yedek disk arizasina karsi korumaz.
  Gunluk: <BackupDir>\yedek.log

  Kullanim:
    Zamanlanmis gorevi kur (her gun 03:00, SYSTEM):
      powershell -ExecutionPolicy Bypass -File C:\WolvoxInvoiceApi\scripts\backup-data.ps1 -Install [-At 03:00] [-CopyTo \\nas\yedek\wolvox]
    Elle yedek:
      powershell -ExecutionPolicy Bypass -File C:\WolvoxInvoiceApi\scripts\backup-data.ps1
#>
param(
    [string]$InstallDir = 'C:\WolvoxInvoiceApi',
    [string]$ServiceName = 'WolvoxInvoiceApi',
    [string]$BackupDir = 'C:\WolvoxYedek',
    [int]$KeepDays = 30,
    [string]$CopyTo = '',
    [switch]$Install,
    [string]$At = '03:00',
    [string]$TaskName = 'WolvoxInvoiceApi Gunluk Yedek',
    [switch]$NoServiceStop   # yalnizca deneme: servis durdurulmaz (yedek tutarsiz olabilir)
)
$ErrorActionPreference = 'Stop'

$admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $admin) { throw "Bu betik yonetici olarak calistirilmali." }

# ---- zamanlanmis gorevi kur ----
if ($Install) {
    $script = $MyInvocation.MyCommand.Path
    $arg = "-NoProfile -ExecutionPolicy Bypass -File `"$script`" -InstallDir `"$InstallDir`" -ServiceName `"$ServiceName`" -BackupDir `"$BackupDir`" -KeepDays $KeepDays"
    if ($CopyTo) { $arg += " -CopyTo `"$CopyTo`"" }
    $action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument $arg
    $trigger = New-ScheduledTaskTrigger -Daily -At $At
    $settings = New-ScheduledTaskSettingsSet -StartWhenAvailable -ExecutionTimeLimit (New-TimeSpan -Minutes 30)
    Register-ScheduledTask -TaskName $TaskName -Action $action -Trigger $trigger -Settings $settings -User 'SYSTEM' -RunLevel Highest -Force | Out-Null
    Write-Host "Zamanlanmis gorev kuruldu: '$TaskName' her gun $At (SYSTEM). Hedef: $BackupDir$(if ($CopyTo) { " + $CopyTo" })"
    Write-Host "Hemen denemek icin: Start-ScheduledTask -TaskName '$TaskName'  (sonuc: $BackupDir\yedek.log)"
    exit 0
}

# ---- yedek ----
New-Item -ItemType Directory -Force $BackupDir | Out-Null
# Yedek klasoru yalnizca SYSTEM ve Yoneticiler (KAMU IBAN, kullanici sifre ozetleri, veri koruma anahtari)
& icacls $BackupDir /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' | Out-Null
$log = Join-Path $BackupDir 'yedek.log'
function Log($m) { $line = "$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss') $m"; Add-Content -LiteralPath $log -Value $line -Encoding UTF8; Write-Host $line }

function Health {
    $envFile = Join-Path $InstallDir '.env'
    $line = if (Test-Path -LiteralPath $envFile) { Get-Content -LiteralPath $envFile | Where-Object { $_ -cmatch '^API_URLS=' } | Select-Object -First 1 }
    $url = if ($line) { (($line -split '=', 2)[1] -split ';')[0].Trim().TrimEnd('/') } else { 'http://localhost:5080' }
    for ($i = 0; $i -lt 30; $i++) {
        try { $r = Invoke-WebRequest "$url/api/health" -UseBasicParsing -TimeoutSec 3; return "HTTP $($r.StatusCode)" }
        catch { if ($_.Exception.Response) { return "HTTP $([int]$_.Exception.Response.StatusCode)" } }
        Start-Sleep -Seconds 2
    }
    return $null
}

function Stop-Svc {
    try { Stop-Service -Name $ServiceName -Force -ErrorAction Stop } catch { Log "UYARI Stop-Service: $($_.Exception.Message)" }
    for ($i = 0; $i -lt 15 -and (Get-Service -Name $ServiceName).Status -ne 'Stopped'; $i++) { Start-Sleep -Seconds 2 }
    if ((Get-Service -Name $ServiceName).Status -ne 'Stopped') {
        $svcPid = (Get-CimInstance Win32_Service -Filter "Name='$ServiceName'").ProcessId
        if ($svcPid -gt 0) { Log "UYARI servis durmadi; surec kapatiliyor (PID $svcPid)"; Stop-Process -Id $svcPid -Force }
        Start-Sleep -Seconds 3
    }
    return (Get-Service -Name $ServiceName).Status -eq 'Stopped'
}

$stamp = Get-Date -Format 'yyyyMMdd-HHmm'
$target = Join-Path $BackupDir $stamp
$data = Join-Path $InstallDir 'data'
$failed = $false
Log "== Yedek basliyor -> $target"

$stopped = $false
if (-not $NoServiceStop) {
    if (-not (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue)) { Log "HATA servis yok: $ServiceName"; exit 1 }
    $stopped = Stop-Svc
    if (-not $stopped) { Log "HATA servis durdurulamadi; yedek alinmadi (servis calismaya devam ediyor)"; exit 1 }
}
try {
    New-Item -ItemType Directory -Force (Join-Path $target 'data') | Out-Null
    # Her sirketin islem kaydi: submissions.db (001) ve submissions-<kod>.db (007 vb.); WAL/SHM yan dosyalari dahil
    $files = Get-ChildItem -LiteralPath $data -File | Where-Object { $_.Name -like 'submissions*.db*' -or $_.Name -like 'web.db*' }
    foreach ($f in $files) { Copy-Item -LiteralPath $f.FullName -Destination (Join-Path $target 'data') }
    if (Test-Path (Join-Path $data 'keys')) { Copy-Item -LiteralPath (Join-Path $data 'keys') -Destination (Join-Path $target 'data') -Recurse }
    if (Test-Path (Join-Path $InstallDir 'config')) { Copy-Item -LiteralPath (Join-Path $InstallDir 'config') -Destination $target -Recurse }
    # Dogrulama: ana dosyalar var ve boyutlari ayni
    $mainDbs = @(Get-ChildItem -LiteralPath $data -File | Where-Object { $_.Name -like 'submissions*.db' -or $_.Name -eq 'web.db' } | ForEach-Object { $_.Name })
    foreach ($name in $mainDbs) {
        $src = Join-Path $data $name; $dst = Join-Path $target "data\$name"
        if (Test-Path -LiteralPath $src) {
            if (-not (Test-Path -LiteralPath $dst) -or (Get-Item -LiteralPath $src).Length -ne (Get-Item -LiteralPath $dst).Length) { throw "$name kopyasi dogrulanamadi" }
        }
    }
    Log "Kopyalandi: $($files.Count) veri dosyasi ($($mainDbs -join ', '))"
} catch {
    $failed = $true
    Log "HATA kopyalama: $($_.Exception.Message)"
} finally {
    if ($stopped) {
        try { Start-Service -Name $ServiceName -ErrorAction Stop } catch { Log "UYARI Start-Service: $($_.Exception.Message); tekrar deneniyor"; Start-Sleep -Seconds 5; try { Start-Service -Name $ServiceName } catch { } }
        $h = Health
        if ($h) { Log "Servis basladi: health $h" } else { $failed = $true; Log "HATA servis yanit vermiyor! Elle kontrol edin: Get-Service $ServiceName" }
    }
}

# Ikinci konum
if (-not $failed -and $CopyTo) {
    try {
        $dst2 = Join-Path $CopyTo $stamp
        New-Item -ItemType Directory -Force $dst2 | Out-Null
        Copy-Item -Path (Join-Path $target '*') -Destination $dst2 -Recurse -Force
        Log "Ikinci konuma kopyalandi: $dst2"
    } catch { $failed = $true; Log "HATA ikinci konum ($CopyTo): $($_.Exception.Message)" }
}

# Eski yedekleri temizle (yalnizca yyyyMMdd-HHmm adli klasorler)
foreach ($root in @($BackupDir) + @($(if ($CopyTo) { $CopyTo }))) {
    if (-not $root -or -not (Test-Path -LiteralPath $root)) { continue }
    Get-ChildItem -LiteralPath $root -Directory | Where-Object { $_.Name -cmatch '^\d{8}-\d{4}$' -and $_.CreationTime -lt (Get-Date).AddDays(-$KeepDays) } |
        ForEach-Object { Remove-Item -LiteralPath $_.FullName -Recurse -Force; Log "Eski yedek silindi: $($_.FullName)" }
}

if ($failed) { Log "== Yedek BASARISIZ"; exit 1 }
Log "== Yedek tamam: $target"
exit 0
