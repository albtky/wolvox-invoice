<#
  Cari listesindeki "Pasife al" icin WOLVOX yazma iznini iki sirkette acar (kullanici karari 2026-11-28).
  SUNUCUDA, YONETICI olarak, guncellemeden SONRA calistirilir.

  Yapilanlar: .env yedeklenir -> iki izin satiri yazilir (varsa degistirilir) -> servis yeniden baslatilir ->
  /api/health; basarisizsa .env eski haline doner -> sirket basina yazma ayarlari (yalniz ac/kapa) yazdirilir.
  Sifre, anahtar ve diger ayar degerleri ekrana YAZILMAZ.

  Kullanim:
    powershell -ExecutionPolicy Bypass -File scripts\cari-pasif-ayari.ps1
  Izni kapatmak icin:
    powershell -ExecutionPolicy Bypass -File scripts\cari-pasif-ayari.ps1 -Kapat
#>
param(
    [string]$InstallDir = 'C:\WolvoxInvoiceApi',
    [string]$ServiceName = 'WolvoxInvoiceApi',
    [string]$SecondCompany = '007',
    [switch]$Kapat,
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
function Test-On([string]$Name) { return ("" + (Read-Value $Name)) -match '^(?i)(true|1)$' }

if (-not (Read-Value "COMPANY_${SecondCompany}_WOLVOX_API_TARGET")) { throw "COMPANY_${SecondCompany}_ ayarlari .env icinde yok; hicbir sey degistirilmedi." }

$value = if ($Kapat) { 'false' } else { 'true' }
$names = @('WOLVOX_ALLOW_CUSTOMER_PASSIVE', "COMPANY_${SecondCompany}_WOLVOX_ALLOW_CUSTOMER_PASSIVE")
$new = @($names | ForEach-Object { "$_=$value" })

$backup = "$envFile.cari-pasif-oncesi"
if (-not (Test-Path -LiteralPath $backup)) { Copy-Item -LiteralPath $envFile -Destination $backup }
$previous = [IO.File]::ReadAllBytes($envFile)
$lines = New-Object System.Collections.Generic.List[string]
foreach ($line in [IO.File]::ReadAllLines($envFile, [Text.Encoding]::UTF8)) {
    $name = ($line -split '=', 2)[0].Trim()
    if ($names -cnotcontains $name) { $lines.Add($line) }
}
foreach ($line in $new) { $lines.Add($line) }
[IO.File]::WriteAllLines($envFile, $lines.ToArray(), (New-Object Text.UTF8Encoding($false)))
Write-Host "== Yazilan satirlar (yedek: $backup)"
$new | ForEach-Object { Write-Host "   $_" }

function Show-Companies {
    Write-Host '== Sirket basina yazma ayarlari'
    foreach ($c in @(@{ Code = '001'; Prefix = '' }, @{ Code = $SecondCompany; Prefix = "COMPANY_${SecondCompany}_" })) {
        $p = $c.Prefix
        $direct = Test-On "${p}ALLOW_DIRECT_DB_WRITE"
        $dry = -not (("" + (Read-Value "${p}DRY_RUN")) -match '^(?i)(false|0)$')   # tanimsizsa prova modu
        $prod = Test-On "${p}WOLVOX_ALLOW_PRODUCTION_WRITE"
        $passive = Test-On "${p}WOLVOX_ALLOW_CUSTOMER_PASSIVE"
        $allowedDb = [bool](Read-Value "${p}WOLVOX_WRITE_ALLOWED_DB")   # degeri yazdirilmaz
        $can = $direct -and (-not $dry) -and $prod -and $allowedDb -and $passive
        Write-Host ("   {0}: yazma={1} prova={2} canli yazma={3} pasife alma={4}  ->  Pasife al WOLVOX'a yazar: {5}" -f `
                $c.Code, $direct, $dry, $prod, $passive, $(if ($can) { 'EVET' } else { 'HAYIR' }))
    }
}
if ($OnlyFile) { Show-Companies; return }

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
    [IO.File]::WriteAllBytes($envFile, $previous)
    Restart-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
    Write-Host "Geri donus sonrasi health: $(Wait-Health)"
    throw 'Ayar uygulanamadi; .env eski haline dondu.'
}
Write-Host "health: $health"
Show-Companies
