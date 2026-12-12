using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Wolvox.Invoice.Core.Despatches;

namespace Wolvox.Invoice.Core.Idempotency;

/// <summary>
/// e-İrsaliye kayıtları (entegrasyonun kendi SQLite deposu, şirket başına; WOLVOX'a yazılmaz). Belge JSON olarak,
/// süzme / tekillik için gereken alanlar ayrı kolonlarda tutulur.
/// </summary>
public sealed partial class SubmissionStore
{
    private void InitDespatch() => Exec("""
        CREATE TABLE IF NOT EXISTS despatches (
            id          INTEGER PRIMARY KEY AUTOINCREMENT,
            client_id   TEXT NOT NULL UNIQUE,
            uuid        TEXT NOT NULL UNIQUE,
            issue_date  TEXT NOT NULL,
            data        TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS despatch_external (
            id          INTEGER PRIMARY KEY AUTOINCREMENT,
            direction   TEXT NOT NULL,
            uuid        TEXT NOT NULL,
            issue_date  TEXT NOT NULL,
            data        TEXT NOT NULL,
            UNIQUE (direction, uuid)
        );
        CREATE TABLE IF NOT EXISTS despatch_ignored (direction TEXT NOT NULL, uuid TEXT NOT NULL, PRIMARY KEY (direction, uuid));
        CREATE TABLE IF NOT EXISTS despatch_meta (name TEXT PRIMARY KEY, value TEXT NOT NULL);
        """);

    private static readonly JsonSerializerOptions DespatchJson = new();

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private SqliteCommand Sql(string sql, params (string Name, object Value)[] args)
    {
        var cmd = _conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);
        return cmd;
    }

    private List<DespatchDoc> ReadDespatches(string where, params (string, object)[] args)
    {
        using var cmd = Sql("SELECT id, data FROM despatches " + where, args);
        using var r = cmd.ExecuteReader();
        var list = new List<DespatchDoc>();
        while (r.Read()) list.Add(JsonSerializer.Deserialize<DespatchDoc>(r.GetString(1), DespatchJson)! with { Id = r.GetInt64(0) });
        return list;
    }

    public DespatchDoc? GetDespatch(long id)
    {
        lock (_gate) return ReadDespatches("WHERE id = $id", ("$id", id)).FirstOrDefault();
    }

    public DespatchDoc? GetDespatchByClientId(string clientId)
    {
        lock (_gate) return ReadDespatches("WHERE client_id = $c", ("$c", clientId)).FirstOrDefault();
    }

    public List<DespatchDoc> ListDespatches(DateOnly from, DateOnly to)
    {
        lock (_gate) return ReadDespatches("WHERE issue_date BETWEEN $f AND $t ORDER BY issue_date DESC, id DESC", ("$f", Iso(from)), ("$t", Iso(to)));
    }

    public List<DespatchDoc> ListDespatchesByCustomer(string customerCode)
    {
        lock (_gate)
            return ReadDespatches("ORDER BY issue_date DESC, id DESC").Where(d => d.Customer.Code == customerCode).ToList();
    }

    public bool HasActiveDespatchFor(string sourceDocumentId)
    {
        lock (_gate) return ReadDespatches("").Any(d => d.SourceDocumentId == sourceDocumentId && !d.Cancelled);
    }

    public bool IsDespatchUuid(string uuid)
    {
        lock (_gate) return ReadDespatches("WHERE uuid = $u", ("$u", uuid.ToUpperInvariant())).Count > 0;
    }

    /// <summary>Numara ayırır (önek + yıl + 9 hane) ve kaydeder. Aynı istemci kimliği ikinci irsaliye üretmez.</summary>
    public (DespatchDoc Doc, bool Replayed) AddDespatch(DespatchDoc doc, string prefix)
    {
        lock (_gate)
        {
            var existing = ReadDespatches("WHERE client_id = $c", ("$c", doc.ClientId)).FirstOrDefault();
            if (existing is not null) return (existing, true);
            using var tx = _conn.BeginTransaction();
            var year = doc.IssueDate.Year.ToString(CultureInfo.InvariantCulture);
            using var counter = Sql("""
                INSERT INTO despatch_meta (name, value) VALUES ($n, '1')
                ON CONFLICT(name) DO UPDATE SET value = CAST(value AS INTEGER) + 1
                RETURNING value
                """, ("$n", "counter-" + year));
            counter.Transaction = tx;
            var no = Convert.ToInt64(counter.ExecuteScalar(), CultureInfo.InvariantCulture);
            doc = doc with { LocalNo = $"{prefix}-{year}-{no.ToString("D6", CultureInfo.InvariantCulture)}" };   // EDM numarasından ayırt edilsin
            using var insert = Sql("INSERT INTO despatches (client_id, uuid, issue_date, data) VALUES ($c, $u, $d, $j) RETURNING id",
                ("$c", doc.ClientId), ("$u", doc.Uuid), ("$d", Iso(doc.IssueDate)), ("$j", JsonSerializer.Serialize(doc, DespatchJson)));
            insert.Transaction = tx;
            var id = Convert.ToInt64(insert.ExecuteScalar(), CultureInfo.InvariantCulture);
            tx.Commit();
            return (doc with { Id = id }, false);
        }
    }

    private void WriteDespatch(DespatchDoc doc)
    {
        using var cmd = Sql("UPDATE despatches SET issue_date = $d, data = $j WHERE id = $id",
            ("$d", Iso(doc.IssueDate)), ("$j", JsonSerializer.Serialize(doc, DespatchJson)), ("$id", doc.Id));
        cmd.ExecuteNonQuery();
    }

    /// <summary>Oku-değiştir-yaz (tek kilit altında). <paramref name="change"/> null dönerse yazılmaz. Dönen: güncel kayıt.</summary>
    public DespatchDoc? ChangeDespatch(long id, Func<DespatchDoc, DespatchDoc?> change)
    {
        lock (_gate)
        {
            var doc = ReadDespatches("WHERE id = $id", ("$id", id)).FirstOrDefault();
            if (doc is null) return null;
            if (change(doc) is not { } next) return doc;
            WriteDespatch(next);
            return next;
        }
    }

    public void DeleteDespatch(long id)
    {
        lock (_gate)
        {
            using var cmd = Sql("DELETE FROM despatches WHERE id = $id", ("$id", id));
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Faturaya bağlar; zaten başka faturaya bağlı ya da iptal olan kayıt atlanır ve geri döner.</summary>
    public List<string> AttachDespatches(IEnumerable<long> ids, string externalId, string? invoiceNo)
    {
        var skipped = new List<string>();
        foreach (var id in ids.Distinct())
            ChangeDespatch(id, d =>
            {
                if (d.Cancelled || (d.InvoiceExternalId is not null && d.InvoiceExternalId != externalId)) { skipped.Add(d.Number); return null; }
                return d with { InvoiceExternalId = externalId, InvoiceNo = invoiceNo };
            });
        return skipped;
    }

    // ---------- EDM'den alınan / içe aktarılan ----------

    private List<DespatchExternal> ReadExternal(string where, params (string, object)[] args)
    {
        using var cmd = Sql("SELECT id, data FROM despatch_external " + where, args);
        using var r = cmd.ExecuteReader();
        var list = new List<DespatchExternal>();
        while (r.Read()) list.Add(JsonSerializer.Deserialize<DespatchExternal>(r.GetString(1), DespatchJson)! with { Id = r.GetInt64(0) });
        return list;
    }

    public DespatchExternal? GetExternalDespatch(long id)
    {
        lock (_gate) return ReadExternal("WHERE id = $id", ("$id", id)).FirstOrDefault();
    }

    public DespatchExternal? FindExternalDespatch(string direction, string uuid)
    {
        lock (_gate) return ReadExternal("WHERE direction = $d AND uuid = $u", ("$d", direction), ("$u", uuid.ToUpperInvariant())).FirstOrDefault();
    }

    public List<DespatchExternal> ListExternalDespatches(DateOnly from, DateOnly to)
    {
        lock (_gate) return ReadExternal("WHERE issue_date BETWEEN $f AND $t ORDER BY issue_date DESC, id DESC", ("$f", Iso(from)), ("$t", Iso(to)));
    }

    /// <summary>Aynı yön + ETTN zaten varsa null.</summary>
    public long? AddExternalDespatch(DespatchExternal doc)
    {
        lock (_gate)
        {
            using var cmd = Sql("""
                INSERT OR IGNORE INTO despatch_external (direction, uuid, issue_date, data) VALUES ($r, $u, $d, $j) RETURNING id
                """, ("$r", doc.Direction), ("$u", doc.Uuid), ("$d", Iso(doc.IssueDate)), ("$j", JsonSerializer.Serialize(doc, DespatchJson)));
            return cmd.ExecuteScalar() is { } v ? Convert.ToInt64(v, CultureInfo.InvariantCulture) : null;
        }
    }

    public void UpdateExternalDespatch(DespatchExternal doc)
    {
        lock (_gate)
        {
            using var cmd = Sql("UPDATE despatch_external SET data = $j WHERE id = $id", ("$j", JsonSerializer.Serialize(doc, DespatchJson)), ("$id", doc.Id));
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Siler; <paramref name="ignore"/> ise sonraki EDM eşitlemelerinde yeniden alınmaz.</summary>
    public void DeleteExternalDespatch(DespatchExternal doc, bool ignore)
    {
        lock (_gate)
        {
            if (ignore)
            {
                using var add = Sql("INSERT OR IGNORE INTO despatch_ignored (direction, uuid) VALUES ($d, $u)", ("$d", doc.Direction), ("$u", doc.Uuid));
                add.ExecuteNonQuery();
            }
            using var cmd = Sql("DELETE FROM despatch_external WHERE id = $id", ("$id", doc.Id));
            cmd.ExecuteNonQuery();
        }
    }

    public bool IsDespatchIgnored(string direction, string uuid)
    {
        lock (_gate)
        {
            using var cmd = Sql("SELECT COUNT(*) FROM despatch_ignored WHERE direction = $d AND uuid = $u", ("$d", direction), ("$u", uuid.ToUpperInvariant()));
            return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;
        }
    }

    // ---------- ayarlar ----------

    public DespatchDefaults DespatchDefaultValues()
    {
        lock (_gate)
        {
            using var cmd = Sql("SELECT value FROM despatch_meta WHERE name = 'defaults'");
            return cmd.ExecuteScalar() is string s ? JsonSerializer.Deserialize<DespatchDefaults>(s, DespatchJson) ?? new() : new();
        }
    }

    public void SaveDespatchDefaults(DespatchDefaults value)
    {
        lock (_gate)
        {
            using var cmd = Sql("INSERT INTO despatch_meta (name, value) VALUES ('defaults', $v) ON CONFLICT(name) DO UPDATE SET value = $v",
                ("$v", JsonSerializer.Serialize(value, DespatchJson)));
            cmd.ExecuteNonQuery();
        }
    }
}
