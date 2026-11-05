using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Wolvox.Invoice.Core.Idempotency;

// ---------- Üretim modülü: durumlar ve kayıtlar ----------

/// <summary>Müşteri talebi durumları. NOT_FEASIBLE/REJECTED/CANCELLED sonlanmış sayılır; IN_WORK = sipariş + iş emri açıldı.</summary>
public static class ProdRequestStatus
{
    public const string New = "NEW", Reviewed = "REVIEWED", NotFeasible = "NOT_FEASIBLE", Costed = "COSTED", Quoted = "QUOTED",
        Accepted = "ACCEPTED", Rejected = "REJECTED", InWork = "IN_WORK", Cancelled = "CANCELLED";
}

/// <summary>İş emri durumları. OPEN = planlama / malzeme; IN_PRODUCTION = üretimde (malzeme rezervi bu durumda); PRODUCED = üretim bitti (kalite, sevkiyat, fatura, tahsilat bu durumda yürür).</summary>
public static class ProdWoStatus
{
    public const string Open = "OPEN", InProduction = "IN_PRODUCTION", Produced = "PRODUCED", Closed = "CLOSED", Cancelled = "CANCELLED";
}

public static class ProdMoveKind
{
    /// <summary>Malzeme kabulü; WOLVOX stoğuna bu kabul için ayrıca alış girilmeyecekse (stokta sayılır).</summary>
    public const string Receipt = "RECEIPT";
    /// <summary>Malzeme kabulü; WOLVOX stoğuna alış faturasıyla girildi/girilecek (WOLVOX bakiyesi zaten sayar: ayrıca sayılmaz).</summary>
    public const string ReceiptWolvox = "RECEIPT_WOLVOX";
    public const string Consumption = "CONSUMPTION", Output = "OUTPUT";
}

public sealed record ProdRequest(
    string Id, string No, string CustomerCode, string CustomerName, string? ProductCode, string ProductName, decimal Quantity, string? Unit, string? Description,
    string Status, string? ReviewResult, string? ReviewNote, string? ReviewBy, DateTimeOffset? ReviewAt, decimal? EstCost, string? EstCostNote, string? EstBy, DateTimeOffset? EstAt,
    string? QuoteId, string? RejectReason, string? WorkOrderId, string CreatedBy, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

public sealed record ProdWorkOrder(
    string Id, string No, string RequestId, string QuoteId, string OrderId, string CustomerCode, string CustomerName, string ProductCode, string ProductName,
    decimal Quantity, string? Unit, string? Depo, DateOnly? PlannedStart, DateOnly? PlannedEnd, string Status, decimal Produced, string? Note,
    string CreatedBy, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, string? ClosedBy, DateTimeOffset? ClosedAt, string? CloseNote);

public sealed record ProdMaterial(string StockCode, string Name, string? Unit, decimal Required, decimal Consumed);
public sealed record ProdPurchase(string Id, string WoId, string StockCode, string Name, string? Unit, decimal QtyOrdered, string? SupplierCode, string? SupplierName,
    string? Note, string Status, string CreatedBy, DateTimeOffset CreatedAt, decimal Received);
public sealed record ProdReceipt(string Id, string PurchaseId, string WoId, string StockCode, decimal Qty, bool InWolvox, string? Note, string By, DateTimeOffset At);
public sealed record ProdMove(long Id, string WoId, string StockCode, string Kind, decimal Qty, string? RefId, string By, DateTimeOffset At);
public sealed record ProdQuality(string Id, string WoId, string Kind, decimal QtyOk, decimal QtyNok, string? Note, string By, DateTimeOffset At);
public sealed record ProdShipApproval(string Id, string WoId, decimal Qty, string? Note, string By, DateTimeOffset At);
public sealed record ProdShipment(string Id, string WoId, decimal Qty, string? Packages, string? Carrier, string? Note, string By, DateTimeOffset At);
public sealed record ProdHistory(long Id, string Entity, string EntityId, string Action, string? From, string? To, string By, DateTimeOffset At, string? Reason);

/// <summary>Üretim toplamları (iş emri başına): sevkiyat zinciri Üretilen ≥ Kalite uygun ≥ Sevkiyat onaylı ≥ Sevk edilen.</summary>
public sealed record ProdTotals(decimal Produced, decimal FinalOk, decimal FinalNok, int FinalChecks, decimal Approved, decimal Shipped);

public sealed record ProdResult(bool Ok, string? Code = null, string? Message = null, bool Replayed = false)
{
    public static ProdResult Success(bool replayed = false) => new(true, null, null, replayed);
    public static ProdResult Fail(string code, string message) => new(false, code, message);
}

/// <summary>Kalan ihtiyaç, kullanılabilir stoktan fazlaysa eksik kalem (üretime geçişte yeniden doğrulanır).</summary>
public sealed record ProdShortage(string StockCode, string Name, decimal Remaining, decimal Available, decimal Missing);

/// <summary>
/// Üretim modülü deposu (şirket başına SQLite; WOLVOX'a YAZMAZ). Talep → teknik inceleme → maliyet → teklif (documents) → sipariş + iş emri → malzeme / satın alma / kabul →
/// üretim (tüketim, üretilen) → kalite → sevkiyat onayı → sevkiyat → fatura / tahsilat bağlantısı → kapanış. Çok adımlı değişiklikler tek transaction'da; tekrar denemeler
/// istemci kimliği (client_id UNIQUE) ve iş kuralı kısıtlarıyla (teklif başına tek iş emri, sevkiyat zinciri) çoğaltılmaz. Tutarlar TEXT (decimal, invariant).
/// </summary>
public sealed partial class SubmissionStore
{
    private void InitProduction()
    {
        Exec("""
            CREATE TABLE IF NOT EXISTS prod_requests (
                id TEXT PRIMARY KEY, no TEXT NOT NULL UNIQUE, customer_code TEXT NOT NULL, customer_name TEXT NOT NULL, product_code TEXT, product_name TEXT NOT NULL,
                quantity TEXT NOT NULL, unit TEXT, description TEXT, status TEXT NOT NULL, review_result TEXT, review_note TEXT, review_by TEXT, review_at TEXT,
                est_cost TEXT, est_cost_note TEXT, est_by TEXT, est_at TEXT, quote_id TEXT, reject_reason TEXT, work_order_id TEXT,
                created_by TEXT NOT NULL, created_at TEXT NOT NULL, updated_at TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS prod_work_orders (
                id TEXT PRIMARY KEY, no TEXT NOT NULL UNIQUE, request_id TEXT NOT NULL UNIQUE, quote_id TEXT NOT NULL UNIQUE, order_id TEXT NOT NULL UNIQUE,
                customer_code TEXT NOT NULL, customer_name TEXT NOT NULL, product_code TEXT NOT NULL, product_name TEXT NOT NULL, quantity TEXT NOT NULL, unit TEXT,
                depo TEXT, planned_start TEXT, planned_end TEXT, status TEXT NOT NULL, produced TEXT NOT NULL, note TEXT,
                created_by TEXT NOT NULL, created_at TEXT NOT NULL, updated_at TEXT NOT NULL, closed_by TEXT, closed_at TEXT, close_note TEXT
            );
            CREATE TABLE IF NOT EXISTS prod_materials (
                wo_id TEXT NOT NULL, stock_code TEXT NOT NULL, name TEXT NOT NULL, unit TEXT, required TEXT NOT NULL, consumed TEXT NOT NULL,
                PRIMARY KEY (wo_id, stock_code)
            );
            CREATE TABLE IF NOT EXISTS prod_purchases (
                id TEXT PRIMARY KEY, wo_id TEXT NOT NULL, stock_code TEXT NOT NULL, name TEXT NOT NULL, unit TEXT, qty_ordered TEXT NOT NULL,
                supplier_code TEXT, supplier_name TEXT, note TEXT, status TEXT NOT NULL, created_by TEXT NOT NULL, created_at TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS prod_receipts (
                id TEXT PRIMARY KEY, purchase_id TEXT NOT NULL, wo_id TEXT NOT NULL, stock_code TEXT NOT NULL, qty TEXT NOT NULL, in_wolvox INTEGER NOT NULL,
                note TEXT, client_id TEXT NOT NULL UNIQUE, by_user TEXT NOT NULL, at TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS prod_moves (
                id INTEGER PRIMARY KEY AUTOINCREMENT, wo_id TEXT NOT NULL, stock_code TEXT NOT NULL, kind TEXT NOT NULL, qty TEXT NOT NULL, ref_id TEXT,
                client_id TEXT NOT NULL UNIQUE, by_user TEXT NOT NULL, at TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_prod_moves_stock ON prod_moves(stock_code, kind);
            CREATE TABLE IF NOT EXISTS prod_quality (
                id TEXT PRIMARY KEY, wo_id TEXT NOT NULL, kind TEXT NOT NULL, qty_ok TEXT NOT NULL, qty_nok TEXT NOT NULL, note TEXT,
                client_id TEXT NOT NULL UNIQUE, by_user TEXT NOT NULL, at TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS prod_ship_approvals (
                id TEXT PRIMARY KEY, wo_id TEXT NOT NULL, qty TEXT NOT NULL, note TEXT, client_id TEXT NOT NULL UNIQUE, by_user TEXT NOT NULL, at TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS prod_shipments (
                id TEXT PRIMARY KEY, wo_id TEXT NOT NULL, qty TEXT NOT NULL, packages TEXT, carrier TEXT, note TEXT,
                client_id TEXT NOT NULL UNIQUE, by_user TEXT NOT NULL, at TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS prod_collection_links (
                collection_client_id TEXT PRIMARY KEY, wo_id TEXT NOT NULL, linked_by TEXT NOT NULL, linked_at TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS prod_history (
                id INTEGER PRIMARY KEY AUTOINCREMENT, entity TEXT NOT NULL, entity_id TEXT NOT NULL, action TEXT NOT NULL, from_status TEXT, to_status TEXT,
                by_user TEXT NOT NULL, at TEXT NOT NULL, reason TEXT
            );
            CREATE INDEX IF NOT EXISTS ix_prod_history ON prod_history(entity, entity_id, id);
            CREATE TABLE IF NOT EXISTS prod_counters (kind TEXT NOT NULL, year INTEGER NOT NULL, last_no INTEGER NOT NULL, PRIMARY KEY (kind, year));
            """);
    }

    // ---------- yardımcılar ----------

    private SqliteCommand PCmd(SqliteTransaction? tx, string sql, params (string Name, object? Value)[] args)
    {
        var cmd = _conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        return cmd;
    }

    private List<T> PList<T>(SqliteTransaction? tx, string sql, Func<SqliteDataReader, T> map, params (string Name, object? Value)[] args)
    {
        using var cmd = PCmd(tx, sql, args);
        using var r = cmd.ExecuteReader();
        var list = new List<T>();
        while (r.Read()) list.Add(map(r));
        return list;
    }

    private int PExec(SqliteTransaction? tx, string sql, params (string Name, object? Value)[] args)
    {
        using var cmd = PCmd(tx, sql, args);
        return cmd.ExecuteNonQuery();
    }

    private bool PExists(SqliteTransaction? tx, string sql, params (string Name, object? Value)[] args)
    {
        using var cmd = PCmd(tx, sql, args);
        return cmd.ExecuteScalar() is not null;
    }

    private decimal PSum(SqliteTransaction? tx, string sql, params (string Name, object? Value)[] args) =>
        PList(tx, sql, r => r.IsDBNull(0) ? 0m : ParseDec(r.GetString(0)), args).Sum();

    private static string? Str(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
    private static DateTimeOffset? TsN(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : ParseTs(r.GetString(i));
    private static DateOnly? DateN(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : DateOnly.ParseExact(r.GetString(i), "yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static string Now() => Ts(DateTimeOffset.Now);

    private T ProdTx<T>(Func<SqliteTransaction, T> work)
    {
        lock (_gate)
        {
            using var tx = _conn.BeginTransaction();
            try
            {
                var result = work(tx);
                tx.Commit();
                return result;
            }
            catch
            {
                tx.Rollback();
                throw;
            }
        }
    }

    private void ProdHist(SqliteTransaction tx, string entity, string id, string action, string? from, string? to, string user, string? reason) =>
        PExec(tx, "INSERT INTO prod_history(entity, entity_id, action, from_status, to_status, by_user, at, reason) VALUES ($e, $i, $a, $f, $t, $u, $at, $r)",
            ("$e", entity), ("$i", id), ("$a", action), ("$f", from), ("$t", to), ("$u", user), ("$at", Now()), ("$r", reason));

    private string ProdNo(SqliteTransaction tx, string kind, int year)
    {
        PExec(tx, "INSERT OR IGNORE INTO prod_counters(kind, year, last_no) VALUES ($k, $y, 0)", ("$k", kind), ("$y", year));
        PExec(tx, "UPDATE prod_counters SET last_no = last_no + 1 WHERE kind = $k AND year = $y", ("$k", kind), ("$y", year));
        using var cmd = PCmd(tx, "SELECT last_no FROM prod_counters WHERE kind = $k AND year = $y", ("$k", kind), ("$y", year));
        return $"{kind}-{year}-{Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture):0000}";
    }

    // ---------- talepler ----------

    private const string ReqCols = """
        id, no, customer_code, customer_name, product_code, product_name, quantity, unit, description, status, review_result, review_note, review_by, review_at,
        est_cost, est_cost_note, est_by, est_at, quote_id, reject_reason, work_order_id, created_by, created_at, updated_at
        """;

    private static ProdRequest ReadReq(SqliteDataReader r) => new(
        r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), Str(r, 4), r.GetString(5), ParseDec(r.GetString(6)), Str(r, 7), Str(r, 8), r.GetString(9),
        Str(r, 10), Str(r, 11), Str(r, 12), TsN(r, 13), r.IsDBNull(14) ? null : ParseDec(r.GetString(14)), Str(r, 15), Str(r, 16), TsN(r, 17), Str(r, 18), Str(r, 19), Str(r, 20),
        r.GetString(21), ParseTs(r.GetString(22)), ParseTs(r.GetString(23)));

    public ProdRequest? GetProdRequest(string id)
    {
        lock (_gate) return PList(null, $"SELECT {ReqCols} FROM prod_requests WHERE id = $id", ReadReq, ("$id", id)).FirstOrDefault();
    }

    public IReadOnlyList<ProdRequest> ListProdRequests(string? q)
    {
        lock (_gate)
        {
            var like = string.IsNullOrWhiteSpace(q) ? null : "%" + q.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
            var sql = $"SELECT {ReqCols} FROM prod_requests" + (like is null ? "" :
                " WHERE no LIKE $q ESCAPE '\\' OR customer_name LIKE $q ESCAPE '\\' OR customer_code LIKE $q ESCAPE '\\' OR product_name LIKE $q ESCAPE '\\' OR COALESCE(product_code, '') LIKE $q ESCAPE '\\'")
                + " ORDER BY created_at DESC LIMIT 500";
            return like is null ? PList(null, sql, ReadReq) : PList(null, sql, ReadReq, ("$q", like));
        }
    }

    /// <summary>Talep oluşturur (kimlik istemciden: tekrar gönderim yeni kayıt açmaz, düzenler) ya da yalnızca henüz teklife bağlanmamış NEW/REVIEWED/COSTED talebi günceller. Düzenlenemezse null.</summary>
    public ProdRequest? SaveProdRequest(string id, string customerCode, string customerName, string? productCode, string productName, decimal quantity, string? unit, string? description, string user)
    {
        return ProdTx<ProdRequest?>(tx =>
        {
            var existing = PList(tx, $"SELECT {ReqCols} FROM prod_requests WHERE id = $id", ReadReq, ("$id", id)).FirstOrDefault();
            if (existing is not null)
            {
                if (existing.QuoteId is not null || existing.Status is not (ProdRequestStatus.New or ProdRequestStatus.Reviewed or ProdRequestStatus.Costed)) return null;
                PExec(tx, "UPDATE prod_requests SET customer_code = $c, customer_name = $cn, product_code = $pc, product_name = $pn, quantity = $q, unit = $u, description = $d, updated_at = $t WHERE id = $id",
                    ("$c", customerCode), ("$cn", customerName), ("$pc", productCode), ("$pn", productName), ("$q", Dec(quantity)), ("$u", unit), ("$d", description), ("$t", Now()), ("$id", id));
                ProdHist(tx, "REQUEST", id, "UPDATED", existing.Status, existing.Status, user, null);
            }
            else
            {
                var no = ProdNo(tx, "TLP", DateTime.Now.Year);
                PExec(tx, $"INSERT INTO prod_requests({ReqCols}) VALUES ($id, $no, $c, $cn, $pc, $pn, $q, $u, $d, 'NEW', NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, $by, $t, $t)",
                    ("$id", id), ("$no", no), ("$c", customerCode), ("$cn", customerName), ("$pc", productCode), ("$pn", productName), ("$q", Dec(quantity)), ("$u", unit),
                    ("$d", description), ("$by", user), ("$t", Now()));
                ProdHist(tx, "REQUEST", id, "CREATED", null, ProdRequestStatus.New, user, null);
            }
            return PList(tx, $"SELECT {ReqCols} FROM prod_requests WHERE id = $id", ReadReq, ("$id", id)).First();
        });
    }

    /// <summary>Teknik inceleme: uygun (REVIEWED) ya da uygun değil (NOT_FEASIBLE). Yalnızca NEW / REVIEWED / NOT_FEASIBLE durumundaki talepte; teklife bağlanmışsa değişmez.</summary>
    public ProdResult ReviewProdRequest(string id, bool feasible, string note, string user)
    {
        return ProdTx(tx =>
        {
            var to = feasible ? ProdRequestStatus.Reviewed : ProdRequestStatus.NotFeasible;
            var from = PList(tx, "SELECT status FROM prod_requests WHERE id = $id", r => r.GetString(0), ("$id", id)).FirstOrDefault();
            if (from is null) return ProdResult.Fail("NOT_FOUND", "Talep bulunamadı.");
            var n = PExec(tx, "UPDATE prod_requests SET status = $to, review_result = $res, review_note = $n, review_by = $u, review_at = $t, updated_at = $t WHERE id = $id AND status IN ('NEW', 'REVIEWED', 'NOT_FEASIBLE') AND quote_id IS NULL",
                ("$to", to), ("$res", feasible ? "FEASIBLE" : "NOT_FEASIBLE"), ("$n", note), ("$u", user), ("$t", Now()), ("$id", id));
            if (n != 1) return ProdResult.Fail("NOT_ALLOWED", "Bu talep artık teknik incelemeye açık değil.");
            ProdHist(tx, "REQUEST", id, "REVIEW", from, to, user, note);
            return ProdResult.Success();
        });
    }

    /// <summary>Tahmini maliyet (TL); teklif fiyatından ayrı saklanır. Yalnızca REVIEWED / COSTED talepte, teklif yokken.</summary>
    public ProdResult CostProdRequest(string id, decimal cost, string? note, string user)
    {
        return ProdTx(tx =>
        {
            var from = PList(tx, "SELECT status FROM prod_requests WHERE id = $id", r => r.GetString(0), ("$id", id)).FirstOrDefault();
            if (from is null) return ProdResult.Fail("NOT_FOUND", "Talep bulunamadı.");
            var n = PExec(tx, "UPDATE prod_requests SET status = 'COSTED', est_cost = $c, est_cost_note = $n, est_by = $u, est_at = $t, updated_at = $t WHERE id = $id AND status IN ('REVIEWED', 'COSTED') AND quote_id IS NULL",
                ("$c", Dec(cost)), ("$n", note), ("$u", user), ("$t", Now()), ("$id", id));
            if (n != 1) return ProdResult.Fail("NOT_ALLOWED", "Maliyet yalnızca teknik incelemesi uygun bulunmuş ve henüz teklif hazırlanmamış talepte girilir.");
            ProdHist(tx, "REQUEST", id, "COST", from, ProdRequestStatus.Costed, user, note);
            return ProdResult.Success();
        });
    }

    /// <summary>Hazırlanan teklif belgesini talebe bağlar (COSTED → QUOTED). Aynı teklif tekrar bağlanırsa sonuç değişmez.</summary>
    public ProdResult AttachProdQuote(string id, string quoteId, string user)
    {
        return ProdTx(tx =>
        {
            var cur = PList(tx, "SELECT status, quote_id FROM prod_requests WHERE id = $id", r => (Status: r.GetString(0), Quote: Str(r, 1)), ("$id", id)).FirstOrDefault();
            if (cur.Status is null) return ProdResult.Fail("NOT_FOUND", "Talep bulunamadı.");
            if (cur.Quote == quoteId && cur.Status == ProdRequestStatus.Quoted) return ProdResult.Success(replayed: true);
            var n = PExec(tx, "UPDATE prod_requests SET status = 'QUOTED', quote_id = $q, updated_at = $t WHERE id = $id AND status = 'COSTED' AND quote_id IS NULL",
                ("$q", quoteId), ("$t", Now()), ("$id", id));
            if (n != 1) return ProdResult.Fail("NOT_ALLOWED", "Teklif yalnızca maliyeti girilmiş ve teklifi olmayan talep için hazırlanır.");
            ProdHist(tx, "REQUEST", id, "QUOTE_ATTACHED", ProdRequestStatus.Costed, ProdRequestStatus.Quoted, user, null);
            return ProdResult.Success();
        });
    }

    /// <summary>Teklif kararı: QUOTED → ACCEPTED / REJECTED (ret gerekçesiyle). Karar zaten kayıtlıysa tekrar yazılmaz.</summary>
    public ProdResult DecideProdQuote(string id, bool accepted, string? reason, string user)
    {
        return ProdTx(tx =>
        {
            var to = accepted ? ProdRequestStatus.Accepted : ProdRequestStatus.Rejected;
            var from = PList(tx, "SELECT status FROM prod_requests WHERE id = $id", r => r.GetString(0), ("$id", id)).FirstOrDefault();
            if (from is null) return ProdResult.Fail("NOT_FOUND", "Talep bulunamadı.");
            if (from == to) return ProdResult.Success(replayed: true);
            var n = PExec(tx, "UPDATE prod_requests SET status = $to, reject_reason = $r, updated_at = $t WHERE id = $id AND status = 'QUOTED'",
                ("$to", to), ("$r", accepted ? null : reason), ("$t", Now()), ("$id", id));
            if (n != 1) return ProdResult.Fail("NOT_ALLOWED", "Karar yalnızca teklifi hazırlanmış (kararı verilmemiş) talepte verilir.");
            ProdHist(tx, "REQUEST", id, accepted ? "QUOTE_ACCEPTED" : "QUOTE_REJECTED", from, to, user, reason);
            return ProdResult.Success();
        });
    }

    public ProdResult CancelProdRequest(string id, string reason, string user)
    {
        return ProdTx(tx =>
        {
            var from = PList(tx, "SELECT status FROM prod_requests WHERE id = $id", r => r.GetString(0), ("$id", id)).FirstOrDefault();
            if (from is null) return ProdResult.Fail("NOT_FOUND", "Talep bulunamadı.");
            var n = PExec(tx, "UPDATE prod_requests SET status = 'CANCELLED', reject_reason = $r, updated_at = $t WHERE id = $id AND status IN ('NEW', 'REVIEWED', 'NOT_FEASIBLE', 'COSTED', 'QUOTED', 'ACCEPTED') AND work_order_id IS NULL",
                ("$r", reason), ("$t", Now()), ("$id", id));
            if (n != 1) return ProdResult.Fail("NOT_ALLOWED", "Bu talep iptal edilemez (iş emri açılmış ya da zaten sonlanmış).");
            ProdHist(tx, "REQUEST", id, "CANCELLED", from, ProdRequestStatus.Cancelled, user, reason);
            return ProdResult.Success();
        });
    }

    // ---------- iş emirleri ----------

    private const string WoCols = """
        id, no, request_id, quote_id, order_id, customer_code, customer_name, product_code, product_name, quantity, unit, depo, planned_start, planned_end, status, produced, note,
        created_by, created_at, updated_at, closed_by, closed_at, close_note
        """;

    private static ProdWorkOrder ReadWo(SqliteDataReader r) => new(
        r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), r.GetString(6), r.GetString(7), r.GetString(8), ParseDec(r.GetString(9)),
        Str(r, 10), Str(r, 11), DateN(r, 12), DateN(r, 13), r.GetString(14), ParseDec(r.GetString(15)), Str(r, 16), r.GetString(17), ParseTs(r.GetString(18)), ParseTs(r.GetString(19)),
        Str(r, 20), TsN(r, 21), Str(r, 22));

    public ProdWorkOrder? GetProdWorkOrder(string id)
    {
        lock (_gate) return PList(null, $"SELECT {WoCols} FROM prod_work_orders WHERE id = $id", ReadWo, ("$id", id)).FirstOrDefault();
    }

    public ProdWorkOrder? GetProdWorkOrderByRequest(string requestId)
    {
        lock (_gate) return PList(null, $"SELECT {WoCols} FROM prod_work_orders WHERE request_id = $id", ReadWo, ("$id", requestId)).FirstOrDefault();
    }

    /// <summary>Siparişe (belge kimliği) bağlı iş emri; yoksa null. Fatura kesiminde "sevkiyat var mı" denetimi için.</summary>
    public ProdWorkOrder? GetProdWorkOrderByOrder(string orderId)
    {
        lock (_gate) return PList(null, $"SELECT {WoCols} FROM prod_work_orders WHERE order_id = $id", ReadWo, ("$id", orderId)).FirstOrDefault();
    }

    public IReadOnlyList<ProdWorkOrder> ListProdWorkOrders(string? q)
    {
        lock (_gate)
        {
            var like = string.IsNullOrWhiteSpace(q) ? null : "%" + q.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
            var sql = $"SELECT {WoCols} FROM prod_work_orders" + (like is null ? "" :
                " WHERE no LIKE $q ESCAPE '\\' OR customer_name LIKE $q ESCAPE '\\' OR customer_code LIKE $q ESCAPE '\\' OR product_name LIKE $q ESCAPE '\\' OR product_code LIKE $q ESCAPE '\\'")
                + " ORDER BY created_at DESC LIMIT 500";
            return like is null ? PList(null, sql, ReadWo) : PList(null, sql, ReadWo, ("$q", like));
        }
    }

    /// <summary>
    /// Kabul edilen tekliften iş emri açar (talep IN_WORK). Teklif başına TEK iş emri: aynı teklif/talep için tekrar çağrı mevcut iş emrini döner (created=false).
    /// Sipariş belgesi çağıran tarafından (documents.ToOrder) önceden hazırlanmış olmalıdır.
    /// </summary>
    public (ProdWorkOrder? Order, bool Created, ProdResult Result) CreateProdWorkOrder(string requestId, string orderId, string productCode, string productName, string? unit, string user)
    {
        return ProdTx<(ProdWorkOrder? Order, bool Created, ProdResult Result)>(tx =>
        {
            var existing = PList(tx, $"SELECT {WoCols} FROM prod_work_orders WHERE request_id = $r", ReadWo, ("$r", requestId)).FirstOrDefault();
            if (existing is not null) return (existing, false, ProdResult.Success(replayed: true));
            var req = PList(tx, $"SELECT {ReqCols} FROM prod_requests WHERE id = $id", ReadReq, ("$id", requestId)).FirstOrDefault();
            if (req is null) return (null, false, ProdResult.Fail("NOT_FOUND", "Talep bulunamadı."));
            if (req.Status != ProdRequestStatus.Accepted || req.QuoteId is null)
                return (null, false, ProdResult.Fail("NOT_ALLOWED", "İş emri yalnızca teklifi KABUL edilmiş talepten açılır (reddedilen / kararsız tekliften açılamaz)."));
            var id = Guid.NewGuid().ToString("N");
            var no = ProdNo(tx, "IE", DateTime.Now.Year);
            PExec(tx, $"INSERT INTO prod_work_orders({WoCols}) VALUES ($id, $no, $r, $q, $o, $c, $cn, $pc, $pn, $qty, $u, NULL, NULL, NULL, 'OPEN', '0', NULL, $by, $t, $t, NULL, NULL, NULL)",
                ("$id", id), ("$no", no), ("$r", requestId), ("$q", req.QuoteId), ("$o", orderId), ("$c", req.CustomerCode), ("$cn", req.CustomerName), ("$pc", productCode),
                ("$pn", productName), ("$qty", Dec(req.Quantity)), ("$u", unit ?? req.Unit), ("$by", user), ("$t", Now()));
            PExec(tx, "UPDATE prod_requests SET status = 'IN_WORK', work_order_id = $w, updated_at = $t WHERE id = $id", ("$w", id), ("$t", Now()), ("$id", requestId));
            ProdHist(tx, "REQUEST", requestId, "WORK_ORDER_OPENED", ProdRequestStatus.Accepted, ProdRequestStatus.InWork, user, no);
            ProdHist(tx, "WORK_ORDER", id, "CREATED", null, ProdWoStatus.Open, user, $"Talep {req.No}");
            return (PList(tx, $"SELECT {WoCols} FROM prod_work_orders WHERE id = $id", ReadWo, ("$id", id)).First(), true, ProdResult.Success());
        });
    }

    public IReadOnlyList<ProdMaterial> ListProdMaterials(string woId)
    {
        lock (_gate)
            return PList(null, "SELECT stock_code, name, unit, required, consumed FROM prod_materials WHERE wo_id = $w ORDER BY rowid",
                r => new ProdMaterial(r.GetString(0), r.GetString(1), Str(r, 2), ParseDec(r.GetString(3)), ParseDec(r.GetString(4))), ("$w", woId));
    }

    /// <summary>Plan: depo, planlanan tarihler, not ve malzeme listesi (iş emri bazında; reçete yok). Yalnızca OPEN iş emrinde; liste baştan yazılır (henüz tüketim yok).</summary>
    public ProdResult PlanProdWorkOrder(string id, string? depo, DateOnly? start, DateOnly? end, string? note, IReadOnlyList<ProdMaterial> materials, string user)
    {
        return ProdTx(tx =>
        {
            var from = PList(tx, "SELECT status FROM prod_work_orders WHERE id = $id", r => r.GetString(0), ("$id", id)).FirstOrDefault();
            if (from is null) return ProdResult.Fail("NOT_FOUND", "İş emri bulunamadı.");
            var n = PExec(tx, "UPDATE prod_work_orders SET depo = $d, planned_start = $s, planned_end = $e, note = $n, updated_at = $t WHERE id = $id AND status = 'OPEN'",
                ("$d", depo), ("$s", start?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)), ("$e", end?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)), ("$n", note), ("$t", Now()), ("$id", id));
            if (n != 1) return ProdResult.Fail("NOT_ALLOWED", "Plan ve malzeme listesi yalnızca açık (üretime geçmemiş) iş emrinde düzenlenir.");
            PExec(tx, "DELETE FROM prod_materials WHERE wo_id = $w", ("$w", id));
            foreach (var m in materials)
                PExec(tx, "INSERT INTO prod_materials(wo_id, stock_code, name, unit, required, consumed) VALUES ($w, $s, $n, $u, $r, '0')",
                    ("$w", id), ("$s", m.StockCode), ("$n", m.Name), ("$u", m.Unit), ("$r", Dec(m.Required)));
            ProdHist(tx, "WORK_ORDER", id, "PLANNED", from, from, user, $"{materials.Count} malzeme");
            return ProdResult.Success();
        });
    }

    // ---------- stok: defter (ledger), rezervasyon, kullanılabilir ----------

    /// <summary>Üretim defterinin bu stok üzerindeki net etkisi: + kabul (WOLVOX'a ayrıca girmeyen) − tüketim + üretilen. WOLVOX bakiyesine EKLENİR.</summary>
    public decimal ProdLedgerNet(string stockCode, SqliteTransaction? tx = null)
    {
        lock (_gate)
        {
            var rows = PList(tx, "SELECT kind, qty FROM prod_moves WHERE stock_code = $s", r => (Kind: r.GetString(0), Qty: ParseDec(r.GetString(1))), ("$s", stockCode));
            return rows.Sum(m => m.Kind switch { ProdMoveKind.Receipt => m.Qty, ProdMoveKind.Consumption => -m.Qty, ProdMoveKind.Output => m.Qty, _ => 0m });
        }
    }

    /// <summary>Başka ÜRETİMDEKİ (IN_PRODUCTION) iş emirlerinin bu malzeme için kalan ihtiyacı (rezerv). OPEN iş emirleri rezerv ETMEZ (varsayım).</summary>
    public decimal ProdReservedByOthers(string stockCode, string exceptWoId, SqliteTransaction? tx = null)
    {
        lock (_gate)
        {
            var rows = PList(tx, """
                SELECT m.required, m.consumed FROM prod_materials m JOIN prod_work_orders w ON w.id = m.wo_id
                WHERE m.stock_code = $s AND w.status = 'IN_PRODUCTION' AND w.id <> $w
                """, r => (Req: ParseDec(r.GetString(0)), Used: ParseDec(r.GetString(1))), ("$s", stockCode), ("$w", exceptWoId));
            return rows.Sum(x => Math.Max(x.Req - x.Used, 0m));
        }
    }

    /// <summary>Kullanılabilir = WOLVOX bakiyesi (okuyan taraf verir) + defter net etkisi − başka üretimdeki iş emirlerinin rezervi.</summary>
    public decimal ProdAvailable(string stockCode, string woId, decimal wolvoxBalance, SqliteTransaction? tx = null) =>
        wolvoxBalance + ProdLedgerNet(stockCode, tx) - ProdReservedByOthers(stockCode, woId, tx);

    /// <summary>İş emrinin kalan ihtiyacı kullanılabilir stoktan fazla olan kalemler (boşsa stok yeterli).</summary>
    public IReadOnlyList<ProdShortage> ProdShortages(string woId, IReadOnlyDictionary<string, decimal> wolvoxBalances, SqliteTransaction? tx = null)
    {
        lock (_gate)
        {
            var list = new List<ProdShortage>();
            foreach (var m in PList(tx, "SELECT stock_code, name, unit, required, consumed FROM prod_materials WHERE wo_id = $w ORDER BY rowid",
                         r => new ProdMaterial(r.GetString(0), r.GetString(1), Str(r, 2), ParseDec(r.GetString(3)), ParseDec(r.GetString(4))), ("$w", woId)))
            {
                var remaining = Math.Max(m.Required - m.Consumed, 0m);
                var available = ProdAvailable(m.StockCode, woId, wolvoxBalances.GetValueOrDefault(m.StockCode), tx);
                if (remaining > available) list.Add(new ProdShortage(m.StockCode, m.Name, remaining, Math.Max(available, 0m), remaining - Math.Max(available, 0m)));
            }
            return list;
        }
    }

    /// <summary>Üretime geçiş (OPEN → IN_PRODUCTION): malzeme listesi dolu ve stok yeterli olmalı; stok TRANSACTION içinde yeniden doğrulanır. Eksik varsa geçilmez, eksikler döner.</summary>
    public (ProdResult Result, IReadOnlyList<ProdShortage> Shortages) StartProdWorkOrder(string id, IReadOnlyDictionary<string, decimal> wolvoxBalances, string user)
    {
        return ProdTx<(ProdResult Result, IReadOnlyList<ProdShortage> Shortages)>(tx =>
        {
            var from = PList(tx, "SELECT status FROM prod_work_orders WHERE id = $id", r => r.GetString(0), ("$id", id)).FirstOrDefault();
            if (from is null) return (ProdResult.Fail("NOT_FOUND", "İş emri bulunamadı."), Array.Empty<ProdShortage>());
            if (from == ProdWoStatus.InProduction) return (ProdResult.Success(replayed: true), Array.Empty<ProdShortage>());
            if (from != ProdWoStatus.Open) return (ProdResult.Fail("NOT_ALLOWED", "Üretime yalnızca açık iş emri geçer."), Array.Empty<ProdShortage>());
            if (!PExists(tx, "SELECT 1 FROM prod_materials WHERE wo_id = $w", ("$w", id)))
                return (ProdResult.Fail("NO_MATERIALS", "Önce planı ve malzeme listesini girin."), Array.Empty<ProdShortage>());
            var shortages = ProdShortages(id, wolvoxBalances, tx);
            if (shortages.Count > 0) return (ProdResult.Fail("SHORTAGE", "Eksik malzeme var: satın alma ve malzeme kabulü tamamlanmadan üretime geçilemez."), shortages);
            PExec(tx, "UPDATE prod_work_orders SET status = 'IN_PRODUCTION', updated_at = $t WHERE id = $id AND status = 'OPEN'", ("$t", Now()), ("$id", id));
            ProdHist(tx, "WORK_ORDER", id, "STARTED", from, ProdWoStatus.InProduction, user, null);
            return (ProdResult.Success(), Array.Empty<ProdShortage>());
        });
    }

    // ---------- satın alma ve malzeme kabulü ----------

    public ProdResult AddProdPurchase(string woId, string stockCode, string name, string? unit, decimal qty, string? supplierCode, string? supplierName, string? note, string user, string id)
    {
        return ProdTx(tx =>
        {
            var st = PList(tx, "SELECT status FROM prod_work_orders WHERE id = $id", r => r.GetString(0), ("$id", woId)).FirstOrDefault();
            if (st is null) return ProdResult.Fail("NOT_FOUND", "İş emri bulunamadı.");
            if (st is not (ProdWoStatus.Open or ProdWoStatus.InProduction)) return ProdResult.Fail("NOT_ALLOWED", "Bu iş emrinde satın alma açılamaz.");
            if (!PExists(tx, "SELECT 1 FROM prod_materials WHERE wo_id = $w AND stock_code = $s", ("$w", woId), ("$s", stockCode)))
                return ProdResult.Fail("NOT_IN_BOM", "Bu stok iş emrinin malzeme listesinde değil.");
            if (PExists(tx, "SELECT 1 FROM prod_purchases WHERE id = $id", ("$id", id))) return ProdResult.Success(replayed: true);
            PExec(tx, "INSERT INTO prod_purchases(id, wo_id, stock_code, name, unit, qty_ordered, supplier_code, supplier_name, note, status, created_by, created_at) VALUES ($id, $w, $s, $n, $u, $q, $sc, $sn, $no, 'OPEN', $by, $t)",
                ("$id", id), ("$w", woId), ("$s", stockCode), ("$n", name), ("$u", unit), ("$q", Dec(qty)), ("$sc", supplierCode), ("$sn", supplierName), ("$no", note), ("$by", user), ("$t", Now()));
            ProdHist(tx, "WORK_ORDER", woId, "PURCHASE", st, st, user, $"{stockCode} × {Dec(qty)}");
            return ProdResult.Success();
        });
    }

    public IReadOnlyList<ProdPurchase> ListProdPurchases(string woId)
    {
        lock (_gate)
        {
            var rows = PList(null, "SELECT id, wo_id, stock_code, name, unit, qty_ordered, supplier_code, supplier_name, note, status, created_by, created_at FROM prod_purchases WHERE wo_id = $w ORDER BY created_at",
                r => (Id: r.GetString(0), Wo: r.GetString(1), Stock: r.GetString(2), Name: r.GetString(3), Unit: Str(r, 4), Ordered: ParseDec(r.GetString(5)), SupCode: Str(r, 6), SupName: Str(r, 7),
                    Note: Str(r, 8), Status: r.GetString(9), By: r.GetString(10), At: ParseTs(r.GetString(11))), ("$w", woId));
            return rows.Select(x => new ProdPurchase(x.Id, x.Wo, x.Stock, x.Name, x.Unit, x.Ordered, x.SupCode, x.SupName, x.Note, x.Status, x.By, x.At,
                PSum(null, "SELECT qty FROM prod_receipts WHERE purchase_id = $p", ("$p", x.Id)))).ToList();
        }
    }

    public IReadOnlyList<ProdReceipt> ListProdReceipts(string woId)
    {
        lock (_gate)
            return PList(null, "SELECT id, purchase_id, wo_id, stock_code, qty, in_wolvox, note, by_user, at FROM prod_receipts WHERE wo_id = $w ORDER BY at",
                r => new ProdReceipt(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), ParseDec(r.GetString(4)), r.GetInt32(5) == 1, Str(r, 6), r.GetString(7), ParseTs(r.GetString(8))), ("$w", woId));
    }

    /// <summary>
    /// Malzeme kabulü (kısmi olabilir): kabul + stok defteri hareketi tek transaction'da. Aynı <paramref name="clientId"/> ikinci kez yazılmaz. Kabul edilen toplam,
    /// satın alma miktarını aşamaz. Satın alma tamamen karşılanınca RECEIVED olur.
    /// </summary>
    public ProdResult AddProdReceipt(string purchaseId, decimal qty, bool inWolvox, string? note, string clientId, string user)
    {
        return ProdTx(tx =>
        {
            if (PExists(tx, "SELECT 1 FROM prod_receipts WHERE client_id = $c", ("$c", clientId))) return ProdResult.Success(replayed: true);
            var p = PList(tx, "SELECT wo_id, stock_code, qty_ordered, status FROM prod_purchases WHERE id = $id",
                r => (Wo: r.GetString(0), Stock: r.GetString(1), Ordered: ParseDec(r.GetString(2)), Status: r.GetString(3)), ("$id", purchaseId)).FirstOrDefault();
            if (p.Wo is null) return ProdResult.Fail("NOT_FOUND", "Satın alma kaydı bulunamadı.");
            if (p.Status != "OPEN") return ProdResult.Fail("NOT_ALLOWED", "Bu satın alma kaydı kabule kapalı.");
            var woStatus = PList(tx, "SELECT status FROM prod_work_orders WHERE id = $id", r => r.GetString(0), ("$id", p.Wo)).First();
            if (woStatus is not (ProdWoStatus.Open or ProdWoStatus.InProduction)) return ProdResult.Fail("NOT_ALLOWED", "Bu iş emrinde malzeme kabulü yapılamaz.");
            var received = PSum(tx, "SELECT qty FROM prod_receipts WHERE purchase_id = $p", ("$p", purchaseId));
            if (received + qty > p.Ordered) return ProdResult.Fail("OVER_RECEIPT", $"Kabul, sipariş edilen miktarı aşıyor (sipariş {Dec(p.Ordered)}, daha önce kabul {Dec(received)}).");
            var id = Guid.NewGuid().ToString("N");
            PExec(tx, "INSERT INTO prod_receipts(id, purchase_id, wo_id, stock_code, qty, in_wolvox, note, client_id, by_user, at) VALUES ($id, $p, $w, $s, $q, $iw, $n, $c, $u, $t)",
                ("$id", id), ("$p", purchaseId), ("$w", p.Wo), ("$s", p.Stock), ("$q", Dec(qty)), ("$iw", inWolvox ? 1 : 0), ("$n", note), ("$c", clientId), ("$u", user), ("$t", Now()));
            PExec(tx, "INSERT INTO prod_moves(wo_id, stock_code, kind, qty, ref_id, client_id, by_user, at) VALUES ($w, $s, $k, $q, $r, $c, $u, $t)",
                ("$w", p.Wo), ("$s", p.Stock), ("$k", inWolvox ? ProdMoveKind.ReceiptWolvox : ProdMoveKind.Receipt), ("$q", Dec(qty)), ("$r", id), ("$c", "move:" + clientId), ("$u", user), ("$t", Now()));
            if (received + qty >= p.Ordered) PExec(tx, "UPDATE prod_purchases SET status = 'RECEIVED' WHERE id = $id", ("$id", purchaseId));
            ProdHist(tx, "WORK_ORDER", p.Wo, "RECEIPT", woStatus, woStatus, user, $"{p.Stock} × {Dec(qty)}");
            return ProdResult.Success();
        });
    }

    // ---------- üretim: tüketim ve üretilen ----------

    public IReadOnlyList<ProdMove> ListProdMoves(string woId)
    {
        lock (_gate)
            return PList(null, "SELECT id, wo_id, stock_code, kind, qty, ref_id, by_user, at FROM prod_moves WHERE wo_id = $w ORDER BY id",
                r => new ProdMove(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), ParseDec(r.GetString(4)), Str(r, 5), r.GetString(6), ParseTs(r.GetString(7))), ("$w", woId));
    }

    /// <summary>
    /// Fiili hammadde/sarf tüketimi: yalnızca üretimdeki iş emrinde, malzeme listesindeki stok için. Kullanılabilir stok TRANSACTION içinde yeniden doğrulanır
    /// (<paramref name="wolvoxBalance"/> çağıranın az önce okuduğu WOLVOX bakiyesi); yetersizse yazılmaz. Hareket iş emrine bağlı kaydedilir; aynı istemci kimliği tekrar yazılmaz.
    /// </summary>
    public ProdResult RecordProdConsumption(string woId, string stockCode, decimal qty, decimal wolvoxBalance, string? note, string clientId, string user)
    {
        return ProdTx(tx =>
        {
            if (PExists(tx, "SELECT 1 FROM prod_moves WHERE client_id = $c", ("$c", clientId))) return ProdResult.Success(replayed: true);
            var st = PList(tx, "SELECT status FROM prod_work_orders WHERE id = $id", r => r.GetString(0), ("$id", woId)).FirstOrDefault();
            if (st is null) return ProdResult.Fail("NOT_FOUND", "İş emri bulunamadı.");
            if (st != ProdWoStatus.InProduction) return ProdResult.Fail("NOT_ALLOWED", "Tüketim yalnızca üretimdeki iş emrinde kaydedilir.");
            if (!PExists(tx, "SELECT 1 FROM prod_materials WHERE wo_id = $w AND stock_code = $s", ("$w", woId), ("$s", stockCode))) return ProdResult.Fail("NOT_IN_BOM", "Bu stok iş emrinin malzeme listesinde değil.");
            var available = ProdAvailable(stockCode, woId, wolvoxBalance, tx);
            // Bu iş emrinin kendi rezervi (kalan ihtiyaç) başkasına ayrılmamıştır: kullanılabilir = diğerlerinin rezervi çıkarılmış serbest stok
            if (qty > available) return ProdResult.Fail("INSUFFICIENT_STOCK", $"Yetersiz stok: kullanılabilir {Dec(Math.Max(available, 0m))}, istenen {Dec(qty)}.");
            PExec(tx, "INSERT INTO prod_moves(wo_id, stock_code, kind, qty, ref_id, client_id, by_user, at) VALUES ($w, $s, 'CONSUMPTION', $q, $n, $c, $u, $t)",
                ("$w", woId), ("$s", stockCode), ("$q", Dec(qty)), ("$n", note), ("$c", clientId), ("$u", user), ("$t", Now()));
            var consumed = PSum(tx, "SELECT consumed FROM prod_materials WHERE wo_id = $w AND stock_code = $s", ("$w", woId), ("$s", stockCode));
            PExec(tx, "UPDATE prod_materials SET consumed = $c WHERE wo_id = $w AND stock_code = $s", ("$c", Dec(consumed + qty)), ("$w", woId), ("$s", stockCode));
            return ProdResult.Success();
        });
    }

    /// <summary>Üretilen miktar (mamul): yalnızca üretimdeki iş emrinde; hareket defterine OUTPUT olarak yazılır, toplam üretilen artar.</summary>
    public ProdResult RecordProdOutput(string woId, decimal qty, string? note, string clientId, string user)
    {
        return ProdTx(tx =>
        {
            if (PExists(tx, "SELECT 1 FROM prod_moves WHERE client_id = $c", ("$c", clientId))) return ProdResult.Success(replayed: true);
            var wo = PList(tx, $"SELECT {WoCols} FROM prod_work_orders WHERE id = $id", ReadWo, ("$id", woId)).FirstOrDefault();
            if (wo is null) return ProdResult.Fail("NOT_FOUND", "İş emri bulunamadı.");
            if (wo.Status != ProdWoStatus.InProduction) return ProdResult.Fail("NOT_ALLOWED", "Üretilen miktar yalnızca üretimdeki iş emrinde kaydedilir.");
            PExec(tx, "INSERT INTO prod_moves(wo_id, stock_code, kind, qty, ref_id, client_id, by_user, at) VALUES ($w, $s, 'OUTPUT', $q, $n, $c, $u, $t)",
                ("$w", woId), ("$s", wo.ProductCode), ("$q", Dec(qty)), ("$n", note), ("$c", clientId), ("$u", user), ("$t", Now()));
            PExec(tx, "UPDATE prod_work_orders SET produced = $p, updated_at = $t WHERE id = $id", ("$p", Dec(wo.Produced + qty)), ("$t", Now()), ("$id", woId));
            return ProdResult.Success();
        });
    }

    /// <summary>Üretimi tamamla (IN_PRODUCTION → PRODUCED): en az bir miktar üretilmiş olmalı.</summary>
    public ProdResult CompleteProdWorkOrder(string id, string user)
    {
        return ProdTx(tx =>
        {
            var wo = PList(tx, $"SELECT {WoCols} FROM prod_work_orders WHERE id = $id", ReadWo, ("$id", id)).FirstOrDefault();
            if (wo is null) return ProdResult.Fail("NOT_FOUND", "İş emri bulunamadı.");
            if (wo.Status == ProdWoStatus.Produced) return ProdResult.Success(replayed: true);
            if (wo.Status != ProdWoStatus.InProduction) return ProdResult.Fail("NOT_ALLOWED", "Yalnızca üretimdeki iş emri tamamlanır.");
            if (wo.Produced <= 0) return ProdResult.Fail("NOTHING_PRODUCED", "Üretilen miktar girilmeden üretim tamamlanamaz.");
            PExec(tx, "UPDATE prod_work_orders SET status = 'PRODUCED', updated_at = $t WHERE id = $id AND status = 'IN_PRODUCTION'", ("$t", Now()), ("$id", id));
            ProdHist(tx, "WORK_ORDER", id, "PRODUCED", ProdWoStatus.InProduction, ProdWoStatus.Produced, user, $"{Dec(wo.Produced)} {wo.Unit}");
            return ProdResult.Success();
        });
    }

    // ---------- kalite ----------

    public IReadOnlyList<ProdQuality> ListProdQuality(string woId)
    {
        lock (_gate)
            return PList(null, "SELECT id, wo_id, kind, qty_ok, qty_nok, note, by_user, at FROM prod_quality WHERE wo_id = $w ORDER BY at",
                r => new ProdQuality(r.GetString(0), r.GetString(1), r.GetString(2), ParseDec(r.GetString(3)), ParseDec(r.GetString(4)), Str(r, 5), r.GetString(6), ParseTs(r.GetString(7))), ("$w", woId));
    }

    /// <summary>
    /// Kalite kaydı. INTERMEDIATE (ara kontrol): üretimdeki iş emrinde; sevkiyatı belirlemez. FINAL: üretimi tamamlanmış iş emrinde; uygun (qty_ok) ve uygunsuz (qty_nok) miktar,
    /// kontrol edilen toplam üretilen miktarı aşamaz. Uygunsuz miktar sevkiyata KAPALIDIR (yeniden işleme / hurda / iade otomatik başlatılmaz; açık iş kuralı).
    /// </summary>
    public ProdResult AddProdQuality(string woId, bool final, decimal qtyOk, decimal qtyNok, string? note, string clientId, string user)
    {
        return ProdTx(tx =>
        {
            if (PExists(tx, "SELECT 1 FROM prod_quality WHERE client_id = $c", ("$c", clientId))) return ProdResult.Success(replayed: true);
            var wo = PList(tx, $"SELECT {WoCols} FROM prod_work_orders WHERE id = $id", ReadWo, ("$id", woId)).FirstOrDefault();
            if (wo is null) return ProdResult.Fail("NOT_FOUND", "İş emri bulunamadı.");
            if (final)
            {
                if (wo.Status != ProdWoStatus.Produced) return ProdResult.Fail("NOT_ALLOWED", "Final kalite kontrolü yalnızca üretimi tamamlanmış iş emrinde girilir.");
                var checkedBefore = PSum(tx, "SELECT qty_ok FROM prod_quality WHERE wo_id = $w AND kind = 'FINAL'", ("$w", woId)) + PSum(tx, "SELECT qty_nok FROM prod_quality WHERE wo_id = $w AND kind = 'FINAL'", ("$w", woId));
                if (checkedBefore + qtyOk + qtyNok > wo.Produced) return ProdResult.Fail("OVER_QUALITY", $"Kontrol edilen toplam, üretilen miktarı ({Dec(wo.Produced)}) aşamaz (daha önce kontrol edilen {Dec(checkedBefore)}).");
            }
            else if (wo.Status != ProdWoStatus.InProduction) return ProdResult.Fail("NOT_ALLOWED", "Ara kalite kontrolü yalnızca üretimdeki iş emrinde girilir.");
            var id = Guid.NewGuid().ToString("N");
            PExec(tx, "INSERT INTO prod_quality(id, wo_id, kind, qty_ok, qty_nok, note, client_id, by_user, at) VALUES ($id, $w, $k, $ok, $nok, $n, $c, $u, $t)",
                ("$id", id), ("$w", woId), ("$k", final ? "FINAL" : "INTERMEDIATE"), ("$ok", Dec(qtyOk)), ("$nok", Dec(qtyNok)), ("$n", note), ("$c", clientId), ("$u", user), ("$t", Now()));
            ProdHist(tx, "WORK_ORDER", woId, final ? "QUALITY_FINAL" : "QUALITY_INTERMEDIATE", wo.Status, wo.Status, user, $"uygun {Dec(qtyOk)}, uygunsuz {Dec(qtyNok)}{(string.IsNullOrWhiteSpace(note) ? "" : " · " + note)}");
            return ProdResult.Success();
        });
    }

    public ProdTotals ProdTotalsOf(string woId)
    {
        lock (_gate)
        {
            var produced = PList(null, "SELECT produced FROM prod_work_orders WHERE id = $id", r => ParseDec(r.GetString(0)), ("$id", woId)).FirstOrDefault();
            var finalOk = PSum(null, "SELECT qty_ok FROM prod_quality WHERE wo_id = $w AND kind = 'FINAL'", ("$w", woId));
            var finalNok = PSum(null, "SELECT qty_nok FROM prod_quality WHERE wo_id = $w AND kind = 'FINAL'", ("$w", woId));
            var checks = PList(null, "SELECT COUNT(*) FROM prod_quality WHERE wo_id = $w AND kind = 'FINAL'", r => r.GetInt32(0), ("$w", woId)).FirstOrDefault();
            var approved = PSum(null, "SELECT qty FROM prod_ship_approvals WHERE wo_id = $w", ("$w", woId));
            var shipped = PSum(null, "SELECT qty FROM prod_shipments WHERE wo_id = $w", ("$w", woId));
            return new ProdTotals(produced, finalOk, finalNok, checks, approved, shipped);
        }
    }

    // ---------- sevkiyat onayı ve sevkiyat ----------

    public IReadOnlyList<ProdShipApproval> ListProdShipApprovals(string woId)
    {
        lock (_gate)
            return PList(null, "SELECT id, wo_id, qty, note, by_user, at FROM prod_ship_approvals WHERE wo_id = $w ORDER BY at",
                r => new ProdShipApproval(r.GetString(0), r.GetString(1), ParseDec(r.GetString(2)), Str(r, 3), r.GetString(4), ParseTs(r.GetString(5))), ("$w", woId));
    }

    public IReadOnlyList<ProdShipment> ListProdShipments(string woId)
    {
        lock (_gate)
            return PList(null, "SELECT id, wo_id, qty, packages, carrier, note, by_user, at FROM prod_shipments WHERE wo_id = $w ORDER BY at",
                r => new ProdShipment(r.GetString(0), r.GetString(1), ParseDec(r.GetString(2)), Str(r, 3), Str(r, 4), Str(r, 5), r.GetString(6), ParseTs(r.GetString(7))), ("$w", woId));
    }

    /// <summary>Sevkiyat onayı (yetkili kullanıcı; yetkiyi çağıran denetler): onaylanan toplam, final kalite kontrolünde UYGUN bulunan miktarı aşamaz.</summary>
    public ProdResult AddProdShipApproval(string woId, decimal qty, string? note, string clientId, string user)
    {
        return ProdTx(tx =>
        {
            if (PExists(tx, "SELECT 1 FROM prod_ship_approvals WHERE client_id = $c", ("$c", clientId))) return ProdResult.Success(replayed: true);
            var head = PList(tx, "SELECT status, quantity FROM prod_work_orders WHERE id = $id", r => (Status: r.GetString(0), Qty: ParseDec(r.GetString(1))), ("$id", woId));
            if (head.Count == 0) return ProdResult.Fail("NOT_FOUND", "İş emri bulunamadı.");
            var (st, orderQty) = head[0];
            if (st != ProdWoStatus.Produced) return ProdResult.Fail("NOT_ALLOWED", "Sevkiyat onayı yalnızca üretimi tamamlanmış iş emrinde verilir.");
            var ok = PSum(tx, "SELECT qty_ok FROM prod_quality WHERE wo_id = $w AND kind = 'FINAL'", ("$w", woId));
            var nok = PSum(tx, "SELECT qty_nok FROM prod_quality WHERE wo_id = $w AND kind = 'FINAL'", ("$w", woId));
            var approved = PSum(tx, "SELECT qty FROM prod_ship_approvals WHERE wo_id = $w", ("$w", woId));
            if (ok <= 0) return ProdResult.Fail("NO_QUALITY_OK", nok > 0 ? $"Final kalite kontrolünde uygun ürün yok ({Dec(nok)} uygunsuz): sevkiyat onaylanamaz." : "Final kalite kontrolü yapılmadan sevkiyat onaylanamaz.");
            if (approved + qty > ok) return ProdResult.Fail("OVER_APPROVAL", $"Onay, kalite kontrolünde uygun bulunan miktarı ({Dec(ok)}) aşamaz (daha önce onaylanan {Dec(approved)}).");
            // fazla üretim sevk edilmez: toplam onay iş emri / sipariş miktarını aşamaz (fazlası üretim defterinde kalır)
            if (approved + qty > orderQty) return ProdResult.Fail("OVER_ORDER", $"Onay, iş emri / sipariş miktarını ({Dec(orderQty)}) aşamaz (daha önce onaylanan {Dec(approved)}).");
            PExec(tx, "INSERT INTO prod_ship_approvals(id, wo_id, qty, note, client_id, by_user, at) VALUES ($id, $w, $q, $n, $c, $u, $t)",
                ("$id", Guid.NewGuid().ToString("N")), ("$w", woId), ("$q", Dec(qty)), ("$n", note), ("$c", clientId), ("$u", user), ("$t", Now()));
            ProdHist(tx, "WORK_ORDER", woId, "SHIP_APPROVED", st, st, user, $"{Dec(qty)}{(string.IsNullOrWhiteSpace(note) ? "" : " · " + note)}");
            return ProdResult.Success();
        });
    }

    /// <summary>Sevkiyat (paketleme dahil): sevk edilen toplam, ONAYLANAN miktarı aşamaz. Aynı istemci kimliği tekrar yazılmaz.</summary>
    public ProdResult AddProdShipment(string woId, decimal qty, string? packages, string? carrier, string? note, string clientId, string user)
    {
        return ProdTx(tx =>
        {
            if (PExists(tx, "SELECT 1 FROM prod_shipments WHERE client_id = $c", ("$c", clientId))) return ProdResult.Success(replayed: true);
            var st = PList(tx, "SELECT status FROM prod_work_orders WHERE id = $id", r => r.GetString(0), ("$id", woId)).FirstOrDefault();
            if (st is null) return ProdResult.Fail("NOT_FOUND", "İş emri bulunamadı.");
            if (st != ProdWoStatus.Produced) return ProdResult.Fail("NOT_ALLOWED", "Sevkiyat yalnızca üretimi tamamlanmış iş emrinde kaydedilir.");
            var approved = PSum(tx, "SELECT qty FROM prod_ship_approvals WHERE wo_id = $w", ("$w", woId));
            var shipped = PSum(tx, "SELECT qty FROM prod_shipments WHERE wo_id = $w", ("$w", woId));
            if (approved <= 0) return ProdResult.Fail("NOT_APPROVED", "Sevkiyat onayı verilmeden sevkiyat kaydedilemez.");
            if (shipped + qty > approved) return ProdResult.Fail("OVER_SHIPMENT", $"Sevkiyat, onaylı miktarı ({Dec(approved)}) aşamaz (daha önce sevk edilen {Dec(shipped)}).");
            PExec(tx, "INSERT INTO prod_shipments(id, wo_id, qty, packages, carrier, note, client_id, by_user, at) VALUES ($id, $w, $q, $p, $ca, $n, $c, $u, $t)",
                ("$id", Guid.NewGuid().ToString("N")), ("$w", woId), ("$q", Dec(qty)), ("$p", packages), ("$ca", carrier), ("$n", note), ("$c", clientId), ("$u", user), ("$t", Now()));
            ProdHist(tx, "WORK_ORDER", woId, "SHIPPED", st, st, user, $"{Dec(qty)}{(string.IsNullOrWhiteSpace(packages) ? "" : " · " + packages)}");
            return ProdResult.Success();
        });
    }

    // ---------- tahsilat bağlantısı ve kapanış ----------

    /// <summary>İş emrine bağlı tahsilat kayıtları (Tahsilat modülündeki istemci kimlikleri).</summary>
    public IReadOnlyList<string> ListProdCollectionLinks(string woId)
    {
        lock (_gate) return PList(null, "SELECT collection_client_id FROM prod_collection_links WHERE wo_id = $w ORDER BY linked_at", r => r.GetString(0), ("$w", woId));
    }

    /// <summary>Tahsilat kaydı başka bir iş emrine bağlıysa o iş emri; yoksa null.</summary>
    public string? ProdCollectionOwner(string collectionClientId)
    {
        lock (_gate) return PList(null, "SELECT wo_id FROM prod_collection_links WHERE collection_client_id = $c", r => r.GetString(0), ("$c", collectionClientId)).FirstOrDefault();
    }

    /// <summary>Tahsilatı iş emrine bağlar (kayıt başına tek bağlantı: aynı tahsilat ikinci kez bağlanmaz / sayılmaz). Aynı iş emrine tekrar bağlama sonuç değişmez.</summary>
    public ProdResult LinkProdCollection(string woId, string collectionClientId, string user)
    {
        return ProdTx(tx =>
        {
            var owner = PList(tx, "SELECT wo_id FROM prod_collection_links WHERE collection_client_id = $c", r => r.GetString(0), ("$c", collectionClientId)).FirstOrDefault();
            if (owner == woId) return ProdResult.Success(replayed: true);
            if (owner is not null) return ProdResult.Fail("ALREADY_LINKED", "Bu tahsilat başka bir iş emrine bağlı.");
            if (!PExists(tx, "SELECT 1 FROM prod_work_orders WHERE id = $id", ("$id", woId))) return ProdResult.Fail("NOT_FOUND", "İş emri bulunamadı.");
            PExec(tx, "INSERT INTO prod_collection_links(collection_client_id, wo_id, linked_by, linked_at) VALUES ($c, $w, $u, $t)", ("$c", collectionClientId), ("$w", woId), ("$u", user), ("$t", Now()));
            ProdHist(tx, "WORK_ORDER", woId, "COLLECTION_LINKED", null, null, user, collectionClientId);
            return ProdResult.Success();
        });
    }

    /// <summary>İşi kapatır (PRODUCED → CLOSED; yetkiyi ve fatura/tahsilat koşullarını çağıran denetler). Zaten kapalıysa tekrar yazılmaz.</summary>
    public ProdResult CloseProdWorkOrder(string id, string? note, string user)
    {
        return ProdTx(tx =>
        {
            var from = PList(tx, "SELECT status FROM prod_work_orders WHERE id = $id", r => r.GetString(0), ("$id", id)).FirstOrDefault();
            if (from is null) return ProdResult.Fail("NOT_FOUND", "İş emri bulunamadı.");
            if (from == ProdWoStatus.Closed) return ProdResult.Success(replayed: true);
            var n = PExec(tx, "UPDATE prod_work_orders SET status = 'CLOSED', closed_by = $u, closed_at = $t, close_note = $n, updated_at = $t WHERE id = $id AND status = 'PRODUCED'",
                ("$u", user), ("$t", Now()), ("$n", note), ("$id", id));
            if (n != 1) return ProdResult.Fail("NOT_ALLOWED", "Yalnızca üretimi tamamlanmış iş emri kapatılır.");
            ProdHist(tx, "WORK_ORDER", id, "CLOSED", from, ProdWoStatus.Closed, user, note);
            return ProdResult.Success();
        });
    }

    /// <summary>Henüz üretime geçmemiş (hareket yok) iş emrini iptal eder.</summary>
    public ProdResult CancelProdWorkOrder(string id, string reason, string user)
    {
        return ProdTx(tx =>
        {
            var from = PList(tx, "SELECT status FROM prod_work_orders WHERE id = $id", r => r.GetString(0), ("$id", id)).FirstOrDefault();
            if (from is null) return ProdResult.Fail("NOT_FOUND", "İş emri bulunamadı.");
            if (from == ProdWoStatus.Cancelled) return ProdResult.Success(replayed: true);
            if (PExists(tx, "SELECT 1 FROM prod_moves WHERE wo_id = $w AND kind IN ('CONSUMPTION', 'OUTPUT')", ("$w", id))) return ProdResult.Fail("NOT_ALLOWED", "Tüketim / üretim kaydı olan iş emri iptal edilemez.");
            var n = PExec(tx, "UPDATE prod_work_orders SET status = 'CANCELLED', close_note = $r, updated_at = $t WHERE id = $id AND status = 'OPEN'", ("$r", reason), ("$t", Now()), ("$id", id));
            if (n != 1) return ProdResult.Fail("NOT_ALLOWED", "Yalnızca açık iş emri iptal edilebilir.");
            ProdHist(tx, "WORK_ORDER", id, "CANCELLED", from, ProdWoStatus.Cancelled, user, reason);
            return ProdResult.Success();
        });
    }

    public IReadOnlyList<ProdHistory> ListProdHistory(string entity, string entityId)
    {
        lock (_gate)
            return PList(null, "SELECT id, entity, entity_id, action, from_status, to_status, by_user, at, reason FROM prod_history WHERE entity = $e AND entity_id = $i ORDER BY id",
                r => new ProdHistory(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), Str(r, 4), Str(r, 5), r.GetString(6), ParseTs(r.GetString(7)), Str(r, 8)), ("$e", entity), ("$i", entityId));
    }
}
