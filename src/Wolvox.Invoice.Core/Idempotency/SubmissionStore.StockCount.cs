using System.Globalization;
using Microsoft.Data.Sqlite;
using Wolvox.Invoice.Core.StockCount;

namespace Wolvox.Invoice.Core.Idempotency;

/// <summary>Listeden silinmiş (geri alınabilir) sayım oturumu.</summary>
public sealed record DeletedStockCountSession(StockCountSession Session, DateTimeOffset DeletedAt, string? DeletedBy);

/// <summary>Bir stokun bir sayım oturumundaki satırı (Stok ara: "hangi sayımlarda sayıldı").</summary>
public sealed record StockCountOccurrence(string SessionId, string Title, string Depo, string Status, DateTimeOffset CreatedAt, decimal Counted, int Scans);

/// <summary>
/// Stok sayım oturumları (barkod okutma + adet): entegrasyonun kendi SQLite deposunda, şirket başına. WOLVOX'a hiçbir şey yazmaz.
/// Adetler TEXT (decimal, invariant) saklanır; ikili kayan nokta yok.
/// </summary>
public sealed partial class SubmissionStore
{
    private void InitStockCount()
    {
        Exec("""
            CREATE TABLE IF NOT EXISTS stock_count_sessions (
                id         TEXT PRIMARY KEY,
                title      TEXT NOT NULL,
                depo       TEXT NOT NULL,
                status     TEXT NOT NULL,
                created_by TEXT NOT NULL,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS stock_count_items (
                session_id TEXT NOT NULL,
                stock_id   INTEGER NOT NULL,
                stock_code TEXT NOT NULL,
                stock_name TEXT,
                barcode    TEXT,
                counted    TEXT NOT NULL,
                scans      INTEGER NOT NULL,
                updated_at TEXT NOT NULL,
                updated_by TEXT,
                PRIMARY KEY (session_id, stock_id)
            );
            """);
        // Geçiş: WOLVOX'a işleme (2026-10-23)
        if (!ColumnExists("stock_count_sessions", "wolvox_count_id")) Exec("ALTER TABLE stock_count_sessions ADD COLUMN wolvox_count_id INTEGER");
        if (!ColumnExists("stock_count_sessions", "posted_at")) Exec("ALTER TABLE stock_count_sessions ADD COLUMN posted_at TEXT");
        if (!ColumnExists("stock_count_sessions", "post_detail")) Exec("ALTER TABLE stock_count_sessions ADD COLUMN post_detail TEXT");
        // Geçiş: tersine sayım (2026-10-23): reversal_of = geri alan oturum → geri alınan oturum; reversed_by = geri alınan oturum → geri alan oturum
        if (!ColumnExists("stock_count_sessions", "reversal_of")) Exec("ALTER TABLE stock_count_sessions ADD COLUMN reversal_of TEXT");
        if (!ColumnExists("stock_count_sessions", "reversed_by")) Exec("ALTER TABLE stock_count_sessions ADD COLUMN reversed_by TEXT");
        // Geçiş: sayımı listeden silme (2026-11-05; yumuşak silme, geri alınabilir; WOLVOX kaydına dokunmaz)
        if (!ColumnExists("stock_count_sessions", "deleted_at")) Exec("ALTER TABLE stock_count_sessions ADD COLUMN deleted_at TEXT");
        if (!ColumnExists("stock_count_sessions", "deleted_by")) Exec("ALTER TABLE stock_count_sessions ADD COLUMN deleted_by TEXT");
    }

    private static string Dec(decimal v) => v.ToString(CultureInfo.InvariantCulture);
    private static decimal ParseDec(string s) => decimal.Parse(s, CultureInfo.InvariantCulture);
    private static string Ts(DateTimeOffset t) => t.ToString("O", CultureInfo.InvariantCulture);
    private static DateTimeOffset ParseTs(string s) => DateTimeOffset.Parse(s, CultureInfo.InvariantCulture);

    public void InsertStockCountSession(StockCountSession s)
    {
        lock (_gate)
            Exec("INSERT INTO stock_count_sessions(id, title, depo, status, created_by, created_at, updated_at, reversal_of) VALUES ($id, $t, $d, $s, $cb, $ca, $ua, $r)",
                null, ("$id", s.Id), ("$t", s.Title), ("$d", s.Depo), ("$s", s.Status), ("$cb", s.CreatedBy), ("$ca", Ts(s.CreatedAt)), ("$ua", Ts(s.UpdatedAt)), ("$r", s.ReversalOf));
    }

    private const string SessionSelect = """
        SELECT s.id, s.title, s.depo, s.status, s.created_by, s.created_at, s.updated_at,
               (SELECT COUNT(*) FROM stock_count_items i WHERE i.session_id = s.id),
               COALESCE((SELECT SUM(CAST(i.counted AS REAL)) FROM stock_count_items i WHERE i.session_id = s.id), 0),
               s.wolvox_count_id, s.posted_at, s.post_detail, s.reversal_of, s.reversed_by, s.deleted_at, s.deleted_by
        FROM stock_count_sessions s
        """;

    private static StockCountSession ReadSession(SqliteDataReader r) => new(
        r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), ParseTs(r.GetString(5)), ParseTs(r.GetString(6)),
        r.GetInt32(7), (decimal)r.GetDouble(8), r.IsDBNull(9) ? null : r.GetInt64(9), r.IsDBNull(10) ? null : ParseTs(r.GetString(10)),
        r.IsDBNull(11) ? null : r.GetString(11), r.IsDBNull(12) ? null : r.GetString(12), r.IsDBNull(13) ? null : r.GetString(13));

    /// <summary>Tüm oturumlar, en yeni önce.</summary>
    public IReadOnlyList<StockCountSession> ListStockCountSessions()
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = SessionSelect + " WHERE s.deleted_at IS NULL ORDER BY s.created_at DESC";
            using var r = cmd.ExecuteReader();
            var list = new List<StockCountSession>();
            while (r.Read()) list.Add(ReadSession(r));
            return list;
        }
    }

    /// <summary>Bir stokun geçtiği sayım oturumları (en yeni önce, en çok 50): oturum, depo, durum, sayılan adet.</summary>
    public IReadOnlyList<StockCountOccurrence> ListStockCountOccurrences(long stockId)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                SELECT s.id, s.title, s.depo, s.status, s.created_at, i.counted, i.scans
                FROM stock_count_items i JOIN stock_count_sessions s ON s.id = i.session_id
                WHERE i.stock_id = $k AND s.deleted_at IS NULL ORDER BY s.created_at DESC LIMIT 50
                """;
            cmd.Parameters.AddWithValue("$k", stockId);
            using var r = cmd.ExecuteReader();
            var list = new List<StockCountOccurrence>();
            while (r.Read())
                list.Add(new StockCountOccurrence(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), ParseTs(r.GetString(4)), ParseDec(r.GetString(5)), r.GetInt32(6)));
            return list;
        }
    }

    public StockCountSession? GetStockCountSession(string id)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = SessionSelect + " WHERE s.id = $id AND s.deleted_at IS NULL";
            cmd.Parameters.AddWithValue("$id", id);
            using var r = cmd.ExecuteReader();
            return r.Read() ? ReadSession(r) : null;
        }
    }

    public IReadOnlyList<StockCountItem> ListStockCountItems(string sessionId)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                SELECT session_id, stock_id, stock_code, stock_name, barcode, counted, scans, updated_at, updated_by
                FROM stock_count_items WHERE session_id = $id ORDER BY updated_at DESC, stock_code
                """;
            cmd.Parameters.AddWithValue("$id", sessionId);
            using var r = cmd.ExecuteReader();
            var list = new List<StockCountItem>();
            while (r.Read())
                list.Add(new StockCountItem(r.GetString(0), r.GetInt64(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3),
                    r.IsDBNull(4) ? null : r.GetString(4), ParseDec(r.GetString(5)), r.GetInt32(6), ParseTs(r.GetString(7)),
                    r.IsDBNull(8) ? null : r.GetString(8)));
            return list;
        }
    }

    /// <summary>
    /// Okutma/adet: <paramref name="add"/> ise mevcut adede eklenir (okutma sayısı +1), değilse adet doğrudan ayarlanır.
    /// Oturum açık değilse null (hiçbir şey değişmez). Yeni toplam adedi ve okutma sayısını döndürür.
    /// </summary>
    public (decimal Counted, int Scans)? UpsertStockCountItem(string sessionId, long stockId, string stockCode, string? stockName,
        string? barcode, decimal quantity, bool add, string? user)
    {
        lock (_gate)
        {
            using var tx = _conn.BeginTransaction();
            using (var chk = _conn.CreateCommand())
            {
                chk.Transaction = tx;
                chk.CommandText = "SELECT status FROM stock_count_sessions WHERE id = $id";
                chk.Parameters.AddWithValue("$id", sessionId);
                if (chk.ExecuteScalar() as string != StockCountStatus.Open) return null;
            }
            decimal counted = quantity; var scans = add ? 1 : 0;
            using (var get = _conn.CreateCommand())
            {
                get.Transaction = tx;
                get.CommandText = "SELECT counted, scans FROM stock_count_items WHERE session_id = $s AND stock_id = $k";
                get.Parameters.AddWithValue("$s", sessionId);
                get.Parameters.AddWithValue("$k", stockId);
                using var r = get.ExecuteReader();
                if (r.Read())
                {
                    var oldCounted = ParseDec(r.GetString(0)); var oldScans = r.GetInt32(1);
                    counted = add ? oldCounted + quantity : quantity;
                    scans = add ? oldScans + 1 : oldScans;
                }
            }
            var now = Ts(DateTimeOffset.Now);
            Exec("""
                INSERT INTO stock_count_items(session_id, stock_id, stock_code, stock_name, barcode, counted, scans, updated_at, updated_by)
                VALUES ($s, $k, $c, $n, $b, $q, $sc, $at, $u)
                ON CONFLICT(session_id, stock_id) DO UPDATE SET counted = excluded.counted, scans = excluded.scans,
                    updated_at = excluded.updated_at, updated_by = excluded.updated_by
                """, tx, ("$s", sessionId), ("$k", stockId), ("$c", stockCode), ("$n", stockName), ("$b", barcode), ("$q", Dec(counted)),
                ("$sc", scans), ("$at", now), ("$u", user));
            Exec("UPDATE stock_count_sessions SET updated_at = $at WHERE id = $s", tx, ("$at", now), ("$s", sessionId));
            tx.Commit();
            return (counted, scans);
        }
    }

    /// <summary>
    /// Stok kartı düzenlenince açık sayım oturumlarındaki ad / barkod kopyasını günceller (kapalı oturumlar sayıldığı andaki halini korur).
    /// Güncellenen satır sayısını döndürür.
    /// </summary>
    public int RefreshStockCountItemCard(long stockId, string? stockName, string? barcode)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                UPDATE stock_count_items SET stock_name = $n, barcode = $b WHERE stock_id = $k
                  AND session_id IN (SELECT id FROM stock_count_sessions WHERE status = $open)
                """;
            cmd.Parameters.AddWithValue("$n", (object?)stockName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$b", (object?)barcode ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$k", stockId);
            cmd.Parameters.AddWithValue("$open", StockCountStatus.Open);
            return cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Oturumdan bir stoğu çıkarır (yalnız açık oturum). Çıkarıldıysa true.</summary>
    public bool RemoveStockCountItem(string sessionId, long stockId)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                DELETE FROM stock_count_items WHERE session_id = $s AND stock_id = $k
                  AND EXISTS (SELECT 1 FROM stock_count_sessions WHERE id = $s AND status = $open)
                """;
            cmd.Parameters.AddWithValue("$s", sessionId);
            cmd.Parameters.AddWithValue("$k", stockId);
            cmd.Parameters.AddWithValue("$open", StockCountStatus.Open);
            return cmd.ExecuteNonQuery() == 1;
        }
    }

    /// <summary>
    /// WOLVOX'a yazımı başlatır: OPEN → POSTING, atomik. Başka bir istek zaten başlattıysa ya da oturum açık değilse false
    /// (böylece aynı sayım iki kez işlenemez).
    /// </summary>
    public bool TryBeginStockCountPost(string sessionId)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "UPDATE stock_count_sessions SET status = $p, updated_at = $at WHERE id = $id AND status = $open";
            cmd.Parameters.AddWithValue("$p", StockCountStatus.Posting);
            cmd.Parameters.AddWithValue("$at", Ts(DateTimeOffset.Now));
            cmd.Parameters.AddWithValue("$id", sessionId);
            cmd.Parameters.AddWithValue("$open", StockCountStatus.Open);
            return cmd.ExecuteNonQuery() == 1;
        }
    }

    /// <summary>Yazım başarısız oldu ve WOLVOX işlemi geri alındı: POSTING → OPEN (yeniden denenebilir).</summary>
    public bool AbortStockCountPost(string sessionId)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "UPDATE stock_count_sessions SET status = $open, updated_at = $at WHERE id = $id AND status = $p";
            cmd.Parameters.AddWithValue("$open", StockCountStatus.Open);
            cmd.Parameters.AddWithValue("$at", Ts(DateTimeOffset.Now));
            cmd.Parameters.AddWithValue("$id", sessionId);
            cmd.Parameters.AddWithValue("$p", StockCountStatus.Posting);
            return cmd.ExecuteNonQuery() == 1;
        }
    }

    /// <summary>WOLVOX'a yazıldı: POSTING → POSTED, fiş numarası ve özet saklanır.</summary>
    public bool FinishStockCountPost(string sessionId, long wolvoxCountId, string? detail)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                UPDATE stock_count_sessions SET status = $posted, wolvox_count_id = $c, posted_at = $at, post_detail = $d, updated_at = $at
                WHERE id = $id AND status = $p
                """;
            cmd.Parameters.AddWithValue("$posted", StockCountStatus.Posted);
            cmd.Parameters.AddWithValue("$c", wolvoxCountId);
            cmd.Parameters.AddWithValue("$at", Ts(DateTimeOffset.Now));
            cmd.Parameters.AddWithValue("$d", (object?)detail ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$id", sessionId);
            cmd.Parameters.AddWithValue("$p", StockCountStatus.Posting);
            return cmd.ExecuteNonQuery() == 1;
        }
    }

    /// <summary>Bu oturumu geri almak için açılmış, henüz işlenmemiş (OPEN) ters sayım oturumları.</summary>
    public IReadOnlyList<StockCountSession> ListOpenReversalSessions(string originalId)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = SessionSelect + " WHERE s.reversal_of = $o AND s.status = $open AND s.deleted_at IS NULL";
            cmd.Parameters.AddWithValue("$o", originalId);
            cmd.Parameters.AddWithValue("$open", StockCountStatus.Open);
            using var r = cmd.ExecuteReader();
            var list = new List<StockCountSession>();
            while (r.Read()) list.Add(ReadSession(r));
            return list;
        }
    }

    /// <summary>Ters sayım WOLVOX'a işlendi: geri alınan oturuma işaret koyar (yalnız POSTED ve henüz geri alınmamışsa). Yoksa false.</summary>
    public bool MarkStockCountReversed(string originalId, string reversalSessionId)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "UPDATE stock_count_sessions SET reversed_by = $r, updated_at = $at WHERE id = $o AND status = $posted AND reversed_by IS NULL";
            cmd.Parameters.AddWithValue("$r", reversalSessionId);
            cmd.Parameters.AddWithValue("$at", Ts(DateTimeOffset.Now));
            cmd.Parameters.AddWithValue("$o", originalId);
            cmd.Parameters.AddWithValue("$posted", StockCountStatus.Posted);
            return cmd.ExecuteNonQuery() == 1;
        }
    }

    /// <summary>Açık oturumu iptal eder (WOLVOX'a bir şey yazılmamıştı). Açık değilse false.</summary>
    /// <summary>Sayımı listeden siler (yumuşak silme: kayıt ve satırlar kalır, geri alınabilir). Yazımı süren (POSTING) ya da zaten silinmiş oturum için false.</summary>
    public bool SoftDeleteStockCountSession(string sessionId, string user)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "UPDATE stock_count_sessions SET deleted_at = $t, deleted_by = $u WHERE id = $id AND deleted_at IS NULL AND status <> $posting";
            cmd.Parameters.AddWithValue("$t", Ts(DateTimeOffset.Now));
            cmd.Parameters.AddWithValue("$u", user);
            cmd.Parameters.AddWithValue("$id", sessionId);
            cmd.Parameters.AddWithValue("$posting", StockCountStatus.Posting);
            return cmd.ExecuteNonQuery() == 1;
        }
    }

    /// <summary>Silinen sayımı listeye geri alır. Silinmiş değilse false.</summary>
    public bool RestoreStockCountSession(string sessionId)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "UPDATE stock_count_sessions SET deleted_at = NULL, deleted_by = NULL WHERE id = $id AND deleted_at IS NOT NULL";
            cmd.Parameters.AddWithValue("$id", sessionId);
            return cmd.ExecuteNonQuery() == 1;
        }
    }

    /// <summary>Silinen sayımlar, en son silinen önce.</summary>
    public IReadOnlyList<DeletedStockCountSession> ListDeletedStockCountSessions()
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = SessionSelect + " WHERE s.deleted_at IS NOT NULL ORDER BY s.deleted_at DESC";
            using var r = cmd.ExecuteReader();
            var list = new List<DeletedStockCountSession>();
            while (r.Read()) list.Add(new DeletedStockCountSession(ReadSession(r), ParseTs(r.GetString(14)), r.IsDBNull(15) ? null : r.GetString(15)));
            return list;
        }
    }

    public bool CancelStockCountSession(string sessionId)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "UPDATE stock_count_sessions SET status = $c, updated_at = $at WHERE id = $id AND status = $open";
            cmd.Parameters.AddWithValue("$c", StockCountStatus.Cancelled);
            cmd.Parameters.AddWithValue("$at", Ts(DateTimeOffset.Now));
            cmd.Parameters.AddWithValue("$id", sessionId);
            cmd.Parameters.AddWithValue("$open", StockCountStatus.Open);
            return cmd.ExecuteNonQuery() == 1;
        }
    }
}
