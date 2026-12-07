using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Wolvox.Invoice.Core.Partner;

namespace Wolvox.Invoice.Core.Idempotency;

/// <summary>Satır eşlemesi: panel talebi ↔ WOLVOX fatura satırı.</summary>
public sealed record UzdLineMap(long TicketNo, int LineNo, long? WolvoxLineId);

/// <summary>Mila'da onaydan önce yapılan kalem düzenlemesi (panelin gönderdiği gövde değişmez).</summary>
/// <summary><see cref="Version"/> her kayıtta (geri alma dahil) bir artar.</summary>
public sealed record UzdAdjustment(int Version, string LinesJson, string? Reason, string By, DateTimeOffset At);

/// <summary>
/// Uzaktan Destek (panel) kayıtları. Yalnız ekleme/güncelleme yapar, silmez; WOLVOX'a yazmaz.
/// "submissions" tablosu fatura durumunun esas kaynağıdır; burada panele özgü bilgi ve son WOLVOX/EDM görünümü tutulur.
/// </summary>
public sealed partial class SubmissionStore
{
    private void InitPartner()
    {
        Exec(PartnerSchema);
        // Geçiş: ödeme durumu (2026-12-05)
        foreach (var (column, type) in new[]
                 {
                     ("payment_state", "TEXT"), ("payment_basis", "TEXT"), ("payment_paid_kurus", "INTEGER"),
                     ("payment_remaining_kurus", "INTEGER"), ("payment_checked_at", "TEXT"),
                     ("payment_check_failed", "INTEGER NOT NULL DEFAULT 0"),
                 })
            if (!ColumnExists("uzd_records", column)) Exec($"ALTER TABLE uzd_records ADD COLUMN {column} {type}");
    }

    private const string PartnerSchema = """
        CREATE TABLE IF NOT EXISTS uzd_records (
            external_id        TEXT PRIMARY KEY,
            period             TEXT NOT NULL,
            panel_customer_id  INTEGER NOT NULL,
            sequence           INTEGER NOT NULL,
            revision           INTEGER NOT NULL,
            body_hash          TEXT NOT NULL,
            body_json          TEXT NOT NULL,
            intake             TEXT NOT NULL,
            intake_error_code  TEXT,
            intake_errors      TEXT,
            intake_started_at  TEXT NOT NULL,
            warnings           TEXT,
            customer_code      TEXT,
            customer_name      TEXT,
            net_kurus          INTEGER,
            vat_kurus          INTEGER,
            gross_kurus        INTEGER,
            vat_rate           TEXT,
            currency_symbol    TEXT,
            approval_started_at TEXT,
            approval_error     TEXT,
            rejected_at        TEXT,
            rejected_by        TEXT,
            reject_reason      TEXT,
            closed_at          TEXT,
            wolvox_state       TEXT,
            wolvox_checked_at  TEXT,
            wolvox_check_failed INTEGER NOT NULL DEFAULT 0,
            wolvox_einvoice_no TEXT,
            wolvox_einvoice_guid TEXT,
            invoice_date       TEXT,
            invoice_net_kurus  INTEGER,
            invoice_gross_kurus INTEGER,
            edm_state          TEXT,
            edm_raw            TEXT,
            edm_checked_at     TEXT,
            edm_check_failed   INTEGER NOT NULL DEFAULT 0,
            first_official_no  TEXT,
            created_at         TEXT NOT NULL,
            updated_at         TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_uzd_period ON uzd_records(period, panel_customer_id, sequence);
        CREATE TABLE IF NOT EXISTS uzd_lines (
            external_id    TEXT NOT NULL,
            ticket_no      INTEGER NOT NULL,
            line_no        INTEGER NOT NULL,
            wolvox_line_id INTEGER,
            PRIMARY KEY (external_id, ticket_no)
        );
        CREATE TABLE IF NOT EXISTS uzd_adjustments (
            external_id    TEXT PRIMARY KEY,
            version        INTEGER NOT NULL,
            lines_json     TEXT NOT NULL,
            reason         TEXT,
            adjusted_by    TEXT NOT NULL,
            adjusted_at    TEXT NOT NULL
        );
        """;

    /// <summary>Mila'da düzenlenen kalemler (hiç düzenlenmediyse null).</summary>
    public UzdAdjustment? UzdAdjustmentOf(string externalId)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT version, lines_json, reason, adjusted_by, adjusted_at FROM uzd_adjustments WHERE external_id = $id";
            cmd.Parameters.AddWithValue("$id", externalId);
            using var r = cmd.ExecuteReader();
            return !r.Read() ? null : new UzdAdjustment(r.GetInt32(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetString(3),
                DateTimeOffset.Parse(r.GetString(4), CultureInfo.InvariantCulture));
        }
    }

    /// <summary>
    /// Düzenlenen kalemleri, yeni toplamları ve talep ↔ satır eşlemesini birlikte kaydeder. Faturadan çıkarılan talebin satır no'su 0 olur.
    /// </summary>
    public void UzdSaveAdjustment(string externalId, string linesJson, string? reason, string by, long netKurus, long vatKurus, long grossKurus,
        IReadOnlyDictionary<long, int> lineNoByTicket, DateTimeOffset now)
    {
        lock (_gate)
        {
            using var tx = _conn.BeginTransaction();
            Exec("""
                INSERT INTO uzd_adjustments(external_id, version, lines_json, reason, adjusted_by, adjusted_at) VALUES ($id, 1, $j, $r, $by, $now)
                ON CONFLICT(external_id) DO UPDATE SET version = version + 1, lines_json = excluded.lines_json, reason = excluded.reason,
                    adjusted_by = excluded.adjusted_by, adjusted_at = excluded.adjusted_at
                """, tx, ("$id", externalId), ("$j", linesJson), ("$r", reason), ("$by", by), ("$now", Iso(now)));
            Exec("UPDATE uzd_records SET net_kurus = $n, vat_kurus = $v, gross_kurus = $g, updated_at = $now WHERE external_id = $id", tx,
                ("$id", externalId), ("$n", netKurus), ("$v", vatKurus), ("$g", grossKurus), ("$now", Iso(now)));
            foreach (var (ticket, lineNo) in lineNoByTicket)
                Exec("UPDATE uzd_lines SET line_no = $n WHERE external_id = $id AND ticket_no = $t", tx,
                    ("$id", externalId), ("$t", ticket), ("$n", lineNo));
            tx.Commit();
        }
    }

    private const string UzdColumns =
        "external_id, period, panel_customer_id, sequence, revision, body_hash, body_json, intake, intake_error_code, intake_errors, " +
        "intake_started_at, warnings, customer_code, customer_name, net_kurus, vat_kurus, gross_kurus, vat_rate, approval_started_at, " +
        "approval_error, rejected_at, rejected_by, reject_reason, closed_at, wolvox_state, wolvox_checked_at, wolvox_check_failed, " +
        "wolvox_einvoice_no, wolvox_einvoice_guid, invoice_date, invoice_net_kurus, invoice_gross_kurus, edm_state, edm_raw, " +
        "edm_checked_at, edm_check_failed, first_official_no, created_at, currency_symbol, payment_state, payment_basis, " +
        "payment_paid_kurus, payment_remaining_kurus, payment_checked_at, payment_check_failed";

    public UzdRecord? UzdGet(string externalId)
    {
        lock (_gate) return UzdQuery("external_id = $id", ("$id", externalId)).FirstOrDefault();
    }

    /// <summary>Aynı (firma, dönem, sıra) için tüm kayıtlar.</summary>
    public IReadOnlyList<UzdRecord> UzdSamePeriod(string period, long panelCustomerId, int sequence)
    {
        lock (_gate)
            return UzdQuery("period = $p AND panel_customer_id = $c AND sequence = $s",
                ("$p", period), ("$c", panelCustomerId), ("$s", sequence));
    }

    /// <summary>Yeniden eskiye panel kayıtları (onay ekranı).</summary>
    public IReadOnlyList<UzdRecord> UzdList(int limit)
    {
        lock (_gate) return UzdQuery("1 = 1 ORDER BY created_at DESC, rowid DESC LIMIT $l", ("$l", limit));
    }

    /// <summary>Alımı başlatır (iş doğrulamasından ÖNCE): kayıt yoksa açar; varsa gövdeyi yenileyip alımı yeniden başlatır.</summary>
    public void UzdBeginIntake(UzdRequest r, string bodyHash, string bodyJson, DateTimeOffset now)
    {
        lock (_gate)
        {
            Exec("""
                INSERT INTO uzd_records(external_id, period, panel_customer_id, sequence, revision, body_hash, body_json, intake, intake_started_at, created_at, updated_at)
                VALUES ($id, $p, $c, $s, $r, $h, $j, 'processing', $now, $now, $now)
                ON CONFLICT(external_id) DO UPDATE SET body_hash = excluded.body_hash, body_json = excluded.body_json, intake = 'processing',
                    intake_error_code = NULL, intake_errors = NULL, warnings = NULL, intake_started_at = excluded.intake_started_at,
                    updated_at = excluded.updated_at
                """, null, ("$id", r.ExternalId), ("$p", r.Period), ("$c", r.PanelCustomerId), ("$s", r.Sequence), ("$r", r.Revision),
                ("$h", bodyHash), ("$j", bodyJson), ("$now", Iso(now)));
        }
    }

    public void UzdFailIntake(string externalId, string errorCode, IReadOnlyList<string> errors, DateTimeOffset now)
    {
        lock (_gate)
            Exec("UPDATE uzd_records SET intake = 'failed', intake_error_code = $c, intake_errors = $e, updated_at = $now WHERE external_id = $id",
                null, ("$id", externalId), ("$c", errorCode), ("$e", JsonSerializer.Serialize(errors)), ("$now", Iso(now)));
    }

    public void UzdAcceptIntake(string externalId, string? customerCode, string? customerName, string? currencySymbol, long netKurus,
        long vatKurus, long grossKurus, decimal vatRate, IReadOnlyList<string> warnings, IReadOnlyList<UzdLineMap> lines, DateTimeOffset now)
    {
        lock (_gate)
        {
            using var tx = _conn.BeginTransaction();
            Exec("""
                UPDATE uzd_records SET intake = 'accepted', intake_error_code = NULL, intake_errors = NULL, customer_code = $cc,
                    customer_name = $cn, currency_symbol = $cs, net_kurus = $n, vat_kurus = $v, gross_kurus = $g, vat_rate = $vr, warnings = $w,
                    updated_at = $now
                WHERE external_id = $id
                """, tx, ("$id", externalId), ("$cc", customerCode), ("$cn", customerName), ("$cs", currencySymbol), ("$n", netKurus), ("$v", vatKurus),
                ("$g", grossKurus), ("$vr", vatRate.ToString(CultureInfo.InvariantCulture)), ("$w", JsonSerializer.Serialize(warnings)),
                ("$now", Iso(now)));
            Exec("DELETE FROM uzd_lines WHERE external_id = $id AND wolvox_line_id IS NULL", tx, ("$id", externalId));
            foreach (var l in lines)
                Exec("INSERT OR REPLACE INTO uzd_lines(external_id, ticket_no, line_no, wolvox_line_id) VALUES ($id, $t, $n, $w)", tx,
                    ("$id", externalId), ("$t", l.TicketNo), ("$n", l.LineNo), ("$w", l.WolvoxLineId));
            tx.Commit();
        }
    }

    /// <summary>Yazımdan sonra WOLVOX satır kimlikleri (SIRA_NO → FATURAHR.BLKODU).</summary>
    public void UzdSetLineIds(string externalId, IReadOnlyDictionary<int, long> byLineNo)
    {
        lock (_gate)
            foreach (var (lineNo, id) in byLineNo)
                Exec("UPDATE uzd_lines SET wolvox_line_id = $w WHERE external_id = $id AND line_no = $n", null,
                    ("$id", externalId), ("$n", lineNo), ("$w", id));
    }

    public IReadOnlyList<UzdLineMap> UzdLines(string externalId)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT ticket_no, line_no, wolvox_line_id FROM uzd_lines WHERE external_id = $id ORDER BY line_no";
            cmd.Parameters.AddWithValue("$id", externalId);
            using var r = cmd.ExecuteReader();
            var list = new List<UzdLineMap>();
            while (r.Read()) list.Add(new UzdLineMap(r.GetInt64(0), r.GetInt32(1), r.IsDBNull(2) ? null : r.GetInt64(2)));
            return list;
        }
    }

    public void UzdMarkApprovalStarted(string externalId, DateTimeOffset now)
    {
        lock (_gate)
            Exec("UPDATE uzd_records SET approval_started_at = $now, approval_error = NULL, updated_at = $now WHERE external_id = $id",
                null, ("$id", externalId), ("$now", Iso(now)));
    }

    public void UzdSetApprovalError(string externalId, string? error, DateTimeOffset now)
    {
        lock (_gate)
            Exec("UPDATE uzd_records SET approval_error = $e, updated_at = $now WHERE external_id = $id",
                null, ("$id", externalId), ("$e", error), ("$now", Iso(now)));
    }

    /// <summary>Ret: yalnız WOLVOX'a yazılmamış, reddedilmemiş ve kapatılmamış kayıt. Fatura kaydı da "iptal" olur.</summary>
    public bool UzdReject(string externalId, string by, string reason, DateTimeOffset now)
    {
        lock (_gate)
        {
            using var tx = _conn.BeginTransaction();
            var written = Get(externalId, tx);
            if (written?.WolvoxInvoiceId is not null) return false;
            using var cmd = _conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE uzd_records SET rejected_at = $now, rejected_by = $by, reject_reason = $r, updated_at = $now
                WHERE external_id = $id AND rejected_at IS NULL AND closed_at IS NULL
                """;
            cmd.Parameters.AddWithValue("$id", externalId);
            cmd.Parameters.AddWithValue("$by", by);
            cmd.Parameters.AddWithValue("$r", reason);
            cmd.Parameters.AddWithValue("$now", Iso(now));
            if (cmd.ExecuteNonQuery() != 1) return false;
            Exec("""
                UPDATE submissions SET status = 'Cancelled', updated_at = $now
                WHERE external_id = $id AND wolvox_invoice_id IS NULL AND status IN ('Received', 'Ready', 'ApprovalRequired', 'Failed')
                """, tx, ("$id", externalId), ("$now", Iso(now)));
            tx.Commit();
            return true;
        }
    }

    /// <summary>Daha yeni revizyon kabul edildi: eski serbest kayıtlar kalıcı kapanır (yazılmamışsa fatura kaydı iptal).</summary>
    public void UzdClose(IReadOnlyCollection<string> externalIds, DateTimeOffset now)
    {
        lock (_gate)
        {
            using var tx = _conn.BeginTransaction();
            foreach (var id in externalIds)
            {
                Exec("UPDATE uzd_records SET closed_at = $now, updated_at = $now WHERE external_id = $id AND closed_at IS NULL",
                    tx, ("$id", id), ("$now", Iso(now)));
                Exec("""
                    UPDATE submissions SET status = 'Cancelled', updated_at = $now
                    WHERE external_id = $id AND wolvox_invoice_id IS NULL AND status IN ('Received', 'Ready', 'ApprovalRequired', 'Failed')
                    """, tx, ("$id", id), ("$now", Iso(now)));
            }
            tx.Commit();
        }
    }

    /// <summary>WOLVOX görünümü. Sorgu başarısızsa yalnız "check_failed" işaretlenir, son bilinen değerler korunur.</summary>
    public void UzdSetWolvox(string externalId, string? state, string? eInvoiceNo, string? eInvoiceGuid, DateOnly? date, long? netKurus,
        long? grossKurus, bool failed, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (failed)
            {
                Exec("UPDATE uzd_records SET wolvox_check_failed = 1 WHERE external_id = $id", null, ("$id", externalId));
                return;
            }
            Exec("""
                UPDATE uzd_records SET wolvox_state = $s, wolvox_checked_at = $now, wolvox_check_failed = 0,
                    wolvox_einvoice_no = COALESCE($no, wolvox_einvoice_no), wolvox_einvoice_guid = COALESCE($g, wolvox_einvoice_guid),
                    invoice_date = COALESCE($d, invoice_date), invoice_net_kurus = COALESCE($n, invoice_net_kurus),
                    invoice_gross_kurus = COALESCE($gr, invoice_gross_kurus), updated_at = $now
                WHERE external_id = $id
                """, null, ("$id", externalId), ("$s", state), ("$no", NullIfBlank(eInvoiceNo)), ("$g", NullIfBlank(eInvoiceGuid)),
                ("$d", date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)), ("$n", netKurus), ("$gr", grossKurus), ("$now", Iso(now)));
        }
    }

    /// <summary>Ödeme durumu. <paramref name="payment"/> null = okunamadı: yalnız işaretlenir, son bilinen değerler korunur.</summary>
    public void UzdSetPayment(string externalId, UzdPayment? payment, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (payment is null)
            {
                Exec("UPDATE uzd_records SET payment_check_failed = 1 WHERE external_id = $id", null, ("$id", externalId));
                return;
            }
            Exec("""
                UPDATE uzd_records SET payment_state = $s, payment_basis = $b, payment_paid_kurus = $p, payment_remaining_kurus = $r,
                    payment_checked_at = $now, payment_check_failed = 0, updated_at = $now
                WHERE external_id = $id
                """, null, ("$id", externalId), ("$s", payment.State), ("$b", payment.Basis), ("$p", payment.PaidKurus),
                ("$r", payment.RemainingKurus), ("$now", Iso(now)));
        }
    }

    public void UzdSetEdm(string externalId, string? state, string? raw, bool failed, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (failed)
            {
                Exec("UPDATE uzd_records SET edm_check_failed = 1 WHERE external_id = $id", null, ("$id", externalId));
                return;
            }
            Exec("""
                UPDATE uzd_records SET edm_state = $s, edm_raw = $r, edm_checked_at = $now, edm_check_failed = 0, updated_at = $now
                WHERE external_id = $id
                """, null, ("$id", externalId), ("$s", state), ("$r", raw), ("$now", Iso(now)));
        }
    }

    public void UzdSetFirstOfficialNo(string externalId, string officialNo)
    {
        lock (_gate)
            Exec("UPDATE uzd_records SET first_official_no = $n WHERE external_id = $id AND first_official_no IS NULL", null,
                ("$id", externalId), ("$n", officialNo));
    }

    private static string Iso(DateTimeOffset t) => t.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private List<UzdRecord> UzdQuery(string where, params (string Name, object Value)[] args)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = $"SELECT {UzdColumns} FROM uzd_records WHERE {where}";
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v);
        using var r = cmd.ExecuteReader();
        var list = new List<UzdRecord>();
        while (r.Read()) list.Add(ReadUzd(r));
        return list;
    }

    private static UzdRecord ReadUzd(SqliteDataReader r)
    {
        string? S(int i) => r.IsDBNull(i) ? null : r.GetString(i);
        long? L(int i) => r.IsDBNull(i) ? null : r.GetInt64(i);
        DateTimeOffset? T(int i) => S(i) is { } v ? DateTimeOffset.Parse(v, CultureInfo.InvariantCulture) : null;
        IReadOnlyList<string> List(int i) => S(i) is { } v ? JsonSerializer.Deserialize<List<string>>(v) ?? new() : Array.Empty<string>();
        return new UzdRecord
        {
            ExternalId = r.GetString(0), Period = r.GetString(1), PanelCustomerId = r.GetInt64(2), Sequence = r.GetInt32(3),
            Revision = r.GetInt32(4), BodyHash = r.GetString(5), BodyJson = r.GetString(6), Intake = r.GetString(7),
            IntakeErrorCode = S(8), IntakeErrors = List(9), IntakeStartedAt = T(10)!.Value, Warnings = List(11),
            CustomerCode = S(12), CustomerName = S(13), NetKurus = L(14), VatKurus = L(15), GrossKurus = L(16),
            VatRate = S(17) is { } vr ? decimal.Parse(vr, CultureInfo.InvariantCulture) : null,
            ApprovalStartedAt = T(18), ApprovalError = S(19), RejectedAt = T(20), RejectedBy = S(21), RejectReason = S(22), ClosedAt = T(23),
            WolvoxState = S(24), WolvoxCheckedAt = T(25), WolvoxCheckFailed = r.GetInt64(26) != 0, WolvoxEInvoiceNo = S(27),
            WolvoxEInvoiceGuid = S(28),
            InvoiceDate = S(29) is { } d ? DateOnly.ParseExact(d, "yyyy-MM-dd", CultureInfo.InvariantCulture) : null,
            InvoiceNetKurus = L(30), InvoiceGrossKurus = L(31), EdmState = S(32), EdmRaw = S(33), EdmCheckedAt = T(34),
            EdmCheckFailed = r.GetInt64(35) != 0, FirstOfficialNo = S(36), CreatedAt = T(37)!.Value, CurrencySymbol = S(38),
            Payment = S(39) is { } ps ? new UzdPayment(ps, S(40) ?? UzdPaymentBases.None, L(41), L(42)) : null,
            PaymentCheckedAt = T(43), PaymentCheckFailed = r.GetInt64(44) != 0,
        };
    }
}
