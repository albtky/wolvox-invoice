using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Wolvox.Invoice.Core.Idempotency;

/// <summary>
/// Sipariş / teklif satırı (stok kartından). Fiyat KDV hariç ya da dahil (<see cref="PriceIncludesVat"/>), belge para birimindedir.
/// <see cref="DiscountRate"/>: satır iskontosu yüzdesi (0–100; 2026-11-05'te eklendi: eski kayıtlarda alan yoktur → 0).
/// </summary>
public sealed record DocumentLine(string StockCode, string? Description, string? Barcode, string? Unit, decimal Quantity, decimal Price, bool PriceIncludesVat, decimal VatRate,
    decimal DiscountRate = 0m);

public static class DocumentType
{
    public const string Quote = "QUOTE", Order = "ORDER";
}

public static class DocumentStatus
{
    // Teklif
    public const string Draft = "DRAFT", Sent = "SENT", Accepted = "ACCEPTED", Rejected = "REJECTED", Ordered = "ORDERED";
    // Sipariş
    public const string Open = "OPEN", Cancelled = "CANCELLED";
    // Ortak
    public const string Invoiced = "INVOICED";
}

/// <summary>
/// Sipariş / teklif kaydı (Kolay Fatura'nın kendi deposunda; WOLVOX'a yazılmaz). <see cref="Lines"/> stok kartı kodlarıyla; tutarlar bilgi amaçlıdır
/// (fatura kesiminde WOLVOX hesabı geçerlidir). <see cref="FromId"/> = siparişin hazırlandığı teklif, <see cref="ToId"/> = tekliften oluşan sipariş.
/// </summary>
public sealed record DocumentRecord(
    string Id, string Type, string No, string Status, string CustomerCode, string CustomerName, DateOnly Date, DateOnly? ValidUntil, string PriceCurrency,
    string? Note, IReadOnlyList<DocumentLine> Lines, decimal TotalExcl, decimal TotalVat, decimal TotalGross, string? FromId, string? ToId,
    string? InvoiceExternalId, string? InvoiceNo, DateTimeOffset? InvoicedAt, string CreatedBy, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

public sealed partial class SubmissionStore
{
    private static readonly JsonSerializerOptions DocJson = new(JsonSerializerDefaults.Web);

    private void InitDocuments()
    {
        Exec("""
            CREATE TABLE IF NOT EXISTS documents (
                id                  TEXT PRIMARY KEY,
                doc_type            TEXT NOT NULL,
                doc_no              TEXT NOT NULL UNIQUE,
                status              TEXT NOT NULL,
                customer_code       TEXT NOT NULL,
                customer_name       TEXT NOT NULL,
                doc_date            TEXT NOT NULL,
                valid_until         TEXT,
                price_currency      TEXT NOT NULL,
                note                TEXT,
                lines_json          TEXT NOT NULL,
                total_excl          TEXT NOT NULL,
                total_vat           TEXT NOT NULL,
                total_gross         TEXT NOT NULL,
                from_id             TEXT,
                to_id               TEXT,
                invoice_external_id TEXT,
                invoice_no          TEXT,
                invoiced_at         TEXT,
                created_by          TEXT NOT NULL,
                created_at          TEXT NOT NULL,
                updated_at          TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_documents_type ON documents(doc_type, doc_date DESC, created_at DESC);
            CREATE TABLE IF NOT EXISTS document_counters (
                doc_type TEXT NOT NULL,
                year     INTEGER NOT NULL,
                last_no  INTEGER NOT NULL,
                PRIMARY KEY (doc_type, year)
            );
            """);
    }

    private const string DocColumns = """
        id, doc_type, doc_no, status, customer_code, customer_name, doc_date, valid_until, price_currency, note, lines_json, total_excl, total_vat, total_gross,
        from_id, to_id, invoice_external_id, invoice_no, invoiced_at, created_by, created_at, updated_at
        """;

    private static DocumentRecord ReadDoc(SqliteDataReader r) => new(
        r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5),
        DateOnly.ParseExact(r.GetString(6), "yyyy-MM-dd", CultureInfo.InvariantCulture), r.IsDBNull(7) ? null : DateOnly.ParseExact(r.GetString(7), "yyyy-MM-dd", CultureInfo.InvariantCulture),
        r.GetString(8), r.IsDBNull(9) ? null : r.GetString(9), JsonSerializer.Deserialize<List<DocumentLine>>(r.GetString(10), DocJson) ?? new(),
        ParseDec(r.GetString(11)), ParseDec(r.GetString(12)), ParseDec(r.GetString(13)), r.IsDBNull(14) ? null : r.GetString(14), r.IsDBNull(15) ? null : r.GetString(15),
        r.IsDBNull(16) ? null : r.GetString(16), r.IsDBNull(17) ? null : r.GetString(17), r.IsDBNull(18) ? null : ParseTs(r.GetString(18)),
        r.GetString(19), ParseTs(r.GetString(20)), ParseTs(r.GetString(21)));

    /// <summary>Sıradaki belge numarası: SIP-2026-0001 / TKL-2026-0001 (yıl bazlı sayaç; atomik).</summary>
    private string NextDocNo(string type, int year)
    {
        Exec("INSERT OR IGNORE INTO document_counters(doc_type, year, last_no) VALUES ($t, $y, 0)", null, ("$t", type), ("$y", year));
        Exec("UPDATE document_counters SET last_no = last_no + 1 WHERE doc_type = $t AND year = $y", null, ("$t", type), ("$y", year));
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT last_no FROM document_counters WHERE doc_type = $t AND year = $y";
        cmd.Parameters.AddWithValue("$t", type);
        cmd.Parameters.AddWithValue("$y", year);
        var n = Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        return $"{(type == DocumentType.Order ? "SIP" : "TKL")}-{year}-{n:0000}";
    }

    public DocumentRecord? GetDocument(string id)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = $"SELECT {DocColumns} FROM documents WHERE id = $id";
            cmd.Parameters.AddWithValue("$id", id);
            using var r = cmd.ExecuteReader();
            return r.Read() ? ReadDoc(r) : null;
        }
    }

    /// <summary>Belgeler, en yeni önce (en çok 500). <paramref name="status"/> / <paramref name="query"/> (numara, cari adı/kodu, not) süzgeçleri isteğe bağlı.</summary>
    public IReadOnlyList<DocumentRecord> ListDocuments(string type, string? status, string? query, int limit = 500)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            var where = "doc_type = $t";
            cmd.Parameters.AddWithValue("$t", type);
            if (!string.IsNullOrEmpty(status)) { where += " AND status = $s"; cmd.Parameters.AddWithValue("$s", status); }
            if (!string.IsNullOrWhiteSpace(query))
            {
                where += " AND (doc_no LIKE $q ESCAPE '\\' OR customer_name LIKE $q ESCAPE '\\' OR customer_code LIKE $q ESCAPE '\\' OR COALESCE(note, '') LIKE $q ESCAPE '\\')";
                cmd.Parameters.AddWithValue("$q", "%" + query.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%");
            }
            cmd.CommandText = $"SELECT {DocColumns} FROM documents WHERE {where} ORDER BY doc_date DESC, created_at DESC LIMIT $n";
            cmd.Parameters.AddWithValue("$n", Math.Clamp(limit, 1, 500));
            using var r = cmd.ExecuteReader();
            var list = new List<DocumentRecord>();
            while (r.Read()) list.Add(ReadDoc(r));
            return list;
        }
    }

    /// <summary>Yeni belge ekler (numarayı depo verir) ya da aynı kimlikle varsa içeriğini günceller (durum değişmez). Güncellenen/eklenen kaydı döner.</summary>
    public DocumentRecord SaveDocument(string id, string type, string status, string customerCode, string customerName, DateOnly date, DateOnly? validUntil,
        string priceCurrency, string? note, IReadOnlyList<DocumentLine> lines, decimal totalExcl, decimal totalVat, decimal totalGross, string? fromId, string user)
    {
        lock (_gate)
        {
            var now = Ts(DateTimeOffset.Now);
            using (var exists = _conn.CreateCommand())
            {
                exists.CommandText = "SELECT 1 FROM documents WHERE id = $id";
                exists.Parameters.AddWithValue("$id", id);
                if (exists.ExecuteScalar() is not null)
                {
                    Exec("""
                        UPDATE documents SET customer_code = $c, customer_name = $cn, doc_date = $d, valid_until = $v, price_currency = $pc, note = $n,
                            lines_json = $l, total_excl = $te, total_vat = $tv, total_gross = $tg, updated_at = $u WHERE id = $id
                        """, null, ("$c", customerCode), ("$cn", customerName), ("$d", date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
                        ("$v", validUntil?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)), ("$pc", priceCurrency), ("$n", note),
                        ("$l", JsonSerializer.Serialize(lines, DocJson)), ("$te", Dec(totalExcl)), ("$tv", Dec(totalVat)), ("$tg", Dec(totalGross)), ("$u", now), ("$id", id));
                    return GetDocument(id)!;
                }
            }
            var no = NextDocNo(type, date.Year);
            Exec($"""
                INSERT INTO documents({DocColumns}) VALUES ($id, $t, $no, $s, $c, $cn, $d, $v, $pc, $n, $l, $te, $tv, $tg, $f, NULL, NULL, NULL, NULL, $u, $ca, $ca)
                """, null, ("$id", id), ("$t", type), ("$no", no), ("$s", status), ("$c", customerCode), ("$cn", customerName),
                ("$d", date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)), ("$v", validUntil?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
                ("$pc", priceCurrency), ("$n", note), ("$l", JsonSerializer.Serialize(lines, DocJson)), ("$te", Dec(totalExcl)), ("$tv", Dec(totalVat)),
                ("$tg", Dec(totalGross)), ("$f", fromId), ("$u", user), ("$ca", now));
            return GetDocument(id)!;
        }
    }

    /// <summary>Durumu günceller; <paramref name="expected"/> boş değilse yalnızca mevcut durum bunlardan biriyse (iyimser denetim).</summary>
    public bool SetDocumentStatus(string id, string status, IReadOnlyCollection<string> expected)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = $"UPDATE documents SET status = $s, updated_at = $u WHERE id = $id AND status IN ({string.Join(",", expected.Select((_, i) => "$e" + i))})";
            cmd.Parameters.AddWithValue("$s", status);
            cmd.Parameters.AddWithValue("$u", Ts(DateTimeOffset.Now));
            cmd.Parameters.AddWithValue("$id", id);
            var k = 0;
            foreach (var e in expected) cmd.Parameters.AddWithValue("$e" + k++, e);
            return cmd.ExecuteNonQuery() == 1;
        }
    }

    /// <summary>Teklifi siparişe çevirir: teklifin durumu ORDERED ve <c>to_id</c> siparişe işaret eder (yalnızca verilen durumlardayken).</summary>
    public bool LinkQuoteToOrder(string quoteId, string orderId, IReadOnlyCollection<string> expected)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = $"UPDATE documents SET status = 'ORDERED', to_id = $o, updated_at = $u WHERE id = $id AND status IN ({string.Join(",", expected.Select((_, i) => "$e" + i))})";
            cmd.Parameters.AddWithValue("$o", orderId);
            cmd.Parameters.AddWithValue("$u", Ts(DateTimeOffset.Now));
            cmd.Parameters.AddWithValue("$id", quoteId);
            var k = 0;
            foreach (var e in expected) cmd.Parameters.AddWithValue("$e" + k++, e);
            return cmd.ExecuteNonQuery() == 1;
        }
    }

    /// <summary>Fatura kesildi: belge INVOICED olur ve fatura bilgisi kaydedilir (yalnızca verilen durumlardayken; ikinci kez faturalanamaz).</summary>
    public bool MarkDocumentInvoiced(string id, string externalId, string? invoiceNo, IReadOnlyCollection<string> expected)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = $"UPDATE documents SET status = 'INVOICED', invoice_external_id = $x, invoice_no = $n, invoiced_at = $t, updated_at = $t WHERE id = $id AND status IN ({string.Join(",", expected.Select((_, i) => "$e" + i))})";
            cmd.Parameters.AddWithValue("$x", externalId);
            cmd.Parameters.AddWithValue("$n", (object?)invoiceNo ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$t", Ts(DateTimeOffset.Now));
            cmd.Parameters.AddWithValue("$id", id);
            var k = 0;
            foreach (var e in expected) cmd.Parameters.AddWithValue("$e" + k++, e);
            return cmd.ExecuteNonQuery() == 1;
        }
    }
}
