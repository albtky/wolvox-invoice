using static Wolvox.Invoice.Adapters.Wolvox.WolvoxReadOnlyDb;

namespace Wolvox.Invoice.Adapters.Wolvox.Reports;

/// <summary>
/// Rapor ekranı ve muhasebe (Zirve) dökümü için WOLVOX faturaları — yalnızca okuma (READ ONLY transaction).
/// Fatura türleri (001, 2025+, stok/cari yönünden; scripts/discovery/report-invoice-kinds.sql, report-kind2.sql):
/// 1 satış (stok çıkış + cari borç), 3 satış türü (e-belge numaralı, çıkış + borç), 2 satıştan iade (giriş + alacak; carileri
/// müşteri, numara müşterinin iade e-faturası), 5 alış (giriş + alacak), 6 alıştan iade (çıkış + borç, FATURA_TEVKIFAT_IADE).
/// </summary>
public sealed class InvoiceReportReader(WolvoxReadOnlyDb db)
{
    /// <summary>Rapora giren fatura türleri (FATURA.FATURA_DURUMU).</summary>
    public static readonly int[] Kinds = [1, 2, 3, 5, 6];

    public sealed record Header(
        long Id, int Kind, string? InvoiceNo, string? EInvoiceNo, string? EInvoiceGuid, int? EInvoiceStatus, int? EInvoiceUse,
        int? EInvoiceType, string? EInvoiceProfileType, DateTime Date, string? CustomerCode, string? CustomerName,
        string? TaxNumber, string? TaxOffice, string? CardTaxNumber, string? CardTcNumber,
        decimal Net, decimal Vat, decimal Total, bool CurrencyUsed, string? Currency, decimal? TotalFx, int? DocumentCurrency,
        bool Cancelled, string? RecordedBy);

    /// <summary>FATURA_KDV satırı: oran başına matrah / KDV / tevkifat.</summary>
    public sealed record VatLine(long InvoiceId, decimal? Rate, decimal Base, decimal Vat, decimal Withholding);

    /// <summary>FATURA_KUR satırı: faturanın döviz kuru (satış).</summary>
    public sealed record Rate(long InvoiceId, string? Currency, decimal? Sell);

    private const string Where = """
        F.TARIHI >= @f AND F.TARIHI < @t AND COALESCE(F.SILINDI, 0) = 0 AND F.FATURA_DURUMU IN (1, 2, 3, 5, 6)
        """;

    private static void Bind(FirebirdSql.Data.FirebirdClient.FbParameterCollection p, DateOnly from, DateOnly to)
    {
        p.Add("@f", from.ToDateTime(TimeOnly.MinValue));
        p.Add("@t", to.AddDays(1).ToDateTime(TimeOnly.MinValue));
    }

    /// <summary>Fatura tarihi [from, to] aralığındaki silinmemiş faturalar (en fazla <paramref name="max"/> + 1; fazlası çağıranda uyarı).</summary>
    public Task<List<Header>> ReadHeadersAsync(DateOnly from, DateOnly to, int max, CancellationToken ct = default) =>
        db.QueryAsync($"""
            SELECT FIRST {Math.Clamp(max + 1, 1, 50_001)} F.BLKODU, F.FATURA_DURUMU, TRIM(REPLACE(F.FATURA_NO, ASCII_CHAR(9), '')),
                   F.EFATURA_FATURANO, F.EFATURA_GUID, F.EFATURA_DURUM, F.EFATURA_KULLAN, F.EFATURA_TURU, F.EFATURA_TIPI, F.TARIHI,
                   F.CARIKODU, COALESCE(NULLIF(TRIM(F.TICARI_UNVANI), ''), TRIM(F.ADI_SOYADI)), F.VERGI_NO, F.VERGI_DAIRESI,
                   C.VERGI_NO, C.TC_KIMLIK_NO,
                   F.TOPLAM_ARA_KPB, F.TOPLAM_KDV_KPB, F.TOPLAM_GENEL_KPB, F.DOVIZ_KULLAN, F.DOVIZ_BIRIMI, F.TOPLAM_GENEL_DVZ,
                   F.EFATURA_HESAP, F.IPTAL, F.KAYDEDEN
            FROM FATURA F LEFT JOIN CARI C ON C.BLKODU = F.BLCRKODU
            WHERE {Where}
            ORDER BY F.TARIHI, F.BLKODU
            """, p => Bind(p, from, to), async r =>
        {
            var list = new List<Header>();
            while (await r.ReadAsync(ct))
                list.Add(new Header(
                    r.GetInt64(0), GetInt(r, 1) ?? 0, Blank(GetString(r, 2)), Blank(GetString(r, 3)), Blank(GetString(r, 4)), GetInt(r, 5),
                    GetInt(r, 6), GetInt(r, 7), Blank(GetString(r, 8)), r.GetDateTime(9),
                    Blank(GetString(r, 10)), Blank(GetString(r, 11)), Blank(GetString(r, 12)), Blank(GetString(r, 13)),
                    Blank(GetString(r, 14)), Blank(GetString(r, 15)),
                    GetDecimalFromDouble(r, 16) ?? 0, GetDecimalFromDouble(r, 17) ?? 0, GetDecimalFromDouble(r, 18) ?? 0,
                    GetInt(r, 19) == 1, Blank(GetString(r, 20)), GetDecimalFromDouble(r, 21), GetInt(r, 22),
                    GetInt(r, 23) == 1, Blank(GetString(r, 24))));
            return list;
        }, ct);

    public Task<List<VatLine>> ReadVatAsync(DateOnly from, DateOnly to, CancellationToken ct = default) =>
        db.QueryAsync($"""
            SELECT K.BLFTKODU, K.KDV_ORANI, K.KDV_MATRAHI, K.KDV_TUTARI, K.TEVKIFAT_TUTARI
            FROM FATURA_KDV K JOIN FATURA F ON F.BLKODU = K.BLFTKODU
            WHERE {Where}
            """, p => Bind(p, from, to), async r =>
        {
            var list = new List<VatLine>();
            while (await r.ReadAsync(ct))
                list.Add(new VatLine(r.GetInt64(0), GetDecimalFromDouble(r, 1), GetDecimalFromDouble(r, 2) ?? 0,
                    GetDecimalFromDouble(r, 3) ?? 0, GetDecimalFromDouble(r, 4) ?? 0));
            return list;
        }, ct);

    public Task<List<Rate>> ReadRatesAsync(DateOnly from, DateOnly to, CancellationToken ct = default) =>
        db.QueryAsync($"""
            SELECT K.BLFTKODU, K.DOVIZ_BIRIMI, K.DOVIZ_SATIS
            FROM FATURA_KUR K JOIN FATURA F ON F.BLKODU = K.BLFTKODU
            WHERE {Where}
            """, p => Bind(p, from, to), async r =>
        {
            var list = new List<Rate>();
            while (await r.ReadAsync(ct))
                list.Add(new Rate(r.GetInt64(0), Blank(GetString(r, 1)), GetDecimalFromDouble(r, 2)));
            return list;
        }, ct);

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
