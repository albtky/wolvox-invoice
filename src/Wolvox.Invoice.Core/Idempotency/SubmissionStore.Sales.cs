using System.Globalization;
using System.Text.Json;
using Wolvox.Invoice.Core.Partner;

namespace Wolvox.Invoice.Core.Idempotency;

/// <summary>Satış kapısı kaydı: ortak alanlar <see cref="UzdRecord"/> biçiminde (aynı durum kuralları), artı kaynak ve personelin seçtiği cari.</summary>
/// <remarks><see cref="UzdRecord.ExternalId"/> fatura kaydı kimliğidir (API-SAT-…); <see cref="UzdRecord.Period"/> revizyonsuz ürün kimliğini tutar.</remarks>
public sealed record SaleRecord(UzdRecord Core, string Source, string? ChosenCustomerCode, string? ChosenBy)
{
    public string InvoiceId => Core.ExternalId;
    public string ProductId => SaleContract.ProductId(Core.ExternalId);
    public string BaseId => Core.Period;
    public int Revision => Core.Revision;
}

/// <summary>
/// Satış kapısı kayıtları ve ürün eşlemesi (şirket başına depo). Yalnız ekleme/güncelleme yapar, kayıt silmez; WOLVOX'a yazmaz.
/// "submissions" tablosu fatura durumunun esas kaynağıdır; burada ürüne özgü bilgi ve son WOLVOX/EDM görünümü tutulur.
/// Kolonlar uzd_records ile aynıdır (durum türetimi ortak): period = revizyonsuz ürün kimliği, panel_customer_id ve sequence kullanılmaz (0).
/// </summary>
public sealed partial class SubmissionStore
{
    private void InitSales()
    {
        Exec(SalesSchema);
    }

    private const string SalesSchema = """
        CREATE TABLE IF NOT EXISTS sat_records (
            external_id        TEXT PRIMARY KEY,
            source             TEXT NOT NULL,
            period             TEXT NOT NULL,
            panel_customer_id  INTEGER NOT NULL DEFAULT 0,
            sequence           INTEGER NOT NULL DEFAULT 0,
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
            chosen_customer_code TEXT,
            chosen_by          TEXT,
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
            payment_state      TEXT,
            payment_basis      TEXT,
            payment_paid_kurus INTEGER,
            payment_remaining_kurus INTEGER,
            payment_checked_at TEXT,
            payment_check_failed INTEGER NOT NULL DEFAULT 0,
            created_at         TEXT NOT NULL,
            updated_at         TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_sat_base ON sat_records(period);
        CREATE TABLE IF NOT EXISTS sat_product_map (
            product_code   TEXT PRIMARY KEY,
            stock_code     TEXT NOT NULL,
            updated_by     TEXT NOT NULL,
            updated_at     TEXT NOT NULL
        );
        """;

    private const string SatExtraColumns = ", source, chosen_customer_code, chosen_by";

    public SaleRecord? SatGet(string invoiceId)
    {
        lock (_gate) return SatQuery("external_id = $id", ("$id", invoiceId)).FirstOrDefault();
    }

    /// <summary>Aynı kaydın (revizyonsuz kimlik) tüm revizyonları.</summary>
    public IReadOnlyList<SaleRecord> SatSameBase(string baseId)
    {
        lock (_gate) return SatQuery("period = $p ORDER BY revision", ("$p", baseId));
    }

    /// <summary>Yeniden eskiye kayıtlar (onay ekranı).</summary>
    public IReadOnlyList<SaleRecord> SatList(int limit)
    {
        lock (_gate) return SatQuery("1 = 1 ORDER BY created_at DESC, rowid DESC LIMIT $l", ("$l", limit));
    }

    /// <summary>Alımı başlatır (iş doğrulamasından ÖNCE): kayıt yoksa açar; varsa gövdeyi yenileyip alımı yeniden başlatır.</summary>
    public void SatBeginIntake(string invoiceId, string source, string baseId, int revision, string bodyHash, string bodyJson, DateTimeOffset now)
    {
        lock (_gate)
            Exec("""
                INSERT INTO sat_records(external_id, source, period, revision, body_hash, body_json, intake, intake_started_at, created_at, updated_at)
                VALUES ($id, $src, $p, $r, $h, $j, 'processing', $now, $now, $now)
                ON CONFLICT(external_id) DO UPDATE SET body_hash = excluded.body_hash, body_json = excluded.body_json, intake = 'processing',
                    intake_error_code = NULL, intake_errors = NULL, warnings = NULL, intake_started_at = excluded.intake_started_at,
                    updated_at = excluded.updated_at
                """, null, ("$id", invoiceId), ("$src", source), ("$p", baseId), ("$r", revision), ("$h", bodyHash), ("$j", bodyJson),
                ("$now", Iso(now)));
    }

    public void SatFailIntake(string invoiceId, string errorCode, IReadOnlyList<string> errors, DateTimeOffset now)
    {
        lock (_gate)
            Exec("UPDATE sat_records SET intake = 'failed', intake_error_code = $c, intake_errors = $e, updated_at = $now WHERE external_id = $id",
                null, ("$id", invoiceId), ("$c", errorCode), ("$e", JsonSerializer.Serialize(errors)), ("$now", Iso(now)));
    }

    public void SatAcceptIntake(string invoiceId, string customerCode, string customerName, string? currencySymbol, long netKurus, long vatKurus,
        long grossKurus, decimal? vatRate, IReadOnlyList<string> warnings, DateTimeOffset now)
    {
        lock (_gate)
            Exec("""
                UPDATE sat_records SET intake = 'accepted', intake_error_code = NULL, intake_errors = NULL, customer_code = $cc,
                    customer_name = $cn, currency_symbol = $cs, net_kurus = $n, vat_kurus = $v, gross_kurus = $g, vat_rate = $vr, warnings = $w,
                    updated_at = $now
                WHERE external_id = $id
                """, null, ("$id", invoiceId), ("$cc", customerCode), ("$cn", customerName), ("$cs", currencySymbol), ("$n", netKurus),
                ("$v", vatKurus), ("$g", grossKurus), ("$vr", vatRate?.ToString(CultureInfo.InvariantCulture)),
                ("$w", JsonSerializer.Serialize(warnings)), ("$now", Iso(now)));
    }

    /// <summary>Personel cariyi elle seçti (aynı numarada birden çok kart ya da kod uyuşmazlığı): sonraki değerlendirmeler bu kodla yapılır.</summary>
    public void SatChooseCustomer(string invoiceId, string customerCode, string by, DateTimeOffset now)
    {
        lock (_gate)
            Exec("UPDATE sat_records SET chosen_customer_code = $c, chosen_by = $by, updated_at = $now WHERE external_id = $id", null,
                ("$id", invoiceId), ("$c", customerCode), ("$by", by), ("$now", Iso(now)));
    }

    public void SatMarkApprovalStarted(string invoiceId, DateTimeOffset now)
    {
        lock (_gate)
            Exec("UPDATE sat_records SET approval_started_at = $now, approval_error = NULL, updated_at = $now WHERE external_id = $id",
                null, ("$id", invoiceId), ("$now", Iso(now)));
    }

    public void SatSetApprovalError(string invoiceId, string? error, DateTimeOffset now)
    {
        lock (_gate)
            Exec("UPDATE sat_records SET approval_error = $e, updated_at = $now WHERE external_id = $id",
                null, ("$id", invoiceId), ("$e", error), ("$now", Iso(now)));
    }

    /// <summary>Ret: yalnız WOLVOX'a yazılmamış, reddedilmemiş ve kapatılmamış kayıt. Fatura kaydı da "iptal" olur.</summary>
    public bool SatReject(string invoiceId, string by, string reason, DateTimeOffset now)
    {
        lock (_gate)
        {
            using var tx = _conn.BeginTransaction();
            if (Get(invoiceId, tx)?.WolvoxInvoiceId is not null) return false;
            using var cmd = _conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE sat_records SET rejected_at = $now, rejected_by = $by, reject_reason = $r, updated_at = $now
                WHERE external_id = $id AND rejected_at IS NULL AND closed_at IS NULL
                """;
            cmd.Parameters.AddWithValue("$id", invoiceId);
            cmd.Parameters.AddWithValue("$by", by);
            cmd.Parameters.AddWithValue("$r", reason);
            cmd.Parameters.AddWithValue("$now", Iso(now));
            if (cmd.ExecuteNonQuery() != 1) return false;
            CancelUnwritten(invoiceId, now, tx);
            tx.Commit();
            return true;
        }
    }

    /// <summary>Daha yeni revizyon kabul edildi: eski serbest kayıtlar kalıcı kapanır (yazılmamışsa fatura kaydı iptal).</summary>
    public void SatClose(IReadOnlyCollection<string> invoiceIds, DateTimeOffset now)
    {
        lock (_gate)
        {
            using var tx = _conn.BeginTransaction();
            foreach (var id in invoiceIds)
            {
                Exec("UPDATE sat_records SET closed_at = $now, updated_at = $now WHERE external_id = $id AND closed_at IS NULL",
                    tx, ("$id", id), ("$now", Iso(now)));
                CancelUnwritten(id, now, tx);
            }
            tx.Commit();
        }
    }

    private void CancelUnwritten(string invoiceId, DateTimeOffset now, Microsoft.Data.Sqlite.SqliteTransaction tx) =>
        Exec("""
            UPDATE submissions SET status = 'Cancelled', updated_at = $now
            WHERE external_id = $id AND wolvox_invoice_id IS NULL AND status IN ('Received', 'Ready', 'ApprovalRequired', 'Failed')
            """, tx, ("$id", invoiceId), ("$now", Iso(now)));

    /// <summary>WOLVOX görünümü. Sorgu başarısızsa yalnız "check_failed" işaretlenir, son bilinen değerler korunur.</summary>
    public void SatSetWolvox(string invoiceId, string? state, string? eInvoiceNo, string? eInvoiceGuid, DateOnly? date, long? netKurus,
        long? grossKurus, bool failed, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (failed)
            {
                Exec("UPDATE sat_records SET wolvox_check_failed = 1 WHERE external_id = $id", null, ("$id", invoiceId));
                return;
            }
            Exec("""
                UPDATE sat_records SET wolvox_state = $s, wolvox_checked_at = $now, wolvox_check_failed = 0,
                    wolvox_einvoice_no = COALESCE($no, wolvox_einvoice_no), wolvox_einvoice_guid = COALESCE($g, wolvox_einvoice_guid),
                    invoice_date = COALESCE($d, invoice_date), invoice_net_kurus = COALESCE($n, invoice_net_kurus),
                    invoice_gross_kurus = COALESCE($gr, invoice_gross_kurus), updated_at = $now
                WHERE external_id = $id
                """, null, ("$id", invoiceId), ("$s", state), ("$no", NullIfBlank(eInvoiceNo)), ("$g", NullIfBlank(eInvoiceGuid)),
                ("$d", date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)), ("$n", netKurus), ("$gr", grossKurus), ("$now", Iso(now)));
        }
    }

    /// <summary>Ödeme durumu. <paramref name="payment"/> null = okunamadı: yalnız işaretlenir, son bilinen değerler korunur.</summary>
    public void SatSetPayment(string invoiceId, UzdPayment? payment, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (payment is null)
            {
                Exec("UPDATE sat_records SET payment_check_failed = 1 WHERE external_id = $id", null, ("$id", invoiceId));
                return;
            }
            Exec("""
                UPDATE sat_records SET payment_state = $s, payment_basis = $b, payment_paid_kurus = $p, payment_remaining_kurus = $r,
                    payment_checked_at = $now, payment_check_failed = 0, updated_at = $now
                WHERE external_id = $id
                """, null, ("$id", invoiceId), ("$s", payment.State), ("$b", payment.Basis), ("$p", payment.PaidKurus),
                ("$r", payment.RemainingKurus), ("$now", Iso(now)));
        }
    }

    public void SatSetEdm(string invoiceId, string? state, string? raw, bool failed, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (failed)
            {
                Exec("UPDATE sat_records SET edm_check_failed = 1 WHERE external_id = $id", null, ("$id", invoiceId));
                return;
            }
            Exec("""
                UPDATE sat_records SET edm_state = $s, edm_raw = $r, edm_checked_at = $now, edm_check_failed = 0, updated_at = $now
                WHERE external_id = $id
                """, null, ("$id", invoiceId), ("$s", state), ("$r", raw), ("$now", Iso(now)));
        }
    }

    public void SatSetFirstOfficialNo(string invoiceId, string officialNo)
    {
        lock (_gate)
            Exec("UPDATE sat_records SET first_official_no = $n WHERE external_id = $id AND first_official_no IS NULL", null,
                ("$id", invoiceId), ("$n", officialNo));
    }

    // ---------------- ürün eşlemesi ----------------

    public IReadOnlyList<SaleProductMap> SatMaps()
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT product_code, stock_code, updated_by, updated_at FROM sat_product_map ORDER BY product_code";
            using var r = cmd.ExecuteReader();
            var list = new List<SaleProductMap>();
            while (r.Read())
                list.Add(new SaleProductMap(r.GetString(0), r.GetString(1), r.GetString(2), DateTimeOffset.Parse(r.GetString(3), CultureInfo.InvariantCulture)));
            return list;
        }
    }

    /// <summary>Ürün kodu eşlemesi (büyük/küçük harf duyarlı); yoksa null.</summary>
    public string? SatStockCodeOf(string productCode)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT stock_code FROM sat_product_map WHERE product_code = $p";
            cmd.Parameters.AddWithValue("$p", productCode);
            return cmd.ExecuteScalar() as string;
        }
    }

    public void SatSetMap(string productCode, string stockCode, string by, DateTimeOffset now)
    {
        lock (_gate)
            Exec("""
                INSERT INTO sat_product_map(product_code, stock_code, updated_by, updated_at) VALUES ($p, $s, $by, $now)
                ON CONFLICT(product_code) DO UPDATE SET stock_code = excluded.stock_code, updated_by = excluded.updated_by, updated_at = excluded.updated_at
                """, null, ("$p", productCode), ("$s", stockCode), ("$by", by), ("$now", Iso(now)));
    }

    public bool SatRemoveMap(string productCode)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "DELETE FROM sat_product_map WHERE product_code = $p";
            cmd.Parameters.AddWithValue("$p", productCode);
            return cmd.ExecuteNonQuery() == 1;
        }
    }

    private List<SaleRecord> SatQuery(string where, params (string Name, object Value)[] args)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = $"SELECT {UzdColumns}{SatExtraColumns} FROM sat_records WHERE {where}";
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v);
        using var r = cmd.ExecuteReader();
        var list = new List<SaleRecord>();
        var extra = UzdColumns.Split(',').Length;
        while (r.Read())
            list.Add(new SaleRecord(ReadUzd(r), r.GetString(extra), r.IsDBNull(extra + 1) ? null : r.GetString(extra + 1),
                r.IsDBNull(extra + 2) ? null : r.GetString(extra + 2)));
        return list;
    }
}
