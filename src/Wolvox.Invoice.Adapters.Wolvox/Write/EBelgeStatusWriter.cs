using FirebirdSql.Data.FirebirdClient;

namespace Wolvox.Invoice.Adapters.Wolvox.Write;

/// <summary>EDM'ye yüklenen/gönderilen faturanın WOLVOX'a yansıtılacak durumu.</summary>
public sealed record EBelgeSentStatus(
    string GibNumber,       // EDM'nin verdiği numara (PBA2026…)
    Guid Uuid,              // ETTN
    DateTime SentAt,        // EFATURA_GOND_TARIHI
    string Description,     // EFATURA_ACIKLAMA: taslak 'SUCCEED', gerçek gönderim 'PROCESSING' (geçmiş veri)
    int GibStatus);         // EFATURA_GIB_DURUM: taslak -100, gerçek gönderim 25 (geçmiş veri)

/// <summary>
/// Entegrasyonun WOLVOX'taki TEK güncelleme yolu: e-belge gönderim sonucunu faturaya yazar.
/// Alanlar WOLVOX'un kendi gönderiminde değiştirdikleriyle aynı (16039, docs/diff/wolvox-invoice-db-diff-10-earsiv-send.md):
///   FATURA: FATURA_NO = EFATURA_FATURANO = GİB no, FATURA_NO_ERP = eski no, EFATURA_DURUM 2, EBELGE 1, ENTEGRATOR 2 (EDM),
///           EFATURA_GUID, EFATURA_GOND_TARIHI, EFATURA_ACIKLAMA, EFATURA_GIB_DURUM
///   CARIHR (FTO_/FTK_) ve STOKHR (FT_): EVRAK_NO = GİB no. Yeni satır yok; DEGISTIREN/DEGISTIRME_TARIHI değişmez.
/// Koşullar aynı transaction içinde: fatura kilitlenir, EFATURA_DURUM=1, EFATURA_KULLAN=1, EFATURA_FATURANO boş,
/// FATURA_NO beklenen değer. Çağıran önce WriteGuard.Ensure çağırmalıdır.
/// </summary>
public sealed class EBelgeStatusWriter(WolvoxConnectionOptions target)
{
    private static readonly FbTransactionOptions WriteTx = new()
    {
        TransactionBehavior = FbTransactionBehavior.Write | FbTransactionBehavior.ReadCommitted
                              | FbTransactionBehavior.RecVersion | FbTransactionBehavior.Wait,
        WaitTimeout = TimeSpan.FromSeconds(10),
    };

    public sealed record Result(int Invoice, int CustomerMovements, int StockMovements, List<string> Warnings);

    public async Task<Result> MarkSentAsync(long invoiceId, string expectedErpNo, EBelgeSentStatus s, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(s.GibNumber)) throw new ArgumentException("GİB numarası boş.");
        var warnings = new List<string>();
        await using var conn = new FbConnection(target.ToConnectionString());
        await conn.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(WriteTx, ct);
        try
        {
            // 1) kilitle + ön koşullar
            await using (var sel = new FbCommand(
                "SELECT FATURA_NO, EFATURA_DURUM, EFATURA_KULLAN, EFATURA_FATURANO FROM FATURA WHERE BLKODU = @id WITH LOCK", conn, tx))
            {
                sel.Parameters.Add("@id", invoiceId);
                await using var r = await sel.ExecuteReaderAsync(ct);
                if (!await r.ReadAsync(ct)) throw new InvalidOperationException($"FATURA {invoiceId} yok.");
                var no = r.IsDBNull(0) ? "" : r.GetString(0).Trim();
                var durum = r.IsDBNull(1) ? 0 : Convert.ToInt32(r.GetValue(1));
                var kullan = r.IsDBNull(2) ? 0 : Convert.ToInt32(r.GetValue(2));
                var gibNo = r.IsDBNull(3) ? "" : r.GetString(3).Trim();
                if (no != expectedErpNo) throw new InvalidOperationException($"FATURA_NO beklenen '{expectedErpNo}', bulunan '{no}'.");
                if (durum != 1) throw new InvalidOperationException($"EFATURA_DURUM={durum}: fatura gönderilecek durumda değil.");
                if (kullan != 1) throw new InvalidOperationException("EFATURA_KULLAN=1 değil (e-belge kutusu işaretsiz).");
                if (gibNo.Length > 0) throw new InvalidOperationException($"Faturada zaten GİB numarası var: {gibNo}.");
            }

            // 2) FATURA
            int inv;
            await using (var up = new FbCommand("""
                UPDATE FATURA SET FATURA_NO_ERP = FATURA_NO, FATURA_NO = @no, EFATURA_FATURANO = @no,
                       EFATURA_DURUM = 2, EBELGE = 1, ENTEGRATOR = 2, EFATURA_GUID = @guid,
                       EFATURA_GOND_TARIHI = @t, EFATURA_ACIKLAMA = @acik, EFATURA_GIB_DURUM = @gib
                WHERE BLKODU = @id AND EFATURA_DURUM = 1
                """, conn, tx))
            {
                up.Parameters.Add("@no", s.GibNumber);
                up.Parameters.Add("@guid", s.Uuid.ToString().ToUpperInvariant());
                up.Parameters.Add("@t", s.SentAt);
                up.Parameters.Add("@acik", s.Description);
                up.Parameters.Add("@gib", s.GibStatus);
                up.Parameters.Add("@id", invoiceId);
                inv = await up.ExecuteNonQueryAsync(ct);
            }
            if (inv != 1) throw new InvalidOperationException($"FATURA güncellemesi {inv} satır etkiledi (1 bekleniyordu).");

            // 3) hareketlerin evrak numarası
            async Task<int> Evrak(string sql, params (string, object)[] ps)
            {
                await using var c = new FbCommand(sql, conn, tx);
                c.Parameters.Add("@no", s.GibNumber);
                foreach (var (n, v) in ps) c.Parameters.Add(n, v);
                return await c.ExecuteNonQueryAsync(ct);
            }
            var ch = await Evrak("UPDATE CARIHR SET EVRAK_NO = @no WHERE ENTEGRASYON IN (@o, @k) AND EVRAK_NO = @old",
                ("@o", $"FTO_{invoiceId}"), ("@k", $"FTK_{invoiceId}"), ("@old", expectedErpNo));
            var sh = await Evrak("UPDATE STOKHR SET EVRAK_NO = @no WHERE ENTEGRASYON = @f AND EVRAK_NO = @old",
                ("@f", $"FT_{invoiceId}"), ("@old", expectedErpNo));

            // KASAHR (kapalı fatura): WOLVOX'un gönderimde güncelleyip güncellemediği doğrulanmadı → dokunulmaz
            await using (var k = new FbCommand(
                "SELECT COUNT(*) FROM KASAHR WHERE BLCHKODU IN (SELECT BLKODU FROM CARIHR WHERE ENTEGRASYON = @k)", conn, tx))
            {
                k.Parameters.Add("@k", $"FTK_{invoiceId}");
                if (Convert.ToInt32(await k.ExecuteScalarAsync(ct)) > 0)
                    warnings.Add("Kapalı fatura: KASAHR.EVRAK_NO güncellenmedi (WOLVOX davranışı doğrulanmadı).");
            }

            await tx.CommitAsync(ct);
            return new Result(inv, ch, sh, warnings);
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None);
            throw;
        }
    }
}
