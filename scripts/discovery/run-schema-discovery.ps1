<#
  WOLVOX read-only schema discovery runner.

  - Bağlantı bilgisini proje kökündeki .env dosyasından okur (WOLVOX_HOST, WOLVOX_PORT,
    WOLVOX_DATABASE, WOLVOX_USER, WOLVOX_PASSWORD).
  - Şifre komut satırına veya loga yazılmaz; isql'e yalnızca bu process'in
    ISC_USER/ISC_PASSWORD ortam değişkenleriyle iletilir ve sonra silinir.
  - SQL dosyasında yazma/DDL/generator artıran ifade varsa çalışmayı reddeder.
  - Varsayılan sonuç: docs/schema/wolvox-schema-raw.txt (UTF-8)

  Kullanım:
    powershell -ExecutionPolicy Bypass -File scripts\discovery\run-schema-discovery.ps1
    powershell -ExecutionPolicy Bypass -File scripts\discovery\run-schema-discovery.ps1 -Sql trigger-sources.sql -Out wolvox-trigger-sources-raw.txt
#>
param(
    [string]$Sql = 'schema-discovery.sql',
    [string]$Out = 'wolvox-schema-raw.txt',
    [ValidateSet('prod', 'test')][string]$Target = 'prod',
    # Başka bir .env (ör. geliştirme .env'i sunucu kopyasıysa: adresi düzeltilmiş salt okuma kopyası)
    [string]$EnvFile
)
$ErrorActionPreference = 'Stop'
$root    = Resolve-Path (Join-Path $PSScriptRoot '..\..')
$sqlFile = Join-Path $PSScriptRoot $Sql
$outDir  = Join-Path $root 'docs\schema'
$outFile = Join-Path $outDir $Out
$isql    = 'C:\Program Files (x86)\Firebird\Firebird_2_5\bin\isql.exe'

# --- .env ---
$envFile = if ($EnvFile) { $EnvFile } else { Join-Path $root '.env' }
if (-not (Test-Path $envFile)) { throw ".env bulunamadı: $envFile (.env.example'dan kopyalayın)" }
$cfg = @{}
Get-Content $envFile | Where-Object { $_ -cmatch '^\s*[A-Z_]+\s*=' } | ForEach-Object {
    $k, $v = $_ -split '=', 2
    $cfg[$k.Trim()] = $v.Trim().Trim('"')
}
# -Target test: WOLVOX_TEST_* anahtarları kullanılır (WOLVOX_TEST_DB -> WOLVOX_DATABASE)
if ($Target -eq 'test') {
    foreach ($k in 'HOST', 'PORT', 'USER', 'PASSWORD') { $cfg["WOLVOX_$k"] = $cfg["WOLVOX_TEST_$k"] }
    $cfg['WOLVOX_DATABASE'] = $cfg['WOLVOX_TEST_DB']
}
foreach ($k in 'WOLVOX_HOST', 'WOLVOX_DATABASE', 'WOLVOX_USER', 'WOLVOX_PASSWORD') {
    if (-not $cfg[$k]) { throw ".env içinde $k boş (Target=$Target)" }
}
if ($cfg['APP_MODE'] -and $cfg['APP_MODE'] -ne 'discovery') { throw "APP_MODE=discovery olmalı (şu an: $($cfg['APP_MODE']))" }

# --- SQL güvenlik kontrolü (yorumlar çıkarılarak) ---
$sql = Get-Content $sqlFile -Raw
$code = [regex]::Replace($sql, '/\*.*?\*/', '', 'Singleline')
$code = [regex]::Replace($code, '--[^\r\n]*', '')
$forbidden = '\b(INSERT|UPDATE|DELETE|MERGE|ALTER|CREATE|RECREATE|DROP|GRANT|REVOKE|EXECUTE|COMMIT|GEN_ID|NEXT\s+VALUE|SET\s+GENERATOR|SET\s+STATISTICS)\b'
$hit = [regex]::Match($code, $forbidden, 'IgnoreCase, CultureInvariant')
if ($hit.Success) { throw "SQL dosyasında izin verilmeyen ifade: '$($hit.Value)'. Çalıştırma iptal." }
if (-not [regex]::IsMatch($code, 'SET\s+TRANSACTION\s+READ\s+ONLY', 'IgnoreCase, CultureInvariant')) { throw 'SQL READ ONLY transaction ile başlamalı.' }

# --- Çalıştır ---
$port = if ($cfg['WOLVOX_PORT']) { "/$($cfg['WOLVOX_PORT'])" } else { '' }
$dsn  = "$($cfg['WOLVOX_HOST'])$port`:$($cfg['WOLVOX_DATABASE'])"
New-Item -ItemType Directory -Force $outDir | Out-Null
$tmp = [IO.Path]::GetTempFileName()
try {
    $env:ISC_USER = $cfg['WOLVOX_USER']
    $env:ISC_PASSWORD = $cfg['WOLVOX_PASSWORD']
    Write-Host "Bağlanılıyor (read-only): $dsn  kullanıcı: $($cfg['WOLVOX_USER'])"
    & $isql -q -m -ch WIN1254 -i $sqlFile -o $tmp $dsn
    $exitCode = $LASTEXITCODE
} finally {
    Remove-Item Env:\ISC_PASSWORD -ErrorAction SilentlyContinue
    Remove-Item Env:\ISC_USER -ErrorAction SilentlyContinue
}
$text = [IO.File]::ReadAllText($tmp, [Text.Encoding]::GetEncoding(1254))
Remove-Item $tmp
$header = "# WOLVOX schema discovery (read-only)`r`n# Tarih: $(Get-Date -Format s)`r`n# DSN: $dsn`r`n`r`n"
[IO.File]::WriteAllText($outFile, $header + $text, (New-Object Text.UTF8Encoding $false))
Write-Host "isql çıkış kodu: $exitCode"
Write-Host "Çıktı: $outFile ($((Get-Item $outFile).Length) byte)"
if ($exitCode -ne 0) { exit $exitCode }
