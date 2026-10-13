using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Wolvox.Invoice.Core.Invoice;
using Wolvox.Invoice.Core.Recurring;

namespace Wolvox.Invoice.Core.Idempotency;

/// <summary>
/// Periyodik fatura planları (aylık bakım, yıllık hosting, aylık VDS…): entegrasyonun kendi SQLite deposunda, şirket başına.
/// WOLVOX'a hiçbir şey yazmaz. <c>recurring_runs</c> (plan, dönem) başına tek kayıttır: aynı dönem iki kez faturalanamaz.
/// </summary>
public sealed partial class SubmissionStore
{
    private void InitRecurring()
    {
        Exec("""
            CREATE TABLE IF NOT EXISTS recurring_plans (
                id               TEXT PRIMARY KEY,
                title            TEXT NOT NULL,
                category         TEXT NOT NULL,
                customer_code    TEXT NOT NULL,
                customer_name    TEXT NOT NULL,
                period_months    INTEGER NOT NULL,
                anchor_day       INTEGER NOT NULL,
                next_due         TEXT NOT NULL,
                remind_days      INTEGER NOT NULL,
                price_currency   TEXT NOT NULL,
                note             TEXT,
                lines_json       TEXT NOT NULL,
                active           INTEGER NOT NULL,
                last_due         TEXT,
                last_external_id TEXT,
                last_invoice_no  TEXT,
                last_invoiced_at TEXT,
                created_by       TEXT NOT NULL,
                created_at       TEXT NOT NULL,
                updated_at       TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS recurring_runs (
                plan_id     TEXT NOT NULL,
                due_date    TEXT NOT NULL,
                kind        TEXT NOT NULL,
                external_id TEXT,
                invoice_no  TEXT,
                at          TEXT NOT NULL,
                by_user     TEXT,
                PRIMARY KEY (plan_id, due_date)
            );
            """);
        // Geçiş: fatura dönem başında mı sonunda mı kesilir (2026-10-13)
        if (!ColumnExists("recurring_plans", "period_basis"))
            Exec("ALTER TABLE recurring_plans ADD COLUMN period_basis TEXT NOT NULL DEFAULT 'START'");
    }

    private const string PlanColumns = """
        id, title, category, customer_code, customer_name, period_months, anchor_day, next_due, remind_days, price_currency, note,
        lines_json, active, last_due, last_external_id, last_invoice_no, last_invoiced_at, created_by, created_at, updated_at, period_basis
        """;

    private static string D(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static DateOnly ParseD(string s) => DateOnly.ParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static RecurringPlan ReadPlan(SqliteDataReader r) => new(
        r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4),
        r.GetInt32(5), r.GetInt32(6), ParseD(r.GetString(7)), r.GetInt32(8), r.GetString(9), r.IsDBNull(10) ? null : r.GetString(10),
        JsonSerializer.Deserialize<List<RecurringLine>>(r.GetString(11), InvoiceJson.Options) ?? new List<RecurringLine>(),
        r.GetInt32(12) == 1,
        r.IsDBNull(13) ? null : ParseD(r.GetString(13)), r.IsDBNull(14) ? null : r.GetString(14), r.IsDBNull(15) ? null : r.GetString(15),
        r.IsDBNull(16) ? null : DateTimeOffset.Parse(r.GetString(16), CultureInfo.InvariantCulture),
        r.GetString(17), DateTimeOffset.Parse(r.GetString(18), CultureInfo.InvariantCulture), DateTimeOffset.Parse(r.GetString(19), CultureInfo.InvariantCulture),
        r.GetString(20));

    /// <summary>Tüm planlar, sıradaki dönem tarihine göre (etkin olanlar önce).</summary>
    public IReadOnlyList<RecurringPlan> ListRecurring()
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = $"SELECT {PlanColumns} FROM recurring_plans ORDER BY active DESC, next_due, title";
            using var r = cmd.ExecuteReader();
            var list = new List<RecurringPlan>();
            while (r.Read()) list.Add(ReadPlan(r));
            return list;
        }
    }

    public RecurringPlan? GetRecurring(string id)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = $"SELECT {PlanColumns} FROM recurring_plans WHERE id = $id";
            cmd.Parameters.AddWithValue("$id", id);
            using var r = cmd.ExecuteReader();
            return r.Read() ? ReadPlan(r) : null;
        }
    }

    public void InsertRecurring(RecurringPlan p)
    {
        lock (_gate)
        {
            Exec($"""
                INSERT INTO recurring_plans({PlanColumns})
                VALUES ($id, $title, $cat, $cc, $cn, $pm, $ad, $nd, $rd, $cur, $note, $lines, $act, $ld, $le, $ln, $la, $cb, $ca, $ua, $pb)
                """, null, ("$pb", p.PeriodBasis),
                ("$id", p.Id), ("$title", p.Title), ("$cat", p.Category), ("$cc", p.CustomerCode), ("$cn", p.CustomerName),
                ("$pm", p.PeriodMonths), ("$ad", p.AnchorDay), ("$nd", D(p.NextDue)), ("$rd", p.RemindDays), ("$cur", p.PriceCurrency),
                ("$note", p.Note), ("$lines", JsonSerializer.Serialize(p.Lines, InvoiceJson.Options)), ("$act", p.Active ? 1 : 0),
                ("$ld", p.LastDue is { } ld ? D(ld) : null), ("$le", p.LastExternalId), ("$ln", p.LastInvoiceNo),
                ("$la", p.LastInvoicedAt?.ToString("O", CultureInfo.InvariantCulture)),
                ("$cb", p.CreatedBy), ("$ca", p.CreatedAt.ToString("O", CultureInfo.InvariantCulture)), ("$ua", p.UpdatedAt.ToString("O", CultureInfo.InvariantCulture)));
        }
    }

    /// <summary>Tanımı günceller (son fatura bilgisine dokunmaz). Plan yoksa false.</summary>
    public bool UpdateRecurring(RecurringPlan p)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                UPDATE recurring_plans SET title = $title, category = $cat, customer_code = $cc, customer_name = $cn, period_months = $pm,
                    anchor_day = $ad, next_due = $nd, remind_days = $rd, price_currency = $cur, note = $note, lines_json = $lines,
                    active = $act, updated_at = $ua, period_basis = $pb
                WHERE id = $id
                """;
            foreach (var (n, v) in new (string, object?)[]
            {
                ("$id", p.Id), ("$title", p.Title), ("$cat", p.Category), ("$cc", p.CustomerCode), ("$cn", p.CustomerName),
                ("$pm", p.PeriodMonths), ("$ad", p.AnchorDay), ("$nd", D(p.NextDue)), ("$rd", p.RemindDays), ("$cur", p.PriceCurrency),
                ("$note", p.Note), ("$lines", JsonSerializer.Serialize(p.Lines, InvoiceJson.Options)), ("$act", p.Active ? 1 : 0),
                ("$ua", p.UpdatedAt.ToString("O", CultureInfo.InvariantCulture)), ("$pb", p.PeriodBasis),
            }) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
            return cmd.ExecuteNonQuery() == 1;
        }
    }

    /// <summary>Planı ve geçmişini siler. Kesilmiş faturalara dokunmaz (onlar WOLVOX'ta / <c>submissions</c>'ta).</summary>
    public bool DeleteRecurring(string id)
    {
        lock (_gate)
        {
            using var tx = _conn.BeginTransaction();
            Exec("DELETE FROM recurring_runs WHERE plan_id = $id", tx, ("$id", id));
            using var cmd = _conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM recurring_plans WHERE id = $id";
            cmd.Parameters.AddWithValue("$id", id);
            var n = cmd.ExecuteNonQuery();
            tx.Commit();
            return n == 1;
        }
    }

    /// <summary>
    /// Dönemi kapatır (fatura kesildi ya da atlandı) ve planı sıradaki döneme ilerletir; tek işlemde.
    /// Plan yoksa, <paramref name="due"/> planın sıradaki dönemi değilse ya da bu dönem zaten kapatılmışsa false (hiçbir şey değişmez).
    /// </summary>
    public bool CloseRecurringPeriod(string planId, DateOnly due, string kind, string? externalId, string? invoiceNo, string? by, DateTimeOffset now)
    {
        lock (_gate)
        {
            using var tx = _conn.BeginTransaction();
            using var get = _conn.CreateCommand();
            get.Transaction = tx;
            get.CommandText = "SELECT next_due, period_months, anchor_day FROM recurring_plans WHERE id = $id";
            get.Parameters.AddWithValue("$id", planId);
            DateOnly next;
            using (var r = get.ExecuteReader())
            {
                if (!r.Read() || ParseD(r.GetString(0)) != due) return false;
                next = RecurrenceSchedule.Next(due, r.GetInt32(1), r.GetInt32(2));
            }
            try
            {
                Exec("INSERT INTO recurring_runs(plan_id, due_date, kind, external_id, invoice_no, at, by_user) VALUES ($p, $d, $k, $e, $n, $at, $by)", tx,
                    ("$p", planId), ("$d", D(due)), ("$k", kind), ("$e", externalId), ("$n", invoiceNo),
                    ("$at", now.ToString("O", CultureInfo.InvariantCulture)), ("$by", by));
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == 19) { return false; }   // bu dönem zaten kapatılmış (PRIMARY KEY)
            var at = now.ToString("O", CultureInfo.InvariantCulture);
            if (kind == "INVOICED")
                Exec("""
                    UPDATE recurring_plans SET next_due = $n, last_due = $d, last_external_id = $e, last_invoice_no = $no, last_invoiced_at = $at, updated_at = $at
                    WHERE id = $id
                    """, tx, ("$n", D(next)), ("$d", D(due)), ("$e", externalId), ("$no", invoiceNo), ("$at", at), ("$id", planId));
            else   // atlanan dönem: son fatura bilgisi korunur
                Exec("UPDATE recurring_plans SET next_due = $n, updated_at = $at WHERE id = $id", tx, ("$n", D(next)), ("$at", at), ("$id", planId));
            tx.Commit();
            return true;
        }
    }

    /// <summary>Planın kapatılmış dönemleri (yeniden eskiye): fatura ya da atlama.</summary>
    public IReadOnlyList<(DateOnly Due, string Kind, string? ExternalId, string? InvoiceNo, DateTimeOffset At, string? By)> RecurringRuns(string planId, int limit)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT due_date, kind, external_id, invoice_no, at, by_user FROM recurring_runs WHERE plan_id = $id ORDER BY due_date DESC LIMIT $l";
            cmd.Parameters.AddWithValue("$id", planId);
            cmd.Parameters.AddWithValue("$l", limit);
            using var r = cmd.ExecuteReader();
            var list = new List<(DateOnly, string, string?, string?, DateTimeOffset, string?)>();
            while (r.Read())
                list.Add((ParseD(r.GetString(0)), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3),
                    DateTimeOffset.Parse(r.GetString(4), CultureInfo.InvariantCulture), r.IsDBNull(5) ? null : r.GetString(5)));
            return list;
        }
    }
}
