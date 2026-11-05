using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Wolvox.Invoice.Core.Idempotency;

/// <summary>Şirket profilinin metin alanları (belge çıktısındaki firma bloğu). Boş alan çıktıda hiç gösterilmez.</summary>
public sealed record CompanyProfileFields(
    string? TradeName, string? Address, string? Phone, string? Email, string? Website, string? TaxOffice, string? TaxNumber, string? Mersis,
    string? BankInfo, string? PaymentTerms, string? DeliveryTerms, string? ValidityTerms);

/// <summary>Kayıtlı şirket profili (logo ayrı okunur: <see cref="SubmissionStore.GetCompanyLogo"/>).</summary>
public sealed record CompanyProfile(CompanyProfileFields Fields, bool HasLogo, DateTimeOffset UpdatedAt, string UpdatedBy);

public sealed record CompanyLogo(byte[] Data, string ContentType, DateTimeOffset UpdatedAt);

/// <summary>
/// Şirket profili ve logosu (Ayarlar → Şirket bilgileri; teklif / sipariş PDF'i bunu kullanır). Şirket başına SQLite'ta tek satır (depo şirkete özel).
/// Logo PNG / JPEG olarak BLOB saklanır (yedeğe dahil: <c>data\</c>). Hiç kayıt yoksa <see cref="GetCompanyProfile"/> null döner (çağıran EDM satıcı bilgisinden önerir).
/// </summary>
public sealed partial class SubmissionStore
{
    private void InitCompanyProfile()
    {
        Exec("""
            CREATE TABLE IF NOT EXISTS company_profile (
                id              INTEGER PRIMARY KEY CHECK (id = 1),
                trade_name      TEXT,
                address         TEXT,
                phone           TEXT,
                email           TEXT,
                website         TEXT,
                tax_office      TEXT,
                tax_number      TEXT,
                mersis          TEXT,
                bank_info       TEXT,
                payment_terms   TEXT,
                delivery_terms  TEXT,
                validity_terms  TEXT,
                logo            BLOB,
                logo_type       TEXT,
                logo_updated_at TEXT,
                updated_at      TEXT NOT NULL,
                updated_by      TEXT NOT NULL
            );
            """);
    }

    private static string? NullIfBlank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    /// <summary>Kayıtlı profil; hiç kaydedilmemişse null.</summary>
    public CompanyProfile? GetCompanyProfile()
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                SELECT trade_name, address, phone, email, website, tax_office, tax_number, mersis, bank_info, payment_terms, delivery_terms, validity_terms,
                       logo IS NOT NULL, updated_at, updated_by
                FROM company_profile WHERE id = 1
                """;
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return null;
            string? S(int i) => r.IsDBNull(i) ? null : r.GetString(i);
            return new CompanyProfile(new CompanyProfileFields(S(0), S(1), S(2), S(3), S(4), S(5), S(6), S(7), S(8), S(9), S(10), S(11)),
                r.GetInt64(12) != 0, DateTimeOffset.Parse(r.GetString(13), CultureInfo.InvariantCulture), r.GetString(14));
        }
    }

    /// <summary>Metin alanlarını yazar (logo korunur). Boş / boşluk alanlar NULL kaydedilir.</summary>
    public void SaveCompanyProfile(CompanyProfileFields f, string user)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO company_profile(id, trade_name, address, phone, email, website, tax_office, tax_number, mersis, bank_info, payment_terms, delivery_terms, validity_terms, updated_at, updated_by)
                VALUES (1, $tn, $ad, $ph, $em, $wb, $to, $tx, $ms, $bk, $pt, $dt, $vt, $t, $u)
                ON CONFLICT(id) DO UPDATE SET trade_name = $tn, address = $ad, phone = $ph, email = $em, website = $wb, tax_office = $to, tax_number = $tx, mersis = $ms,
                    bank_info = $bk, payment_terms = $pt, delivery_terms = $dt, validity_terms = $vt, updated_at = $t, updated_by = $u
                """;
            cmd.Parameters.AddWithValue("$tn", (object?)NullIfBlank(f.TradeName) ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$ad", (object?)NullIfBlank(f.Address) ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$ph", (object?)NullIfBlank(f.Phone) ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$em", (object?)NullIfBlank(f.Email) ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$wb", (object?)NullIfBlank(f.Website) ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$to", (object?)NullIfBlank(f.TaxOffice) ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$tx", (object?)NullIfBlank(f.TaxNumber) ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$ms", (object?)NullIfBlank(f.Mersis) ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$bk", (object?)NullIfBlank(f.BankInfo) ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$pt", (object?)NullIfBlank(f.PaymentTerms) ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$dt", (object?)NullIfBlank(f.DeliveryTerms) ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$vt", (object?)NullIfBlank(f.ValidityTerms) ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$t", DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$u", user);
            cmd.ExecuteNonQuery();
        }
    }

    public CompanyLogo? GetCompanyLogo()
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT logo, logo_type, logo_updated_at FROM company_profile WHERE id = 1 AND logo IS NOT NULL";
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return null;
            return new CompanyLogo((byte[])r["logo"], r.GetString(1), DateTimeOffset.Parse(r.GetString(2), CultureInfo.InvariantCulture));
        }
    }

    /// <summary>Logoyu yazar (profil satırı yoksa açılır; metin alanları boş kalır).</summary>
    public void SetCompanyLogo(byte[] data, string contentType, string user)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO company_profile(id, logo, logo_type, logo_updated_at, updated_at, updated_by) VALUES (1, $l, $ty, $t, $t, $u)
                ON CONFLICT(id) DO UPDATE SET logo = $l, logo_type = $ty, logo_updated_at = $t, updated_at = $t, updated_by = $u
                """;
            cmd.Parameters.AddWithValue("$l", data);
            cmd.Parameters.AddWithValue("$ty", contentType);
            cmd.Parameters.AddWithValue("$t", DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$u", user);
            cmd.ExecuteNonQuery();
        }
    }

    public bool ClearCompanyLogo(string user)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "UPDATE company_profile SET logo = NULL, logo_type = NULL, logo_updated_at = NULL, updated_at = $t, updated_by = $u WHERE id = 1 AND logo IS NOT NULL";
            cmd.Parameters.AddWithValue("$t", DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$u", user);
            return cmd.ExecuteNonQuery() == 1;
        }
    }
}
