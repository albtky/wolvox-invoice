using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Wolvox.Invoice.Core.Invoice;

namespace Wolvox.Invoice.Core.Idempotency;

public sealed record SubmissionRecord(
    string ExternalId,
    string RequestHash,
    InvoiceStatus Status,
    string? ErrorCode,
    long? WolvoxInvoiceId,
    string? WolvoxInvoiceNo,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string? EdmUuid = null,          // e-belge ETTN (EDM'ye yüklemeden ÖNCE yazılır: çift yüklemeye karşı)
    string? EdmInvoiceNo = null);    // EDM'nin verdiği GİB numarası

public enum ReserveOutcome
{
    /// <summary>Yeni kayıt açıldı.</summary>
    Reserved,

    /// <summary>Önceki deneme FAILED idi ve WOLVOX'a yazılmamıştı; yeniden işlenebilir.</summary>
    RetryAllowed,

    /// <summary>external_id daha önce işlendi → DUPLICATE_REQUEST.</summary>
    Duplicate,
}

public sealed record ReserveResult(ReserveOutcome Outcome, SubmissionRecord? Existing);

/// <summary>
/// Entegrasyonun kendi SQLite deposu: external_id idempotency'si ve adım bazlı audit log.
/// WOLVOX DB'sine hiçbir şey yazmaz.
/// </summary>
public sealed partial class SubmissionStore : IDisposable
{
    private readonly SqliteConnection _conn;
    private readonly object _gate = new();

    public SubmissionStore(string connectionString)
    {
        _conn = new SqliteConnection(connectionString);
        _conn.Open();
        Exec("""
            PRAGMA journal_mode = WAL;
            CREATE TABLE IF NOT EXISTS submissions (
                external_id       TEXT PRIMARY KEY,
                request_hash      TEXT NOT NULL,
                status            TEXT NOT NULL,
                error_code        TEXT,
                wolvox_invoice_id INTEGER,
                wolvox_invoice_no TEXT,
                created_at        TEXT NOT NULL,
                updated_at        TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS audit_log (
                id          INTEGER PRIMARY KEY AUTOINCREMENT,
                ts          TEXT NOT NULL,
                request_id  TEXT NOT NULL,
                external_id TEXT,
                step        TEXT NOT NULL,
                status      TEXT NOT NULL,
                error_code  TEXT,
                duration_ms INTEGER,
                detail      TEXT
            );
            CREATE INDEX IF NOT EXISTS ix_audit_external_id ON audit_log(external_id);
            """);
        // Geçiş: onay sonradan geldiğinde plan kurabilmek için isteğin kendisi saklanır
        if (!ColumnExists("submissions", "request_json"))
            Exec("ALTER TABLE submissions ADD COLUMN request_json TEXT");
        // Geçiş: WOLVOX'ta silinen/iptal edilen faturanın Kolay Fatura listesinden kaldırılması (kayıt silinmez, gizlenir: idempotency + iz)
        if (!ColumnExists("submissions", "hidden_at")) Exec("ALTER TABLE submissions ADD COLUMN hidden_at TEXT");
        if (!ColumnExists("submissions", "hidden_by")) Exec("ALTER TABLE submissions ADD COLUMN hidden_by TEXT");
        // Geçiş: EDM (e-belge) alanları
        if (!ColumnExists("submissions", "edm_uuid")) Exec("ALTER TABLE submissions ADD COLUMN edm_uuid TEXT");
        if (!ColumnExists("submissions", "edm_invoice_no")) Exec("ALTER TABLE submissions ADD COLUMN edm_invoice_no TEXT");
        // Gelen e-fatura → alış faturası: tedarikçinin ürünü ↔ WOLVOX stok kartı (kullanıcının seçimi hatırlanır, 2026-10-08)
        Exec("""
            CREATE TABLE IF NOT EXISTS purchase_item_map (
                supplier_tax_id TEXT NOT NULL,
                item_key        TEXT NOT NULL,
                stock_code      TEXT NOT NULL,
                updated_at      TEXT NOT NULL,
                updated_by      TEXT,
                PRIMARY KEY (supplier_tax_id, item_key)
            );
            """);
        InitRecurring();   // periyodik fatura planları (SubmissionStore.Recurring.cs)
        InitAccountant();  // mali müşavir (GİB) bilgileri (SubmissionStore.Accountant.cs)
        InitStockCount();  // stok sayım oturumları (SubmissionStore.StockCount.cs; WOLVOX'a yazmaz)
        InitCollection();  // cari tahsilat/tediye kayıtları (SubmissionStore.Collection.cs)
        InitShopFloor();   // atölye (iş emri / operasyon / barkod; SubmissionStore.ShopFloor.cs)
        InitProduction();  // üretim modülü (SubmissionStore.Production.cs; WOLVOX'a yazmaz)
        InitModules();     // modül aktif / pasif ayarları (SubmissionStore.Modules.cs; şirket başına)
        InitCompanyProfile();  // şirket profili + logo (SubmissionStore.CompanyProfile.cs; belge çıktısı)
        InitDocuments();   // sipariş / teklif (SubmissionStore.Documents.cs; WOLVOX'a yazmaz)
        InitDespatch();   // e-İrsaliye (SubmissionStore.Despatch.cs; WOLVOX'a yazmaz)
        InitBank();        // banka ekstresi hareketleri + karşı taraf → cari eşlemeleri (SubmissionStore.Bank.cs; WOLVOX'a yazmaz)
        InitPartner();     // Uzaktan Destek paneli kayıtları (SubmissionStore.Partner.cs; WOLVOX'a yazmaz)
        InitSales();       // satış kapısı kayıtları ve ürün eşlemesi (SubmissionStore.Sales.cs; WOLVOX'a yazmaz)
    }

    /// <summary>Tedarikçinin (VKN/TCKN) hatırlanan ürün eşlemeleri: ürün anahtarı → WOLVOX stok kodu.</summary>
    public IReadOnlyDictionary<string, string> GetItemMappings(string supplierTaxId)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT item_key, stock_code FROM purchase_item_map WHERE supplier_tax_id = $t";
            cmd.Parameters.AddWithValue("$t", supplierTaxId);
            using var r = cmd.ExecuteReader();
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            while (r.Read()) map[r.GetString(0)] = r.GetString(1);
            return map;
        }
    }

    /// <summary>Kullanıcının seçtiği eşlemeyi kaydeder (varsa günceller).</summary>
    public void SaveItemMapping(string supplierTaxId, string itemKey, string stockCode, string? user)
    {
        lock (_gate)
        {
            Exec("""
                INSERT INTO purchase_item_map(supplier_tax_id, item_key, stock_code, updated_at, updated_by)
                VALUES ($t, $k, $s, $now, $u)
                ON CONFLICT(supplier_tax_id, item_key) DO UPDATE SET stock_code = excluded.stock_code,
                    updated_at = excluded.updated_at, updated_by = excluded.updated_by
                """, null, ("$t", supplierTaxId), ("$k", itemKey), ("$s", stockCode), ("$now", DateTimeOffset.UtcNow.ToString("O")), ("$u", user));
        }
    }

    private bool ColumnExists(string table, string column)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info({table})";
        using var r = cmd.ExecuteReader();
        while (r.Read()) if (string.Equals(r.GetString(1), column, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>
    /// WOLVOX'a yazılmamış bir kaydın isteğini değiştirir (revizyon). Yalnızca RECEIVED/READY/APPROVAL_REQUIRED/FAILED
    /// durumlarında ve WOLVOX kimliği yoksa izin verilir; aksi halde false.
    /// </summary>
    public bool ReplaceRequest(string externalId, string requestHash, string requestJson)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                UPDATE submissions SET request_hash = $hash, request_json = $json, status = $received, error_code = NULL, updated_at = $now
                WHERE external_id = $id AND wolvox_invoice_id IS NULL AND status IN ($s1, $s2, $s3, $s4)
                """;
            cmd.Parameters.AddWithValue("$id", externalId);
            cmd.Parameters.AddWithValue("$hash", requestHash);
            cmd.Parameters.AddWithValue("$json", requestJson);
            cmd.Parameters.AddWithValue("$received", InvoiceStatus.Received.ToString());
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("$s1", InvoiceStatus.Received.ToString());
            cmd.Parameters.AddWithValue("$s2", InvoiceStatus.Ready.ToString());
            cmd.Parameters.AddWithValue("$s3", InvoiceStatus.ApprovalRequired.ToString());
            cmd.Parameters.AddWithValue("$s4", InvoiceStatus.Failed.ToString());
            return cmd.ExecuteNonQuery() == 1;
        }
    }

    /// <summary>Durumu yalnızca beklenen durumlardan biriyse değiştirir (yarış koşullarına karşı).</summary>
    public bool TryTransition(string externalId, InvoiceStatus to, params InvoiceStatus[] from)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            var names = from.Select((_, i) => $"$f{i}").ToArray();
            cmd.CommandText = $"UPDATE submissions SET status = $to, updated_at = $now WHERE external_id = $id AND status IN ({string.Join(", ", names)})";
            cmd.Parameters.AddWithValue("$id", externalId);
            cmd.Parameters.AddWithValue("$to", to.ToString());
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
            for (var i = 0; i < from.Length; i++) cmd.Parameters.AddWithValue(names[i], from[i].ToString());
            return cmd.ExecuteNonQuery() == 1;
        }
    }

    /// <summary>Rezervasyon sırasında saklanan istek (JSON). Onay/retry bununla yapılır.</summary>
    public string? GetRequestJson(string externalId)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT request_json FROM submissions WHERE external_id = $id";
            cmd.Parameters.AddWithValue("$id", externalId);
            return cmd.ExecuteScalar() as string;
        }
    }

    public static SubmissionStore OpenFile(string path)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        return new SubmissionStore(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
    }

    /// <summary>Testler için bellek içi depo.</summary>
    public static SubmissionStore OpenInMemory() => new("Data Source=:memory:");

    public static string HashRequest(InvoiceRequest request)
    {
        var json = InvoiceJson.Serialize(request);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
    }

    /// <summary>external_id'yi atomik olarak rezerve eder.</summary>
    public ReserveResult TryReserve(string externalId, string requestHash, string? requestJson = null)
    {
        lock (_gate)
        {
            using var tx = _conn.BeginTransaction();
            var existing = Get(externalId, tx);
            var now = DateTimeOffset.UtcNow.ToString("O");

            if (existing is null)
            {
                Exec("""
                    INSERT INTO submissions(external_id, request_hash, request_json, status, created_at, updated_at)
                    VALUES ($id, $hash, $json, $status, $now, $now)
                    """, tx, ("$id", externalId), ("$hash", requestHash), ("$json", requestJson), ("$status", InvoiceStatus.Received.ToString()), ("$now", now));
                tx.Commit();
                return new(ReserveOutcome.Reserved, null);
            }

            if (existing.Status == InvoiceStatus.Failed && existing.WolvoxInvoiceId is null)
            {
                Exec("""
                    UPDATE submissions SET request_hash = $hash, request_json = COALESCE($json, request_json), status = $status, error_code = NULL, updated_at = $now
                    WHERE external_id = $id
                    """, tx, ("$id", externalId), ("$hash", requestHash), ("$json", requestJson), ("$status", InvoiceStatus.Received.ToString()), ("$now", now));
                tx.Commit();
                return new(ReserveOutcome.RetryAllowed, existing);
            }

            tx.Rollback();
            return new(ReserveOutcome.Duplicate, existing);
        }
    }

    public void UpdateStatus(string externalId, InvoiceStatus status, string? errorCode = null)
    {
        lock (_gate)
        {
            Exec("""
                UPDATE submissions SET status = $status, error_code = $err, updated_at = $now WHERE external_id = $id
                """, null, ("$id", externalId), ("$status", status.ToString()), ("$err", errorCode), ("$now", DateTimeOffset.UtcNow.ToString("O")));
        }
    }

    /// <summary>WOLVOX'a yazım tamamlandı: fatura kimliği ve numarası kaydedilir (bundan sonra retry yok).</summary>
    public void MarkCreated(string externalId, long invoiceId, string invoiceNo)
    {
        lock (_gate)
        {
            Exec("""
                UPDATE submissions SET status = $status, error_code = NULL, wolvox_invoice_id = $fid, wolvox_invoice_no = $fno, updated_at = $now
                WHERE external_id = $id
                """, null, ("$id", externalId), ("$status", InvoiceStatus.Created.ToString()), ("$fid", invoiceId),
                ("$fno", invoiceNo), ("$now", DateTimeOffset.UtcNow.ToString("O")));
        }
    }

    /// <summary>EDM'ye yüklemeden önce: ETTN ayrılır (aynı fatura ikinci kez yüklenmez). Yalnızca CREATED ve UUID'siz kayıtta.</summary>
    public bool TryReserveEdmUuid(string externalId, Guid uuid)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                UPDATE submissions SET edm_uuid = $u, status = $st, updated_at = $now
                WHERE external_id = $id AND edm_uuid IS NULL AND status = $created
                """;
            cmd.Parameters.AddWithValue("$u", uuid.ToString().ToUpperInvariant());
            cmd.Parameters.AddWithValue("$st", InvoiceStatus.EInvoicePending.ToString());
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("$id", externalId);
            cmd.Parameters.AddWithValue("$created", InvoiceStatus.Created.ToString());
            return cmd.ExecuteNonQuery() == 1;
        }
    }

    /// <summary>EDM sonucu: numara ve WOLVOX'a geri yazıldıysa COMPLETED.</summary>
    public void MarkEInvoice(string externalId, InvoiceStatus status, string? edmInvoiceNo, bool writtenBackToWolvox, string? errorCode = null)
    {
        lock (_gate)
        {
            Exec("""
                UPDATE submissions SET status = $st, edm_invoice_no = COALESCE($no, edm_invoice_no),
                       wolvox_invoice_no = CASE WHEN $wb = 1 AND $no IS NOT NULL THEN $no ELSE wolvox_invoice_no END,
                       error_code = $err, updated_at = $now
                WHERE external_id = $id
                """, null, ("$id", externalId), ("$st", status.ToString()), ("$no", edmInvoiceNo), ("$wb", writtenBackToWolvox ? 1 : 0), ("$err", errorCode),
                ("$now", DateTimeOffset.UtcNow.ToString("O")));
        }
    }

    public SubmissionRecord? Get(string externalId)
    {
        lock (_gate) return Get(externalId, null);
    }

    /// <summary>
    /// WOLVOX'a yazılmış kayıtlar (external_id öneki ile, ör. web arayüzü "WEB-"), oluşturma zamanı aralığında, yeniden eskiye.
    /// İstek JSON'u da döner (cari, tarih, toplam). Yalnızca okuma.
    /// </summary>
    public IReadOnlyList<(SubmissionRecord Record, string? RequestJson)> ListWritten(string prefix, DateTimeOffset createdFrom, DateTimeOffset createdTo, int limit,
        bool includeHidden = false)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            // includeHidden: Kolay Fatura listesinden kaldırılmış kayıtlar da (WOLVOX tarafı listelerinde "bizim fatura" ayrımı için gerekir)
            cmd.CommandText = $"""
                SELECT external_id, request_hash, status, error_code, wolvox_invoice_id, wolvox_invoice_no, created_at, updated_at,
                       edm_uuid, edm_invoice_no, request_json
                FROM submissions
                WHERE substr(external_id, 1, length($p)) = $p AND wolvox_invoice_id IS NOT NULL
                  AND created_at >= $f AND created_at < $t{(includeHidden ? "" : " AND hidden_at IS NULL")}
                ORDER BY created_at DESC, rowid DESC LIMIT $l
                """;
            cmd.Parameters.AddWithValue("$p", prefix);
            cmd.Parameters.AddWithValue("$f", createdFrom.ToUniversalTime().ToString("O"));
            cmd.Parameters.AddWithValue("$t", createdTo.ToUniversalTime().ToString("O"));
            cmd.Parameters.AddWithValue("$l", limit);
            using var r = cmd.ExecuteReader();
            var list = new List<(SubmissionRecord, string?)>();
            while (r.Read())
                list.Add((new SubmissionRecord(
                    r.GetString(0), r.GetString(1), Enum.Parse<InvoiceStatus>(r.GetString(2)),
                    r.IsDBNull(3) ? null : r.GetString(3),
                    r.IsDBNull(4) ? null : r.GetInt64(4),
                    r.IsDBNull(5) ? null : r.GetString(5),
                    DateTimeOffset.Parse(r.GetString(6)), DateTimeOffset.Parse(r.GetString(7)),
                    r.IsDBNull(8) ? null : r.GetString(8), r.IsDBNull(9) ? null : r.GetString(9)),
                    r.IsDBNull(10) ? null : r.GetString(10)));
            return list;
        }
    }

    /// <summary>
    /// Kaydı Kolay Fatura listelerinden kaldırır (gizler; kayıt, external_id ve EDM bilgisi silinmez → aynı istek yine "zaten kesildi").
    /// WOLVOX'a yazılmış kayıt değilse ya da zaten gizliyse false.
    /// </summary>
    public bool HideSubmission(string externalId, string? by, DateTimeOffset now)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "UPDATE submissions SET hidden_at = $t, hidden_by = $b WHERE external_id = $id AND wolvox_invoice_id IS NOT NULL AND hidden_at IS NULL";
            cmd.Parameters.AddWithValue("$t", now.ToUniversalTime().ToString("O"));
            cmd.Parameters.AddWithValue("$b", (object?)by ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$id", externalId);
            return cmd.ExecuteNonQuery() == 1;
        }
    }

    /// <summary>Audit log. Şifre, token vb. hassas veri detail'e yazılmamalı.</summary>
    public void Audit(string requestId, string? externalId, string step, string status, string? errorCode = null, long? durationMs = null, string? detail = null)
    {
        lock (_gate)
        {
            Exec("""
                INSERT INTO audit_log(ts, request_id, external_id, step, status, error_code, duration_ms, detail)
                VALUES ($ts, $rid, $eid, $step, $status, $err, $dur, $detail)
                """, null, ("$ts", DateTimeOffset.UtcNow.ToString("O")), ("$rid", requestId), ("$eid", externalId), ("$step", step),
                ("$status", status), ("$err", errorCode), ("$dur", durationMs), ("$detail", detail));
        }
    }

    public IReadOnlyList<(string Step, string Status, string? ErrorCode)> GetAudit(string externalId)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT step, status, error_code FROM audit_log WHERE external_id = $id ORDER BY id";
            cmd.Parameters.AddWithValue("$id", externalId);
            using var r = cmd.ExecuteReader();
            var list = new List<(string, string, string?)>();
            while (r.Read()) list.Add((r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2)));
            return list;
        }
    }

    private SubmissionRecord? Get(string externalId, SqliteTransaction? tx)
    {
        using var cmd = _conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT external_id, request_hash, status, error_code, wolvox_invoice_id, wolvox_invoice_no, created_at, updated_at,
                   edm_uuid, edm_invoice_no
            FROM submissions WHERE external_id = $id
            """;
        cmd.Parameters.AddWithValue("$id", externalId);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        return new SubmissionRecord(
            r.GetString(0), r.GetString(1), Enum.Parse<InvoiceStatus>(r.GetString(2)),
            r.IsDBNull(3) ? null : r.GetString(3),
            r.IsDBNull(4) ? null : r.GetInt64(4),
            r.IsDBNull(5) ? null : r.GetString(5),
            DateTimeOffset.Parse(r.GetString(6)), DateTimeOffset.Parse(r.GetString(7)),
            r.IsDBNull(8) ? null : r.GetString(8), r.IsDBNull(9) ? null : r.GetString(9));
    }

    private void Exec(string sql, SqliteTransaction? tx = null, params (string Name, object? Value)[] args)
    {
        using var cmd = _conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    public void Dispose() => _conn.Dispose();
}
