param([string]$Root)
# API duman testi. API_KEY .env'den okunur, ekrana yazılmaz. WOLVOX'a yazma yok (DRY_RUN).
$ErrorActionPreference = 'Continue'
$key = ((Get-Content (Join-Path $Root '.env')) | Where-Object { $_ -cmatch '^API_KEY=' } | Select-Object -First 1).Substring(8)
$base = 'http://localhost:5080'
$ok = 0; $fail = 0

function Call($method, $path, $body = $null, [switch]$NoKey) {
    $h = @{}; if (-not $NoKey) { $h['X-Api-Key'] = $key }
    $args = @{ Uri = "$base$path"; Method = $method; Headers = $h; UseBasicParsing = $true; ContentType = 'application/json; charset=utf-8' }
    if ($body) { $args.Body = [Text.Encoding]::UTF8.GetBytes($body) }
    try { $r = Invoke-WebRequest @args; return @{ Code = [int]$r.StatusCode; Body = [Text.Encoding]::UTF8.GetString($r.RawContentStream.ToArray()) } }
    catch {
        $resp = $_.Exception.Response
        if ($resp) { $sr = New-Object IO.StreamReader($resp.GetResponseStream(), [Text.Encoding]::UTF8); return @{ Code = [int]$resp.StatusCode; Body = $sr.ReadToEnd() } }
        return @{ Code = -1; Body = $_.Exception.Message }
    }
}
function Check($name, $res, $expectCode, $mustContain = $null) {
    $pass = $res.Code -eq $expectCode -and (-not $mustContain -or $res.Body -match [regex]::Escape($mustContain))
    if ($pass) { $script:ok++ } else { $script:fail++ }
    $snippet = ($res.Body -replace '\s+', ' '); if ($snippet.Length -gt 180) { $snippet = $snippet.Substring(0, 180) + '…' }
    "{0} {1,-48} HTTP {2} (beklenen {3})  {4}" -f ($(if ($pass) { 'OK  ' } else { 'FAIL' })), $name, $res.Code, $expectCode, $snippet
}

# API hazır olana kadar bekle
for ($i = 0; $i -lt 30; $i++) { if ((Call GET '/api/health' -NoKey).Code -in 200, 503) { break }; Start-Sleep -Seconds 1 }

$id = 'API-TEST-' + (Get-Date -Format 'HHmmss')
$inv = @"
{ "external_id": "$id", "customer": { "code": "PBE1624" }, "invoice": { "type": "SALE", "currency": "TRY", "description": "API TEST" },
  "items": [ { "stock_code": "ST06042", "quantity": 1, "unit": "ADET", "unit_price": 100.00, "vat_rate": 20 } ], "totals": { "grand_total": 120.00 } }
"@
$inv2 = $inv.Replace('"unit_price": 100.00', '"unit_price": 200.00').Replace('"grand_total": 120.00', '"grand_total": 240.00')

Check 'health (anahtarsız)'                    (Call GET '/api/health' -NoKey) 200 '"status":"ok"'
Check 'anahtarsız istek → 401'                  (Call GET "/api/v1/invoices/$id" -NoKey) 401 'UNAUTHORIZED'
Check 'cari arama (kod)'                        (Call GET '/api/v1/customers/search?code=PBE1624') 200 'PBE1624'
Check 'cari arama (yok)'                        (Call GET '/api/v1/customers/search?code=YOKYOK') 404 'CUSTOMER_NOT_FOUND'
Check 'stok arama'                              (Call GET '/api/v1/stocks/search?code=ST06042') 200 'TEST-STOK'
Check 'yeni fatura → 202 APPROVAL_REQUIRED'     (Call POST '/api/v1/invoices' $inv) 202 'APPROVAL_REQUIRED'
Check 'aynı istek tekrar → 200 replayed'        (Call POST '/api/v1/invoices' $inv) 200 '"replayed":true'
Check 'aynı id farklı içerik → 409'             (Call POST '/api/v1/invoices' $inv2) 409 'DUPLICATE_REQUEST'
Check 'revizyon (PUT) → 200, 240'               (Call PUT "/api/v1/invoices/$id" $inv2) 200 '"grand_total":240'
Check 'bilinmeyen alan → 400'                   (Call POST '/api/v1/invoices' $inv.Replace('"description"', '"yeni_alan": 1, "description"')) 400 'JSON'
Check 'yanlış toplam → 422 TOTAL_MISMATCH'      (Call POST '/api/v1/invoices' $inv.Replace($id, "$id-X").Replace('120.00 }', '121.00 }')) 422 'TOTAL_MISMATCH'
Check 'durum'                                   (Call GET "/api/v1/invoices/$id/status") 200 'APPROVAL_REQUIRED'
Check 'onay → DRY_RUN plan (yazma yok)'         (Call POST "/api/v1/invoices/$id/approve") 200 '"dry_run":true'
Check 'onay sonrası hâlâ onay bekliyor'         (Call GET "/api/v1/invoices/$id/status") 200 'APPROVAL_REQUIRED'
Check 'iptal → 200 CANCELLED'                   (Call POST "/api/v1/invoices/$id/cancel") 200 'CANCELLED'
Check 'iptal edilmişi onaylama → 409'           (Call POST "/api/v1/invoices/$id/approve") 409 'REVISION_NOT_ALLOWED'
Check 'yazılmış faturayı (ENT-TEST-0001) revize → 409' (Call PUT '/api/v1/invoices/ENT-TEST-0001' $inv.Replace($id, 'ENT-TEST-0001')) 409 'REVISION_NOT_ALLOWED'
Check 'olmayan kayıt → 404'                     (Call GET '/api/v1/invoices/YOK-YOK') 404 'NOT_FOUND'
"--- sonuç: $ok başarılı, $fail başarısız"
