using FirebirdSql.Data.FirebirdClient;
using static Wolvox.Invoice.Adapters.Wolvox.WolvoxReadOnlyDb;

namespace Wolvox.Invoice.Adapters.Wolvox.Write;

/// <summary>Cari kartının aktiflik durumu ve silinmemiş cari hareketlerinden TL borç / alacak toplamı.</summary>
public sealed record CustomerStatus(long Id, string Code, string Name, int? Active, DateTime? PassiveSince, decimal Debit, decimal Credit)
{
    /// <summary>Pozitif: cari borçlu; negatif: alacaklı.</summary>
    public decimal Balance => Math.Round(Debit - Credit, 2, MidpointRounding.AwayFromZero);
}

/// <summary>
/// Mevcut cari kartını pasife alma / yeniden aktife alma (kullanıcı kararı 2026-11-28: Cari listesinde "Pasife al"). Kart SİLİNMEZ.
///
/// Yazılan alanlar, WOLVOX'un daha önce pasife aldığı kartlardan okunarak belirlendi (001 ve 007, salt okunur, 28.11.2026):
/// pasif kartlarda AKTIF=0, PASIFLIK_TARIHI dolu (001: 28'in 26'sı), DEGISTIREN ve DEGISTIRME_TARIHI dolu; yeniden aktife alınmış
/// kartlarda PASIFLIK_TARIHI duruyor. Tetikleyici / prosedür bu alanları kullanmıyor (WEBENTTRG_CARI güncellemeyi WEBENT'e yazar).
/// Bakiyesi olan pasif kartlar da var: bakiye engel değil, uyarı.
///
/// DOĞRULANMAMIŞ: tek bir pasife alma işleminin önce / sonra referans farkı alınmadı. İlk gerçek yazım küçük bir kartta, kullanıcı
/// onayıyla yapılır ve WOLVOX'ta kontrol edilir. Çağıran önce <see cref="WriteGuard.Ensure"/> + WOLVOX_ALLOW_CUSTOMER_PASSIVE doğrular.
/// </summary>
public sealed class CustomerStatusUpdater(WolvoxReadOnlyDb db)
{
    private static readonly FbTransactionOptions WriteTx = new()
    {
        TransactionBehavior = FbTransactionBehavior.Write | FbTransactionBehavior.ReadCommitted
                              | FbTransactionBehavior.RecVersion | FbTransactionBehavior.Wait,
        WaitTimeout = TimeSpan.FromSeconds(10),
    };

    /// <summary>İstenen duruma geçilemiyorsa gerekçe. AKTIF boş ya da 1 = aktif, 0 = pasif; başka değerlere dokunulmaz.</summary>
    public static string? Refusal(int? current, bool makeActive) => current switch
    {
        null or 1 => makeActive ? "Cari kartı zaten aktif." : null,
        0 => makeActive ? null : "Cari kartı zaten pasif.",
        _ => $"Cari kartı WOLVOX'ta farklı bir durumda (AKTIF={current}); WOLVOX'tan değiştirin.",
    };

    /// <summary>Yazılan tek komut; yeniden aktife alırken pasiflik tarihi WOLVOX'taki gibi korunur.</summary>
    public static string UpdateSql(bool makeActive) => makeActive
        ? "UPDATE CARI SET AKTIF = 1, DEGISTIREN = @u, DEGISTIRME_TARIHI = @t WHERE BLKODU = @id"
        : "UPDATE CARI SET AKTIF = 0, PASIFLIK_TARIHI = @t, DEGISTIREN = @u, DEGISTIRME_TARIHI = @t WHERE BLKODU = @id";

    public async Task<CustomerStatus?> ReadAsync(long id, CancellationToken ct = default)
    {
        var card = await db.QueryAsync("""
            SELECT TRIM(CARIKODU), TRIM(TICARI_UNVANI), TRIM(ADI), TRIM(SOYADI), AKTIF, PASIFLIK_TARIHI
            FROM CARI WHERE BLKODU = @id AND COALESCE(SILINDI, 0) = 0
            """, p => p.Add("@id", id), async r =>
        {
            if (!await r.ReadAsync(ct)) return null;
            var trade = GetString(r, 1)?.Trim();
            var name = !string.IsNullOrEmpty(trade) ? trade
                : string.Join(' ', new[] { GetString(r, 2), GetString(r, 3) }.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!.Trim()));
            return new CustomerStatus(id, GetString(r, 0)?.Trim() ?? "", name, GetInt(r, 4), r.IsDBNull(5) ? null : r.GetDateTime(5), 0m, 0m);
        }, ct);
        if (card is null) return null;
        var (debit, credit) = await db.QueryAsync(
            "SELECT SUM(COALESCE(KPB_BTUT, 0)), SUM(COALESCE(KPB_ATUT, 0)) FROM CARIHR WHERE BLCRKODU = @id AND COALESCE(SILINDI, 0) = 0",
            p => p.Add("@id", id), async r => await r.ReadAsync(ct)
                ? (GetDecimalFromDouble(r, 0) ?? 0m, GetDecimalFromDouble(r, 1) ?? 0m) : (0m, 0m), ct);
        return card with { Debit = debit, Credit = credit };
    }

    /// <summary>Tek transaction: kartı kilitle, durumu yeniden denetle, tek satır güncelle, commit.</summary>
    public async Task ApplyAsync(long id, bool makeActive, string user, DateTime now, CancellationToken ct = default)
    {
        await using var conn = new FbConnection(db.Options.ToConnectionString());
        await conn.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(WriteTx, ct);
        try
        {
            await using (var sel = new FbCommand("SELECT AKTIF FROM CARI WHERE BLKODU = @id AND COALESCE(SILINDI, 0) = 0 WITH LOCK", conn, tx))
            {
                sel.Parameters.Add("@id", id);
                await using var r = await sel.ExecuteReaderAsync(ct);
                if (!await r.ReadAsync(ct)) throw new CustomerChangedException("Cari kartı bulunamadı.");
                if (Refusal(GetInt(r, 0), makeActive) is { } refusal) throw new CustomerChangedException(refusal);
            }
            await using (var up = new FbCommand(UpdateSql(makeActive), conn, tx))
            {
                up.Parameters.Add("@u", user.Length <= 20 ? user : user[..20]);
                up.Parameters.Add("@t", now);
                up.Parameters.Add("@id", id);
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
    }
}
