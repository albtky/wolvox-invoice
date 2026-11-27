namespace Wolvox.Invoice.Core.Invoice;

/// <summary>
/// Kaynak sistemlerden gelen, WOLVOX'tan bağımsız normalize fatura isteği.
/// JSON alan adları snake_case (bkz. <see cref="InvoiceJson"/>).
/// </summary>
public sealed class InvoiceRequest
{
    public string ExternalId { get; set; } = "";
    public CustomerInfo Customer { get; set; } = new();
    public InvoiceHeader Invoice { get; set; } = new();
    public List<InvoiceItem> Items { get; set; } = new();

    /// <summary>Kaynak sistemin hesapladığı toplamlar. Verilirse yeniden hesaplananla birebir eşleşmeli.</summary>
    public SourceTotals? Totals { get; set; }
}

public sealed class CustomerInfo
{
    public string? Code { get; set; }
    public string? Name { get; set; }
    public string? TaxNumber { get; set; }
    public string? TcNumber { get; set; }
    public string? TaxOffice { get; set; }
    public string? Email { get; set; }
    public string? Phone { get; set; }
    public string? Address { get; set; }
}

public sealed class InvoiceHeader
{
    /// <summary>
    /// SALE: satış faturası. PURCHASE_RETURN: alıştan iade (tedarikçiye iade; WOLVOX FATURA_DURUMU=6, EFATURA_TIPI=IADE,
    /// referans 16046) — <see cref="ReturnOf"/> zorunlu.
    /// </summary>
    public string Type { get; set; } = "SALE";

    /// <summary>İadeye konu fatura (PURCHASE_RETURN): WOLVOX "e-Fatura Detaylar → Fatura Bilgileri" → FATURA_TEVKIFAT_IADE.</summary>
    public ReturnReference? ReturnOf { get; set; }

    /// <summary>
    /// PURCHASE (alış faturası, gelen e-faturadan; WOLVOX FATURA_DURUMU=5, sayaç 25 AF): tedarikçinin fatura numarası
    /// (ör. KBE2026000001056) → FATURA_NO, STOKHR/CARIHR.EVRAK_NO. Zorunlu; AF sayacı kullanılmaz (kullanıcı kararı 2026-10-08).
    /// </summary>
    public string? SupplierInvoiceNo { get; set; }

    /// <summary>e-Fatura senaryosu: "TEMEL" (1) veya "TICARI" (2) → FATURA.EFATURA_SENARYO. Boşsa cari kartındaki değer.</summary>
    public string? Scenario { get; set; }

    /// <summary>Kamu faturalarında harcama birimi VKN/TCKN → FATURA.EFATURA_HBIRIMI_VERGINO.</summary>
    public string? SpendingUnitTaxNumber { get; set; }
    public string Currency { get; set; } = "TRY";

    /// <summary>Fatura notu → FATURA.ACIKLAMA_2. (FATURA.ACIKLAMA, WOLVOX ayarına göre stok adlarından otomatik üretilir.)</summary>
    public string? Description { get; set; }

    public DateOnly? InvoiceDate { get; set; }

    /// <summary>Kapalı fatura: cari borçlandırılır ve aynı anda kasaya tahsil edilir (CARIHR FTK_ + KASAHR).</summary>
    public bool Closed { get; set; }

    /// <summary>
    /// Döviz takibi. null → yapılandırma varsayılanı (WOLVOX_CURRENCY_TRACKING=cari: cari kartına göre, ör. $);
    /// false → dövizsiz fatura. true iken cari kartında döviz yoksa dövizsiz kalır.
    /// </summary>
    public bool? CurrencyTracking { get; set; }

    /// <summary>
    /// e-belge para birimi: "TRY" ya da "USD" → FATURA.EFATURA_HESAP 1 / 2. Boşsa cari kartındaki (CARI.EFATURA_HESAP), WOLVOX gibi.
    /// USD yalnızca dolar ($) takipli faturada; WOLVOX'ta tutarlar yine TL + $ karşılığı, e-belge $ tutarlarla (PBE2026000000423).
    /// </summary>
    public string? DocumentCurrency { get; set; }

    /// <summary>
    /// Fatura kuru (1 $ = ? ₺, en fazla 4 ondalık). Verilirse alış = satış = bu kur (WOLVOX'ta elle girilen kur gibi; 2025+ USD
    /// belgelerin 313/337'si). Boşsa fatura anındaki DOVIZ_HAREKET kuru. Yalnızca döviz takipli faturada kullanılır.
    /// </summary>
    public decimal? ExchangeRate { get; set; }

    /// <summary>
    /// Tüm satırlara KDV öncesi uygulanan yüzde iskonto (0-100). WOLVOX'ta cari iskontosu alanlarına yazılır
    /// (FATURA/FATURAHR.ISK_ORAN_CARI / ISK_TUTAR_CARI, referans 16031). Satır iskontosuyla birlikte kullanılamaz.
    /// </summary>
    public decimal DiscountRate { get; set; }

    /// <summary>Tevkifat oranı payı (WOLVOX TEVKIFAT_ORANI_1, ör. 5/10 için 5).</summary>
    public int WithholdingNumerator { get; set; }

    /// <summary>Tevkifat oranı paydası (WOLVOX TEVKIFAT_ORANI_2, ör. 5/10 için 10).</summary>
    public int WithholdingDenominator { get; set; }

    /// <summary>
    /// İnternet satışı (web sitesi siparişi): e-Arşiv faturada GİB'in zorunlu tuttuğu bilgiler. Verilirse fatura
    /// internet satışı olarak işaretlenir ve elektronik teslim edilir (alıcı e-postası gerekir). WOLVOX'a yazılmaz;
    /// yalnızca e-belgeye (UBL + EDM başlığı) girer. Bkz. docs/edm-integration.md "İnternet satışı".
    /// </summary>
    public InternetSaleInfo? InternetSale { get; set; }
}

public sealed class ReturnReference
{
    /// <summary>İade edilen faturanın numarası (ör. tedarikçinin e-Fatura no'su YZA2026000000001).</summary>
    public string? InvoiceNo { get; set; }
    public DateOnly? InvoiceDate { get; set; }
}

public sealed class InternetSaleInfo
{
    /// <summary>Satışın yapıldığı web adresi (https://...).</summary>
    public string? WebAddress { get; set; }

    /// <summary>KREDIKARTI/BANKAKARTI | EFT/HAVALE | KAPIDAODEME | ODEMEARACISI | DIGER</summary>
    public string? PaymentMethod { get; set; }

    /// <summary>Ödeme aracısının adı (PaymentMethod = ODEMEARACISI).</summary>
    public string? PaymentIntermediary { get; set; }

    /// <summary>Ödeme şekli açıklaması (PaymentMethod = DIGER).</summary>
    public string? PaymentNote { get; set; }

    public DateOnly? PaymentDate { get; set; }

    /// <summary>Malın gönderildiği (kargoya verildiği) tarih.</summary>
    public DateOnly? ShipmentDate { get; set; }

    public CarrierInfo? Carrier { get; set; }
}

/// <summary>Gönderiyi taşıyan: tüzel kişi (VKN + unvan) veya gerçek kişi (TCKN + ad soyad).</summary>
public sealed class CarrierInfo
{
    public string? TaxNumber { get; set; }
    public string? TcNumber { get; set; }
    public string? Name { get; set; }
}

public sealed class InvoiceItem
{
    public string StockCode { get; set; } = "";

    /// <summary>
    /// Fatura satırında görünecek ürün/hizmet adı → FATURAHR.STOK_ADI (ve e-belge satır adı, otomatik fatura açıklaması). Boşsa stok kartının
    /// adı. Stok kartlarında yer tutucu ad (".") kullanan şirketler için (007: gerçek ad fatura satırına elle yazılıyor). En fazla 250 karakter.
    /// </summary>
    public string? Description { get; set; }
    public const int DescriptionMaxLength = 250;

    public decimal Quantity { get; set; }
    public string Unit { get; set; } = "ADET";
    public decimal UnitPrice { get; set; }
    public decimal VatRate { get; set; }

    /// <summary>Satır iskonto yüzdesi (0-100). WOLVOX: FATURAHR.ISK_TUTAR_STOK.</summary>
    public decimal DiscountRate { get; set; }

    /// <summary>Tevkifat oranı payı (WOLVOX TEVKIFAT_ORANI_1, ör. 5/10 için 5).</summary>
    public int WithholdingNumerator { get; set; }

    /// <summary>Tevkifat oranı paydası (WOLVOX TEVKIFAT_ORANI_2, ör. 5/10 için 10).</summary>
    public int WithholdingDenominator { get; set; }

    /// <summary>
    /// Alış faturasında satırın döviz birim fiyatı (dövizli e-faturadaki fiyat): verilirse fiyat dövizden girilmiş sayılır
    /// (FATURAHR.KPBDVZ 0; 001'deki alış satırlarının 1028/1228'i), DVZ_FIYATI = bu değer, <see cref="UnitPrice"/> = TL karşılığı
    /// (döviz fiyat × kur; 15660: 69 × 45,2714 = 3123,7266). Yalnızca PURCHASE.
    /// </summary>
    public decimal? UnitPriceFx { get; set; }
}

public sealed class SourceTotals
{
    public decimal? Subtotal { get; set; }
    public decimal? DiscountTotal { get; set; }
    public decimal? VatTotal { get; set; }
    public decimal GrandTotal { get; set; }
}
