<#
  Panel anahtarini (PARTNER_API_KEY) yeniler. SUNUCUDA, YONETICI olarak calistirilir.

  Yapilanlar: .env yedeklenir -> yeni rastgele anahtar yazilir -> servis yeniden baslatilir -> yeni anahtar kabul, eski anahtar red
  denetlenir (olmazsa .env eski haline doner) -> yeni anahtar yalnizca gecici bir dosyaya yazilip Not Defteri'nde acilir.
  Anahtar ekrana YAZILMAZ. Panel yeni anahtari alana kadar panel baglantisi KESIKTIR.

  Kullanim:
    powershell -ExecutionPolicy Bypass -File panel-anahtar-yenile.ps1            yeni anahtar
    powershell -ExecutionPolicy Bypass -File panel-anahtar-yenile.ps1 -Geri      eski anahtara don (panel baglanamadiysa)
    powershell -ExecutionPolicy Bypass -File panel-anahtar-yenile.ps1 -Temizle   panel dogrulandiktan sonra gecici dosyayi ve yedegi sil
#>
param(
    [string]$InstallDir = 'C:\WolvoxInvoiceApi',
    [string]$ServiceName = 'WolvoxInvoiceApi',
    [switch]$Geri,
    [switch]$Temizle,
    [switch]$NoRestart   # servise ve Not Defteri'ne dokunmadan (deneme icin)
)
$ErrorActionPreference = 'Stop'
$envFile = Join-Path $InstallDir '.env'
$backup = "$envFile.anahtar-oncesi"
$keyFile = Join-Path $env:TEMP 'yeni-panel-anahtari.txt'
if (-not (Test-Path -LiteralPath $envFile)) { throw ".env bulunamadi: $envFile" }
if (-not $NoRestart) {
    $admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    if (-not $admin) { throw 'Bu betik yonetici olarak calistirilmali.' }
}

if ($Temizle) {
    foreach ($f in @($keyFile, $backup)) { if (Test-Path -LiteralPath $f) { Remove-Item -LiteralPath $f -Force -Confirm:$false; Write-Host "silindi: $f" } }
    Write-Host 'Temizlik tamam. Acik kalan Not Defteri penceresini kaydetmeden kapatin.'
    return
}

function Read-Value([string]$Name) {
    $value = $null
    foreach ($line in [IO.File]::ReadAllLines($envFile, [Text.Encoding]::UTF8)) {
        if ($line.StartsWith("$Name=", [StringComparison]::Ordinal)) { $value = $line.Substring($Name.Length + 1).Trim() }
    }
    return $value
}
function Get-Url([string]$Name, [string]$Default) {
    $value = Read-Value $Name
    $url = if ($value) { ($value -split ';')[0].Trim().TrimEnd('/') } else { $Default }
    return ($url -replace '//(0\.0\.0\.0|\+|\*|\[::\])(?=[:/]|$)', '//localhost')
}
function Wait-Health {
    $url = Get-Url 'API_URLS' 'http://localhost:5080'
    for ($i = 0; $i -lt 30; $i++) {
        try { $r = Invoke-WebRequest "$url/api/health" -UseBasicParsing -TimeoutSec 3; return "HTTP $($r.StatusCode) $($r.Content)" }
        catch { if ($_.Exception.Response) { return "HTTP $([int]$_.Exception.Response.StatusCode)" } }
        Start-Sleep -Seconds 2
    }
    return $null
}
function Restart-Panel {
    if (-not $NoRestart) { Restart-Service -Name $ServiceName -Force -ErrorAction Stop }
    $h = Wait-Health
    if (-not $h) { throw 'Servis yanit vermedi.' }
    Write-Host "health: $h"
}
# Panel kapisi bu anahtara ne cevap veriyor: yalniz HTTP durumu
function Test-Key([string]$Key) {
    $partner = Get-Url 'PARTNER_URLS' 'http://localhost:9092'
    $headers = @{ 'X-Partner-Key' = $Key; 'X-Sent-At' = [DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ', [Globalization.CultureInfo]::InvariantCulture) }
    try {
        $r = Invoke-WebRequest "$partner/partner/v1/uzd/invoices/status" -Method Post -UseBasicParsing -TimeoutSec 60 -Headers $headers -ContentType 'application/json' -Body '{"external_ids":["API-UZD-2000-01-0000-S1-R1"]}'
        return [int]$r.StatusCode
    } catch { if ($_.Exception.Response) { return [int]$_.Exception.Response.StatusCode } else { return 0 } }
}

if ($Geri) {
    if (-not (Test-Path -LiteralPath $backup)) { throw "Yedek yok: $backup" }
    # Yalniz anahtar satiri geri alinir: sonradan degisen diger ayarlar korunur
    $old = @([IO.File]::ReadAllLines($backup, [Text.Encoding]::UTF8) | Where-Object { $_.StartsWith('PARTNER_API_KEY=', [StringComparison]::Ordinal) })
    if ($old.Count -eq 0) { throw 'Yedekte PARTNER_API_KEY yok; hicbir sey degistirilmedi.' }
    $lines = New-Object System.Collections.Generic.List[string]
    foreach ($line in [IO.File]::ReadAllLines($envFile, [Text.Encoding]::UTF8)) {
        if (-not $line.StartsWith('PARTNER_API_KEY=', [StringComparison]::Ordinal)) { $lines.Add($line) }
    }
    $lines.Add($old[$old.Count - 1])
    [IO.File]::WriteAllLines($envFile, $lines.ToArray(), (New-Object Text.UTF8Encoding($false)))
    Restart-Panel
    Write-Host "Eski anahtar denemesi: HTTP $(Test-Key (Read-Value 'PARTNER_API_KEY')) (beklenen 200)"
    foreach ($f in @($keyFile, $backup)) { if (Test-Path -LiteralPath $f) { Remove-Item -LiteralPath $f -Force -Confirm:$false } }
    Write-Host 'ESKI anahtara donuldu.'
    return
}

$oldKey = Read-Value 'PARTNER_API_KEY'
if (-not $oldKey) { throw 'PARTNER_API_KEY .env icinde yok: panel kapisi kurulu degil; hicbir sey degistirilmedi.' }
if (Test-Path -LiteralPath $backup) { throw "Yarim kalmis bir yenileme var ($backup). Once -Geri ya da -Temizle calistirin; hicbir sey degistirilmedi." }
$before = Test-Key $oldKey
if ($before -ne 200) { throw "Mevcut anahtarla panel kapisi HTTP $before veriyor; hicbir sey degistirilmedi." }

$bytes = New-Object byte[] 32
$rng = [Security.Cryptography.RandomNumberGenerator]::Create()
try { $rng.GetBytes($bytes) } finally { $rng.Dispose() }
$newKey = -join ($bytes | ForEach-Object { $_.ToString('x2') })

$original = [IO.File]::ReadAllBytes($envFile)
Copy-Item -LiteralPath $envFile -Destination $backup
$lines = New-Object System.Collections.Generic.List[string]
foreach ($line in [IO.File]::ReadAllLines($envFile, [Text.Encoding]::UTF8)) {
    if (-not $line.StartsWith('PARTNER_API_KEY=', [StringComparison]::Ordinal)) { $lines.Add($line) }
}
$lines.Add("PARTNER_API_KEY=$newKey")
[IO.File]::WriteAllLines($envFile, $lines.ToArray(), (New-Object Text.UTF8Encoding($false)))

Write-Host '== Yeni anahtar yazildi, servis yeniden baslatiliyor'
$ok = $false
try {
    Restart-Panel
    $newStatus = Test-Key $newKey
    $oldStatus = Test-Key $oldKey
    Write-Host "Yeni anahtar: HTTP $newStatus (beklenen 200)"
    Write-Host "Eski anahtar: HTTP $oldStatus (beklenen 401)"
    $ok = ($newStatus -eq 200 -and $oldStatus -eq 401)
} catch { Write-Warning $_.Exception.Message }
if (-not $ok) {
    Write-Warning 'Denetim basarisiz -> .env ESKI HALINE donuyor'
    [IO.File]::WriteAllBytes($envFile, $original)
    Remove-Item -LiteralPath $backup -Force -Confirm:$false
    if (-not $NoRestart) { Restart-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue }
    Write-Host "Geri donus sonrasi health: $(Wait-Health)"
    throw 'Anahtar yenilenemedi; eski anahtar gecerli.'
}

[IO.File]::WriteAllText($keyFile, $newKey, (New-Object Text.UTF8Encoding($false)))
if (-not $NoRestart) { Start-Process notepad.exe -ArgumentList "`"$keyFile`"" }
Write-Host "== Yeni anahtar su dosyada (Not Defteri'nde acildi): $keyFile"
Write-Host 'Panel sunucusuna girin; hicbir sohbete / mesaja yapistirmayin. Panel dogrulaninca -Temizle calistirin.'
