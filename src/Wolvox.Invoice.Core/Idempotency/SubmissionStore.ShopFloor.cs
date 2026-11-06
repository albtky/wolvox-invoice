using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Wolvox.Invoice.Core.Idempotency;

// ---------- Atölye (iş emri / operasyon / barkodlu saha girişi): durumlar ve kayıtlar ----------

public static class SfOrderState
{
    public const string Draft = "draft", Approved = "approved", InProgress = "in_progress", Completed = "completed", OnHold = "on_hold", Cancelled = "cancelled";
}

public static class SfOpState
{
    public const string Pending = "pending", InProgress = "in_progress", Paused = "paused", Completed = "completed";
}

public static class SfEventKind
{
    public const string Start = "START", Pause = "PAUSE", Resume = "RESUME", Report = "REPORT", Complete = "COMPLETE", Accept = "ACCEPT";
}

public sealed record SfWorkCenter(string Id, string Code, string Name, bool Active);

public sealed record SfOrder(string Id, string No, string? ParentNo, string? CustomerCode, string? CustomerName, string? ProductCode, string ProductName, string? Drawing, string? DrawingRev,
    string? SalesOrderNo, decimal TargetQty, string? Unit, DateOnly? OrderDate, DateOnly? DueDate, string State, string? Note, string? LegacyKey, string CreatedBy, DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt, int Version);

public sealed record SfOp(string Id, string OrderId, int Seq, string OpType, string? WorkCenterId, string? WorkCenterName, int? PlannedMinutes, string State,
    decimal Good, decimal Scrap, decimal Rework);

public sealed record SfEvent(long Id, string OrderId, string OpId, int Seq, string Kind, decimal Good, decimal Scrap, decimal Rework, string? Reason, string By, DateTimeOffset At);

/// <summary>Miktar özeti. Kalan = max(hedef − kabul edilmiş sağlam mamul, 0); operasyon miktarları TOPLANMAZ (mamul = yalnızca kabul kayıtları); fazla üretim ayrı.</summary>
public sealed record SfTotals(decimal Target, decimal Accepted, decimal Remaining, decimal Over, decimal LastOpGood, decimal ScrapTotal, decimal ReworkTotal, decimal ProcessedFirstOp, decimal? ScrapRate);

public sealed record SfImportRowIn(string LegacyKey, string OrderNo, string? ParentNo, string? Customer, string? Drawing, string? Description, string? SalesOrderNo, decimal Qty, string? Unit,
    DateOnly? OrderDate, DateOnly? DueDate, string? Note);

public sealed record SfOpIn(string OpType, string? WorkCenterId, int? PlannedMinutes);

public sealed record SfOrderIn(string? ParentNo, string? CustomerCode, string? CustomerName, string? ProductCode, string ProductName, string? Drawing, string? DrawingRev, string? SalesOrderNo,
    decimal TargetQty, string? Unit, DateOnly? OrderDate, DateOnly? DueDate, string? Note, List<SfOpIn> Ops);

public sealed partial class SubmissionStore
{
    /// <summary>Operasyon tipi varsayılanları (uretim.md §3.2): yalnızca kullanıcı "varsayılanları yükle" derse eklenir.</summary>
    public static readonly string[] SfDefaultOpTypes =
        { "Testere", "CNC Torna", "Freze", "Tesviye", "Isıl İşlem", "İndüksiyon", "Taşlama", "Asitleme", "Kama", "Galvaniz", "Lazer Kesim", "Son Kontrol", "Paketleme", "Sevkiyat" };

    private void InitShopFloor()
    {
        Exec("""
            CREATE TABLE IF NOT EXISTS sf_work_centers (id TEXT PRIMARY KEY, code TEXT NOT NULL UNIQUE, name TEXT NOT NULL, active INTEGER NOT NULL DEFAULT 1);
            CREATE TABLE IF NOT EXISTS sf_op_types (name TEXT PRIMARY KEY, active INTEGER NOT NULL DEFAULT 1);
            CREATE TABLE IF NOT EXISTS sf_orders (
                id TEXT PRIMARY KEY, no TEXT NOT NULL UNIQUE, client_id TEXT UNIQUE, legacy_key TEXT UNIQUE, parent_no TEXT, customer_code TEXT, customer_name TEXT,
                product_code TEXT, product_name TEXT NOT NULL, drawing TEXT, drawing_rev TEXT, sales_order_no TEXT, target_qty TEXT NOT NULL, unit TEXT,
                order_date TEXT, due_date TEXT, state TEXT NOT NULL, note TEXT, created_by TEXT NOT NULL, created_at TEXT NOT NULL, updated_at TEXT NOT NULL, version INTEGER NOT NULL DEFAULT 1
            );
            CREATE INDEX IF NOT EXISTS ix_sf_orders_state ON sf_orders(state, due_date);
            CREATE TABLE IF NOT EXISTS sf_ops (
                id TEXT PRIMARY KEY, order_id TEXT NOT NULL, seq INTEGER NOT NULL, op_type TEXT NOT NULL, work_center_id TEXT, planned_minutes INTEGER, state TEXT NOT NULL,
                UNIQUE (order_id, seq)
            );
            CREATE TABLE IF NOT EXISTS sf_events (
                id INTEGER PRIMARY KEY AUTOINCREMENT, order_id TEXT NOT NULL, op_id TEXT NOT NULL, kind TEXT NOT NULL, good TEXT NOT NULL, scrap TEXT NOT NULL, rework TEXT NOT NULL,
                reason TEXT, client_id TEXT NOT NULL UNIQUE, by_user TEXT NOT NULL, at TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_sf_events_op ON sf_events(op_id, kind);
            CREATE TABLE IF NOT EXISTS sf_import_batches (id TEXT PRIMARY KEY, file_name TEXT, file_hash TEXT, sheet TEXT, created INTEGER NOT NULL, skipped INTEGER NOT NULL, by_user TEXT NOT NULL, at TEXT NOT NULL);
            """);
    }

    private static string NewSfId() => Guid.NewGuid().ToString("N");
    private static bool IntegerUnit(string? u) => u is not null && u.Trim().ToUpperInvariant() is "ADET" or "AD" or "ADT" or "PCS" or "TAKIM" or "SET";

    // ---------- iş merkezleri / operasyon tipleri ----------

    public List<SfWorkCenter> SfWorkCenters(bool onlyActive = false) =>
        PList(null, "SELECT id, code, name, active FROM sf_work_centers" + (onlyActive ? " WHERE active = 1" : "") + " ORDER BY code",
            r => new SfWorkCenter(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt32(3) == 1));

    public ProdResult SfSaveWorkCenter(string code, string name, bool active, string user) => ProdTx(tx =>
    {
        var existing = PList(tx, "SELECT id FROM sf_work_centers WHERE code = $c", r => r.GetString(0), ("$c", code)).FirstOrDefault();
        if (existing is null)
            PExec(tx, "INSERT INTO sf_work_centers(id, code, name, active) VALUES ($i, $c, $n, $a)", ("$i", NewSfId()), ("$c", code), ("$n", name), ("$a", active ? 1 : 0));
        else PExec(tx, "UPDATE sf_work_centers SET name = $n, active = $a WHERE id = $i", ("$n", name), ("$a", active ? 1 : 0), ("$i", existing));
        ProdHist(tx, "SF_WORK_CENTER", code, existing is null ? "create" : "update", null, active ? "active" : "inactive", user, name);
        return ProdResult.Success();
    });

    public List<string> SfOpTypes() => PList(null, "SELECT name FROM sf_op_types WHERE active = 1 ORDER BY name", r => r.GetString(0));

    public int SfAddOpTypes(IEnumerable<string> names, string user) => ProdTx(tx =>
    {
        var n = 0;
        foreach (var name in names) n += PExec(tx, "INSERT OR IGNORE INTO sf_op_types(name, active) VALUES ($n, 1)", ("$n", name));
        if (n > 0) ProdHist(tx, "SF_OP_TYPE", "-", "add", null, null, user, $"{n} operasyon tipi");
        return n;
    });

    // ---------- iş emirleri ----------

    private const string SfCols = "id, no, parent_no, customer_code, customer_name, product_code, product_name, drawing, drawing_rev, sales_order_no, target_qty, unit, order_date, due_date, state, note, legacy_key, created_by, created_at, updated_at, version";

    private static SfOrder MapOrder(SqliteDataReader r) => new(r.GetString(0), r.GetString(1), Str(r, 2), Str(r, 3), Str(r, 4), Str(r, 5), r.GetString(6), Str(r, 7), Str(r, 8), Str(r, 9),
        ParseDec(r.GetString(10)), Str(r, 11), DateN(r, 12), DateN(r, 13), r.GetString(14), Str(r, 15), Str(r, 16), r.GetString(17), ParseTs(r.GetString(18)), ParseTs(r.GetString(19)), r.GetInt32(20));

    public SfOrder? SfGetOrder(string id) => PList(null, $"SELECT {SfCols} FROM sf_orders WHERE id = $i", MapOrder, ("$i", id)).FirstOrDefault();

    /// <summary>Numara ("UE-2026-0001") ya da kimlikle.</summary>
    public SfOrder? SfFindOrder(string idOrNo) => PList(null, $"SELECT {SfCols} FROM sf_orders WHERE id = $i OR no = $i", MapOrder, ("$i", idOrNo)).FirstOrDefault();

    public List<SfOrder> SfListOrders(string? state, string? q, int limit = 200, int offset = 0)
    {
        var like = "%" + (q ?? "").Trim().Replace("%", "").Replace("_", "") + "%";
        return PList(null, $"SELECT {SfCols} FROM sf_orders WHERE ($s IS NULL OR state = $s) AND ($q = '%%' OR no LIKE $q OR customer_name LIKE $q OR product_name LIKE $q OR drawing LIKE $q OR sales_order_no LIKE $q) " +
            "ORDER BY created_at DESC, no DESC LIMIT $l OFFSET $o", MapOrder, ("$s", string.IsNullOrWhiteSpace(state) ? null : state), ("$q", like), ("$l", Math.Clamp(limit, 1, 500)), ("$o", Math.Max(offset, 0)));
    }

    public List<SfOp> SfOps(string orderId) => SfOps(null, orderId);

    private List<SfOp> SfOps(SqliteTransaction? tx, string orderId) => PList(tx,
        """
        SELECT o.id, o.order_id, o.seq, o.op_type, o.work_center_id, w.name, o.planned_minutes, o.state,
               (SELECT COALESCE(SUM(CAST(e.good AS REAL)), 0) FROM sf_events e WHERE e.op_id = o.id AND e.kind = 'REPORT'),
               (SELECT COALESCE(SUM(CAST(e.scrap AS REAL)), 0) FROM sf_events e WHERE e.op_id = o.id AND e.kind = 'REPORT'),
               (SELECT COALESCE(SUM(CAST(e.rework AS REAL)), 0) FROM sf_events e WHERE e.op_id = o.id AND e.kind = 'REPORT')
        FROM sf_ops o LEFT JOIN sf_work_centers w ON w.id = o.work_center_id WHERE o.order_id = $o ORDER BY o.seq
        """,
        r => new SfOp(r.GetString(0), r.GetString(1), r.GetInt32(2), r.GetString(3), Str(r, 4), Str(r, 5), r.IsDBNull(6) ? null : r.GetInt32(6), r.GetString(7),
            (decimal)r.GetDouble(8), (decimal)r.GetDouble(9), (decimal)r.GetDouble(10)), ("$o", orderId));

    // miktarlar kayan nokta toplamıyla değil metin → decimal ile hesaplanır (sağlam yol)
    private decimal SfSum(SqliteTransaction? tx, string opId, string col) =>
        PList(tx, $"SELECT {col} FROM sf_events WHERE op_id = $o AND kind = 'REPORT'", r => ParseDec(r.GetString(0)), ("$o", opId)).Sum();

    private decimal SfAccepted(SqliteTransaction? tx, string orderId) =>
        PList(tx, "SELECT good FROM sf_events WHERE order_id = $o AND kind = 'ACCEPT'", r => ParseDec(r.GetString(0)), ("$o", orderId)).Sum();

    public SfTotals SfTotalsOf(string orderId) => SfTotalsOf(null, orderId);

    private SfTotals SfTotalsOf(SqliteTransaction? tx, string orderId)
    {
        var order = PList(tx, $"SELECT {SfCols} FROM sf_orders WHERE id = $i", MapOrder, ("$i", orderId)).First();
        var ops = SfOps(tx, orderId);
        decimal G(SfOp o) => SfSum(tx, o.Id, "good");
        var last = ops.Count == 0 ? 0m : G(ops[^1]);
        var scrap = ops.Sum(o => SfSum(tx, o.Id, "scrap"));
        var rework = ops.Sum(o => SfSum(tx, o.Id, "rework"));
        var first = ops.Count == 0 ? 0m : G(ops[0]) + SfSum(tx, ops[0].Id, "scrap") + SfSum(tx, ops[0].Id, "rework");
        var accepted = SfAccepted(tx, orderId);
        var processed = ops.Sum(o => G(o) + SfSum(tx, o.Id, "scrap") + SfSum(tx, o.Id, "rework"));
        return new SfTotals(order.TargetQty, accepted, Math.Max(order.TargetQty - accepted, 0m), Math.Max(accepted - order.TargetQty, 0m), last, scrap, rework, first,
            processed > 0 ? decimal.Round(scrap / processed, 4) : null);
    }

    public List<SfEvent> SfEvents(string orderId, int limit = 200) => PList(null,
        "SELECT e.id, e.order_id, e.op_id, COALESCE(o.seq, 0), e.kind, e.good, e.scrap, e.rework, e.reason, e.by_user, e.at FROM sf_events e LEFT JOIN sf_ops o ON o.id = e.op_id " +
        "WHERE e.order_id = $o ORDER BY e.id DESC LIMIT $l",
        r => new SfEvent(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetInt32(3), r.GetString(4), ParseDec(r.GetString(5)), ParseDec(r.GetString(6)), ParseDec(r.GetString(7)), Str(r, 8), r.GetString(9), ParseTs(r.GetString(10))),
        ("$o", orderId), ("$l", Math.Clamp(limit, 1, 1000)));

    public List<(string Entity, string Action, string? From, string? To, string By, DateTimeOffset At, string? Reason)> SfHistory(string orderId) => PList(null,
        "SELECT entity, action, from_status, to_status, by_user, at, reason FROM prod_history WHERE entity = 'SF_ORDER' AND entity_id = $i ORDER BY id DESC",
        r => (r.GetString(0), r.GetString(1), Str(r, 2), Str(r, 3), r.GetString(4), ParseTs(r.GetString(5)), Str(r, 6)), ("$i", orderId));

    /// <summary>Taslak iş emri + (varsa) operasyon rotası. client_id ile idempotent: aynı kimlik ikinci kez emir açmaz, mevcut kaydı döner (Replayed).</summary>
    public (ProdResult Result, string? OrderId) SfCreateOrder(string clientId, SfOrderIn i, string user) => ProdTx(tx =>
    {
        var dup = PList(tx, "SELECT id FROM sf_orders WHERE client_id = $c", r => r.GetString(0), ("$c", clientId)).FirstOrDefault();
        if (dup is not null) return (ProdResult.Success(replayed: true), dup);
        var id = NewSfId();
        var no = ProdNo(tx, "UE", DateTime.Now.Year);
        PExec(tx, "INSERT INTO sf_orders(id, no, client_id, parent_no, customer_code, customer_name, product_code, product_name, drawing, drawing_rev, sales_order_no, target_qty, unit, order_date, due_date, state, note, created_by, created_at, updated_at, version) " +
            "VALUES ($id, $no, $cl, $p, $cc, $cn, $pc, $pn, $d, $dr, $so, $q, $u, $od, $dd, 'draft', $nt, $by, $at, $at, 1)",
            ("$id", id), ("$no", no), ("$cl", clientId), ("$p", i.ParentNo), ("$cc", i.CustomerCode), ("$cn", i.CustomerName), ("$pc", i.ProductCode), ("$pn", i.ProductName), ("$d", i.Drawing), ("$dr", i.DrawingRev),
            ("$so", i.SalesOrderNo), ("$q", Dec(i.TargetQty)), ("$u", i.Unit), ("$od", i.OrderDate?.ToString("yyyy-MM-dd")), ("$dd", i.DueDate?.ToString("yyyy-MM-dd")), ("$nt", i.Note), ("$by", user), ("$at", Now()));
        SfInsertOps(tx, id, i.Ops);
        ProdHist(tx, "SF_ORDER", id, "create", null, SfOrderState.Draft, user, no);
        return (ProdResult.Success(), id);
    });

    private void SfInsertOps(SqliteTransaction tx, string orderId, List<SfOpIn> ops)
    {
        var seq = 0;
        foreach (var o in ops)
            PExec(tx, "INSERT INTO sf_ops(id, order_id, seq, op_type, work_center_id, planned_minutes, state) VALUES ($i, $o, $s, $t, $w, $m, 'pending')",
                ("$i", NewSfId()), ("$o", orderId), ("$s", seq += 10), ("$t", o.OpType), ("$w", o.WorkCenterId), ("$m", o.PlannedMinutes));
    }

    /// <summary>Rotayı değiştirir (yalnızca taslak). Beklenen sürüm uyuşmazsa CONFLICT (iyimser kilit).</summary>
    public ProdResult SfReplaceOps(string orderId, List<SfOpIn> ops, int expectedVersion, string user) => ProdTx(tx =>
    {
        var o = PList(tx, $"SELECT {SfCols} FROM sf_orders WHERE id = $i", MapOrder, ("$i", orderId)).FirstOrDefault();
        if (o is null) return ProdResult.Fail("NOT_FOUND", "İş emri bulunamadı.");
        if (o.State != SfOrderState.Draft) return ProdResult.Fail("INVALID_STATE", "Rota yalnızca taslak iş emrinde değiştirilir.");
        if (o.Version != expectedVersion) return ProdResult.Fail("CONFLICT", "İş emri başka biri tarafından değiştirildi; sayfayı yenileyin.");
        PExec(tx, "DELETE FROM sf_ops WHERE order_id = $o", ("$o", orderId));
        SfInsertOps(tx, orderId, ops);
        PExec(tx, "UPDATE sf_orders SET version = version + 1, updated_at = $at WHERE id = $i", ("$at", Now()), ("$i", orderId));
        ProdHist(tx, "SF_ORDER", orderId, "route", null, null, user, $"{ops.Count} operasyon");
        return ProdResult.Success();
    });

    private static readonly Dictionary<string, (string[] From, string To)> Transitions = new()
    {
        ["approve"] = (new[] { SfOrderState.Draft }, SfOrderState.Approved),
        ["hold"] = (new[] { SfOrderState.Approved, SfOrderState.InProgress }, SfOrderState.OnHold),
        ["resume"] = (new[] { SfOrderState.OnHold }, SfOrderState.Approved),   // devam: işlem başladıysa aşağıda in_progress'e döner
        ["cancel"] = (new[] { SfOrderState.Draft, SfOrderState.Approved, SfOrderState.OnHold }, SfOrderState.Cancelled),
        ["complete"] = (new[] { SfOrderState.InProgress, SfOrderState.Approved }, SfOrderState.Completed),
    };

    /// <summary>Sunucu durum makinesi. approve: en az bir operasyon; cancel: hiç saha olayı yok; complete: kabul edilmiş sağlam mamul &gt; 0 (eksikse gerekçe zorunlu).</summary>
    public ProdResult SfTransition(string orderId, string action, string? reason, int? expectedVersion, string user) => ProdTx(tx =>
    {
        if (!Transitions.TryGetValue(action, out var t)) return ProdResult.Fail("UNKNOWN_ACTION", "Bilinmeyen işlem.");
        var o = PList(tx, $"SELECT {SfCols} FROM sf_orders WHERE id = $i", MapOrder, ("$i", orderId)).FirstOrDefault();
        if (o is null) return ProdResult.Fail("NOT_FOUND", "İş emri bulunamadı.");
        if (expectedVersion is { } v && v != o.Version) return ProdResult.Fail("CONFLICT", "İş emri başka biri tarafından değiştirildi; sayfayı yenileyin.");
        if (!t.From.Contains(o.State)) return ProdResult.Fail("INVALID_STATE", $"Bu işlem '{o.State}' durumunda yapılamaz.");
        var to = t.To;
        var hasEvents = PExists(tx, "SELECT 1 FROM sf_events WHERE order_id = $o LIMIT 1", ("$o", orderId));
        switch (action)
        {
            case "approve" when !PExists(tx, "SELECT 1 FROM sf_ops WHERE order_id = $o", ("$o", orderId)): return ProdResult.Fail("NO_ROUTE", "Onaylamak için en az bir operasyon gerekir.");
            case "cancel" when hasEvents: return ProdResult.Fail("HAS_EVENTS", "Saha hareketi olan iş emri iptal edilemez (beklemeye alın).");
            case "cancel" or "hold" when string.IsNullOrWhiteSpace(reason): return ProdResult.Fail("REASON_REQUIRED", "Gerekçe zorunlu.");
            case "resume" when hasEvents: to = SfOrderState.InProgress; break;
            case "complete":
                var accepted = SfAccepted(tx, orderId);
                if (accepted <= 0) return ProdResult.Fail("NOTHING_ACCEPTED", "Tamamlamak için kabul edilmiş sağlam mamul gerekir.");
                if (accepted < o.TargetQty && string.IsNullOrWhiteSpace(reason)) return ProdResult.Fail("REASON_REQUIRED", "Hedefin altında tamamlama için gerekçe zorunlu.");
                break;
        }
        var n = PExec(tx, "UPDATE sf_orders SET state = $to, version = version + 1, updated_at = $at WHERE id = $i AND state = $from", ("$to", to), ("$at", Now()), ("$i", orderId), ("$from", o.State));
        if (n == 0) return ProdResult.Fail("CONFLICT", "İş emri başka biri tarafından değiştirildi.");
        ProdHist(tx, "SF_ORDER", orderId, action, o.State, to, user, reason);
        return ProdResult.Success();
    });

    // ---------- saha olayları ----------

    /// <summary>
    /// Operasyon olayı (barkod okutma / terminal). client_id UNIQUE: aynı istek ikinci kez hareket üretmez (Replayed).
    /// START: iş emri onaylı / devam ediyor, önceki operasyonda en az bir sağlam adet raporlanmış olmalı. PAUSE: gerekçe zorunlu. RESUME. COMPLETE: en az bir rapor + önceki operasyon tamam.
    /// REPORT: sağlam / fire / yeniden işleme (≥ 0, en az biri &gt; 0); toplam, bir önceki operasyonun sağlam toplamını (ilk operasyonda hedefin %<paramref name="overPct"/> fazlasını) aşamaz.
    /// </summary>
    public ProdResult SfEvent(string clientId, string opId, string kind, decimal good, decimal scrap, decimal rework, string? reason, decimal overPct, string user) => ProdTx(tx =>
    {
        if (PExists(tx, "SELECT 1 FROM sf_events WHERE client_id = $c", ("$c", clientId))) return ProdResult.Success(replayed: true);
        var op = PList(tx, "SELECT id, order_id, seq, state, op_type FROM sf_ops WHERE id = $i", r => (Id: r.GetString(0), OrderId: r.GetString(1), Seq: r.GetInt32(2), State: r.GetString(3), Type: r.GetString(4)), ("$i", opId)).FirstOrDefault();
        if (op.Id is null) return ProdResult.Fail("NOT_FOUND", "Operasyon bulunamadı.");
        var order = PList(tx, $"SELECT {SfCols} FROM sf_orders WHERE id = $i", MapOrder, ("$i", op.OrderId)).First();
        if (order.State is not (SfOrderState.Approved or SfOrderState.InProgress))
            return ProdResult.Fail("ORDER_NOT_ACTIVE", order.State == SfOrderState.OnHold ? "İş emri beklemede." : $"İş emri bu durumda saha işlemi kabul etmez ({order.State}).");
        var ops = SfOps(tx, order.Id);
        var prev = ops.Where(o => o.Seq < op.Seq).OrderByDescending(o => o.Seq).FirstOrDefault();
        var prevGood = prev is null ? (decimal?)null : SfSum(tx, prev.Id, "good");
        var doneQty = SfSum(tx, op.Id, "good") + SfSum(tx, op.Id, "scrap") + SfSum(tx, op.Id, "rework");
        string newState = op.State;
        switch (kind)
        {
            case SfEventKind.Start:
                if (op.State != SfOpState.Pending) return ProdResult.Fail("INVALID_STATE", "Operasyon zaten başlatılmış (devam için 'Devam' kullanın).");
                if (prev is not null && (prevGood ?? 0) <= 0) return ProdResult.Fail("PREVIOUS_NOT_READY", $"Önceki operasyonda ({prev.OpType}) henüz sağlam adet raporlanmadı.");
                newState = SfOpState.InProgress; break;
            case SfEventKind.Pause:
                if (op.State != SfOpState.InProgress) return ProdResult.Fail("INVALID_STATE", "Yalnızca devam eden operasyon duraklatılır.");
                if (string.IsNullOrWhiteSpace(reason)) return ProdResult.Fail("REASON_REQUIRED", "Duruş nedeni zorunlu.");
                newState = SfOpState.Paused; break;
            case SfEventKind.Resume:
                if (op.State != SfOpState.Paused) return ProdResult.Fail("INVALID_STATE", "Yalnızca duraklatılmış operasyon devam ettirilir.");
                newState = SfOpState.InProgress; break;
            case SfEventKind.Report:
                if (op.State != SfOpState.InProgress) return ProdResult.Fail("INVALID_STATE", "Miktar yalnızca devam eden operasyona girilir.");
                if (good < 0 || scrap < 0 || rework < 0 || good + scrap + rework <= 0) return ProdResult.Fail("INVALID_QTY", "Miktarlar negatif olamaz; en az biri sıfırdan büyük olmalı.");
                if (scrap > 0 && string.IsNullOrWhiteSpace(reason)) return ProdResult.Fail("REASON_REQUIRED", "Fire için neden zorunlu.");
                foreach (var q in new[] { good, scrap, rework })
                    if (decimal.Round(q, 4) != q || q > 1_000_000_000m || (IntegerUnit(order.Unit) && q != decimal.Truncate(q)))
                        return ProdResult.Fail("INVALID_QTY", IntegerUnit(order.Unit) ? "Bu birimde miktar tam sayı olmalı." : "Miktar geçersiz.");
                var cap = prev is null ? decimal.Round(order.TargetQty * (1 + overPct / 100m), 4) : prevGood!.Value;
                if (doneQty + good + scrap + rework > cap)
                    return ProdResult.Fail("QTY_EXCEEDED", prev is null
                        ? $"Toplam ({doneQty + good + scrap + rework:0.####}) hedefin izin verilen üst sınırını ({cap:0.####}) aşıyor."
                        : $"Toplam ({doneQty + good + scrap + rework:0.####}) önceki operasyonun ({prev.OpType}) sağlam çıkışını ({cap:0.####}) aşıyor.");
                break;
            case SfEventKind.Complete:
                if (op.State is not (SfOpState.InProgress or SfOpState.Paused)) return ProdResult.Fail("INVALID_STATE", "Operasyon devam etmiyor.");
                if (doneQty <= 0) return ProdResult.Fail("NO_QTY", "Tamamlamak için en az bir miktar raporlanmalı.");
                if (prev is not null && prev.State != SfOpState.Completed) return ProdResult.Fail("PREVIOUS_NOT_COMPLETED", $"Önceki operasyon ({prev.OpType}) tamamlanmadan bu operasyon tamamlanamaz.");
                newState = SfOpState.Completed; break;
            default: return ProdResult.Fail("UNKNOWN_ACTION", "Bilinmeyen olay.");
        }
        PExec(tx, "INSERT INTO sf_events(order_id, op_id, kind, good, scrap, rework, reason, client_id, by_user, at) VALUES ($o, $p, $k, $g, $s, $r, $re, $c, $u, $at)",
            ("$o", order.Id), ("$p", op.Id), ("$k", kind), ("$g", Dec(kind == SfEventKind.Report ? good : 0)), ("$s", Dec(kind == SfEventKind.Report ? scrap : 0)), ("$r", Dec(kind == SfEventKind.Report ? rework : 0)),
            ("$re", reason), ("$c", clientId), ("$u", user), ("$at", Now()));
        if (newState != op.State) PExec(tx, "UPDATE sf_ops SET state = $s WHERE id = $i", ("$s", newState), ("$i", op.Id));
        if (order.State == SfOrderState.Approved && kind == SfEventKind.Start)
        {
            PExec(tx, "UPDATE sf_orders SET state = 'in_progress', version = version + 1, updated_at = $at WHERE id = $i AND state = 'approved'", ("$at", Now()), ("$i", order.Id));
            ProdHist(tx, "SF_ORDER", order.Id, "start", SfOrderState.Approved, SfOrderState.InProgress, user, op.Type);
        }
        return ProdResult.Success();
    });

    /// <summary>
    /// Mamul kabulü (yetkili): kabul edilmiş sağlam mamul miktarı. Toplam kabul, SON operasyonun sağlam toplamını aşamaz; operasyon miktarları toplanarak mamul çıkarılmaz.
    /// Kalan üretim = max(hedef − kabul, 0); hedefi aşan kabul fazla üretim olarak ayrı raporlanır.
    /// </summary>
    public ProdResult SfAccept(string clientId, string orderId, decimal qty, string? note, string user) => ProdTx(tx =>
    {
        if (PExists(tx, "SELECT 1 FROM sf_events WHERE client_id = $c", ("$c", clientId))) return ProdResult.Success(replayed: true);
        var o = PList(tx, $"SELECT {SfCols} FROM sf_orders WHERE id = $i", MapOrder, ("$i", orderId)).FirstOrDefault();
        if (o is null) return ProdResult.Fail("NOT_FOUND", "İş emri bulunamadı.");
        if (o.State is not (SfOrderState.InProgress or SfOrderState.Approved)) return ProdResult.Fail("ORDER_NOT_ACTIVE", "İş emri bu durumda mamul kabulü almaz.");
        if (qty <= 0 || decimal.Round(qty, 4) != qty || (IntegerUnit(o.Unit) && qty != decimal.Truncate(qty))) return ProdResult.Fail("INVALID_QTY", "Miktar geçersiz.");
        var ops = SfOps(tx, orderId);
        if (ops.Count == 0) return ProdResult.Fail("NO_ROUTE", "Operasyon yok.");
        var lastGood = SfSum(tx, ops[^1].Id, "good");
        var accepted = SfAccepted(tx, orderId);
        if (accepted + qty > lastGood) return ProdResult.Fail("QTY_EXCEEDED", $"Kabul toplamı ({accepted + qty:0.####}), son operasyonun ({ops[^1].OpType}) sağlam çıkışını ({lastGood:0.####}) aşamaz.");
        PExec(tx, "INSERT INTO sf_events(order_id, op_id, kind, good, scrap, rework, reason, client_id, by_user, at) VALUES ($o, $p, 'ACCEPT', $g, '0', '0', $re, $c, $u, $at)",
            ("$o", orderId), ("$p", ops[^1].Id), ("$g", Dec(qty)), ("$re", note), ("$c", clientId), ("$u", user), ("$at", Now()));
        ProdHist(tx, "SF_ORDER", orderId, "accept", null, null, user, qty.ToString("0.####", CultureInfo.InvariantCulture));
        return ProdResult.Success();
    });

    // ---------- Excel içe aktarma ----------

    public bool SfLegacyExists(string legacyKey) => PExists(null, "SELECT 1 FROM sf_orders WHERE legacy_key = $k", ("$k", legacyKey));

    /// <summary>
    /// Onaylanmış içe aktarma: her satır taslak iş emri (rota yok), eski kimlik (legacy_key UNIQUE) ile tekrar çalıştırmada çoğalmaz. Tek transaction; hata olursa hiçbiri yazılmaz.
    /// Cari adı serbest metin olarak taşınır (otomatik cari bağlama yok).
    /// </summary>
    public (int Created, int Skipped) SfCommitImport(string sheet, string? fileName, string? fileHash, IReadOnlyList<SfImportRowIn> rows, string user) => ProdTx(tx =>
    {
        int created = 0, skipped = 0;
        foreach (var r in rows)
        {
            if (PExists(tx, "SELECT 1 FROM sf_orders WHERE legacy_key = $k", ("$k", r.LegacyKey))) { skipped++; continue; }
            var id = NewSfId();
            var year = r.OrderDate?.Year ?? DateTime.Now.Year;
            PExec(tx, "INSERT INTO sf_orders(id, no, legacy_key, parent_no, customer_name, product_name, drawing, sales_order_no, target_qty, unit, order_date, due_date, state, note, created_by, created_at, updated_at, version) " +
                "VALUES ($id, $no, $lk, $p, $cn, $pn, $d, $so, $q, $u, $od, $dd, 'draft', $nt, $by, $at, $at, 1)",
                ("$id", id), ("$no", r.OrderNo), ("$lk", r.LegacyKey), ("$p", r.ParentNo), ("$cn", r.Customer), ("$pn", r.Description ?? r.OrderNo), ("$d", r.Drawing), ("$so", r.SalesOrderNo),
                ("$q", Dec(r.Qty)), ("$u", r.Unit), ("$od", r.OrderDate?.ToString("yyyy-MM-dd")), ("$dd", r.DueDate?.ToString("yyyy-MM-dd")), ("$nt", r.Note), ("$by", user), ("$at", Now()));
            ProdHist(tx, "SF_ORDER", id, "import", null, SfOrderState.Draft, user, r.LegacyKey);
            created++;
        }
        PExec(tx, "INSERT INTO sf_import_batches(id, file_name, file_hash, sheet, created, skipped, by_user, at) VALUES ($i, $f, $h, $s, $c, $k, $u, $at)",
            ("$i", NewSfId()), ("$f", fileName), ("$h", fileHash), ("$s", sheet), ("$c", created), ("$k", skipped), ("$u", user), ("$at", Now()));
        return (created, skipped);
    });
}
