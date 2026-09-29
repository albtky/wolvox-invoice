<#
  Servisi kaldirir. SUNUCUDA, YONETICI olarak calistirin.
  Varsayilan: kurulum klasoru, .env, data\ (external_id gecmisi) ve logs\ KORUNUR.
  -RemoveFiles verilirse data\ ve .env disindaki dosyalar silinir (data\ ve .env her zaman korunur).

  Kullanim:
    powershell -ExecutionPolicy Bypass -File scripts\uninstall-service.ps1 [-InstallDir C:\WolvoxInvoiceApi] [-ServiceName WolvoxInvoiceApi] [-RemoveFiles]
#>
param(
    [string]$InstallDir = 'C:\WolvoxInvoiceApi',
    [string]$ServiceName = 'WolvoxInvoiceApi',
    [switch]$RemoveFiles
)
$ErrorActionPreference = 'Stop'
$admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $admin) { throw "Bu betik yonetici olarak calistirilmali." }

if (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue) {
    Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 2
    & sc.exe delete $ServiceName | Out-Host
} else { Write-Host "Servis zaten yok: $ServiceName" }

if ($RemoveFiles -and (Test-Path $InstallDir)) {
    Get-ChildItem -LiteralPath $InstallDir -Force | Where-Object { $_.Name -notin '.env', 'data' } |
        ForEach-Object { Remove-Item -LiteralPath $_.FullName -Recurse -Force }
    Write-Host "Program dosyalari silindi; .env ve data\ korundu: $InstallDir"
} else {
    Write-Host "Dosyalar korundu: $InstallDir"
}
