using Wolvox.Invoice.Core.Partner;

namespace Wolvox.Invoice.Adapters.Wolvox;

/// <summary>CARI tablosunun tamamı (pasif ve silinmiş işaretliler dahil), salt okunur işlemde tek sorgu. Panel eşitlemesi için.</summary>
public sealed class CustomerSnapshotReader(WolvoxReadOnlyDb db)
{
    private const string Sql =
        "SELECT BLKODU, CARIKODU, TICARI_UNVANI, ADI, SOYADI, VERGI_NO, TC_KIMLIK_NO, AKTIF, SILINDI FROM CARI ORDER BY BLKODU";

    public Task<IReadOnlyList<CariRow>> ReadAllAsync(CancellationToken ct = default) =>
        db.QueryAsync<IReadOnlyList<CariRow>>(Sql, null, async r =>
        {
            var list = new List<CariRow>();
            while (await r.ReadAsync(ct))
                list.Add(CariContract.Row(r.GetInt64(0), WolvoxReadOnlyDb.GetString(r, 1), WolvoxReadOnlyDb.GetString(r, 2),
                    WolvoxReadOnlyDb.GetString(r, 3), WolvoxReadOnlyDb.GetString(r, 4), WolvoxReadOnlyDb.GetString(r, 5),
                    WolvoxReadOnlyDb.GetString(r, 6), (WolvoxReadOnlyDb.GetInt(r, 7) ?? 1) == 1, (WolvoxReadOnlyDb.GetInt(r, 8) ?? 0) == 1));
            return list;
        }, ct);
}
