<#
  Gunluk veri yedegi (SUNUCUDA, YONETICI / SYSTEM olarak).

  Neden: data\submissions.db ayni faturanin iki kez kesilmesini engelleyen esas kaynak (EDM UUID'leri, Faturalar sayfasi)
  ve yeniden uretilemez; data\web.db "kim kesti" denetim kaydi. SQLite WAL modunda calisiyor: servis acikken duz kopya
  tutarsiz olabilir -> servis kisa sure durdurulur, dosyalar kopyalanir, servis baslatilip /api/health denetlenir.

  Yedeklenen (TUM SIRKETLER, TUM MODULLER):
    data\ klasorunun TAMAMI: her sirketin islem kaydi (001 submissions.db, 007 submissions-007.db, ... + WAL/SHM; icinde fatura kayitlari,
         siparis/teklif, banka hareketleri, tahsilat, sayim, periyodik planlar, kart eslemeleri), web.db (kullanicilar + denetim), keys\ ve ileride eklenen her dosya
    config\ (varsayilan sirket: firma bilgisi, XSLT, KAMU IBAN, yazma profilleri: fatura/tahsilat/sayim/banka sifir profilleri)
    companies\<kod>\config\ (diger sirketler: satici bilgisi, XSLT, yazma profilleri); companies\*\docs (ham musteri verisi) haric
    .env'de SUBMISSION_DB_PATH / WEB_USERS_DB ile data\ DISINA yonlendirilmis veritabani dosyalari (extra\ altina)
    Her yedekte yedek-ozeti.txt: sirketler, dosya listesi ve boyutlari.
  Yedeklenmeyen: .env (gizli degerler; asil kopyalari parola yoneticisinde - docs\git-disi-dosyalar.md). Istenirse -IncludeEnv ile .env de
                 yedege eklenir (yedek klasoru yalnizca SYSTEM ve Yoneticilere aciktir; yine de gizli deger icerir, yedegi korunakli tutun).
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
    [switch]$IncludeEnv,     # .env'yi de yedege ekle (varsayilan kapali: gizli degerler)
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
    if ($IncludeEnv) { $arg += " -IncludeEnv" }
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
    $targetData = Join-Path $target 'data'
    New-Item -ItemType Directory -Force $targetData | Out-Null

    # 1) data\ klasorunun tamami: tum sirketlerin islem kayitlari (submissions*.db + WAL/SHM), web.db, keys\ ve sonradan eklenen her dosya
    if (Test-Path -LiteralPath $data) { Copy-Item -Path (Join-Path $data '*') -Destination $targetData -Recurse -Force }

    # 2) config\ (varsayilan sirket) ve companies\ (diger sirketlerin config\ klasoru; docs\ = ham musteri verisi haric)
    if (Test-Path (Join-Path $InstallDir 'config')) { Copy-Item -LiteralPath (Join-Path $InstallDir 'config') -Destination $target -Recurse -Force }
    $companiesDir = Join-Path $InstallDir 'companies'
    if (Test-Path -LiteralPath $companiesDir) {
        & robocopy $companiesDir (Join-Path $target 'companies') /E /XD docs /NFL /NDL /NJH /NJS /NP | Out-Null
        if ($LASTEXITCODE -ge 8) { throw "companies\ kopyalanamadi (robocopy $LASTEXITCODE)" }
    }

    # 3) .env ile data\ disina yonlendirilmis veritabanlari (SUBMISSION_DB_PATH, COMPANY_<kod>_SUBMISSION_DB_PATH, WEB_USERS_DB); degerler yol, gizli degil
    $extra = @()
    $envFile = Join-Path $InstallDir '.env'
    $companies = '001'
    if (Test-Path -LiteralPath $envFile) {
        foreach ($l in (Get-Content -LiteralPath $envFile -Encoding UTF8)) {
            if ($l -cmatch '^COMPANIES=(.*)$') { $companies = $Matches[1].Trim() }
            if ($l -cmatch '^(COMPANY_[A-Za-z0-9]+_)?(SUBMISSION_DB_PATH|WEB_USERS_DB)=(.+)$') {
                $pth = $Matches[3].Trim().Trim('"')
                if (-not [IO.Path]::IsPathRooted($pth)) { $pth = Join-Path $InstallDir $pth }
                $pth = [IO.Path]::GetFullPath($pth)
                if ($pth.StartsWith([IO.Path]::GetFullPath($data), [StringComparison]::OrdinalIgnoreCase)) { continue }   # data\ icinde: zaten yedekte
                foreach ($suffix in '', '-wal', '-shm') {
                    if (Test-Path -LiteralPath ($pth + $suffix)) { $extra += ($pth + $suffix) }
                }
            }
        }
    }
    if ($extra.Count -gt 0) {
        $targetExtra = Join-Path $target 'extra'
        New-Item -ItemType Directory -Force $targetExtra | Out-Null
        foreach ($f in ($extra | Select-Object -Unique)) { Copy-Item -LiteralPath $f -Destination $targetExtra -Force }
    }

    # 4) istege bagli: .env
    if ($IncludeEnv -and (Test-Path -LiteralPath $envFile)) { Copy-Item -LiteralPath $envFile -Destination (Join-Path $target '.env') -Force }

    # Dogrulama: data\ altindaki her dosya yedekte var; ana veritabani dosyalari (*.db) ve anahtarlar ayni boyutta
    $srcFiles = @(); if (Test-Path -LiteralPath $data) { $srcFiles = @(Get-ChildItem -LiteralPath $data -Recurse -File) }
    foreach ($f in $srcFiles) {
        $rel = $f.FullName.Substring($data.Length).TrimStart('\')
        $dst = Join-Path $targetData $rel
        if (-not (Test-Path -LiteralPath $dst)) { throw "$rel yedekte yok" }
        if (($f.Extension -eq '.db' -or $rel -like 'keys\*') -and (Get-Item -LiteralPath $dst).Length -ne $f.Length) { throw "$rel kopyasi dogrulanamadi" }
    }

    # Ozet: hangi sirketler / dosyalar
    $summary = New-Object System.Collections.Generic.List[string]
    $summary.Add("Yedek: $stamp"); $summary.Add("Sirketler (.env COMPANIES): $companies"); $summary.Add("")
    foreach ($f in (Get-ChildItem -LiteralPath $target -Recurse -File | Sort-Object FullName)) {
        $summary.Add(("{0,10:N0} KB  {1}" -f ([math]::Ceiling($f.Length / 1KB)), $f.FullName.Substring($target.Length).TrimStart('\')))
    }
    Set-Content -LiteralPath (Join-Path $target 'yedek-ozeti.txt') -Value $summary -Encoding UTF8
    $dbList = @(Get-ChildItem -LiteralPath $targetData -File | Where-Object { $_.Name -like '*.db' } | ForEach-Object { $_.Name })
    Log "Kopyalandi: $($srcFiles.Count) veri dosyasi; veritabanlari: $($dbList -join ', '); sirketler: $companies$(if ($extra.Count) { "; data disi: $($extra.Count) dosya" })"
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
