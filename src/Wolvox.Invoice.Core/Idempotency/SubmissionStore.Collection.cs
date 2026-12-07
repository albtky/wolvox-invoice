using System.Globalization;

namespace Wolvox.Invoice.Core.Idempotency;

/// <summary>Cari tahsilat/tediye kaydı (Kolay Fatura'dan WOLVOX'a yazılan ya da yazılmakta olan).</summary>
public sealed record CollectionEntry(
    string ClientId, string Kind, long CustomerId, string? CustomerCode, string? CustomerName, decimal AmountTl, decimal? AmountFx,
    string? Symbol, decimal? Rate, string Kasa, string? Description, DateTimeOffset EntryDate, string Status, long? CariHrId, string? EvrakNo,
    string CreatedBy, DateTimeOffset CreatedAt, string? Detail, DateTimeOffset? DeletedAt = null, string? DeletedBy = null,
    bool? MoneyForeign = null, bool? AccountForeign = null);   // null: bu iki seçim eklenmeden önceki kayıt

public static class CollectionStatus
{
    public const string Posting = "POSTING", Posted = "POSTED";
}

/// <summary>
/// Cari tahsilat/tediye kayıtları: entegrasyonun kendi SQLite deposunda, şirket başına. İstemci kimliği (client_id) yinelenen gönderimi
/// engeller: aynı kimlikle ikinci yazım yapılmaz. Tutarlar TEXT (decimal, invariant) saklanır.
/// </summary>
public sealed partial class SubmissionStore
{
    private void InitCollection()
    {
        Exec("""
            CREATE TABLE IF NOT EXISTS collection_entries (
                client_id     TEXT PRIMARY KEY,
                kind          TEXT NOT NULL,
                customer_id   INTEGER NOT NULL,
                customer_code TEXT,
                customer_name TEXT,
                amount_tl     TEXT NOT NULL,
                amount_fx     TEXT,
                symbol        TEXT,
                rate          TEXT,
                kasa          TEXT NOT NULL,
                description   TEXT,
                entry_date    TEXT NOT NULL,
                status        TEXT NOT NULL,
                carihr_id     INTEGER,
                evrak_no      TEXT,
                created_by    TEXT NOT NULL,
                created_at    TEXT NOT NULL,
                detail        TEXT
            );
            """);
        // Geçiş: WOLVOX'tan silme (SILINDI=1) kaydı
        if (!ColumnExists("collection_entries", "deleted_at")) Exec("ALTER TABLE collection_entries ADD COLUMN deleted_at TEXT");
        if (!ColumnExists("collection_entries", "deleted_by")) Exec("ALTER TABLE collection_entries ADD COLUMN deleted_by TEXT");
        // Geçiş: alınan paranın birimi ve işlendiği cari hesabı (2026-12-05)
        if (!ColumnExists("collection_entries", "money_fx")) Exec("ALTER TABLE collection_entries ADD COLUMN money_fx INTEGER");
        if (!ColumnExists("collection_entries", "account_fx")) Exec("ALTER TABLE collection_entries ADD COLUMN account_fx INTEGER");
    }

    /// <summary>Yazımı başlatır (POSTING). Aynı istemci kimliği daha önce kullanıldıysa false (hiçbir şey değişmez).</summary>
    public bool TryBeginCollection(CollectionEntry e)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                INSERT OR IGNORE INTO collection_entries(client_id, kind, customer_id, customer_code, customer_name, amount_tl, amount_fx, symbol, rate,
                    kasa, description, entry_date, status, created_by, created_at, money_fx, account_fx)
                VALUES ($id, $k, $c, $cc, $cn, $tl, $fx, $s, $r, $kasa, $d, $ed, 'POSTING', $u, $ca, $mf, $af)
                """;
            cmd.Parameters.AddWithValue("$mf", e.MoneyForeign is { } mf ? (mf ? 1 : 0) : DBNull.Value);
            cmd.Parameters.AddWithValue("$af", e.AccountForeign is { } af ? (af ? 1 : 0) : DBNull.Value);
            cmd.Parameters.AddWithValue("$id", e.ClientId);
            cmd.Parameters.AddWithValue("$k", e.Kind);
            cmd.Parameters.AddWithValue("$c", e.CustomerId);
            cmd.Parameters.AddWithValue("$cc", (object?)e.CustomerCode ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$cn", (object?)e.CustomerName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$tl", e.AmountTl.ToString(CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$fx", e.AmountFx is { } fx ? fx.ToString(CultureInfo.InvariantCulture) : DBNull.Value);
            cmd.Parameters.AddWithValue("$s", (object?)e.Symbol ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$r", e.Rate is { } r ? r.ToString(CultureInfo.InvariantCulture) : DBNull.Value);
            cmd.Parameters.AddWithValue("$kasa", e.Kasa);
            cmd.Parameters.AddWithValue("$d", (object?)e.Description ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$ed", e.EntryDate.ToString("O", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$u", e.CreatedBy);
            cmd.Parameters.AddWithValue("$ca", e.CreatedAt.ToString("O", CultureInfo.InvariantCulture));
            return cmd.ExecuteNonQuery() == 1;
        }
    }

    /// <summary>WOLVOX'a yazım tamamlandı.</summary>
    public void FinishCollection(string clientId, long carihrId, string evrakNo, string? detail)
    {
        lock (_gate)
            Exec("UPDATE collection_entries SET status = 'POSTED', carihr_id = $c, evrak_no = $e, detail = $d WHERE client_id = $id AND status = 'POSTING'",
                null, ("$c", carihrId), ("$e", evrakNo), ("$d", detail), ("$id", clientId));
    }

    /// <summary>WOLVOX'ta silindi (SILINDI=1): kayıt tutulur, silinmiş olarak işaretlenir. İşlenmiş ve daha önce silinmemiş kayıt için true.</summary>
    public bool MarkCollectionDeleted(string clientId, string user)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "UPDATE collection_entries SET deleted_at = $t, deleted_by = $u WHERE client_id = $id AND status = 'POSTED' AND deleted_at IS NULL";
            cmd.Parameters.AddWithValue("$t", DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$u", user);
            cmd.Parameters.AddWithValue("$id", clientId);
            return cmd.ExecuteNonQuery() == 1;
        }
    }

    /// <summary>WOLVOX yazımı geri alındı (kayıt oluşmadı): istemci kimliği yeniden kullanılabilsin diye kayıt silinir.</summary>
    public void AbortCollection(string clientId)
    {
        lock (_gate)
            Exec("DELETE FROM collection_entries WHERE client_id = $id AND status = 'POSTING'", null, ("$id", clientId));
    }

    private const string CollectionSelect = """
        SELECT client_id, kind, customer_id, customer_code, customer_name, amount_tl, amount_fx, symbol, rate, kasa, description, entry_date,
               status, carihr_id, evrak_no, created_by, created_at, detail, deleted_at, deleted_by, money_fx, account_fx
        FROM collection_entries
        """;

    private static CollectionEntry ReadCollection(Microsoft.Data.Sqlite.SqliteDataReader r) => new(
        r.GetString(0), r.GetString(1), r.GetInt64(2), r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4),
        ParseDec(r.GetString(5)), r.IsDBNull(6) ? null : ParseDec(r.GetString(6)), r.IsDBNull(7) ? null : r.GetString(7),
        r.IsDBNull(8) ? null : ParseDec(r.GetString(8)), r.GetString(9), r.IsDBNull(10) ? null : r.GetString(10), ParseTs(r.GetString(11)),
        r.GetString(12), r.IsDBNull(13) ? null : r.GetInt64(13), r.IsDBNull(14) ? null : r.GetString(14), r.GetString(15), ParseTs(r.GetString(16)),
        r.IsDBNull(17) ? null : r.GetString(17), r.IsDBNull(18) ? null : ParseTs(r.GetString(18)), r.IsDBNull(19) ? null : r.GetString(19),
        r.IsDBNull(20) ? null : r.GetInt64(20) == 1, r.IsDBNull(21) ? null : r.GetInt64(21) == 1);

    public CollectionEntry? GetCollection(string clientId)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = CollectionSelect + " WHERE client_id = $id";
            cmd.Parameters.AddWithValue("$id", clientId);
            using var r = cmd.ExecuteReader();
            return r.Read() ? ReadCollection(r) : null;
        }
    }

    /// <summary>Son kayıtlar, en yeni önce.</summary>
    public IReadOnlyList<CollectionEntry> ListCollections(int limit)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = CollectionSelect + " ORDER BY created_at DESC LIMIT $n";
            cmd.Parameters.AddWithValue("$n", Math.Clamp(limit, 1, 500));
            using var r = cmd.ExecuteReader();
            var list = new List<CollectionEntry>();
            while (r.Read()) list.Add(ReadCollection(r));
            return list;
        }
    }
}
