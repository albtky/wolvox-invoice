<#
  Panelde sirket secimini acar (Uzaktan Destek). SUNUCUDA, YONETICI olarak, guncellemeden SONRA calistirilir.

  Yapilanlar: .env yedeklenir -> uc satir yazilir (ayni anahtar varsa degistirilir) -> servis yeniden baslatilir ->
  /api/health; basarisizsa .env eski haline doner -> panel sirket listesi okunup yazdirilir.
  Ayar degerleri ve anahtarlar ekrana YAZILMAZ (yalnizca yazilan uc satir ve sirket listesi gorunur).

  Kullanim:
    powershell -ExecutionPolicy Bypass -File scripts\panel-sirket-ayari.ps1
#>
param(
    [string]$InstallDir = 'C:\WolvoxInvoiceApi',
    [string]$ServiceName = 'WolvoxInvoiceApi',
    [string[]]$Companies = @('001', '007'),
    [string]$SecondCompany = '007',
    [string]$StockCode = 'SPR1607400',
    [string]$VatRate = '20',
    [switch]$OnlyFile   # servise dokunmadan yalnizca .env (deneme icin)
)
$ErrorActionPreference = 'Stop'
$envFile = Join-Path $InstallDir '.env'
if (-not (Test-Path -LiteralPath $envFile)) { throw ".env bulunamadi: $envFile" }
if (-not $OnlyFile) {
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
if (-not (Read-Value "COMPANY_${SecondCompany}_WOLVOX_API_TARGET")) { throw "COMPANY_${SecondCompany}_ ayarlari .env icinde yok; hicbir sey degistirilmedi." }

$new = @(
    "PARTNER_COMPANIES=$($Companies -join ',')",
    "COMPANY_${SecondCompany}_PARTNER_UZD_STOCK_CODE=$StockCode",
    "COMPANY_${SecondCompany}_PARTNER_UZD_VAT_RATE=$VatRate"
)
$names = @('PARTNER_COMPANIES', "COMPANY_${SecondCompany}_PARTNER_UZD_STOCK_CODE", "COMPANY_${SecondCompany}_PARTNER_UZD_VAT_RATE")

$backup = "$envFile.sirket-secimi-oncesi"
if (-not (Test-Path -LiteralPath $backup)) { Copy-Item -LiteralPath $envFile -Destination $backup }
$lines = New-Object System.Collections.Generic.List[string]
foreach ($line in [IO.File]::ReadAllLines($envFile, [Text.Encoding]::UTF8)) {
    $name = ($line -split '=', 2)[0].Trim()
    if ($names -cnotcontains $name) { $lines.Add($line) }
}
foreach ($line in $new) { $lines.Add($line) }
[IO.File]::WriteAllLines($envFile, $lines.ToArray(), (New-Object Text.UTF8Encoding($false)))
Write-Host "== Yazilan satirlar (yedek: $backup)"
$new | ForEach-Object { Write-Host "   $_" }
if ($OnlyFile) { return }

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

Write-Host '== Servis yeniden baslatiliyor'
$health = $null
try { Restart-Service -Name $ServiceName -Force -ErrorAction Stop; $health = Wait-Health } catch { Write-Warning "Restart-Service: $($_.Exception.Message)" }
if (-not $health) {
    Write-Warning 'Servis yanit vermedi -> .env ESKI HALINE donuyor'
    Copy-Item -LiteralPath $backup -Destination $envFile -Force
    Restart-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
    Write-Host "Geri donus sonrasi health: $(Wait-Health)"
    throw 'Ayar uygulanamadi; .env eski haline dondu.'
}
Write-Host "health: $health"

Write-Host '== Panel sirket listesi'
try {
    $partner = Get-Url 'PARTNER_URLS' 'http://localhost:9092'
    $r = Invoke-WebRequest "$partner/partner/v1/uzd/companies" -UseBasicParsing -TimeoutSec 30 -Headers @{ 'X-Partner-Key' = (Read-Value 'PARTNER_API_KEY') }
    Write-Host ([Text.Encoding]::UTF8.GetString($r.RawContentStream.ToArray()))
    Write-Host 'Beklenen: iki sirket de "ready": true'
} catch { Write-Warning "Sirket listesi okunamadi: $($_.Exception.Message)" }
