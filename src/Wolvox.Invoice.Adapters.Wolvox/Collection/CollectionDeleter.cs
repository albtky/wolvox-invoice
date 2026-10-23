using FirebirdSql.Data.FirebirdClient;

namespace Wolvox.Invoice.Adapters.Wolvox.Collection;

/// <summary>
/// Kolay Fatura'dan işlenmiş bir tahsilat/tediyeyi WOLVOX'un kendi silme biçimiyle siler: CARIHR ve bağlı KASAHR satırında
/// <c>SILINDI = 1</c>, DEGISTIREN, DEGISTIRME_TARIHI (001'de 15, 007'de 5 gerçek silinmiş kayıtta aynı; fiziksel silme yok, docs/collection-payment-module.md §4).
/// Tek transaction; satırlar kilitlenir ve beklenen değerlerle (evrak no, cari, tür, tutar, kasa satırı sayısı) doğrulanır, hiçbiri tutmazsa dokunulmaz.
/// Çağıran önce <see cref="Write.WriteGuard.Ensure"/> çağırmalıdır.
/// </summary>
public sealed class CollectionDeleter(WolvoxConnectionOptions target)
{
    private static readonly FbTransactionOptions WriteTx = new()
    {
        TransactionBehavior = FbTransactionBehavior.Write | FbTransactionBehavior.ReadCommitted
                              | FbTransactionBehavior.RecVersion | FbTransactionBehavior.Wait,
        WaitTimeout = TimeSpan.FromSeconds(10),
    };

    public enum Outcome { Deleted, AlreadyDeletedInWolvox }

    public async Task<Outcome> DeleteAsync(long carihrId, string expectedEvrakNo, long expectedCustomerId, CollectionKind kind, decimal expectedAmountTl,
        string user, DateTime now, CancellationToken ct = default)
    {
        await using var conn = new FbConnection(target.ToConnectionString());
        await conn.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(WriteTx, ct);
        try
        {
            string evrak; long customer; int turu, silindi; double atut, btut; string? entegrasyon;
            await using (var sel = new FbCommand(
                "SELECT EVRAK_NO, BLCRKODU, ISLEM_TURU, COALESCE(SILINDI, 0), COALESCE(KPB_ATUT, 0), COALESCE(KPB_BTUT, 0), ENTEGRASYON FROM CARIHR WHERE BLKODU = @id WITH LOCK", conn, tx))
            {
                sel.Parameters.Add("@id", carihrId);
                await using var r = await sel.ExecuteReaderAsync(ct);
                if (!await r.ReadAsync(ct)) throw new InvalidOperationException($"CARIHR {carihrId} yok (WOLVOX'ta fiziksel olarak silinmiş).");
                evrak = r.IsDBNull(0) ? "" : r.GetString(0).Trim();
                customer = r.IsDBNull(1) ? 0 : Convert.ToInt64(r.GetValue(1));
                turu = Convert.ToInt32(r.GetValue(2));
                silindi = Convert.ToInt32(r.GetValue(3));
                atut = Convert.ToDouble(r.GetValue(4));
                btut = Convert.ToDouble(r.GetValue(5));
                entegrasyon = r.IsDBNull(6) ? null : r.GetString(6).Trim();
            }
            if (evrak != expectedEvrakNo) throw new InvalidOperationException($"Evrak no beklenen '{expectedEvrakNo}', WOLVOX'ta '{evrak}'; silinmedi.");
            if (customer != expectedCustomerId) throw new InvalidOperationException("Hareketin carisi değişmiş; silinmedi.");
            if (turu != 3 || !string.IsNullOrEmpty(entegrasyon)) throw new InvalidOperationException("Bu kayıt bağımsız kasa hareketi değil (faturaya bağlı ya da başka tür); silinmedi.");
            var amount = (decimal)(kind == CollectionKind.Collection ? atut : btut);
            var other = (decimal)(kind == CollectionKind.Collection ? btut : atut);
            if (Math.Abs(amount - expectedAmountTl) > 0.005m || other != 0m) throw new InvalidOperationException("Hareket tutarı/yönü işlenen kayıtla uyuşmuyor (WOLVOX'ta değiştirilmiş olabilir); silinmedi.");
            if (silindi == 1) { await tx.RollbackAsync(ct); return Outcome.AlreadyDeletedInWolvox; }

            int kasaCount;
            await using (var cnt = new FbCommand("SELECT BLKODU FROM KASAHR WHERE BLCHKODU = @id AND COALESCE(SILINDI, 0) = 0 WITH LOCK", conn, tx))
            {
                cnt.Parameters.Add("@id", carihrId);
                kasaCount = 0;
                await using var kr = await cnt.ExecuteReaderAsync(ct);
                while (await kr.ReadAsync(ct)) kasaCount++;
            }
            if (kasaCount != 1) throw new InvalidOperationException($"Bağlı kasa hareketi sayısı {kasaCount} (1 bekleniyordu); silinmedi.");

            var nowSec = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, now.Second);
            await using (var up = new FbCommand("UPDATE CARIHR SET SILINDI = 1, DEGISTIREN = @u, DEGISTIRME_TARIHI = @t WHERE BLKODU = @id AND COALESCE(SILINDI, 0) = 0", conn, tx))
            {
                up.Parameters.Add("@u", user); up.Parameters.Add("@t", now); up.Parameters.Add("@id", carihrId);
                var n = await up.ExecuteNonQueryAsync(ct);
                if (n != 1) throw new InvalidOperationException($"CARIHR güncellemesi {n} satır etkiledi (1 bekleniyordu).");
            }
            await using (var up = new FbCommand("UPDATE KASAHR SET SILINDI = 1, DEGISTIREN = @u, DEGISTIRME_TARIHI = @t WHERE BLCHKODU = @id AND COALESCE(SILINDI, 0) = 0", conn, tx))
            {
                up.Parameters.Add("@u", user); up.Parameters.Add("@t", nowSec); up.Parameters.Add("@id", carihrId);
                var n = await up.ExecuteNonQueryAsync(ct);
                if (n != 1) throw new InvalidOperationException($"KASAHR güncellemesi {n} satır etkiledi (1 bekleniyordu).");
            }
            await tx.CommitAsync(ct);
            return Outcome.Deleted;
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None);
            throw;
        }
    }
}
