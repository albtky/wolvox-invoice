using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Wolvox.Invoice.Core.Idempotency;

/// <summary>Şirketin mali müşavir (GİB e-belge) bilgisi; depoya şifreli parola dahil tek satır olarak yazılır (şirket başına ayrı depo).</summary>
public sealed record AccountantRecord(
    string Vkn, string FullName, string Phone, string Email, string GibUser, string? GibPasswordEncrypted,
    bool OtherIntegrator, bool EArsiv, bool ESmm, bool EMm, bool EOkc, DateTimeOffset UpdatedAt, string UpdatedBy);

public sealed partial class SubmissionStore
{
    private void InitAccountant() => Exec("""
        CREATE TABLE IF NOT EXISTS accountant_settings (
            id                  INTEGER PRIMARY KEY CHECK (id = 1),
            vkn                 TEXT NOT NULL,
            full_name           TEXT NOT NULL,
            phone               TEXT NOT NULL,
            email               TEXT NOT NULL,
            gib_user            TEXT NOT NULL,
            gib_password_enc    TEXT,
            opt_other_integr    INTEGER NOT NULL,
            opt_earsiv          INTEGER NOT NULL,
            opt_esmm            INTEGER NOT NULL,
            opt_emm             INTEGER NOT NULL,
            opt_eokc            INTEGER NOT NULL,
            updated_at          TEXT NOT NULL,
            updated_by          TEXT NOT NULL
        );
        """);

    public AccountantRecord? GetAccountant()
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                SELECT vkn, full_name, phone, email, gib_user, gib_password_enc,
                       opt_other_integr, opt_earsiv, opt_esmm, opt_emm, opt_eokc, updated_at, updated_by
                FROM accountant_settings WHERE id = 1
                """;
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return null;
            return new AccountantRecord(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4),
                r.IsDBNull(5) ? null : r.GetString(5),
                r.GetInt32(6) == 1, r.GetInt32(7) == 1, r.GetInt32(8) == 1, r.GetInt32(9) == 1, r.GetInt32(10) == 1,
                DateTimeOffset.Parse(r.GetString(11), CultureInfo.InvariantCulture), r.GetString(12));
        }
    }

    public void SaveAccountant(AccountantRecord a)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO accountant_settings (id, vkn, full_name, phone, email, gib_user, gib_password_enc,
                    opt_other_integr, opt_earsiv, opt_esmm, opt_emm, opt_eokc, updated_at, updated_by)
                VALUES (1, $vkn, $name, $phone, $email, $user, $pw, $o1, $o2, $o3, $o4, $o5, $at, $by)
                ON CONFLICT(id) DO UPDATE SET vkn = $vkn, full_name = $name, phone = $phone, email = $email, gib_user = $user,
                    gib_password_enc = $pw, opt_other_integr = $o1, opt_earsiv = $o2, opt_esmm = $o3, opt_emm = $o4, opt_eokc = $o5,
                    updated_at = $at, updated_by = $by
                """;
            cmd.Parameters.AddWithValue("$vkn", a.Vkn);
            cmd.Parameters.AddWithValue("$name", a.FullName);
            cmd.Parameters.AddWithValue("$phone", a.Phone);
            cmd.Parameters.AddWithValue("$email", a.Email);
            cmd.Parameters.AddWithValue("$user", a.GibUser);
            cmd.Parameters.AddWithValue("$pw", (object?)a.GibPasswordEncrypted ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$o1", a.OtherIntegrator ? 1 : 0);
            cmd.Parameters.AddWithValue("$o2", a.EArsiv ? 1 : 0);
            cmd.Parameters.AddWithValue("$o3", a.ESmm ? 1 : 0);
            cmd.Parameters.AddWithValue("$o4", a.EMm ? 1 : 0);
            cmd.Parameters.AddWithValue("$o5", a.EOkc ? 1 : 0);
            cmd.Parameters.AddWithValue("$at", a.UpdatedAt.ToString("o", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$by", a.UpdatedBy);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Mali müşavir kaydını siler (parola dahil).</summary>
    public void DeleteAccountant()
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "DELETE FROM accountant_settings WHERE id = 1";
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Anahtar dosyasının konumu: depo dosyasının yanındaki <c>keys\secret.key</c> (bellek içi depoda null → süreç ömrü anahtar).</summary>
    public string? SecretKeyPath
    {
        get
        {
            var ds = _conn.DataSource;
            if (string.IsNullOrWhiteSpace(ds) || ds.Contains(":memory:", StringComparison.OrdinalIgnoreCase)) return null;
            return Path.Combine(Path.GetDirectoryName(Path.GetFullPath(ds))!, "keys", "secret.key");
        }
    }
}
