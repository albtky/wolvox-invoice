<#
  007 (Yz Robotik) için TEK bir fatura taslağını 007'nin EDM hesabına yükler (kullanıcı onayı 2026-10-12).

  Bu bilgisayarda (geliştirme bilgisayarı) çalıştırılır; WOLVOX sunucusunda hiçbir şey gerekmez.
  - WOLVOX'a YAZMAZ (yalnızca salt okunur okuma), numara istemez (seri tüketilmez), geri yazım yok.
  - Taslak yalnızca EDM'de kalır: portalda görüp SİLİN (GİB'e gönderilmez).
  - Geçici .env kopyası kullanır (proje .env'ine dokunmaz): WOLVOX sunucu adresi 176.240.28.12, COMPANY_007_EDM_SEND_ENABLED=true.
    İş bitince geçici klasör (şifreli .env dahil) silinir.

  Kullanım (proje klasöründen):
    powershell -ExecutionPolicy Bypass -File scripts\dev\run-live-draft-007.ps1 -Blkodu 14038
#>
param([long]$Blkodu = 14038)
$ErrorActionPreference = 'Stop'
$repo   = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$dotnet = 'C:\Users\W11\.dotnet\dotnet.exe'
if (-not (Test-Path $dotnet)) { throw "dotnet bulunamadı: $dotnet" }
$tmp = Join-Path $env:TEMP ('kf-draft-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force "$tmp\cli", "$tmp\config", "$tmp\companies\007\config" | Out-Null
try {
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'; $env:DOTNET_NOLOGO = '1'
    Write-Host '1/3 CLI derleniyor...'
    & $dotnet build (Join-Path $repo 'src\Wolvox.Invoice.Cli') -c Release -nologo -v:q -o "$tmp\cli"
    if ($LASTEXITCODE -ne 0) { throw 'Derleme başarısız.' }

    Write-Host '2/3 Geçici .env hazırlanıyor (yalnızca adres ve bu komut için EDM bayrağı değişir)...'
    $lines = [IO.File]::ReadAllLines((Join-Path $repo '.env'), [Text.Encoding]::UTF8) | ForEach-Object {
        if     ($_ -cmatch '^(COMPANY_007_)?WOLVOX_HOST=')            { ($_ -split '=')[0] + '=176.240.28.12' }
        elseif ($_ -cmatch '^COMPANY_007_EDM_SEND_ENABLED=')          { 'COMPANY_007_EDM_SEND_ENABLED=true' }
        elseif ($_ -cmatch '^COMPANY_007_EDM_DRAFT_ONLY=')            { 'COMPANY_007_EDM_DRAFT_ONLY=true' }
        else { $_ }
    }
    [IO.File]::WriteAllLines("$tmp\.env", $lines, (New-Object Text.UTF8Encoding($false)))
    Copy-Item (Join-Path $repo 'config\wolvox-default-zeros.json') "$tmp\config\" -Force
    Copy-Item (Join-Path $repo 'companies\007\config\*') "$tmp\companies\007\config\" -Recurse -Force

    Write-Host "3/3 007 EDM'sine taslak yükleniyor (fatura $Blkodu)..."
    Push-Location $tmp
    try {
        & $dotnet "$tmp\cli\Wolvox.Invoice.Cli.dll" edm-load-draft $Blkodu --confirm $Blkodu --company 007 --target prod --allow-live-draft
        $code = $LASTEXITCODE
    } finally { Pop-Location }

    # Yüklenen taslağın kaydı (UUID) projeye alınır (git dışı companies/ altında)
    $outSrc = "$tmp\companies\007\docs\diff\edm"
    if (Test-Path $outSrc) {
        $outDst = Join-Path $repo 'companies\007\docs\diff\edm'
        New-Item -ItemType Directory -Force $outDst | Out-Null
        Copy-Item "$outSrc\*" $outDst -Force
        Write-Host "Kayıt: $outDst"
    }
    Write-Host ''
    Write-Host "Çıkış kodu: $code (0 = EDM taslağı kabul etti). EDM portalında 007 hesabında TASLAK listesine bakıp bu taslağı SİLİN."
} finally {
    Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue
    Write-Host 'Geçici klasör (şifreli .env dahil) silindi.'
}
