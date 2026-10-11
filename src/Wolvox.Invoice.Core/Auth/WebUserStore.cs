using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Wolvox.Invoice.Core.Auth;

public sealed record WebUser(
    long Id, string Username, string? DisplayName, string PasswordHash, string? TotpSecret, long TotpLastStep,
    bool Active, int FailedCount, DateTimeOffset? LockedUntil, string SecurityStamp, DateTimeOffset CreatedAt, DateTimeOffset? LastLoginAt);

public sealed record WebAuditEntry(DateTimeOffset At, string? Username, string Action, string Result, string? ExternalId, string? Detail);

/// <summary>
/// Web arayüzü kullanıcıları ve web işlem kaydı (git dışı SQLite, varsayılan data/web.db).
/// Giriş: şifre (PBKDF2) + iki adımlı kod (TOTP); 5 hatalı denemede hesap 15 dk kilitlenir.
/// Hata nedeni dışarıya söylenmez (kullanıcı adı / şifre / kod / kilit ayrımı yalnızca kayıtta).
/// </summary>
public sealed partial class WebUserStore : IDisposable
{
    public const int MaxFailures = 5;
    public static readonly TimeSpan LockDuration = TimeSpan.FromMinutes(15);

    private readonly SqliteConnection _conn;
    private readonly object _gate = new();

    [GeneratedRegex("^[A-Za-z0-9._-]{3,32}$")]
    private static partial Regex UsernamePattern();

    public WebUserStore(string connectionString)
    {
        _conn = new SqliteConnection(connectionString);
        _conn.Open();
        Exec("""
            PRAGMA journal_mode = WAL;
            CREATE TABLE IF NOT EXISTS users (
                id             INTEGER PRIMARY KEY AUTOINCREMENT,
                username       TEXT NOT NULL UNIQUE COLLATE NOCASE,
                display_name   TEXT,
                password_hash  TEXT NOT NULL,
                totp_secret    TEXT,
                totp_last_step INTEGER NOT NULL DEFAULT 0,
                active         INTEGER NOT NULL DEFAULT 1,
                failed_count   INTEGER NOT NULL DEFAULT 0,
                locked_until   TEXT,
                security_stamp TEXT NOT NULL,
                created_at     TEXT NOT NULL,
                last_login_at  TEXT
            );
            CREATE TABLE IF NOT EXISTS web_audit (
                id          INTEGER PRIMARY KEY AUTOINCREMENT,
                ts          TEXT NOT NULL,
                username    TEXT,
                action      TEXT NOT NULL,
                result      TEXT NOT NULL,
                external_id TEXT,
                ip          TEXT,
                detail      TEXT
            );
            CREATE INDEX IF NOT EXISTS ix_web_audit_action ON web_audit(action, id);
            """);
        // Geçiş: WhatsApp numarası (PHP Kolay Fatura girişinde tek kullanımlık kod bu numaraya gider; PHP de aynı sütunu ekler)
        if (!HasColumn("users", "whatsapp_phone")) Exec("ALTER TABLE users ADD COLUMN whatsapp_phone TEXT");
        // Geçiş: e-posta adresi (PHP Kolay Fatura girişinde kod e-postayla da gidebilir; PHP de aynı sütunu ekler)
        if (!HasColumn("users", "email")) Exec("ALTER TABLE users ADD COLUMN email TEXT");
        // Geçiş: çok şirketli çalışma — işlem kaydı hangi şirket için (eski kayıtlar null = varsayılan şirket)
        if (!HasColumn("web_audit", "company")) Exec("ALTER TABLE web_audit ADD COLUMN company TEXT");
    }

    /// <summary>Geçerli e-posta adresini küçük harfe çevirir; geçersizse null. PHP Mailer::normalizeEmail ile uyumlu.</summary>
    public static string? NormalizeEmail(string raw)
    {
        var e = raw.Trim().ToLowerInvariant();
        if (e.Length is 0 or > 254 || e.Any(c => char.IsWhiteSpace(c) || c is '<' or '>' or '"')) return null;
        var at = e.IndexOf('@');
        if (at <= 0 || at != e.LastIndexOf('@')) return null;
        var domain = e[(at + 1)..];
        return domain.Contains('.') && !domain.StartsWith('.') && !domain.EndsWith('.') && !domain.Contains("..")
               && System.Net.Mail.MailAddress.TryCreate(e, out var m) && m.Address == e ? e : null;
    }

    /// <summary>Ekranda gösterim: e***h@p***s.com.tr (PHP Mailer::mask ile aynı).</summary>
    public static string MaskEmail(string email)
    {
        var at = email.IndexOf('@');
        if (at < 0) return email;
        string M(string s) => s.Length == 0 ? "" : s.Length <= 2 ? s[0] + "*" : s[0] + "***" + s[^1];
        var domain = email[(at + 1)..];
        var dot = domain.IndexOf('.');
        return M(email[..at]) + "@" + (dot < 0 ? M(domain) : M(domain[..dot]) + domain[dot..]);
    }

    /// <summary>E-posta adresini tanımlar (null: kaldırır). Bekleyen tek kullanımlık kod (PHP login_otps) silinir.</summary>
    public void SetEmail(string username, string? email)
    {
        string? normalized = null;
        if (email is not null && (normalized = NormalizeEmail(email)) is null)
            throw new ArgumentException("E-posta adresi geçersiz (ör. ad.soyad@firma.com).");
        Update(username, "email = $v", normalized);
        lock (_gate)
            if (HasTable("login_otps")) Exec("DELETE FROM login_otps WHERE user_id = (SELECT id FROM users WHERE username = $u)", ("$u", username));
    }

    public string? Email(string username)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT email FROM users WHERE username = $u";
            cmd.Parameters.AddWithValue("$u", username);
            return cmd.ExecuteScalar() as string;
        }
    }

    private bool HasColumn(string table, string column)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info({table})";
        using var r = cmd.ExecuteReader();
        while (r.Read()) if (string.Equals(r.GetString(1), column, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>
    /// Numarayı WhatsApp sağlayıcısının biçimine çevirir: yalnızca rakam, ülke koduyla (TR: 905xxxxxxxxx).
    /// "0532 …", "532 …", "+90 532 …", "0090 532 …" kabul edilir; geçersizse null. PHP WhatsApp::normalizePhone ile aynı.
    /// </summary>
    public static string? NormalizePhone(string raw)
    {
        var d = new string(raw.Where(char.IsAsciiDigit).ToArray());
        if (d.StartsWith("00", StringComparison.Ordinal)) d = d[2..];
        if (d.Length == 11 && d[0] == '0') d = "9" + d;
        else if (d.Length == 10 && d[0] == '5') d = "90" + d;
        if (d.StartsWith("90", StringComparison.Ordinal) && d.Length != 12) return null;
        return d.Length is >= 10 and <= 15 && d[0] != '0' ? d : null;
    }

    public static string MaskPhone(string phone) =>
        "+" + phone[..2] + " " + string.Join(' ', new string('*', Math.Max(0, phone.Length - 4)).Chunk(3).Select(c => new string(c))) + " " + phone[^2..];

    /// <summary>WhatsApp numarasını tanımlar (null: kaldırır). Bekleyen WhatsApp kodu (PHP login_otps) silinir.</summary>
    public void SetWhatsappPhone(string username, string? phone)
    {
        string? normalized = null;
        if (phone is not null && (normalized = NormalizePhone(phone)) is null)
            throw new ArgumentException("Telefon numarası geçersiz (ör. 0532 123 45 67 ya da 905321234567).");
        Update(username, "whatsapp_phone = $v", normalized);
        lock (_gate)
            if (HasTable("login_otps")) Exec("DELETE FROM login_otps WHERE user_id = (SELECT id FROM users WHERE username = $u)", ("$u", username));
    }

    public string? WhatsappPhone(string username)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT whatsapp_phone FROM users WHERE username = $u";
            cmd.Parameters.AddWithValue("$u", username);
            return cmd.ExecuteScalar() as string;
        }
    }

    private bool HasTable(string table)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $n";
        cmd.Parameters.AddWithValue("$n", table);
        return cmd.ExecuteScalar() is not null;
    }

    public static WebUserStore OpenFile(string path)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        return new WebUserStore(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
    }

    public static WebUserStore OpenInMemory() => new("Data Source=:memory:");

    public static string? UsernameProblem(string username) =>
        UsernamePattern().IsMatch(username) ? null : "Kullanıcı adı 3-32 karakter: harf, rakam, . _ -";

    public WebUser Create(string username, string? displayName, string password, string? totpSecret)
    {
        if (UsernameProblem(username) is { } u) throw new ArgumentException(u);
        if (PasswordHasher.Weakness(password, username) is { } w) throw new ArgumentException(w);
        lock (_gate)
        {
            if (FindUnlocked(username) is not null) throw new InvalidOperationException($"'{username}' zaten var.");
            Exec("""
                INSERT INTO users (username, display_name, password_hash, totp_secret, security_stamp, created_at)
                VALUES ($u, $d, $p, $t, $s, $c)
                """, ("$u", username), ("$d", displayName), ("$p", PasswordHasher.Hash(password)), ("$t", totpSecret),
                ("$s", Guid.NewGuid().ToString("N")), ("$c", Now()));
            return FindUnlocked(username)!;
        }
    }

    public WebUser? Find(string username) { lock (_gate) return FindUnlocked(username); }

    public WebUser? FindById(long id)
    {
        lock (_gate) return Query("SELECT * FROM users WHERE id = $i", ("$i", id)).FirstOrDefault();
    }

    public IReadOnlyList<WebUser> List() { lock (_gate) return Query("SELECT * FROM users ORDER BY username"); }

    public void SetPassword(string username, string password)
    {
        if (PasswordHasher.Weakness(password, username) is { } w) throw new ArgumentException(w);
        Update(username, "password_hash = $v, failed_count = 0, locked_until = NULL", PasswordHasher.Hash(password));
    }

    public void SetActive(string username, bool active) => Update(username, "active = $v", active ? 1 : 0);

    /// <summary>İki adımlı doğrulama anahtarını değiştirir (null: kaldırır).</summary>
    public void SetTotp(string username, string? secret) => Update(username, "totp_secret = $v, totp_last_step = 0", secret);

    public void Unlock(string username) => Update(username, "failed_count = 0, locked_until = NULL", null);

    /// <summary>Şifre + (gerekiyorsa) kod doğrulaması. Dönen kullanıcı yalnızca başarıda; neden <paramref name="reason"/>'da (yalnızca kayıt için).</summary>
    public WebUser? Login(string username, string password, string? code, bool requireTotp, DateTimeOffset now, out string reason)
    {
        lock (_gate)
        {
            var user = UsernameProblem(username) is null ? FindUnlocked(username) : null;
            if (user is null)
            {
                PasswordHasher.Verify(password, PasswordHasher.Dummy.Value);
                reason = "NO_USER";
                return null;
            }
            if (!user.Active) { PasswordHasher.Verify(password, PasswordHasher.Dummy.Value); reason = "INACTIVE"; return null; }
            if (user.LockedUntil is { } until && until > now) { PasswordHasher.Verify(password, PasswordHasher.Dummy.Value); reason = "LOCKED"; return null; }

            var passwordOk = PasswordHasher.Verify(password, user.PasswordHash);
            long? step = null;
            var codeOk = !requireTotp
                         || (user.TotpSecret is { } secret && (step = Totp.Verify(secret, code, now, user.TotpLastStep)) is not null);
            if (!passwordOk || !codeOk)
            {
                reason = !passwordOk ? "BAD_PASSWORD" : user.TotpSecret is null ? "NO_TOTP" : "BAD_CODE";
                var failures = user.FailedCount + 1;
                if (failures >= MaxFailures)
                    Exec("UPDATE users SET failed_count = 0, locked_until = $l WHERE id = $i", null, ("$l", (now + LockDuration).ToString("O")), ("$i", user.Id));
                else
                    Exec("UPDATE users SET failed_count = $f WHERE id = $i", null, ("$f", failures), ("$i", user.Id));
                if (failures >= MaxFailures) reason += "+LOCKED";
                return null;
            }

            Exec("UPDATE users SET failed_count = 0, locked_until = NULL, last_login_at = $n, totp_last_step = $s WHERE id = $i", null,
                ("$n", now.ToString("O")), ("$s", step ?? user.TotpLastStep), ("$i", user.Id));
            reason = "OK";
            return FindUnlocked(username);
        }
    }

    public void Audit(string? username, string action, string result, string? externalId = null, string? ip = null, string? detail = null)
    {
        lock (_gate)
            Exec("INSERT INTO web_audit (ts, username, action, result, external_id, ip, detail, company) VALUES ($t, $u, $a, $r, $e, $ip, $d, $c)", null,
                ("$t", Now()), ("$u", username), ("$a", action), ("$r", result), ("$e", externalId), ("$ip", ip), ("$d", detail),
                ("$c", Wolvox.Invoice.Core.Config.CompanyAmbient.Current));
    }

    public IReadOnlyList<WebAuditEntry> Recent(string action, int limit)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT ts, username, action, result, external_id, detail FROM web_audit WHERE action = $a ORDER BY id DESC LIMIT $l";
            cmd.Parameters.AddWithValue("$a", action);
            cmd.Parameters.AddWithValue("$l", limit);
            using var r = cmd.ExecuteReader();
            var list = new List<WebAuditEntry>();
            while (r.Read())
                list.Add(new WebAuditEntry(DateTimeOffset.Parse(r.GetString(0)), r.IsDBNull(1) ? null : r.GetString(1), r.GetString(2),
                    r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5)));
            return list;
        }
    }

    /// <summary>
    /// Her kayıt için verilen sonuçlardan birini taşıyan en son denetim satırı (ör. faturayı kim, ne zaman kesti).
    /// </summary>
    public IReadOnlyDictionary<string, WebAuditEntry> LatestByExternalId(string action, IReadOnlyCollection<string> externalIds, IReadOnlyCollection<string> results)
    {
        var map = new Dictionary<string, WebAuditEntry>(StringComparer.Ordinal);
        if (externalIds.Count == 0 || results.Count == 0) return map;
        lock (_gate)
        {
            foreach (var chunk in externalIds.Distinct().Chunk(400))
            {
                using var cmd = _conn.CreateCommand();
                var ids = chunk.Select((_, i) => "$e" + i).ToArray();
                var res = results.Select((_, i) => "$r" + i).ToArray();
                cmd.CommandText = $"""
                    SELECT ts, username, action, result, external_id, detail FROM web_audit
                    WHERE action = $a AND external_id IN ({string.Join(", ", ids)}) AND result IN ({string.Join(", ", res)})
                    ORDER BY id
                    """;
                cmd.Parameters.AddWithValue("$a", action);
                for (var i = 0; i < chunk.Length; i++) cmd.Parameters.AddWithValue(ids[i], chunk[i]);
                var k = 0;
                foreach (var r in results) cmd.Parameters.AddWithValue(res[k++], r);
                using var rd = cmd.ExecuteReader();
                while (rd.Read())   // artan id: sonuncusu kalır
                    map[rd.GetString(4)] = new WebAuditEntry(DateTimeOffset.Parse(rd.GetString(0)), rd.IsDBNull(1) ? null : rd.GetString(1),
                        rd.GetString(2), rd.GetString(3), rd.GetString(4), rd.IsDBNull(5) ? null : rd.GetString(5));
            }
        }
        return map;
    }

    // ---- iç ----

    /// <summary>Her güvenlik değişikliğinde damga yenilenir: açık oturumlar bir sonraki istekte düşer.</summary>
    private void Update(string username, string set, object? value)
    {
        lock (_gate)
        {
            var user = FindUnlocked(username) ?? throw new InvalidOperationException($"'{username}' bulunamadı.");
            Exec($"UPDATE users SET {set}, security_stamp = $s WHERE id = $i", null,
                ("$v", value), ("$s", Guid.NewGuid().ToString("N")), ("$i", user.Id));
        }
    }

    private WebUser? FindUnlocked(string username) =>
        Query("SELECT * FROM users WHERE username = $u", ("$u", username)).FirstOrDefault();

    private List<WebUser> Query(string sql, params (string Name, object? Value)[] args)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        using var r = cmd.ExecuteReader();
        var list = new List<WebUser>();
        string? S(string c) => r.IsDBNull(r.GetOrdinal(c)) ? null : r.GetString(r.GetOrdinal(c));
        while (r.Read())
            list.Add(new WebUser(
                r.GetInt64(r.GetOrdinal("id")), S("username")!, S("display_name"), S("password_hash")!, S("totp_secret"),
                r.GetInt64(r.GetOrdinal("totp_last_step")), r.GetInt64(r.GetOrdinal("active")) == 1, r.GetInt32(r.GetOrdinal("failed_count")),
                S("locked_until") is { } l ? DateTimeOffset.Parse(l) : null, S("security_stamp")!, DateTimeOffset.Parse(S("created_at")!),
                S("last_login_at") is { } ll ? DateTimeOffset.Parse(ll) : null));
        return list;
    }

    private void Exec(string sql, params (string Name, object? Value)[] args) => Exec(sql, null, args);

    private void Exec(string sql, SqliteTransaction? tx, params (string Name, object? Value)[] args)
    {
        using var cmd = _conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    private static string Now() => DateTimeOffset.Now.ToString("O");

    public void Dispose() => _conn.Dispose();
}
