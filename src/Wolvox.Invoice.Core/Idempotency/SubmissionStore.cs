using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Wolvox.Invoice.Core.Invoice;

namespace Wolvox.Invoice.Core.Idempotency;

public sealed record SubmissionRecord(
    string ExternalId,
    string RequestHash,
    InvoiceStatus Status,
    string? ErrorCode,
    long? WolvoxInvoiceId,
    string? WolvoxInvoiceNo,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public enum ReserveOutcome
{
    /// <summary>Yeni kayıt açıldı.</summary>
    Reserved,

    /// <summary>Önceki deneme FAILED idi ve WOLVOX'a yazılmamıştı; yeniden işlenebilir.</summary>
    RetryAllowed,

    /// <summary>external_id daha önce işlendi → DUPLICATE_REQUEST.</summary>
    Duplicate,
}

public sealed record ReserveResult(ReserveOutcome Outcome, SubmissionRecord? Existing);

/// <summary>
/// Entegrasyonun kendi SQLite deposu: external_id idempotency'si ve adım bazlı audit log.
/// WOLVOX DB'sine hiçbir şey yazmaz.
/// </summary>
public sealed class SubmissionStore : IDisposable
{
    private readonly SqliteConnection _conn;
    private readonly object _gate = new();

    public SubmissionStore(string connectionString)
    {
        _conn = new SqliteConnection(connectionString);
        _conn.Open();
        Exec("""
            PRAGMA journal_mode = WAL;
            CREATE TABLE IF NOT EXISTS submissions (
                external_id       TEXT PRIMARY KEY,
                request_hash      TEXT NOT NULL,
                status            TEXT NOT NULL,
                error_code        TEXT,
                wolvox_invoice_id INTEGER,
                wolvox_invoice_no TEXT,
                created_at        TEXT NOT NULL,
                updated_at        TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS audit_log (
                id          INTEGER PRIMARY KEY AUTOINCREMENT,
                ts          TEXT NOT NULL,
                request_id  TEXT NOT NULL,
                external_id TEXT,
                step        TEXT NOT NULL,
                status      TEXT NOT NULL,
                error_code  TEXT,
                duration_ms INTEGER,
                detail      TEXT
            );
            CREATE INDEX IF NOT EXISTS ix_audit_external_id ON audit_log(external_id);
            """);
    }

    public static SubmissionStore OpenFile(string path)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        return new SubmissionStore(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
    }

    /// <summary>Testler için bellek içi depo.</summary>
    public static SubmissionStore OpenInMemory() => new("Data Source=:memory:");

    public static string HashRequest(InvoiceRequest request)
    {
        var json = InvoiceJson.Serialize(request);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
    }

    /// <summary>external_id'yi atomik olarak rezerve eder.</summary>
    public ReserveResult TryReserve(string externalId, string requestHash)
    {
        lock (_gate)
        {
            using var tx = _conn.BeginTransaction();
            var existing = Get(externalId, tx);
            var now = DateTimeOffset.UtcNow.ToString("O");

            if (existing is null)
            {
                Exec("""
                    INSERT INTO submissions(external_id, request_hash, status, created_at, updated_at)
                    VALUES ($id, $hash, $status, $now, $now)
                    """, tx, ("$id", externalId), ("$hash", requestHash), ("$status", InvoiceStatus.Received.ToString()), ("$now", now));
                tx.Commit();
                return new(ReserveOutcome.Reserved, null);
            }

            if (existing.Status == InvoiceStatus.Failed && existing.WolvoxInvoiceId is null)
            {
                Exec("""
                    UPDATE submissions SET request_hash = $hash, status = $status, error_code = NULL, updated_at = $now
                    WHERE external_id = $id
                    """, tx, ("$id", externalId), ("$hash", requestHash), ("$status", InvoiceStatus.Received.ToString()), ("$now", now));
                tx.Commit();
                return new(ReserveOutcome.RetryAllowed, existing);
            }

            tx.Rollback();
            return new(ReserveOutcome.Duplicate, existing);
        }
    }

    public void UpdateStatus(string externalId, InvoiceStatus status, string? errorCode = null)
    {
        lock (_gate)
        {
            Exec("""
                UPDATE submissions SET status = $status, error_code = $err, updated_at = $now WHERE external_id = $id
                """, null, ("$id", externalId), ("$status", status.ToString()), ("$err", errorCode), ("$now", DateTimeOffset.UtcNow.ToString("O")));
        }
    }

    /// <summary>WOLVOX'a yazım tamamlandı: fatura kimliği ve numarası kaydedilir (bundan sonra retry yok).</summary>
    public void MarkCreated(string externalId, long invoiceId, string invoiceNo)
    {
        lock (_gate)
        {
            Exec("""
                UPDATE submissions SET status = $status, error_code = NULL, wolvox_invoice_id = $fid, wolvox_invoice_no = $fno, updated_at = $now
                WHERE external_id = $id
                """, null, ("$id", externalId), ("$status", InvoiceStatus.Created.ToString()), ("$fid", invoiceId),
                ("$fno", invoiceNo), ("$now", DateTimeOffset.UtcNow.ToString("O")));
        }
    }

    public SubmissionRecord? Get(string externalId)
    {
        lock (_gate) return Get(externalId, null);
    }

    /// <summary>Audit log. Şifre, token vb. hassas veri detail'e yazılmamalı.</summary>
    public void Audit(string requestId, string? externalId, string step, string status, string? errorCode = null, long? durationMs = null, string? detail = null)
    {
        lock (_gate)
        {
            Exec("""
                INSERT INTO audit_log(ts, request_id, external_id, step, status, error_code, duration_ms, detail)
                VALUES ($ts, $rid, $eid, $step, $status, $err, $dur, $detail)
                """, null, ("$ts", DateTimeOffset.UtcNow.ToString("O")), ("$rid", requestId), ("$eid", externalId), ("$step", step),
                ("$status", status), ("$err", errorCode), ("$dur", durationMs), ("$detail", detail));
        }
    }

    public IReadOnlyList<(string Step, string Status, string? ErrorCode)> GetAudit(string externalId)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT step, status, error_code FROM audit_log WHERE external_id = $id ORDER BY id";
            cmd.Parameters.AddWithValue("$id", externalId);
            using var r = cmd.ExecuteReader();
            var list = new List<(string, string, string?)>();
            while (r.Read()) list.Add((r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2)));
            return list;
        }
    }

    private SubmissionRecord? Get(string externalId, SqliteTransaction? tx)
    {
        using var cmd = _conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT external_id, request_hash, status, error_code, wolvox_invoice_id, wolvox_invoice_no, created_at, updated_at
            FROM submissions WHERE external_id = $id
            """;
        cmd.Parameters.AddWithValue("$id", externalId);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        return new SubmissionRecord(
            r.GetString(0), r.GetString(1), Enum.Parse<InvoiceStatus>(r.GetString(2)),
            r.IsDBNull(3) ? null : r.GetString(3),
            r.IsDBNull(4) ? null : r.GetInt64(4),
            r.IsDBNull(5) ? null : r.GetString(5),
            DateTimeOffset.Parse(r.GetString(6)), DateTimeOffset.Parse(r.GetString(7)));
    }

    private void Exec(string sql, SqliteTransaction? tx = null, params (string Name, object? Value)[] args)
    {
        using var cmd = _conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    public void Dispose() => _conn.Dispose();
}
