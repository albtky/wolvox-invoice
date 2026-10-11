namespace Wolvox.Invoice.Adapters.Wolvox.Write;

/// <summary>AYAR tablosundan satış faturası için gereken ayarlar.</summary>
public sealed record WolvoxSettings(
    decimal DefaultVatRate,       // AYAR.SF_KDV_ORANI → FATURA.KDV_ORANI
    string? DefaultDepot,         // AYAR.DEPO_ADI
    bool PostCustomerMovement,    // AYAR.FT_CARIHRK_ISLE → FATURA.CARIHRK_ISLE
    bool PostStockMovement,       // AYAR.FT_STOKHRK_ISLE → FATURA.STOKHRK_ISLE
    int CustomerCurrencyMode,     // AYAR.SF_KPBDVZ_CR → FATURA.KPBDVZ_CARI
    bool AutoDescription,         // AYAR.SF_OTO_ACIKLAMA
    int AutoDescriptionMaxLines,  // AYAR.SF_OTO_ACIKLAMA_ADET
    int MoneyPrecision,           // AYAR.PARA_HASSASIYETI
    int CurrencyPrecision,        // AYAR.DOVIZ_HASSASIYET
    int PricePrecision = 3,       // AYAR.STOK_FIYAT_HASSASIYETI (e-belge döviz fiyat yuvarlaması, 16041)
    bool EBelgePriceRounding = true, // EFATURA_AYAR.FATURA_HAREKET_FIYAT_YUVARLA
    PurchaseSettings? Purchase = null,
    int VatStatus = 0,               // AYAR.SF_KDV_DURUMU → FATURA.KDV_DURUMU (001: 0, 007: 1; 2026-10 007'de 101 faturanın 100'ü)
    bool UseBonus = false);          // AYAR.BONUS_KULLAN → FATURA.BONUS_ISLE (001: 0, 007: 1)

/// <summary>AYAR'daki alış faturasına özel ayarlar (AF_*): alış faturası planı satış ayarları yerine bunları kullanır.</summary>
public sealed record PurchaseSettings(
    decimal DefaultVatRate,       // AYAR.AF_KDV_ORANI → FATURA.KDV_ORANI
    bool AutoDescription,         // AYAR.AF_OTO_ACIKLAMA
    int AutoDescriptionMaxLines,  // AYAR.AF_OTO_ACIKLAMA_ADET
    int CustomerCurrencyMode,     // AYAR.AF_KPBDVZ_CR → FATURA.KPBDVZ_CARI
    bool AutoDescriptionShort = true,   // AYAR.AF_OTO_ACIKLAMA_BSL: açıklamada stok adlarının ilk 10 karakteri (15513, 15510)
    int VatStatus = 0);                 // AYAR.AF_KDV_DURUMU → FATURA.KDV_DURUMU (alış)

/// <summary>FATURAFISSAYAC satırı: belge numarası sayacı.</summary>
public sealed record InvoiceCounter(
    long Id,            // BLKODU → FATURA.BLSAYACKODU
    string Type,        // SAYACTIPI (SF, ESF, EASF)
    int Digits,         // BASAMAK_SAYISI
    string? Prefix,     // BASINA_EKLE
    string? Suffix,     // SONUNA_EKLE
    string? Series)     // FATURA_SERI → FATURA.FATURA_SERI
{
    /// <summary>Doğrulandı: SAYAC_SF_22_GEN, SAYAC_ESF_23_GEN, SAYAC_EASF_43_GEN.</summary>
    public string GeneratorName => $"SAYAC_{Type}_{Id}_GEN";

    public string Format(long value) => $"{Prefix}{value.ToString().PadLeft(Digits, '0')}{Suffix}";
}

/// <summary>DOVIZ_HAREKET: fatura anından önceki son kur.</summary>
public sealed record ExchangeRate(string Symbol, decimal Buy, decimal Sell, DateTime Date);

/// <summary>Faturaya kopyalanan CARI alanları.</summary>
public sealed record CustomerDetails(
    long Id, string Code,
    string? TradeName, string? FirstName, string? LastName,
    string? TaxNumber, string? TcNumber, string? TaxOffice,
    string? Phone, string? Address, string? City, string? District, string? Country, string? Email,
    bool CurrencyTracking, string? CurrencySymbol, int? PriceList,
    int? EInvoiceUsage, int? EInvoiceScenario, int? EInvoiceSendType, int? EInvoiceAccount,
    bool PublicInstitution = false);   // CARI.KAMU_KURUMU (2025+ 342 KAMU faturasının hepsinde 1 ve harcama birimi dolu)

/// <summary>Satıra kopyalanan STOK alanları.</summary>
public sealed record StockDetails(
    long Id, string Code, string Name, string? Unit, string? Depot, bool CurrencyTracking, string? CurrencySymbol,
    string? UnitsBlob = null,  // STOK.BIRIMLER (BLOB) → FATURAHR.BIRIMLER (ör. 'V01')
    string? Barcode = null);   // STOK.BARKODU → FATURAHR.BARKODU (2025+ satırların 3780'i; ek barkod 212, boş 348)
