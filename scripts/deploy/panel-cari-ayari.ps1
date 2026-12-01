<#
  Panelin cari listesini cekmesini acar. SUNUCUDA, YONETICI olarak, guncellemeden SONRA calistirilir.

  Yapilanlar: .env yedeklenir -> PARTNER_CARI_COMPANIES satiri yazilir (varsa degistirilir) -> servis yeniden baslatilir ->
  /api/health; basarisizsa .env eski haline doner -> her sirket icin cari ucu denenir ve YALNIZCA kart sayisi yazilir.
  Ayar degerleri, anahtarlar ve cari bilgileri ekrana YAZILMAZ.

  Kullanim:
    powershell -ExecutionPolicy Bypass -File scripts\panel-cari-ayari.ps1
    powershell -ExecutionPolicy Bypass -File scripts\panel-cari-ayari.ps1 -Kapat
  -Kapat: toplu liste ucunu kapatir (panel numarayla sorguya gectikten SONRA); beklenen cevap HTTP 404.
#>
param(
    [string]$InstallDir = 'C:\WolvoxInvoiceApi',
    [string]$ServiceName = 'WolvoxInvoiceApi',
    [string[]]$Companies = @('001', '007'),
    [switch]$Kapat,
    [switch]$NoRestart   # servise dokunmadan (deneme icin)
)
$ErrorActionPreference = 'Stop'
$envFile = Join-Path $InstallDir '.env'
if (-not (Test-Path -LiteralPath $envFile)) { throw ".env bulunamadi: $envFile" }
if (-not $NoRestart) {
    $admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    if (-not $admin) { throw 'Bu betik yonetici olarak calistirilmali.' }
}

function Read-Value([string]$Name) {
    $value = $null
    foreach ($line in [IO.File]::ReadAllLines($envFile, [Text.Encoding]::UTF8)) {
        if ($line.StartsWith("$Name=", [StringComparison]::Ordinal)) { $value = $line.Substring($Name.Length + 1).Trim() }
    }
    return $value
}

if (-not (Read-Value 'PARTNER_API_KEY')) { throw 'PARTNER_API_KEY .env icinde yok: panel kapisi kurulu degil; hicbir sey degistirilmedi.' }
$selectable = @((("" + (Read-Value 'PARTNER_COMPANIES')) -split ',') | ForEach-Object { $_.Trim() } | Where-Object { $_ })
foreach ($c in $Companies) {
    if (-not $Kapat -and $selectable -notcontains $c) { throw "PARTNER_COMPANIES icinde $c yok (once panel-sirket-ayari.ps1); hicbir sey degistirilmedi." }
}

$new = "PARTNER_CARI_COMPANIES=$(if ($Kapat) { '' } else { $Companies -join ',' })"
$original = [IO.File]::ReadAllBytes($envFile)
$backup = if ($Kapat) { "$envFile.cari-kapat-oncesi" } else { "$envFile.cari-oncesi" }
if (-not (Test-Path -LiteralPath $backup)) { Copy-Item -LiteralPath $envFile -Destination $backup }
$lines = New-Object System.Collections.Generic.List[string]
foreach ($line in [IO.File]::ReadAllLines($envFile, [Text.Encoding]::UTF8)) {
    if (($line -split '=', 2)[0].Trim() -cne 'PARTNER_CARI_COMPANIES') { $lines.Add($line) }
}
$lines.Add($new)
[IO.File]::WriteAllLines($envFile, $lines.ToArray(), (New-Object Text.UTF8Encoding($false)))
Write-Host "== Yazilan satir (yedek: $backup)"
Write-Host "   $new"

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

if (-not $NoRestart) { Write-Host '== Servis yeniden baslatiliyor' }
$health = $null
try {
    if (-not $NoRestart) { Restart-Service -Name $ServiceName -Force -ErrorAction Stop }
    $health = Wait-Health
} catch { Write-Warning "Restart-Service: $($_.Exception.Message)" }
if (-not $health) {
    Write-Warning 'Servis yanit vermedi -> .env ESKI HALINE donuyor'
    [IO.File]::WriteAllBytes($envFile, $original)
    if (-not $NoRestart) { Restart-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue }
    Write-Host "Geri donus sonrasi health: $(Wait-Health)"
    throw 'Ayar uygulanamadi; .env eski haline dondu.'
}
Write-Host "health: $health"

Write-Host '== Cari ucu denemesi (yalniz sayi)'
$partner = Get-Url 'PARTNER_URLS' 'http://localhost:9092'
foreach ($c in $Companies) {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    try {
        $headers = @{ 'X-Partner-Key' = (Read-Value 'PARTNER_API_KEY'); 'X-Sent-At' = [DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ', [Globalization.CultureInfo]::InvariantCulture) }
        $r = Invoke-WebRequest "$partner/partner/v1/cari/snapshot" -Method Post -UseBasicParsing -TimeoutSec 60 -Headers $headers -ContentType 'application/json' -Body "{`"company`":`"$c`",`"size`":1}"
        $total = ([Text.Encoding]::UTF8.GetString($r.RawContentStream.ToArray()) | ConvertFrom-Json).total
        Write-Host ("   {0}: HTTP {1}, kart sayisi {2}, sure {3:N1} sn" -f $c, [int]$r.StatusCode, $total, $watch.Elapsed.TotalSeconds)
    } catch {
        $status = if ($_.Exception.Response) { "HTTP $([int]$_.Exception.Response.StatusCode)" } else { $_.Exception.GetType().Name }
        if ($Kapat -and $status -eq 'HTTP 404') { Write-Host "   ${c}: HTTP 404 (kapali)" } else { Write-Warning "$c cari ucu okunamadi: $status" }
    }
}
if ($Kapat) { Write-Host 'Beklenen: iki sirkette de HTTP 404 (toplu liste kapali)' }
else { Write-Host 'Beklenen: iki sirkette de HTTP 200 ve binlerce kart' }
