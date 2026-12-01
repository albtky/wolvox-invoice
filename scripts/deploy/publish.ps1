<#
  Sunucuya kopyalanacak API paketini uretir (bu bilgisayarda, gelistirme ortaminda calistirilir).

  Cikti:  publish\WolvoxInvoiceApi\  ve  publish\WolvoxInvoiceApi-<surum>.zip
  Icerik: Wolvox.Invoice.Api.exe (tek dosya, win-x64), config\wolvox-default-zeros.json,
          .env.example, kurulum betikleri, docs (api.md, kurulum kilavuzu)
  ASLA konmaz: .env, data\ (external_id deposu), logs\, docs\diff\ (gercek veri)

  Varsayilan: .NET runtime exe'nin ICINE GOMULU (self-contained) -> sunucuya .NET kurmak gerekmez.
  -FrameworkDependent: kucuk exe; sunucuda "ASP.NET Core Runtime 8.0 (x64)" kurulu olmali.

  Kullanim:  powershell -ExecutionPolicy Bypass -File scripts\deploy\publish.ps1 [-FrameworkDependent]
#>
param(
    [string]$Version = (Get-Date -Format 'yyyyMMdd-HHmm'),
    [switch]$FrameworkDependent
)
$ErrorActionPreference = 'Stop'
$root = Resolve-Path (Join-Path $PSScriptRoot '..\..')
$out  = Join-Path $root 'publish\WolvoxInvoiceApi'
# dotnet: SDK'sı (sdk\ klasörü) olan ilk konum (Program Files ya da kullanıcı klasörüne kurulu .dotnet)
$dotnetDir = @('C:\Program Files\dotnet', (Join-Path $env:USERPROFILE '.dotnet')) | Where-Object { Test-Path (Join-Path $_ 'sdk') } | Select-Object -First 1
if ($dotnetDir) { $env:PATH = "$dotnetDir;$env:PATH" }
$env:DOTNET_NOLOGO = '1'

if (Test-Path $out) { Remove-Item -LiteralPath $out -Recurse -Force }

Write-Host "Testler calistiriliyor..."
# Ayri gecici klasore derlenir: calisan bir gelistirme sunucusu bin\Debug'i kilitlese de paketleme durmaz
$testOut = Join-Path ([IO.Path]::GetTempPath()) ("wolvox-publish-test-" + [Guid]::NewGuid().ToString('N'))
try {
    & dotnet test (Join-Path $root 'WolvoxInvoice.sln') -nologo -v q "-p:OutDir=$testOut\"
    if ($LASTEXITCODE -ne 0) { throw "Testler basarisiz; paket uretilmedi." }
} finally {
    if (Test-Path $testOut) { Remove-Item -LiteralPath $testOut -Recurse -Force -ErrorAction SilentlyContinue }
}

$selfContained = -not $FrameworkDependent
Write-Host "Yayinlaniyor... (runtime gomulu: $selfContained)"
$publishArgs = @(
    'publish', (Join-Path $root 'src\Wolvox.Invoice.Api\Wolvox.Invoice.Api.csproj'),
    '-c', 'Release', '-r', 'win-x64', '--self-contained', $selfContained.ToString().ToLower(),
    '-p:PublishSingleFile=true', '-p:DebugType=None', '-o', $out, '-nologo', '-v', 'q'
)
if ($selfContained) {
    # Yerel kutuphaneler (SQLite) de exe icine; tek dosya sikistirilir
    $publishArgs += '-p:IncludeNativeLibrariesForSelfExtract=true', '-p:EnableCompressionInSingleFile=true'
}
& dotnet @publishArgs
if ($LASTEXITCODE -ne 0) { throw "dotnet publish basarisiz." }
# Kurulum betigi bu isarete bakarak runtime kontrolunu atlar
if ($selfContained) { Set-Content -LiteralPath (Join-Path $out 'SELF_CONTAINED.txt') -Value 'runtime gomulu (win-x64)' -Encoding UTF8 }

# Ek dosyalar
New-Item -ItemType Directory -Force (Join-Path $out 'config'), (Join-Path $out 'scripts'), (Join-Path $out 'docs') | Out-Null
Copy-Item (Join-Path $root 'config\wolvox-default-zeros.json'), (Join-Path $root 'config\wolvox-stockcount-zeros.json'), (Join-Path $root 'config\wolvox-collection-zeros.json') (Join-Path $out 'config\')
Copy-Item (Join-Path $root '.env.example') (Join-Path $out '.env.example')
Copy-Item (Join-Path $PSScriptRoot 'install-service.ps1'), (Join-Path $PSScriptRoot 'update-service.ps1'), (Join-Path $PSScriptRoot 'uninstall-service.ps1'), (Join-Path $PSScriptRoot 'backup-data.ps1'), (Join-Path $PSScriptRoot 'add-company-007.ps1'), (Join-Path $PSScriptRoot 'panel-sirket-ayari.ps1'), (Join-Path $PSScriptRoot 'panel-cari-ayari.ps1'), (Join-Path $PSScriptRoot 'panel-cari-sorgu-ayari.ps1'),(Join-Path $PSScriptRoot 'cari-pasif-ayari.ps1') (Join-Path $out 'scripts\')
Copy-Item (Join-Path $root 'docs\api.md'), (Join-Path $root 'docs\deployment-windows-service.md'), (Join-Path $root 'docs\production-readiness.md') (Join-Path $out 'docs\')
Set-Content -LiteralPath (Join-Path $out 'VERSION.txt') -Value $Version -Encoding UTF8

# Guvenlik: gizli/gercek veri pakete girmemeli
$forbidden = Get-ChildItem -LiteralPath $out -Recurse -Force | Where-Object { $_.Name -in '.env', 'submissions.db' -or $_.FullName -match '\\(data|logs|diff)\\' }
if ($forbidden) { throw "Pakette olmamasi gereken dosya var: $($forbidden.FullName -join ', ')" }
# appsettings*.json sadece varsayilan loglama icerir (gizli deger yok)

$zip = Join-Path $root "publish\WolvoxInvoiceApi-$Version.zip"
if (Test-Path $zip) { Remove-Item -LiteralPath $zip -Force }
Compress-Archive -Path (Join-Path $out '*') -DestinationPath $zip
Write-Host "Paket hazir: $out"
Write-Host "Zip:        $zip"
