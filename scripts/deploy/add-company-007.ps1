<#
  Sunucudaki .env'e 007 (Yz Robotik) sirket blogunu ekler. WOLVOX SUNUCUSUNDA, yonetici PowerShell'de calistirilir.

  - Once .env yedegi alinir (.env.coklu-oncesi-<tarih>).
  - Firebird kullanici/sifresi sunucudaki mevcut .env'den (WOLVOX_USER/WOLVOX_PASSWORD, ayni sunucu) alinir.
  - 007'nin EDM kullanici adi ve sifresi sorulur (sifre ekranda gorunmez, hicbir yere yazdirilmaz).
  - Degerler ekrana basilmaz; yalnizca eklenen anahtar adlari listelenir.
  - Varsayilan: 007 SALT OKUNUR (yazma bayraklari eklenmez). Yazmayi acmak icin -EnableWrite verin (kullanici karari 2026-10-12).
  - Zaten COMPANIES varsa durur (cift blok eklemez).

  Kullanim:
    powershell -ExecutionPolicy Bypass -File C:\kurulum\<paket>\scripts\add-company-007.ps1 -EnvPath C:\WolvoxInvoiceApi\.env
    ... -EnableWrite      (007'de fatura yazimi + EDM taslak yukleme acik)
  Sonra servisi yeniden baslatin:  Restart-Service WolvoxInvoiceApi
#>
param(
    [string]$EnvPath = 'C:\WolvoxInvoiceApi\.env',
    [string]$Database = 'C:\AKINSOFT\Wolvox9\Database_FB\007\2023\WOLVOX.FDB',
    [switch]$EnableWrite
)
$ErrorActionPreference = 'Stop'
if (-not (Test-Path -LiteralPath $EnvPath)) { throw ".env bulunamadi: $EnvPath" }
$utf8 = New-Object Text.UTF8Encoding($false)
$lines = [IO.File]::ReadAllLines($EnvPath, [Text.Encoding]::UTF8)
function KeyOf([string]$l) { $t = $l.Trim(); if ($t -eq '' -or $t.StartsWith('#') -or -not $t.Contains('=')) { return $null }; return $t.Substring(0, $t.IndexOf('=')).Trim() }
function ValueOf([string]$key) {
    $m = $lines | Where-Object { (KeyOf $_) -ceq $key } | Select-Object -Last 1
    if ($null -eq $m) { return '' }
    $t = $m.Trim(); return $t.Substring($t.IndexOf('=') + 1).Trim().Trim('"')
}
if ($lines | Where-Object { (KeyOf $_) -ceq 'COMPANIES' }) { throw ".env'de COMPANIES zaten var; blok eklenmedi (elle kontrol edin)." }

$fbUser = ValueOf 'WOLVOX_USER'; $fbPass = ValueOf 'WOLVOX_PASSWORD'
if (-not $fbUser -or -not $fbPass) { throw ".env'de WOLVOX_USER / WOLVOX_PASSWORD yok (007 ayni Firebird sunucusunu kullanir)." }
Write-Host "007 EDM hesabi (EDM portalindaki 29134321904 web servis kullanicisi)"
$edmUser = Read-Host '  EDM kullanici adi'
$sec = Read-Host '  EDM sifresi' -AsSecureString
$bstr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($sec)
try { $edmPass = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($bstr) } finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr) }
if (-not $edmUser -or -not $edmPass) { throw 'EDM kullanici adi/sifresi bos olamaz.' }

$backup = "$EnvPath.coklu-oncesi-$(Get-Date -Format 'yyyyMMdd-HHmm')"
Copy-Item -LiteralPath $EnvPath -Destination $backup
Write-Host "Yedek: $backup"

$block = New-Object System.Collections.Generic.List[string]
$block.Add('')
$block.Add('# ---- Cok sirketli calisma (docs/multi-company.md): 001 varsayilan (yukaridaki onekli olmayan anahtarlar), 007 asagida ----')
$block.Add('COMPANIES=001,007')
$block.Add('DEFAULT_COMPANY=001')
# Turkce karakterler karakter koduyla (BOM'suz dosya PowerShell 5.1'de bozulmasin): s=0x015F, i=0x0131, g=0x011F
$s = [char]0x015F; $i = [char]0x0131; $g = [char]0x011F
$block.Add("COMPANY_001_NAME=Prodos Bili${s}im - Ya${s}ar Yolas${i}${g}maz")
$block.Add("COMPANY_007_NAME=Yz Robotik - Emrullah Yolas${i}${g}maz")
$block.Add('COMPANY_007_WOLVOX_API_TARGET=prod')
$block.Add('COMPANY_007_WOLVOX_HOST=localhost')
$block.Add('COMPANY_007_WOLVOX_PORT=3050')
$block.Add("COMPANY_007_WOLVOX_DATABASE=$Database")
$block.Add("COMPANY_007_WOLVOX_USER=$fbUser")
$block.Add("COMPANY_007_WOLVOX_PASSWORD=$fbPass")
$block.Add("COMPANY_007_EDM_API_USER=$edmUser")
$block.Add("COMPANY_007_EDM_API_PASSWORD=$edmPass")
$block.Add('# 007 sayaclari (007 DB FATURAFISSAYAC): SF=23, ESF=24, EASF=46, AF=25, CR=1, ST=11 (12 = stok barkod sayaci); kasa YZRBT')
$block.Add('COMPANY_007_WOLVOX_COUNTER_ID=23')
$block.Add('COMPANY_007_WOLVOX_COUNTER_EFATURA=24')
$block.Add('COMPANY_007_WOLVOX_COUNTER_EARSIV=46')
$block.Add('COMPANY_007_WOLVOX_COUNTER_PURCHASE=25')
$block.Add('COMPANY_007_WOLVOX_CARI_COUNTER_ID=1')
$block.Add('COMPANY_007_WOLVOX_STOK_COUNTER_ID=11')
$block.Add('COMPANY_007_WOLVOX_CASH_NAME=YZRBT')
$block.Add('COMPANY_007_WOLVOX_WRITE_USER=ENTEGRASYON')
if ($EnableWrite) {
    $block.Add('# 007 yazma + e-belge (EDM yalnizca TASLAK; GIB gonderimi EDM portalindan). Kart ve alis yazimi kapali.')
    $block.Add('COMPANY_007_ALLOW_DIRECT_DB_WRITE=true')
    $block.Add('COMPANY_007_DRY_RUN=false')
    $block.Add("COMPANY_007_WOLVOX_WRITE_ALLOWED_DB=$Database")
    $block.Add('COMPANY_007_WOLVOX_ALLOW_PRODUCTION_WRITE=true')
    $block.Add('COMPANY_007_WOLVOX_EBELGE=true')
    $block.Add('COMPANY_007_EDM_SEND_ENABLED=true')
    $block.Add('COMPANY_007_EDM_DRAFT_ONLY=true')
} else {
    $block.Add('# 007 SALT OKUNUR: yazma bayraklari yok (DRY_RUN varsayilan true). Yazmayi acmak icin betigi -EnableWrite ile yeni bir .env uzerinde calistirin.')
    $block.Add('COMPANY_007_EDM_SEND_ENABLED=false')
    $block.Add('COMPANY_007_EDM_DRAFT_ONLY=true')
}
[IO.File]::AppendAllLines($EnvPath, $block, $utf8)

Write-Host ''
Write-Host 'Eklenen anahtarlar (degerler gosterilmez):'
$block | ForEach-Object { $k = KeyOf $_; if ($k) { Write-Host "  $k" } }
Write-Host ''
Write-Host 'Servisi yeniden baslatin:  Restart-Service WolvoxInvoiceApi'
Write-Host 'Gunlukte (C:\WolvoxInvoiceApi\logs) "Sirket 007 ... yazma ..." satirini kontrol edin.'
