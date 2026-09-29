<#
  WOLVOX test DB diff aracı (read-only).

  Akış (tek test şirketi DB'si üzerinde):
    1) snapshot -Label before      # manuel faturadan ÖNCE
    2) WOLVOX'ta manuel test faturası kes
    3) snapshot -Label after       # manuel faturadan SONRA
    4) compare  -From before -To after   → docs/wolvox-invoice-db-diff.md

  İki ayrı DB kopyası için: snapshot'ları -Database ile farklı dosyalardan alıp aynı şekilde compare edin.

  Snapshot içeriği:
    - Satır sayısı <= -ValueRowLimit olan ve tek kolonlu PK'lı tablolar: satırın TÜM değerleri
      (kolon bazlı diff yapılabilir)
    - Daha büyük PK'lı tablolar: satır başına HASH (yalnızca değişti/değişmedi)
    - PK'sız tablolar: tablo düzeyi COUNT + SUM(HASH)
    - Generator değerleri: GEN_ID(g, 0)  (artırmaz)
    - BLOB kolonları: yalnızca uzunluk

  Güvenlik:
    - Yalnızca READ ONLY transaction + SELECT, sonunda ROLLBACK.
    - Üretilen SQL'de yazma/DDL varsa veya GEN_ID artımı 0 değilse çalışma reddedilir.
    - Hedef, .env'deki production DB (WOLVOX_HOST + WOLVOX_DATABASE) ise reddedilir.
    - Şifre yalnızca ISC_PASSWORD ortam değişkeniyle isql'e verilir, loglanmaz.

  .env: WOLVOX_TEST_HOST, WOLVOX_TEST_PORT, WOLVOX_TEST_USER, WOLVOX_TEST_PASSWORD, WOLVOX_TEST_DB

  Kullanım:
    powershell -ExecutionPolicy Bypass -File scripts\diff\compare-wolvox-db.ps1 -Mode snapshot -Label before
    powershell -ExecutionPolicy Bypass -File scripts\diff\compare-wolvox-db.ps1 -Mode snapshot -Label after
    powershell -ExecutionPolicy Bypass -File scripts\diff\compare-wolvox-db.ps1 -Mode compare -From before -To after
#>
param(
    [Parameter(Mandatory)][ValidateSet('snapshot', 'compare')][string]$Mode,
    [string]$Label,
    [string]$Database,
    [string]$From = 'before',
    [string]$To = 'after',
    [int]$ValueRowLimit = 1000,
    [string]$Report = 'wolvox-invoice-db-diff.md'
)
$ErrorActionPreference = 'Stop'
$root   = Resolve-Path (Join-Path $PSScriptRoot '..\..')
$isql   = 'C:\Program Files (x86)\Firebird\Firebird_2_5\bin\isql.exe'
$rawDir = Join-Path $root 'docs\diff'
$enc    = [Text.Encoding]::GetEncoding(1254)
$utf8   = New-Object Text.UTF8Encoding $false
$US     = [char]31   # kolon ayırıcı
$NULL_  = '~'        # NULL işareti

# ---------- config ----------
$cfg = @{}
Get-Content (Join-Path $root '.env') | Where-Object { $_ -cmatch '^\s*[A-Z_]+\s*=' } | ForEach-Object {
    $k, $v = $_ -split '=', 2
    $cfg[$k.Trim()] = $v.Trim().Trim('"')
}
function Get-Dsn([string]$db) {
    $port = if ($cfg['WOLVOX_TEST_PORT']) { "/$($cfg['WOLVOX_TEST_PORT'])" } else { '' }
    "$($cfg['WOLVOX_TEST_HOST'])$port`:$db"
}

# ---------- isql helper ----------
$forbidden = '\b(INSERT|UPDATE|DELETE|MERGE|ALTER|CREATE|RECREATE|DROP|GRANT|REVOKE|EXECUTE|COMMIT|NEXT\s+VALUE|SET\s+GENERATOR|SET\s+STATISTICS)\b'
function Assert-ReadOnlySql([string]$sql) {
    # tanımlayıcı ve string literal'leri çıkararak kontrol et (ör. "UPDATE_RULE" kolon adı)
    $code = [regex]::Replace($sql, '"[^"]*"', '""')
    $code = [regex]::Replace($code, "'[^']*'", "''")
    $hit = [regex]::Match($code, $forbidden, 'IgnoreCase, CultureInvariant')
    if ($hit.Success) { throw "Üretilen SQL'de izin verilmeyen ifade: $($hit.Value)" }
    if ([regex]::IsMatch($code, 'GEN_ID\s*\(\s*[^,]+,(?!\s*0\s*\))', 'IgnoreCase, CultureInvariant')) { throw 'GEN_ID yalnızca 0 artımla kullanılabilir.' }
    if (-not [regex]::IsMatch($code, '^\s*SET\s+TRANSACTION\s+READ\s+ONLY', 'IgnoreCase, CultureInvariant')) { throw 'SQL READ ONLY transaction ile başlamalı.' }
}
function Invoke-Isql([string]$db, [string]$body) {
    $sql = "SET TRANSACTION READ ONLY ISOLATION LEVEL SNAPSHOT;`r`n$body`r`nROLLBACK;`r`n"
    Assert-ReadOnlySql $sql
    $in = [IO.Path]::GetTempFileName(); $out = [IO.Path]::GetTempFileName()
    [IO.File]::WriteAllText($in, $sql, $enc)
    try {
        $env:ISC_USER = $cfg['WOLVOX_TEST_USER']; $env:ISC_PASSWORD = $cfg['WOLVOX_TEST_PASSWORD']
        & $isql -q -m -ch WIN1254 -i $in -o $out (Get-Dsn $db)
        $exit = $LASTEXITCODE
    } finally {
        Remove-Item Env:\ISC_PASSWORD, Env:\ISC_USER -ErrorAction SilentlyContinue
    }
    $lines = [IO.File]::ReadAllLines($out, $enc)
    Remove-Item $in, $out
    $err = $lines | Where-Object { $_ -match 'Statement failed|SQLSTATE' } | Select-Object -First 3
    if ($exit -ne 0 -or $err) { throw "isql hata ($db): $($err -join ' / ')" }
    return $lines
}
function Get-Tagged([string[]]$lines, [string]$tag) {
    $p = "@@$tag|"
    foreach ($l in $lines) { if ($l.StartsWith($p)) { $l.TrimEnd().Substring($p.Length) } }
}

# =====================================================================
if ($Mode -eq 'snapshot') {
    if (-not $Label) { throw '-Label gerekli (ör. before / after)' }
    if (-not $Database) { $Database = $cfg['WOLVOX_TEST_DB'] }
    foreach ($k in 'WOLVOX_TEST_HOST', 'WOLVOX_TEST_USER', 'WOLVOX_TEST_PASSWORD') { if (-not $cfg[$k]) { throw ".env içinde $k boş" } }
    if (-not $Database) { throw '.env içinde WOLVOX_TEST_DB boş (veya -Database verin)' }
    if ($cfg['WOLVOX_DATABASE'] -and $Database -ieq $cfg['WOLVOX_DATABASE'] -and $cfg['WOLVOX_TEST_HOST'] -ieq $cfg['WOLVOX_HOST']) {
        throw "Hedef production DB ile aynı ($($cfg['WOLVOX_HOST']):$Database). Çalıştırma iptal."
    }

    Write-Host "Metadata okunuyor: $(Get-Dsn $Database)"
    $meta = Invoke-Isql $Database @"
SELECT '@@C|' || TRIM(RF.RDB`$RELATION_NAME) || '|' || TRIM(RF.RDB`$FIELD_NAME) || '|' || F.RDB`$FIELD_TYPE
       || '|' || COALESCE(F.RDB`$CHARACTER_LENGTH, F.RDB`$FIELD_LENGTH, 0) || '|' || IIF(F.RDB`$COMPUTED_BLR IS NULL, 0, 1)
FROM RDB`$RELATION_FIELDS RF
JOIN RDB`$FIELDS F ON F.RDB`$FIELD_NAME = RF.RDB`$FIELD_SOURCE
JOIN RDB`$RELATIONS R ON R.RDB`$RELATION_NAME = RF.RDB`$RELATION_NAME
WHERE COALESCE(R.RDB`$SYSTEM_FLAG, 0) = 0 AND R.RDB`$VIEW_BLR IS NULL
ORDER BY RF.RDB`$RELATION_NAME, RF.RDB`$FIELD_POSITION;
SELECT '@@P|' || TRIM(RC.RDB`$RELATION_NAME) || '|' || TRIM(S.RDB`$FIELD_NAME)
FROM RDB`$RELATION_CONSTRAINTS RC
JOIN RDB`$INDEX_SEGMENTS S ON S.RDB`$INDEX_NAME = RC.RDB`$INDEX_NAME
WHERE RC.RDB`$CONSTRAINT_TYPE = 'PRIMARY KEY';
SELECT '@@N|' || TRIM(RDB`$GENERATOR_NAME) FROM RDB`$GENERATORS WHERE COALESCE(RDB`$SYSTEM_FLAG, 0) = 0;
"@
    $tables = [ordered]@{}
    foreach ($l in Get-Tagged $meta 'C') {
        $t, $f, $ty, $len, $comp = $l -split '\|'
        if ($comp -eq '1') { continue }
        if (-not $tables.Contains($t)) { $tables[$t] = New-Object System.Collections.ArrayList }
        [void]$tables[$t].Add([pscustomobject]@{ F = $f; Ty = [int]$ty; Len = [int]$len })
    }
    $pk = @{}
    foreach ($l in Get-Tagged $meta 'P') { $t, $f = $l -split '\|'; $pk[$t] = @(@($pk[$t]) + $f | Where-Object { $_ }) }
    $generators = @(Get-Tagged $meta 'N')

    # satır sayıları
    $cntSql = ($tables.Keys | ForEach-Object { "SELECT '@@K|$_|' || COUNT(*) FROM `"$_`";" }) -join "`r`n"
    $counts = @{}
    foreach ($l in Get-Tagged (Invoke-Isql $Database $cntSql) 'K') { $t, $n = $l -split '\|'; $counts[$t] = [int64]$n }
    Write-Host "Tablo: $($tables.Count) (dolu: $(@($counts.Keys | Where-Object { $counts[$_] -gt 0 }).Count)), generator: $($generators.Count)"

    function Get-ColExpr($c) {
        $q = '"' + $c.F + '"'
        switch ($c.Ty) {
            # CR/LF ve kolon ayırıcı (ASCII 31) kaçışlanır: isql çıktısında satır bölünmesin, kolonlar kaymasın
            { $_ -in 14, 37 } { return "COALESCE(REPLACE(REPLACE(REPLACE($q, ASCII_CHAR(13), '\r'), ASCII_CHAR(10), '\n'), ASCII_CHAR(31), '\x1f'), '$NULL_')", ($c.Len * 4) }
            261               { return "COALESCE(CAST(OCTET_LENGTH($q) AS VARCHAR(20)), '$NULL_')", 20 }
            default           { return "COALESCE(CAST($q AS VARCHAR(40)), '$NULL_')", 40 }
        }
    }
    $sb = New-Object Text.StringBuilder
    foreach ($t in $tables.Keys) {
        # kolonları ~8000 karakterlik parçalara böl (Firebird string limiti 32765)
        $chunks = @(); $cur = @(); $size = 0
        foreach ($c in $tables[$t]) {
            $e, $n = Get-ColExpr $c
            if ($size + $n + 1 -gt 8000 -and $cur.Count) { $chunks += , $cur; $cur = @(); $size = 0 }
            $cur += $e; $size += $n + 1
        }
        if ($cur.Count) { $chunks += , $cur }
        $exprs = @($chunks | ForEach-Object { $_ -join ' || ASCII_CHAR(31) || ' })
        $key = @($pk[$t] | Where-Object { $_ })
        if (@($key).Count -eq 1) {
            $k = "CAST(`"$($key[0])`" AS VARCHAR(40))"
            if ($counts[$t] -eq 0) { continue }
            if ($counts[$t] -le $ValueRowLimit) {
                for ($i = 0; $i -lt $exprs.Count; $i++) {
                    [void]$sb.AppendLine("SELECT '@@V|$t|' || $k || '|$i|' || $($exprs[$i]) FROM `"$t`";")
                }
            } else {
                $h = ($exprs | ForEach-Object { "HASH($_)" }) -join " || ':' || "
                [void]$sb.AppendLine("SELECT '@@H|$t|' || $k || '|' || $h FROM `"$t`";")
            }
        } else {
            $h = ($exprs | ForEach-Object { "HASH($_)" }) -join " || ':' || "
            [void]$sb.AppendLine("SELECT '@@T|$t|' || COUNT(*) || '|' || COALESCE(SUM(HASH($h)), 0) FROM `"$t`";")
        }
    }
    foreach ($g in $generators) { [void]$sb.AppendLine("SELECT '@@G|$g|' || GEN_ID(`"$g`", 0) FROM RDB`$DATABASE;") }

    Write-Host 'Snapshot alınıyor...'
    $data = Invoke-Isql $Database $sb.ToString()
    New-Item -ItemType Directory -Force $rawDir | Out-Null
    $file = Join-Path $rawDir "snapshot-$Label.txt"
    $outLines = New-Object System.Collections.Generic.List[string]
    $outLines.Add("@@M|dsn|$(Get-Dsn $Database)"); $outLines.Add("@@M|time|$(Get-Date -Format s)")
    foreach ($l in $meta + $data) { if ($l.StartsWith('@@')) { $outLines.Add($l.TrimEnd()) } }
    foreach ($t in $counts.Keys) { $outLines.Add("@@K|$t|$($counts[$t])") }
    [IO.File]::WriteAllLines($file, $outLines, $utf8)
    Write-Host "Snapshot: $file ($($outLines.Count) satır)"
    exit 0
}

# =====================================================================
# compare
# Büyük snapshot'larda hız için okuma ve satır eşleştirme C# ile yapılır.
Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

public class WxSnapshot {
    public Dictionary<string, string> Meta = new Dictionary<string, string>();
    public Dictionary<string, List<string>> Cols = new Dictionary<string, List<string>>();
    public Dictionary<string, List<string>> Pk = new Dictionary<string, List<string>>();
    public Dictionary<string, Dictionary<string, SortedDictionary<int, string>>> VRaw = new Dictionary<string, Dictionary<string, SortedDictionary<int, string>>>();
    public Dictionary<string, Dictionary<string, string[]>> V = new Dictionary<string, Dictionary<string, string[]>>();
    public Dictionary<string, Dictionary<string, string>> H = new Dictionary<string, Dictionary<string, string>>();
    public Dictionary<string, string> T = new Dictionary<string, string>();
    public Dictionary<string, long> G = new Dictionary<string, long>();
    public Dictionary<string, long> K = new Dictionary<string, long>();
    public int Incomplete;   // kolon sayısı eksik okunan satır (eski snapshot'larda CR/LF bölünmesi)

    static List<string> L(Dictionary<string, List<string>> d, string k) { List<string> l; if (!d.TryGetValue(k, out l)) { l = new List<string>(); d[k] = l; } return l; }

    public static WxSnapshot Load(string path) {
        var s = new WxSnapshot();
        foreach (var l in File.ReadLines(path, new UTF8Encoding(false))) {
            if (l.Length < 5 || !l.StartsWith("@@")) continue;
            char tag = l[2]; string rest = l.Substring(4);
            switch (tag) {
                case 'M': { var a = rest.Split(new[] { '|' }, 2); s.Meta[a[0]] = a.Length > 1 ? a[1] : ""; break; }
                case 'C': { var a = rest.Split('|'); if (a.Length > 4 && a[4] != "1") L(s.Cols, a[0]).Add(a[1]); break; }
                case 'P': { var a = rest.Split('|'); if (a.Length > 1 && a[1] != "") L(s.Pk, a[0]).Add(a[1]); break; }
                case 'V': {
                    var a = rest.Split(new[] { '|' }, 4);
                    Dictionary<string, SortedDictionary<int, string>> t;
                    if (!s.VRaw.TryGetValue(a[0], out t)) { t = new Dictionary<string, SortedDictionary<int, string>>(); s.VRaw[a[0]] = t; }
                    SortedDictionary<int, string> r;
                    if (!t.TryGetValue(a[1], out r)) { r = new SortedDictionary<int, string>(); t[a[1]] = r; }
                    r[int.Parse(a[2])] = a.Length > 3 ? a[3] : "";
                    break;
                }
                case 'H': {
                    var a = rest.Split(new[] { '|' }, 3);
                    Dictionary<string, string> t;
                    if (!s.H.TryGetValue(a[0], out t)) { t = new Dictionary<string, string>(); s.H[a[0]] = t; }
                    t[a[1]] = a[2]; break;
                }
                case 'T': { var a = rest.Split(new[] { '|' }, 2); s.T[a[0]] = a[1]; break; }
                case 'G': { var a = rest.Split('|'); s.G[a[0]] = long.Parse(a[1]); break; }
                case 'K': { var a = rest.Split('|'); s.K[a[0]] = long.Parse(a[1]); break; }
            }
        }
        char us = (char)31;
        foreach (var t in s.VRaw) {
            var d = new Dictionary<string, string[]>();
            List<string> cols; int expected = s.Cols.TryGetValue(t.Key, out cols) ? cols.Count : -1;
            foreach (var r in t.Value) {
                var vals = string.Join(us.ToString(), r.Value.Values).Split(us);
                if (expected >= 0 && vals.Length != expected) s.Incomplete++;
                d[r.Key] = vals;
            }
            s.V[t.Key] = d;
        }
        s.VRaw = null;
        return s;
    }

    public string[] Values(string t, string k) {
        Dictionary<string, string[]> d; string[] v;
        return V.TryGetValue(t, out d) && d.TryGetValue(k, out v) ? v : null;
    }
    public string[] ColsOf(string t) { List<string> l; return Cols.TryGetValue(t, out l) ? l.ToArray() : new string[0]; }
    public string[] PkOf(string t) { List<string> l; return Pk.TryGetValue(t, out l) ? l.ToArray() : new string[0]; }
    public string TableSig(string t) { string v; return T.TryGetValue(t, out v) ? v : null; }
    public string Count(string t) { long v; return K.TryGetValue(t, out v) ? v.ToString() : ""; }

    IEnumerable<string> Keys(string t) {
        Dictionary<string, string[]> d; Dictionary<string, string> h;
        if (V.TryGetValue(t, out d)) return d.Keys;
        if (H.TryGetValue(t, out h)) return h.Keys;
        return new string[0];
    }
    string Sig(string t, string k) {
        Dictionary<string, string[]> d; Dictionary<string, string> h; string[] v; string hv;
        if (V.TryGetValue(t, out d) && d.TryGetValue(k, out v)) return string.Join("\u001f", v);
        if (H.TryGetValue(t, out h) && h.TryGetValue(k, out hv)) return "H:" + hv;
        return null;
    }
    static long Num(string k) { long n; return long.TryParse(k, out n) ? n : long.MaxValue; }

    // [added, removed, updated]
    public static string[][] DiffRows(WxSnapshot a, WxSnapshot b, string t) {
        var ka = new HashSet<string>(a.Keys(t)); var kb = new HashSet<string>(b.Keys(t));
        var added = kb.Where(k => !ka.Contains(k)).OrderBy(Num).ThenBy(k => k).ToArray();
        var removed = ka.Where(k => !kb.Contains(k)).OrderBy(Num).ThenBy(k => k).ToArray();
        var updated = kb.Where(k => ka.Contains(k) && a.Sig(t, k) != b.Sig(t, k)).OrderBy(Num).ThenBy(k => k).ToArray();
        return new[] { added, removed, updated };
    }
}
'@

function Read-Snapshot([string]$name) {
    $file = Join-Path $rawDir "snapshot-$name.txt"
    if (-not (Test-Path $file)) { throw "Snapshot yok: $file" }
    Write-Host "Okunuyor: $file"
    [WxSnapshot]::Load($file)
}
$A = Read-Snapshot $From
$B = Read-Snapshot $To

function Format-Val([string]$v) { if ($v -eq $NULL_) { 'NULL' } else { $v.TrimEnd() } }

$allTables = @(@($A.Cols.Keys) + @($B.Cols.Keys) | Sort-Object -Unique)
$md = New-Object Text.StringBuilder
function W([string]$s = '') { [void]$md.AppendLine($s) }
W '# WOLVOX Manuel Fatura DB Diff'
W
W "- ÖNCE : ``$($A.Meta['dsn'])`` @ $($A.Meta['time']) (snapshot-$From)"
W "- SONRA: ``$($B.Meta['dsn'])`` @ $($B.Meta['time']) (snapshot-$To)"
if ($A.Incomplete + $B.Incomplete -gt 0) {
    W "- **UYARI:** eksik kolonla okunmuş satır var (ÖNCE: $($A.Incomplete), SONRA: $($B.Incomplete)). Bu satırlardaki bazı kolon değişiklikleri görünmeyebilir; snapshot'ları güncel araçla yeniden alın."
    Write-Warning "Eksik kolonlu satır: ÖNCE=$($A.Incomplete) SONRA=$($B.Incomplete)"
}
W "- Yöntem: salt okunur snapshot. <= $ValueRowLimit satırlı tablolarda kolon bazlı, büyük tablolarda HASH bazlı karşılaştırma. BLOB: yalnızca uzunluk. Generator: GEN_ID(g, 0)."
W
$summary = @(); $details = New-Object Text.StringBuilder
foreach ($t in $allTables) {
    $cols = @(if ($B.ColsOf($t).Count) { $B.ColsOf($t) } else { $A.ColsOf($t) })
    $key = @(if ($B.PkOf($t).Count) { $B.PkOf($t) } else { $A.PkOf($t) })
    if ($key.Count -ne 1) {
        if ($A.TableSig($t) -ne $B.TableSig($t)) { $summary += "| ``$t`` | (PK yok) | | | | tablo düzeyi değişti: ``$($A.TableSig($t) -replace '\|', '/')`` → ``$($B.TableSig($t) -replace '\|', '/')`` (count/hash) |" }
        continue
    }
    $r = [WxSnapshot]::DiffRows($A, $B, $t)
    $added = $r[0]; $removed = $r[1]; $updated = $r[2]
    if (-not ($added.Count + $removed.Count + $updated.Count)) { continue }
    $summary += "| ``$t`` | $($key[0]) | $($added.Count) | $($removed.Count) | $($updated.Count) | satır: $($A.Count($t)) → $($B.Count($t)) |"

    [void]$details.AppendLine(); [void]$details.AppendLine("### $t")
    foreach ($k in $added) {
        [void]$details.AppendLine(); [void]$details.AppendLine("**Eklendi** ``$($key[0]) = $k``")
        $vals = $B.Values($t, $k)
        if ($vals) {
            [void]$details.AppendLine(); [void]$details.AppendLine('| Kolon | Değer |'); [void]$details.AppendLine('|---|---|')
            for ($i = 0; $i -lt $cols.Count; $i++) {
                $v = Format-Val $vals[$i]
                if ($v -ne 'NULL' -and $v -ne '' -and $v -ne '0' -and $v -notmatch '^0\.0+$') { [void]$details.AppendLine("| $($cols[$i]) | ``$($v -replace '\|', '\|')`` |") }
            }
            [void]$details.AppendLine("_(NULL / boş / 0 değerli kolonlar gösterilmedi)_")
        } else { [void]$details.AppendLine('_(büyük tablo: yalnızca HASH saklandı)_') }
    }
    foreach ($k in $updated) {
        [void]$details.AppendLine(); [void]$details.AppendLine("**Güncellendi** ``$($key[0]) = $k``")
        $va = $A.Values($t, $k); $vb = $B.Values($t, $k)
        if ($va -and $vb) {
            [void]$details.AppendLine(); [void]$details.AppendLine('| Kolon | Önce | Sonra |'); [void]$details.AppendLine('|---|---|---|')
            for ($i = 0; $i -lt $cols.Count; $i++) {
                if ($va[$i] -ne $vb[$i]) { [void]$details.AppendLine("| $($cols[$i]) | ``$((Format-Val $va[$i]) -replace '\|', '\|')`` | ``$((Format-Val $vb[$i]) -replace '\|', '\|')`` |") }
            }
        } else { [void]$details.AppendLine('_(büyük tablo: yalnızca HASH saklandı, kolon detayı yok)_') }
    }
    foreach ($k in $removed) { [void]$details.AppendLine(); [void]$details.AppendLine("**Silindi** ``$($key[0]) = $k``") }
}

W '## Değişen tablolar'
W
W '| Tablo | PK | Eklenen | Silinen | Güncellenen | Not |'
W '|---|---|---|---|---|---|'
if ($summary) { $summary | ForEach-Object { W $_ } } else { W '| (değişiklik yok) | | | | | |' }
W
W '## Generator değişimleri'
W
W '| Generator | Önce | Sonra | Fark |'
W '|---|---|---|---|'
$gens = @(@($A.G.Keys) + @($B.G.Keys) | Sort-Object -Unique | Where-Object { -not ($A.G.ContainsKey($_) -and $B.G.ContainsKey($_)) -or $A.G[$_] -ne $B.G[$_] })
if ($gens) { foreach ($g in $gens) { W "| ``$g`` | $($A.G[$g]) | $($B.G[$g]) | $($B.G[$g] - $A.G[$g]) |" } } else { W '| (değişiklik yok) | | | |' }
W
W '## Satır detayları'
[void]$md.Append($details.ToString())

# Raporlar gerçek veri içerebilir: varsayılan konum git dışı docs/diff/
$reportPath = Join-Path $rawDir $Report
[IO.File]::WriteAllText($reportPath, $md.ToString(), $utf8)
Write-Host "Değişen tablo: $($summary.Count), değişen generator: $($gens.Count)"
Write-Host "Rapor: $reportPath"
