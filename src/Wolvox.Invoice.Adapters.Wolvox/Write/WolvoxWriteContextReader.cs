using FirebirdSql.Data.FirebirdClient;
using Wolvox.Invoice.Core.Partner;
using static Wolvox.Invoice.Adapters.Wolvox.WolvoxReadOnlyDb;

namespace Wolvox.Invoice.Adapters.Wolvox.Write;

/// <summary>Plan için gereken ayar, sayaç, kur ve ana veri detaylarını READ ONLY transaction ile okur.</summary>
public sealed class WolvoxWriteContextReader(WolvoxReadOnlyDb db)
{
    /// <summary>
    /// Faturanın WOLVOX'taki şu anki numarası ve e-belge durumu (EFATURA_DURUM 1 gönderilecek, 2 gönderildi).
    /// Gönderilince EFATURA_GUID = ETTN, EFATURA_FATURANO = GİB no (16039).
    /// </summary>
    /// <param name="Deleted">FATURA.SILINDI = 1 (WOLVOX'ta silinmiş ama kayıt duruyor).</param>
    /// <param name="Cancelled">FATURA.IPTAL = 1 (WOLVOX'ta iptal).</param>
    public sealed record InvoiceState(string? InvoiceNo, int? EInvoiceStatus, string? EInvoiceGuid = null, string? EInvoiceNo = null,
        bool Deleted = false, bool Cancelled = false);

    /// <summary>
    /// Verilen faturaların WOLVOX'taki güncel hali (listede olmayan = WOLVOX'ta silinmiş). Fatura WOLVOX'tan gönderilince
    /// FATURA_NO EDM numarasına döner (16039), entegrasyon deposu bunu bilmez.
    /// </summary>
    public async Task<Dictionary<long, InvoiceState>> ReadInvoiceStatesAsync(IReadOnlyCollection<long> ids, CancellationToken ct = default)
    {
        var map = new Dictionary<long, InvoiceState>();
        foreach (var chunk in ids.Distinct().Chunk(200))
        {
            var names = chunk.Select((_, i) => "@b" + i).ToArray();
            await db.QueryAsync(
                $"SELECT BLKODU, FATURA_NO, EFATURA_DURUM, EFATURA_GUID, EFATURA_FATURANO, SILINDI, IPTAL FROM FATURA WHERE BLKODU IN ({string.Join(", ", names)})",
                p => { for (var i = 0; i < chunk.Length; i++) p.Add(names[i], chunk[i]); },
                async r =>
                {
                    while (await r.ReadAsync(ct))
                        map[Convert.ToInt64(r.GetValue(0))] = new InvoiceState(GetString(r, 1), GetInt(r, 2), GetString(r, 3), GetString(r, 4),
                            (GetInt(r, 5) ?? 0) == 1, (GetInt(r, 6) ?? 0) == 1);
                    return 0;
                }, ct);
        }
        return map;
    }

    /// <summary>Panel durum sorgusu için faturanın güncel hali: numara/e-belge alanları + tarih, ara toplam (KDV hariç) ve genel toplam.</summary>
    public sealed record InvoiceDetail(InvoiceState State, DateOnly? Date, decimal? NetTl, decimal? GrossTl);

    /// <summary>Verilen faturaların güncel hali (listede olmayan = WOLVOX'ta kalıcı silinmiş). Salt okunur.</summary>
    public async Task<Dictionary<long, InvoiceDetail>> ReadInvoiceDetailsAsync(IReadOnlyCollection<long> ids, CancellationToken ct = default)
    {
        var map = new Dictionary<long, InvoiceDetail>();
        foreach (var chunk in ids.Distinct().Chunk(200))
        {
            var names = chunk.Select((_, i) => "@b" + i).ToArray();
            await db.QueryAsync(
                "SELECT BLKODU, FATURA_NO, EFATURA_DURUM, EFATURA_GUID, EFATURA_FATURANO, SILINDI, IPTAL, TARIHI, TOPLAM_ARA_KPB, TOPLAM_GENEL_KPB " +
                $"FROM FATURA WHERE BLKODU IN ({string.Join(", ", names)})",
                p => { for (var i = 0; i < chunk.Length; i++) p.Add(names[i], chunk[i]); },
                async r =>
                {
                    while (await r.ReadAsync(ct))
                        map[Convert.ToInt64(r.GetValue(0))] = new InvoiceDetail(
                            new InvoiceState(GetString(r, 1), GetInt(r, 2), GetString(r, 3), GetString(r, 4),
                                (GetInt(r, 5) ?? 0) == 1, (GetInt(r, 6) ?? 0) == 1),
                            r.IsDBNull(7) ? null : DateOnly.FromDateTime(r.GetDateTime(7)),
                            GetDecimalFromDouble(r, 8), GetDecimalFromDouble(r, 9));
                    return 0;
                }, ct);
        }
        return map;
    }

    /// <summary>
    /// Verilen faturaların carilerine ait silinmemiş TÜM hareketler (ödeme durumu için). Anahtar fatura BLKODU; cari hareketi
    /// (FTO_) olmayan fatura sonuçta yer almaz. Salt okunur.
    /// </summary>
    public async Task<Dictionary<long, IReadOnlyList<CariMovement>>> ReadInvoiceLedgersAsync(IReadOnlyCollection<long> ids,
        CancellationToken ct = default)
    {
        var customerOf = new Dictionary<long, long>();
        foreach (var chunk in ids.Distinct().Chunk(200))
        {
            var names = chunk.Select((_, i) => "@f" + i).ToArray();
            await db.QueryAsync(
                $"SELECT ENTEGRASYON, BLCRKODU FROM CARIHR WHERE ENTEGRASYON IN ({string.Join(", ", names)}) AND COALESCE(SILINDI, 0) = 0",
                p => { for (var i = 0; i < chunk.Length; i++) p.Add(names[i], $"FTO_{chunk[i]}"); },
                async r =>
                {
                    while (await r.ReadAsync(ct))
                        if (!r.IsDBNull(1) && GetString(r, 0)?.Trim() is { Length: > 4 } link && long.TryParse(link[4..], out var invoice))
                            customerOf[invoice] = Convert.ToInt64(r.GetValue(1));
                    return 0;
                }, ct);
        }

        var ledgers = new Dictionary<long, List<CariMovement>>();
        foreach (var chunk in customerOf.Values.Distinct().Chunk(200))
        {
            var names = chunk.Select((_, i) => "@c" + i).ToArray();
            await db.QueryAsync(
                "SELECT BLCRKODU, BLKODU, TARIHI, ENTEGRASYON, KPB_BTUT, KPB_ATUT, DOVIZ_HES_ISLE, DOVIZ_BIRIMI, DVZ_BTUT, DVZ_ATUT " +
                $"FROM CARIHR WHERE BLCRKODU IN ({string.Join(", ", names)}) AND COALESCE(SILINDI, 0) = 0",
                p => { for (var i = 0; i < chunk.Length; i++) p.Add(names[i], chunk[i]); },
                async r =>
                {
                    while (await r.ReadAsync(ct))
                    {
                        var customer = Convert.ToInt64(r.GetValue(0));
                        if (!ledgers.TryGetValue(customer, out var list)) ledgers[customer] = list = new();
                        list.Add(new CariMovement(Convert.ToInt64(r.GetValue(1)), r.IsDBNull(2) ? DateTime.MinValue : r.GetDateTime(2),
                            GetString(r, 3)?.Trim(), GetDecimalFromDouble(r, 4) ?? 0, GetDecimalFromDouble(r, 5) ?? 0,
                            // DOVIZ_HES_ISLE = 1: döviz hesabı; diğer her hareket TL hesabında (KPBDVZ bunu belirlemiyor)
                            GetInt(r, 6) == 1 ? GetString(r, 7)?.Trim() ?? "" : null,
                            GetDecimalFromDouble(r, 8) ?? 0, GetDecimalFromDouble(r, 9) ?? 0));
                    }
                    return 0;
                }, ct);
        }

        return customerOf.Where(c => ledgers.ContainsKey(c.Value))
            .ToDictionary(c => c.Key, c => (IReadOnlyList<CariMovement>)ledgers[c.Value]);
    }

    /// <summary>WOLVOX'ta numarası verilen alış faturası (Gelen Faturalar listesinde "WOLVOX'ta var"): BLKODU, numara, cari VKN/TCKN.</summary>
    public sealed record PurchaseByNumber(long Id, string InvoiceNo, string? TaxNumber, string? TcNumber);

    /// <summary>
    /// Silinmemiş alış faturaları (FATURA_DURUMU 5) içinde FATURA_NO'su verilen numaralardan biri olanlar. Elle yapıştırılan numaranın
    /// başındaki/sonundaki sekme ve boşluk yok sayılır (15475: numara sekmeyle başlıyor). Cari VKN/TCKN eşleşmesi çağıranda.
    /// </summary>
    public async Task<List<PurchaseByNumber>> ReadPurchasesByNumbersAsync(IReadOnlyCollection<string> numbers, CancellationToken ct = default)
    {
        var list = new List<PurchaseByNumber>();
        foreach (var chunk in numbers.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()).Distinct().Chunk(200))
        {
            var names = chunk.Select((_, i) => "@n" + i).ToArray();
            await db.QueryAsync($"""
                SELECT F.BLKODU, TRIM(REPLACE(F.FATURA_NO, ASCII_CHAR(9), '')), C.VERGI_NO, C.TC_KIMLIK_NO
                FROM FATURA F LEFT JOIN CARI C ON C.BLKODU = F.BLCRKODU
                WHERE F.FATURA_DURUMU = 5 AND COALESCE(F.SILINDI, 0) = 0
                  AND TRIM(REPLACE(F.FATURA_NO, ASCII_CHAR(9), '')) IN ({string.Join(", ", names)})
                """, p => { for (var i = 0; i < chunk.Length; i++) p.Add(names[i], chunk[i]); }, async r =>
            {
                while (await r.ReadAsync(ct))
                    list.Add(new PurchaseByNumber(r.GetInt64(0), GetString(r, 1)?.Trim() ?? "", NullIfEmpty(GetString(r, 2)?.Trim()), NullIfEmpty(GetString(r, 3)?.Trim())));
                return 0;
            }, ct);
        }
        return list;
    }

    /// <summary>WOLVOX'taki bir alış faturası (FATURA_DURUMU 5), gelen e-faturanın mükerrer kontrolü için.</summary>
    public sealed record PurchaseInvoice(long Id, string? InvoiceNo, DateTime Date, long? CustomerId, decimal TotalTl, decimal? TotalFx,
        string? EInvoiceGuid, bool Cancelled);

    /// <summary>
    /// Gelen e-faturanın WOLVOX'ta zaten girilmiş olabileceği alış faturaları (silinmemiş, FATURA_DURUMU 5): aynı numara
    /// (FATURA_NO = tedarikçinin e-fatura no'su), aynı ETTN (EFATURA_GUID; WOLVOX'un kendi gelen fatura aktarımı) ya da aynı cari +
    /// aynı gün (16013: KBE…1056 WOLVOX'a AF numarasıyla tek özet satır girilmiş). Karar çağıranda (engel / uyarı).
    /// </summary>
    public Task<List<PurchaseInvoice>> ReadPurchaseCandidatesAsync(string supplierInvoiceNo, Guid? uuid, long supplierId, DateOnly date,
        CancellationToken ct = default) =>
        db.QueryAsync("""
            SELECT FIRST 50 BLKODU, FATURA_NO, TARIHI, BLCRKODU, TOPLAM_GENEL_KPB, TOPLAM_GENEL_DVZ, EFATURA_GUID, IPTAL
            FROM FATURA
            WHERE FATURA_DURUMU = 5 AND COALESCE(SILINDI, 0) = 0
              AND (FATURA_NO = @no OR EFATURA_GUID IN (@u1, @u2, @u3)
                   OR (BLCRKODU = @c AND TARIHI >= @d0 AND TARIHI < @d1))
            ORDER BY BLKODU DESC
            """, p =>
        {
            var u = uuid?.ToString().ToUpperInvariant() ?? "-";
            p.Add("@no", supplierInvoiceNo.Trim());
            p.Add("@u1", u);
            p.Add("@u2", u.ToLowerInvariant());
            p.Add("@u3", "{" + u + "}");
            p.Add("@c", supplierId);
            p.Add("@d0", date.ToDateTime(TimeOnly.MinValue));
            p.Add("@d1", date.AddDays(1).ToDateTime(TimeOnly.MinValue));
        }, async r =>
        {
            var list = new List<PurchaseInvoice>();
            while (await r.ReadAsync(ct))
                list.Add(new PurchaseInvoice(
                    r.GetInt64(0), GetString(r, 1)?.Trim(), r.GetDateTime(2), r.IsDBNull(3) ? null : Convert.ToInt64(r.GetValue(3)),
                    Math.Round(GetDecimalFromDouble(r, 4) ?? 0, 2, MidpointRounding.AwayFromZero),
                    GetDecimalFromDouble(r, 5) is { } fx ? Math.Round(fx, 2, MidpointRounding.AwayFromZero) : null,
                    NullIfEmpty(GetString(r, 6)?.Trim()), (GetInt(r, 7) ?? 0) == 1));
            return list;
        }, ct);

    /// <summary>WOLVOX'tan EDM'ye gönderilmiş (EFATURA_DURUM 2) bir fatura: Faturalar sayfasında "WOLVOX'tan gönderilenler".</summary>
    public sealed record SentInvoice(
        long Id, string? InvoiceNo, DateTime Date, string? CustomerCode, string? CustomerName,
        decimal TotalTl, decimal? TotalUsd, int? EInvoiceAccount, string? EInvoiceGuid, string? EInvoiceNo,
        DateTime? SentAt, string? RecordedBy, int? InvoiceKind, bool Cancelled);

    /// <summary>
    /// Fatura tarihi [from, to] aralığında WOLVOX'tan e-belgesi gönderilmiş, silinmemiş faturalar (yeniden eskiye, en fazla
    /// <paramref name="max"/>). FATURA.TARIHI indeksli (FT_TARIHI). Tutar TOPLAM_GENEL_KPB (TL, KDV dahil).
    /// </summary>
    public Task<List<SentInvoice>> ReadSentEInvoicesAsync(DateOnly from, DateOnly to, int max, CancellationToken ct = default) =>
        db.QueryAsync($"""
            SELECT FIRST {Math.Clamp(max, 1, 5000)} BLKODU, FATURA_NO, TARIHI, CARIKODU,
                   COALESCE(NULLIF(TRIM(TICARI_UNVANI), ''), TRIM(ADI_SOYADI)), TOPLAM_GENEL_KPB, TOPLAM_GENEL_DVZ, EFATURA_HESAP,
                   EFATURA_GUID, EFATURA_FATURANO, EFATURA_GOND_TARIHI, KAYDEDEN, FATURA_DURUMU, IPTAL
            FROM FATURA
            WHERE TARIHI >= @f AND TARIHI < @t AND EFATURA_DURUM = 2 AND COALESCE(SILINDI, 0) = 0
            ORDER BY TARIHI DESC, BLKODU DESC
            """, p => { p.Add("@f", from.ToDateTime(TimeOnly.MinValue)); p.Add("@t", to.AddDays(1).ToDateTime(TimeOnly.MinValue)); }, async r =>
        {
            var list = new List<SentInvoice>();
            while (await r.ReadAsync(ct))
                list.Add(new SentInvoice(
                    r.GetInt64(0), GetString(r, 1)?.Trim(), r.GetDateTime(2), GetString(r, 3)?.Trim(), NullIfEmpty(GetString(r, 4)?.Trim()),
                    Math.Round(GetDecimalFromDouble(r, 5) ?? 0, 2, MidpointRounding.AwayFromZero),
                    GetDecimalFromDouble(r, 6) is { } u ? Math.Round(u, 2, MidpointRounding.AwayFromZero) : null,
                    GetInt(r, 7), NullIfEmpty(GetString(r, 8)?.Trim()), NullIfEmpty(GetString(r, 9)?.Trim()),
                    r.IsDBNull(10) ? null : r.GetDateTime(10), NullIfEmpty(GetString(r, 11)?.Trim()), GetInt(r, 12), (GetInt(r, 13) ?? 0) == 1));
            return list;
        }, ct);

    /// <summary>
    /// WOLVOX'ta kesilmiş ama e-belgesi HENÜZ gönderilmemiş satış faturaları (EFATURA_DURUM 1, e-belge kutusu işaretli, resmi numara yok):
    /// Faturalar sayfasında "WOLVOX'ta kesilenler (gönderilmemiş)" ve "EDM'ye taslak gönder" için. Silinmiş/iptal edilmiş hariç.
    /// <see cref="SentInvoice.SentAt"/> hep null.
    /// </summary>
    public Task<List<SentInvoice>> ReadUnsentEInvoicesAsync(DateOnly from, DateOnly to, int max, CancellationToken ct = default) =>
        db.QueryAsync($"""
            SELECT FIRST {Math.Clamp(max, 1, 5000)} BLKODU, FATURA_NO, TARIHI, CARIKODU,
                   COALESCE(NULLIF(TRIM(TICARI_UNVANI), ''), TRIM(ADI_SOYADI)), TOPLAM_GENEL_KPB, TOPLAM_GENEL_DVZ, EFATURA_HESAP,
                   EFATURA_GUID, EFATURA_FATURANO, KAYDEDEN, EFATURA_TURU
            FROM FATURA
            WHERE TARIHI >= @f AND TARIHI < @t AND FATURA_TIPI = 1 AND FATURA_DURUMU = 1 AND EFATURA_DURUM = 1 AND EFATURA_KULLAN = 1
              AND COALESCE(SILINDI, 0) = 0 AND COALESCE(IPTAL, 0) = 0 AND COALESCE(TRIM(EFATURA_FATURANO), '') = ''
            ORDER BY TARIHI DESC, BLKODU DESC
            """, p => { p.Add("@f", from.ToDateTime(TimeOnly.MinValue)); p.Add("@t", to.AddDays(1).ToDateTime(TimeOnly.MinValue)); }, async r =>
        {
            var list = new List<SentInvoice>();
            while (await r.ReadAsync(ct))
                list.Add(new SentInvoice(
                    r.GetInt64(0), GetString(r, 1)?.Trim(), r.GetDateTime(2), GetString(r, 3)?.Trim(), NullIfEmpty(GetString(r, 4)?.Trim()),
                    Math.Round(GetDecimalFromDouble(r, 5) ?? 0, 2, MidpointRounding.AwayFromZero),
                    GetDecimalFromDouble(r, 6) is { } u ? Math.Round(u, 2, MidpointRounding.AwayFromZero) : null,
                    GetInt(r, 7), NullIfEmpty(GetString(r, 8)?.Trim()), NullIfEmpty(GetString(r, 9)?.Trim()),
                    null, NullIfEmpty(GetString(r, 10)?.Trim()), GetInt(r, 11), false));
            return list;
        }, ct);

    public async Task<WolvoxSettings> ReadSettingsAsync(CancellationToken ct = default)
    {
        var s = await db.QueryAsync("""
            SELECT FIRST 1 SF_KDV_ORANI, DEPO_ADI, FT_CARIHRK_ISLE, FT_STOKHRK_ISLE, SF_KPBDVZ_CR,
                   SF_OTO_ACIKLAMA, SF_OTO_ACIKLAMA_ADET, PARA_HASSASIYETI, DOVIZ_HASSASIYET, STOK_FIYAT_HASSASIYETI,
                   SF_KDV_DURUMU, BONUS_KULLAN
            FROM AYAR
            """, null, async r =>
        {
            if (!await r.ReadAsync(ct)) throw new InvalidOperationException("AYAR satırı yok.");
            return new WolvoxSettings(
                GetDecimalFromDouble(r, 0) ?? 20m,
                GetString(r, 1),
                (GetInt(r, 2) ?? 1) == 1,
                (GetInt(r, 3) ?? 1) == 1,
                GetInt(r, 4) ?? 1,
                (GetInt(r, 5) ?? 0) == 1,
                GetInt(r, 6) ?? 10,
                GetInt(r, 7) ?? 2,
                GetInt(r, 8) ?? 4,
                GetInt(r, 9) ?? 3,
                VatStatus: GetInt(r, 10) ?? 0,
                UseBonus: (GetInt(r, 11) ?? 0) == 1);
        }, ct);
        var rounding = await db.QueryAsync("SELECT FIRST 1 FATURA_HAREKET_FIYAT_YUVARLA FROM EFATURA_AYAR", null,
            async r => await r.ReadAsync(ct) && (GetInt(r, 0) ?? 0) == 1, ct);
        var purchase = await db.QueryAsync("SELECT FIRST 1 AF_KDV_ORANI, AF_OTO_ACIKLAMA, AF_OTO_ACIKLAMA_ADET, AF_KPBDVZ_CR, AF_OTO_ACIKLAMA_BSL, AF_KDV_DURUMU FROM AYAR", null,
            async r => await r.ReadAsync(ct)
                ? new PurchaseSettings(GetDecimalFromDouble(r, 0) ?? 20m, (GetInt(r, 1) ?? 0) == 1, GetInt(r, 2) ?? 10, GetInt(r, 3) ?? 0, (GetInt(r, 4) ?? 0) == 1,
                    GetInt(r, 5) ?? 0)
                : null, ct);
        return s with { EBelgePriceRounding = rounding, Purchase = purchase };
    }

    public Task<InvoiceCounter> ReadCounterAsync(long counterId, CancellationToken ct = default) =>
        db.QueryAsync("""
            SELECT BLKODU, SAYACTIPI, BASAMAK_SAYISI, BASINA_EKLE, SONUNA_EKLE, FATURA_SERI
            FROM FATURAFISSAYAC WHERE BLKODU = @id
            """, p => p.Add("@id", counterId), async r =>
        {
            if (!await r.ReadAsync(ct)) throw new InvalidOperationException($"FATURAFISSAYAC {counterId} bulunamadı.");
            return new InvoiceCounter(r.GetInt64(0), GetString(r, 1) ?? "", GetInt(r, 2) ?? 0,
                GetString(r, 3), GetString(r, 4), GetString(r, 5));
        }, ct);

    /// <summary>Verilen anda geçerli son kur (DOVIZ_HAREKET, TARIHI &lt;= an).</summary>
    public Task<ExchangeRate?> ReadRateAsync(string symbol, DateTime at, CancellationToken ct = default) =>
        db.QueryAsync("""
            SELECT FIRST 1 DOVIZ_BIRIMI, ALIS_FIYATI, SATIS_FIYATI, TARIHI
            FROM DOVIZ_HAREKET WHERE DOVIZ_BIRIMI = @s AND TARIHI <= @t
            ORDER BY TARIHI DESC, BLKODU DESC
            """, p => { p.Add("@s", symbol); p.Add("@t", at); }, async r =>
        {
            if (!await r.ReadAsync(ct)) return (ExchangeRate?)null;
            return new ExchangeRate(GetString(r, 0) ?? symbol,
                GetDecimalFromDouble(r, 1) ?? 0, GetDecimalFromDouble(r, 2) ?? 0, r.GetDateTime(3));
        }, ct);

    /// <summary>
    /// Kur geçmişi (en yeni önce, TARIHI &lt;= an) ve ileri tarihli kayıtlar. Kur denetimi için: WOLVOX döviz kartındaki eski
    /// kuru fatura kaydında DOVIZ_HAREKET'e yeniden yazıyor (production 2026-10: 49,02'den sonra 45,2714; 2027 tarihli kayıtlar).
    /// </summary>
    public async Task<(List<ExchangeRate> History, int FutureCount, DateTime? FirstFuture)> ReadRateHistoryAsync(
        string symbol, DateTime at, int take = 30, CancellationToken ct = default)
    {
        var history = await db.QueryAsync($"""
            SELECT FIRST {take} DOVIZ_BIRIMI, ALIS_FIYATI, SATIS_FIYATI, TARIHI
            FROM DOVIZ_HAREKET WHERE DOVIZ_BIRIMI = @s AND TARIHI <= @t
            ORDER BY TARIHI DESC, BLKODU DESC
            """, p => { p.Add("@s", symbol); p.Add("@t", at); }, async r =>
        {
            var list = new List<ExchangeRate>();
            while (await r.ReadAsync(ct))
                list.Add(new ExchangeRate(GetString(r, 0) ?? symbol, GetDecimalFromDouble(r, 1) ?? 0, GetDecimalFromDouble(r, 2) ?? 0, r.GetDateTime(3)));
            return list;
        }, ct);
        var (count, first) = await db.QueryAsync(
            "SELECT COUNT(*), MIN(TARIHI) FROM DOVIZ_HAREKET WHERE DOVIZ_BIRIMI = @s AND TARIHI > @t",
            p => { p.Add("@s", symbol); p.Add("@t", at); }, async r =>
            {
                if (!await r.ReadAsync(ct)) return (0, (DateTime?)null);
                return (GetInt(r, 0) ?? 0, r.IsDBNull(1) ? (DateTime?)null : r.GetDateTime(1));
            }, ct);
        return (history, count, first);
    }

    /// <summary>Döviz kartındaki semboller (DOVIZ.DOVIZ_SIMGESI, BLKODU sırasıyla): e-belge DVZ_KUR notu için.</summary>
    public Task<List<string>> ReadCurrencySymbolsAsync(CancellationToken ct = default) =>
        db.QueryAsync("SELECT DOVIZ_SIMGESI FROM DOVIZ ORDER BY BLKODU", null, async r =>
        {
            var list = new List<string>();
            while (await r.ReadAsync(ct)) if (GetString(r, 0)?.Trim() is { Length: > 0 } s) list.Add(s);
            return list;
        }, ct);

    /// <summary>VKN/TCKN'lerden biri GİB e-Fatura mükellef listesinde (EFATURA_FIRMA, indeks EFTFRM_VERGINO) var mı.</summary>
    public async Task<bool> IsInEInvoiceRegistryAsync(IEnumerable<string?> taxIds, CancellationToken ct = default)
    {
        foreach (var id in taxIds.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t!.Trim()).Distinct())
        {
            var found = await db.QueryAsync("SELECT FIRST 1 1 FROM EFATURA_FIRMA WHERE VERGI_NO = @v",
                p => p.Add("@v", id), async r => await r.ReadAsync(ct), ct);
            if (found) return true;
        }
        return false;
    }

    public Task<CustomerDetails> ReadCustomerAsync(long id, CancellationToken ct = default) =>
        db.QueryAsync("""
            SELECT BLKODU, CARIKODU, TICARI_UNVANI, ADI, SOYADI, VERGI_NO, TC_KIMLIK_NO, VERGI_DAIRESI,
                   TEL1, ADRESI_1, ILI_1, ILCESI_1, ULKESI_1, E_MAIL,
                   DOVIZ_KULLAN, DOVIZ_BIRIMI, STOK_FIYATI,
                   EFATURA_KULLAN, EFATURA_SENARYO, EFATURA_GONDTIPI, EFATURA_HESAP, KAMU_KURUMU
            FROM CARI WHERE BLKODU = @id
            """, p => p.Add("@id", id), async r =>
        {
            if (!await r.ReadAsync(ct)) throw new InvalidOperationException($"CARI {id} bulunamadı.");
            return new CustomerDetails(
                r.GetInt64(0), GetString(r, 1) ?? "", GetString(r, 2), GetString(r, 3), GetString(r, 4),
                NullIfEmpty(GetString(r, 5)), NullIfEmpty(GetString(r, 6)), GetString(r, 7),
                GetString(r, 8), GetString(r, 9), GetString(r, 10), GetString(r, 11), GetString(r, 12), GetString(r, 13),
                (GetInt(r, 14) ?? 0) == 1, GetString(r, 15), GetInt(r, 16),
                GetInt(r, 17), GetInt(r, 18), GetInt(r, 19), GetInt(r, 20), (GetInt(r, 21) ?? 0) == 1);
        }, ct);

    /// <summary>
    /// KAMU alıcı kurumu (BuyerCustomerParty): harcama birimi VKN'sinin cari kartı — ad, CARI.ILCESI_1, CARI.ILI_1
    /// (PBE2026000000419: faturada "İzmit", kartta ve UBL'de "İZMİT"). Aynı VKN'de birden çok kart varsa faturanın carisi.
    /// </summary>
    public Task<(string Name, string? District, string? City)> ReadSpendingUnitAsync(string taxNumber, long invoiceCustomerId,
        CancellationToken ct = default) =>
        db.QueryAsync("SELECT BLKODU, TICARI_UNVANI, ILCESI_1, ILI_1 FROM CARI WHERE VERGI_NO = @v", p => p.Add("@v", taxNumber), async r =>
        {
            var rows = new List<(long Id, string? Name, string? District, string? City)>();
            while (await r.ReadAsync(ct))
                rows.Add((r.GetInt64(0), NullIfEmpty(GetString(r, 1)?.Trim()), NullIfEmpty(GetString(r, 2)?.Trim()), NullIfEmpty(GetString(r, 3)?.Trim())));
            var pick = rows.Where(x => x.Id == invoiceCustomerId).Concat(rows.Count == 1 ? rows : []).FirstOrDefault();
            if (pick == default)
                throw new InvalidOperationException(rows.Count == 0
                    ? "KAMU faturası: harcama birimi VKN'sine ait cari kartı yok."
                    : $"KAMU faturası: harcama birimi VKN'sinde {rows.Count} cari kartı var; alıcı kurum seçilemedi.");
            return (pick.Name ?? throw new InvalidOperationException($"KAMU faturası: harcama birimi carisinin (CARI {pick.Id}) ticari unvanı boş."),
                pick.District, pick.City);
        }, ct);

    public async Task<IReadOnlyDictionary<string, StockDetails>> ReadStocksAsync(IReadOnlyCollection<string> codes, CancellationToken ct = default)
    {
        var result = new Dictionary<string, StockDetails>(StringComparer.Ordinal);
        foreach (var batch in codes.Distinct(StringComparer.Ordinal).Chunk(200))
        {
            var names = batch.Select((_, i) => $"@c{i}").ToArray();
            await db.QueryAsync(
                $"SELECT BLKODU, STOKKODU, STOK_ADI, BIRIMI, DEPO_ADI, DOVIZ_KULLAN, DOVIZ_BIRIMI, BIRIMLER, BARKODU FROM STOK WHERE STOKKODU IN ({string.Join(", ", names)})",
                p => { for (var i = 0; i < batch.Length; i++) p.Add(names[i], batch[i]); }, async r =>
                {
                    while (await r.ReadAsync(ct))
                    {
                        var code = GetString(r, 1) ?? "";
                        var units = r.IsDBNull(7) ? null
                            : r.GetValue(7) is byte[] b ? System.Text.Encoding.GetEncoding(1254).GetString(b) : r.GetValue(7).ToString();
                        result[code] = new StockDetails(r.GetInt64(0), code, GetString(r, 2) ?? "", GetString(r, 3),
                            GetString(r, 4), (GetInt(r, 5) ?? 0) == 1, GetString(r, 6), units, NullIfEmpty(GetString(r, 8)?.Trim()));
                    }
                    return 0;
                }, ct);
        }
        return result;
    }

    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;
}

/// <summary>WOLVOX'un kendi kaydettiği bir faturanın tüm ilgili satırlarını okur (referans karşılaştırması için).</summary>
public sealed class GoldenInvoiceReader(WolvoxReadOnlyDb db)
{
    public sealed record GoldenInvoice(long Id, Dictionary<string, List<Dictionary<string, object?>>> Tables);

    public async Task<GoldenInvoice> ReadAsync(long faturaId, CancellationToken ct = default)
    {
        var tables = new Dictionary<string, List<Dictionary<string, object?>>>
        {
            ["FATURA"] = await Rows("SELECT * FROM FATURA WHERE BLKODU = @v", faturaId, ct),
            ["FATURAHR"] = await Rows("SELECT * FROM FATURAHR WHERE BLFTKODU = @v ORDER BY SIRA_NO, BLKODU", faturaId, ct),
            ["FATURA_KDV"] = await Rows("SELECT * FROM FATURA_KDV WHERE BLFTKODU = @v ORDER BY KDV_ORANI, BLKODU", faturaId, ct),
            ["FATURA_KUR"] = await Rows("SELECT * FROM FATURA_KUR WHERE BLFTKODU = @v ORDER BY BLKODU", faturaId, ct),
            // İade faturası: iadeye konu fatura (no + tarih), 16046
            ["FATURA_TEVKIFAT_IADE"] = await Rows("SELECT * FROM FATURA_TEVKIFAT_IADE WHERE BLFTKODU = @v ORDER BY BLKODU", faturaId, ct),
            ["STOKHR"] = await Rows("SELECT * FROM STOKHR WHERE ENTEGRASYON = @v ORDER BY BLFHKODU, BLKODU", $"FT_{faturaId}", ct),
            // borç (FTO_) önce, kapalı faturada tahsilat (FTK_) sonra
            ["CARIHR"] = await Rows("""
                SELECT * FROM CARIHR WHERE ENTEGRASYON IN ('FTO_' || CAST(@v AS VARCHAR(20)), 'FTK_' || CAST(@v AS VARCHAR(20)))
                ORDER BY IIF(ENTEGRASYON STARTING WITH 'FTO_', 0, 1), BLKODU
                """, faturaId.ToString(), ct),
            ["KASAHR"] = await Rows("""
                SELECT * FROM KASAHR WHERE BLCHKODU IN (SELECT BLKODU FROM CARIHR WHERE ENTEGRASYON = 'FTK_' || CAST(@v AS VARCHAR(20)))
                ORDER BY BLKODU
                """, faturaId.ToString(), ct),
        };
        if (tables["FATURA"].Count == 0) throw new InvalidOperationException($"FATURA {faturaId} bulunamadı.");
        return new GoldenInvoice(faturaId, tables);
    }

    private Task<List<Dictionary<string, object?>>> Rows(string sql, object value, CancellationToken ct) =>
        db.QueryAsync(sql, p => p.Add("@v", value), async r =>
        {
            var list = new List<Dictionary<string, object?>>();
            while (await r.ReadAsync(ct))
            {
                var row = new Dictionary<string, object?>(StringComparer.Ordinal);
                for (var i = 0; i < r.FieldCount; i++) row[r.GetName(i).Trim()] = r.IsDBNull(i) ? null : r.GetValue(i);
                list.Add(row);
            }
            return list;
        }, ct);
}
