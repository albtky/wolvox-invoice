using System.Globalization;

namespace Wolvox.Invoice.Core.Idempotency;

/// <summary>Banka ekstresinden içeri alınan bir hesap hareketi (Faz 1: yalnızca Kolay Fatura deposunda; WOLVOX'a yazılmaz).</summary>
public sealed record BankRow(
    string Id, string Iban, string AccountLabel, string TxDate, string Description, string? Label, decimal Amount, decimal? Balance, string? ReceiptNo,
    string? Party, string Status, string? CustomerCode, string? CustomerName, string? Note, string ImportedBy, DateTimeOffset ImportedAt,
    string? UpdatedBy, DateTimeOffset? UpdatedAt);

public static class BankRowStatus
{
    /// <summary>İçeri alındı, cariye eşlenmedi.</summary>
    public const string New = "NEW";
    /// <summary>Cariye eşlendi (WOLVOX'a işlenmeyi bekler).</summary>
    public const string Assigned = "ASSIGNED";
    /// <summary>Cariyle ilgisiz (masraf, kart ödemesi, hesaplar arası vb.): atlandı.</summary>
    public const string Skipped = "SKIPPED";
}

/// <summary>
/// Banka modülü (Faz 1): ekstreden içeri alınan hareketler ve "karşı taraf → cari" hatırlanan eşlemeler; şirket başına SQLite deposunda.
/// Hareket kimliği = hesap + tarih + dekont + tutar + açıklama özeti (aynı ekstreyi ya da çakışan dönemi yeniden yüklemek kopya üretmez).
/// </summary>
public sealed partial class SubmissionStore
{
    private void InitBank()
    {
        Exec("""
            CREATE TABLE IF NOT EXISTS bank_rows (
                id            TEXT PRIMARY KEY,
                iban          TEXT NOT NULL,
                account_label TEXT NOT NULL,
                tx_date       TEXT NOT NULL,
                description   TEXT NOT NULL,
                label         TEXT,
                amount        TEXT NOT NULL,
                balance       TEXT,
                receipt_no    TEXT,
                party         TEXT,
                status        TEXT NOT NULL,
                customer_code TEXT,
                customer_name TEXT,
                note          TEXT,
                imported_by   TEXT NOT NULL,
                imported_at   TEXT NOT NULL,
                updated_by    TEXT,
                updated_at    TEXT
            );
            CREATE INDEX IF NOT EXISTS ix_bank_rows_date ON bank_rows(tx_date DESC, imported_at DESC);
            CREATE TABLE IF NOT EXISTS bank_party_map (
                party_key     TEXT PRIMARY KEY,
                customer_code TEXT NOT NULL,
                customer_name TEXT,
                updated_by    TEXT,
                updated_at    TEXT NOT NULL
            );
            """);
    }

    /// <summary>Hareketi ekler; aynı kimlik varsa false (hiçbir şey değişmez).</summary>
    public bool TryAddBankRow(BankRow r)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                INSERT OR IGNORE INTO bank_rows(id, iban, account_label, tx_date, description, label, amount, balance, receipt_no, party, status,
                    customer_code, customer_name, note, imported_by, imported_at)
                VALUES ($id, $iban, $al, $d, $desc, $lbl, $amt, $bal, $rc, $p, $st, $cc, $cn, $n, $u, $t)
                """;
            cmd.Parameters.AddWithValue("$id", r.Id);
            cmd.Parameters.AddWithValue("$iban", r.Iban);
            cmd.Parameters.AddWithValue("$al", r.AccountLabel);
            cmd.Parameters.AddWithValue("$d", r.TxDate);
            cmd.Parameters.AddWithValue("$desc", r.Description);
            cmd.Parameters.AddWithValue("$lbl", (object?)r.Label ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$amt", r.Amount.ToString(CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$bal", r.Balance is { } b ? b.ToString(CultureInfo.InvariantCulture) : DBNull.Value);
            cmd.Parameters.AddWithValue("$rc", (object?)r.ReceiptNo ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$p", (object?)r.Party ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$st", r.Status);
            cmd.Parameters.AddWithValue("$cc", (object?)r.CustomerCode ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$cn", (object?)r.CustomerName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$n", (object?)r.Note ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$u", r.ImportedBy);
            cmd.Parameters.AddWithValue("$t", r.ImportedAt.ToString("O", CultureInfo.InvariantCulture));
            return cmd.ExecuteNonQuery() == 1;
        }
    }

    private const string BankSelect = """
        SELECT id, iban, account_label, tx_date, description, label, amount, balance, receipt_no, party, status, customer_code, customer_name, note,
               imported_by, imported_at, updated_by, updated_at
        FROM bank_rows
        """;

    private static BankRow ReadBank(Microsoft.Data.Sqlite.SqliteDataReader r) => new(
        r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5),
        ParseDec(r.GetString(6)), r.IsDBNull(7) ? null : ParseDec(r.GetString(7)), r.IsDBNull(8) ? null : r.GetString(8), r.IsDBNull(9) ? null : r.GetString(9),
        r.GetString(10), r.IsDBNull(11) ? null : r.GetString(11), r.IsDBNull(12) ? null : r.GetString(12), r.IsDBNull(13) ? null : r.GetString(13),
        r.GetString(14), ParseTs(r.GetString(15)), r.IsDBNull(16) ? null : r.GetString(16), r.IsDBNull(17) ? null : ParseTs(r.GetString(17)));

    public BankRow? GetBankRow(string id)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = BankSelect + " WHERE id = $id";
            cmd.Parameters.AddWithValue("$id", id);
            using var r = cmd.ExecuteReader();
            return r.Read() ? ReadBank(r) : null;
        }
    }

    /// <summary>Hareketler, tarihe göre yeni önce. <paramref name="status"/> boşsa hepsi.</summary>
    public IReadOnlyList<BankRow> ListBankRows(string? status, int limit)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = BankSelect + (status is null ? "" : " WHERE status = $s") + " ORDER BY tx_date DESC, imported_at DESC, id LIMIT $n";
            if (status is not null) cmd.Parameters.AddWithValue("$s", status);
            cmd.Parameters.AddWithValue("$n", Math.Clamp(limit, 1, 5000));
            using var r = cmd.ExecuteReader();
            var list = new List<BankRow>();
            while (r.Read()) list.Add(ReadBank(r));
            return list;
        }
    }

    /// <summary>Durum günceller (eşle / atla / geri al). Hareket yoksa false.</summary>
    public bool UpdateBankRow(string id, string status, string? customerCode, string? customerName, string? note, string user)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                UPDATE bank_rows SET status = $s, customer_code = $cc, customer_name = $cn, note = $n, updated_by = $u, updated_at = $t WHERE id = $id
                """;
            cmd.Parameters.AddWithValue("$s", status);
            cmd.Parameters.AddWithValue("$cc", (object?)customerCode ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$cn", (object?)customerName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$n", (object?)note ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$u", user);
            cmd.Parameters.AddWithValue("$t", DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$id", id);
            return cmd.ExecuteNonQuery() == 1;
        }
    }

    /// <summary>Hatırlanan eşlemeler: karşı taraf anahtarı → (cari kodu, cari adı).</summary>
    public IReadOnlyDictionary<string, (string Code, string? Name)> GetBankPartyMap()
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT party_key, customer_code, customer_name FROM bank_party_map";
            using var r = cmd.ExecuteReader();
            var map = new Dictionary<string, (string, string?)>(StringComparer.Ordinal);
            while (r.Read()) map[r.GetString(0)] = (r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2));
            return map;
        }
    }

    public void SetBankPartyMap(string partyKey, string customerCode, string? customerName, string user)
    {
        lock (_gate)
            Exec("""
                INSERT INTO bank_party_map(party_key, customer_code, customer_name, updated_by, updated_at) VALUES ($k, $c, $n, $u, $t)
                ON CONFLICT(party_key) DO UPDATE SET customer_code = $c, customer_name = $n, updated_by = $u, updated_at = $t
                """, null, ("$k", partyKey), ("$c", customerCode), ("$n", customerName), ("$u", user), ("$t", DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture)));
    }

    public void RemoveBankPartyMap(string partyKey)
    {
        lock (_gate) Exec("DELETE FROM bank_party_map WHERE party_key = $k", null, ("$k", partyKey));
    }
}
