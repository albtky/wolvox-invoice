using System.Globalization;
using System.Text.RegularExpressions;
using FirebirdSql.Data.FirebirdClient;
using static Wolvox.Invoice.Adapters.Wolvox.WolvoxReadOnlyDb;

namespace Wolvox.Invoice.Adapters.Wolvox.Write;

/// <summary>Düzenlenecek mevcut cari kartı (yalnızca düzenlenebilen alanlar). TradeName doluysa firma kartı (ünvan), boşsa kişi kartı (ad + soyad).</summary>
public sealed record ExistingCustomer(long Id, string Code, string? TradeName, string? FirstName, string? LastName, string? TaxOffice,
    string? Address, string? City, string? District, string? Phone, string? Email, bool Active)
{
    public bool IsCompany => !string.IsNullOrWhiteSpace(TradeName);
}

/// <summary>İstenen değerler (form): boş metin = alanı boşalt. Firma kartında yalnızca <see cref="TradeName"/>, kişi kartında yalnızca ad/soyad dikkate alınır.</summary>
public sealed record CustomerEdit(string? TradeName, string? FirstName, string? LastName, string? TaxOffice, string? Address, string? City,
    string? District, string? Phone, string? Email);

public sealed record CustomerColumnChange(string Column, string? Old, string? New)
{
    public string Describe() => $"CARI.{Column}: {(Old is null ? "∅" : Old)} → {(New is null ? "∅" : New)}";
}

public sealed record CustomerUpdatePlan(ExistingCustomer Before, IReadOnlyList<CustomerColumnChange> Changes, List<string> Errors, List<string> Warnings)
{
    public bool HasChanges => Changes.Count > 0;
}

public sealed record CustomerUpdateOutcome(IReadOnlyList<string> Applied, IReadOnlyList<string> Issues, string? VerificationError)
{
    public bool VerifiedClean => VerificationError is null && Issues.Count == 0;
}

/// <summary>Kart değişikliği sırasında başka bir yerden değiştirilmiş (iyimser kilit): yazılmadı, kart yeniden okunmalı.</summary>
public sealed class CustomerChangedException(string message) : Exception(message);

/// <summary>
/// Mevcut WOLVOX cari kartında SINIRLI düzenleme (kullanıcı kararı 2026-11-05: Cari listesinden kart düzeltme, her şirkette).
/// Düzenlenebilenler: ünvan (firma) ya da ad + soyad (kişi), vergi dairesi, adres, il, ilçe, telefon, e-posta. Kod, VKN/TCKN, döviz, e-belge türü,
/// bakiye, iskonto, muhasebe kodları ve aktiflik DEĞİŞMEZ (faturaları ve cari bakiyeyi etkilerler).
/// Tek transaction: kart kilitlenir, okunan değerlerin planın "önceki" değerleriyle aynı olduğu doğrulanır (değilse <see cref="CustomerChangedException"/>),
/// her UPDATE'in tek satır etkilediği denetlenir, sonra kart geri okunur. <c>DEGISTIREN</c> / <c>DEGISTIRME_TARIHI</c> yazılır (stok düzenlemesindeki gibi).
///
/// DOĞRULANMAMIŞ: WOLVOX'un kendi cari düzenlemesinden alınmış referans fark (compare-golden) yoktur; WEBENTTRG_CARI tetikleyicisi güncellemeyi
/// WEBENT_LOG_TABLE'a yazar. İlk gerçek yazım yedekle ve kullanıcı onayıyla, küçük bir kartta denenir.
/// Çağıran önce <see cref="WriteGuard.Ensure"/> + WOLVOX_ALLOW_CUSTOMER_UPDATE izinlerini doğrulamalıdır.
/// </summary>
public sealed partial class CustomerCardUpdater(WolvoxReadOnlyDb db)
{
    private static readonly FbTransactionOptions WriteTx = new()
    {
        TransactionBehavior = FbTransactionBehavior.Write | FbTransactionBehavior.ReadCommitted
                              | FbTransactionBehavior.RecVersion | FbTransactionBehavior.Wait,
        WaitTimeout = TimeSpan.FromSeconds(10),
    };

    /// <summary>Yazılmasına izin verilen CARI kolonları (SQL'e yalnızca bunlar girer) ve en çok karakter sayıları (docs/schema).</summary>
    private static readonly Dictionary<string, int> Columns = new(StringComparer.Ordinal)
    {
        ["TICARI_UNVANI"] = 250, ["ADI"] = 50, ["SOYADI"] = 50, ["VERGI_DAIRESI"] = 250, ["ADRESI_1"] = 250,
        ["ILI_1"] = 25, ["ILCESI_1"] = 25, ["TEL1"] = 20, ["E_MAIL"] = 60,
    };

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"^[^@\s]+@[^@\s]+\.[^@\s]+$")]
    private static partial Regex EmailPattern();

    private static string? Norm(string? s)
    {
        var t = Spaces().Replace((s ?? "").Trim(), " ");
        return t.Length == 0 ? null : t;
    }

    public async Task<ExistingCustomer?> ReadAsync(long id, CancellationToken ct = default) =>
        await db.QueryAsync("""
            SELECT BLKODU, TRIM(CARIKODU), TRIM(TICARI_UNVANI), TRIM(ADI), TRIM(SOYADI), TRIM(VERGI_DAIRESI), TRIM(ADRESI_1), TRIM(ILI_1), TRIM(ILCESI_1),
                   TRIM(TEL1), TRIM(E_MAIL), AKTIF
            FROM CARI WHERE BLKODU = @id AND COALESCE(SILINDI, 0) = 0
            """, p => p.Add("@id", id), async r =>
        {
            if (!await r.ReadAsync(ct)) return null;
            return new ExistingCustomer(Convert.ToInt64(r.GetValue(0)), GetString(r, 1) ?? "", Norm(GetString(r, 2)), Norm(GetString(r, 3)), Norm(GetString(r, 4)),
                Norm(GetString(r, 5)), Norm(GetString(r, 6)), Norm(GetString(r, 7)), Norm(GetString(r, 8)), Norm(GetString(r, 9)), Norm(GetString(r, 10)),
                (GetInt(r, 11) ?? 1) == 1);
        }, ct);

    /// <summary>Saf plan: mevcut kart + istenen değerler → değişen kolonlar ve hatalar.</summary>
    public static CustomerUpdatePlan Plan(ExistingCustomer before, CustomerEdit want)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        var changes = new List<CustomerColumnChange>();
        if (!before.Active) warnings.Add("Cari kartı WOLVOX'ta pasif (AKTIF=0).");

        void Field(string column, string? oldValue, string? raw, bool required = false, string? label = null)
        {
            var now = Norm(raw);
            label ??= column;
            if (required && now is null) { errors.Add($"{label} boş bırakılamaz."); return; }
            if (now is not null && now.Length > Columns[column]) { errors.Add($"{label} en fazla {Columns[column]} karakter olabilir."); return; }
            if (!string.Equals(now, oldValue, StringComparison.Ordinal)) changes.Add(new CustomerColumnChange(column, oldValue, now));
        }

        if (before.IsCompany) Field("TICARI_UNVANI", before.TradeName, want.TradeName, required: true, label: "Ünvan");
        else
        {
            Field("ADI", before.FirstName, want.FirstName, required: true, label: "Ad");
            Field("SOYADI", before.LastName, want.LastName, label: "Soyad");
        }
        Field("VERGI_DAIRESI", before.TaxOffice, want.TaxOffice, label: "Vergi dairesi");
        Field("ADRESI_1", before.Address, want.Address, label: "Adres");
        Field("ILI_1", before.City, want.City, label: "İl");
        Field("ILCESI_1", before.District, want.District, label: "İlçe");

        var phone = Norm(want.Phone);
        if (phone is not null && !phone.All(c => char.IsDigit(c) || " +()-".Contains(c))) errors.Add("Telefon yalnızca rakam, boşluk ve + ( ) - içerebilir.");
        else Field("TEL1", before.Phone, phone, label: "Telefon");

        var email = Norm(want.Email);
        if (email is not null && !EmailPattern().IsMatch(email)) errors.Add("E-posta adresi geçerli değil.");
        else Field("E_MAIL", before.Email, email, label: "E-posta");

        if (changes.Any(c => c.Column is "TICARI_UNVANI" or "ADI" or "SOYADI"))
            warnings.Add("Ünvan / ad değişikliği bu cariye bundan sonra kesilecek belgelerde (ve gönderim anındaki e-belgede) görünür; kesilmiş belgeler değişmez.");
        return new CustomerUpdatePlan(before, changes, errors, warnings);
    }

    private static string? ColumnValue(ExistingCustomer c, string column) => column switch
    {
        "TICARI_UNVANI" => c.TradeName, "ADI" => c.FirstName, "SOYADI" => c.LastName, "VERGI_DAIRESI" => c.TaxOffice, "ADRESI_1" => c.Address,
        "ILI_1" => c.City, "ILCESI_1" => c.District, "TEL1" => c.Phone, "E_MAIL" => c.Email, _ => null,
    };

    /// <summary>Planı tek transaction'da uygular (kilitle → önceki değerleri doğrula → UPDATE → tek satır denetimi → commit) ve kartı geri okur.</summary>
    public async Task<CustomerUpdateOutcome> ApplyAsync(CustomerUpdatePlan plan, string user, DateTime now, CancellationToken ct = default)
    {
        if (plan.Errors.Count > 0) throw new InvalidOperationException("Plan hatalı; yazılamaz.");
        if (!plan.HasChanges) throw new InvalidOperationException("Değişiklik yok.");
        foreach (var c in plan.Changes)
            if (!Columns.ContainsKey(c.Column)) throw new InvalidOperationException($"İzinsiz kolon: {c.Column}");
        var id = plan.Before.Id;

        await using var conn = new FbConnection(db.Options.ToConnectionString());
        await conn.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(WriteTx, ct);
        try
        {
            // 1) kilitle + kart aynı mı (iyimser kilit): değişecek kolonların şimdiki değeri planın "önceki" değeriyle aynı olmalı
            var cols = string.Join(", ", plan.Changes.Select(c => $"TRIM({c.Column})"));
            await using (var sel = new FbCommand($"SELECT {cols} FROM CARI WHERE BLKODU = @id AND COALESCE(SILINDI, 0) = 0 WITH LOCK", conn, tx))
            {
                sel.Parameters.Add("@id", id);
                await using var r = await sel.ExecuteReaderAsync(ct);
                if (!await r.ReadAsync(ct)) throw new InvalidOperationException($"CARI {id} yok.");
                for (var i = 0; i < plan.Changes.Count; i++)
                    if (Norm(GetString(r, i)) != plan.Changes[i].Old)
                        throw new CustomerChangedException("Cari kartı başka bir yerde değiştirilmiş; kartı yeniden açıp tekrar deneyin.");
            }

            // 2) CARI
            await using (var up = new FbCommand { Connection = conn, Transaction = tx })
            {
                var sets = new List<string>();
                foreach (var c in plan.Changes)
                {
                    var p = $"@p{sets.Count}";
                    sets.Add($"{c.Column} = {p}");
                    up.Parameters.Add(p, (object?)c.New ?? DBNull.Value);
                }
                sets.Add("DEGISTIREN = @u"); up.Parameters.Add("@u", user.Length <= 20 ? user : user[..20]);
                sets.Add("DEGISTIRME_TARIHI = @t"); up.Parameters.Add("@t", now);
                up.Parameters.Add("@id", id);
                up.CommandText = $"UPDATE CARI SET {string.Join(", ", sets)} WHERE BLKODU = @id";
                var n = await up.ExecuteNonQueryAsync(ct);
                if (n != 1) throw new InvalidOperationException($"CARI güncellemesi {n} satır etkiledi (1 bekleniyordu).");
            }
            await tx.CommitAsync(ct);
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None);
            throw;
        }

        // 3) geri okuma: yazılan değerler kartta aynen duruyor mu
        var applied = plan.Changes.Select(c => c.Describe()).ToList();
        try
        {
            var after = await ReadAsync(id, CancellationToken.None);
            if (after is null) return new CustomerUpdateOutcome(applied, [], "Kart geri okunamadı.");
            var issues = plan.Changes
                .Where(c => !string.Equals(ColumnValue(after, c.Column), c.New, StringComparison.Ordinal))
                .Select(c => $"CARI.{c.Column}: plan {c.New ?? "∅"}, WOLVOX {ColumnValue(after, c.Column) ?? "∅"}").ToList();
            return new CustomerUpdateOutcome(applied, issues, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new CustomerUpdateOutcome(applied, [], $"{ex.GetType().Name}: {ex.Message.Split('\n')[0]}");
        }
    }
}
