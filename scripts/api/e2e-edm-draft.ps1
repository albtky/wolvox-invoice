param([string]$Root, [string]$RequestFile)
# API uçtan uca e-belge testi (WEB): POST → approve → WOLVOX'a yazım → EDM taslak → geri yazım → GET.
# API çalışıyor olmalı (yazma/e-belge/EDM izinleri açık .env ile). API_KEY .env'den okunur, ekrana yazılmaz.
$ErrorActionPreference = 'Continue'
$key = ((Get-Content (Join-Path $Root '.env')) | Where-Object { $_ -cmatch '^API_KEY=' } | Select-Object -First 1).Substring(8)
$base = 'http://localhost:5080'
function Call($method, $path, $body = $null) {
    $args = @{ Uri = "$base$path"; Method = $method; Headers = @{ 'X-Api-Key' = $key }; UseBasicParsing = $true; ContentType = 'application/json; charset=utf-8'; TimeoutSec = 180 }
    if ($body) { $args.Body = [Text.Encoding]::UTF8.GetBytes($body) }
    try { $r = Invoke-WebRequest @args; return @{ Code = [int]$r.StatusCode; Body = [Text.Encoding]::UTF8.GetString($r.RawContentStream.ToArray()) } }
    catch {
        $resp = $_.Exception.Response
        if ($resp) { $sr = New-Object IO.StreamReader($resp.GetResponseStream(), [Text.Encoding]::UTF8); return @{ Code = [int]$resp.StatusCode; Body = $sr.ReadToEnd() } }
        return @{ Code = -1; Body = $_.Exception.Message }
    }
}
for ($i = 0; $i -lt 60; $i++) { if ((Call GET '/api/health').Code -in 200, 503) { break }; Start-Sleep -Seconds 1 }

$body = [IO.File]::ReadAllText($RequestFile)
$id = ($body | ConvertFrom-Json).external_id
$r = Call POST '/api/v1/invoices' $body;                 "POST     HTTP $($r.Code): $($r.Body)"
$r = Call POST "/api/v1/invoices/$id/approve";           "APPROVE  HTTP $($r.Code): $($r.Body)"
$r = Call GET "/api/v1/invoices/$id";                    "GET      HTTP $($r.Code): $($r.Body)"
