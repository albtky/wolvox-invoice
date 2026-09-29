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
    public string Type { get; set; } = "SALE";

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
    /// Tüm satırlara KDV öncesi uygulanan yüzde iskonto (0-100). WOLVOX'ta cari iskontosu alanlarına yazılır
    /// (FATURA/FATURAHR.ISK_ORAN_CARI / ISK_TUTAR_CARI, referans 16031). Satır iskontosuyla birlikte kullanılamaz.
    /// </summary>
    public decimal DiscountRate { get; set; }
}

public sealed class InvoiceItem
{
    public string StockCode { get; set; } = "";
    public string? Description { get; set; }
    public decimal Quantity { get; set; }
    public string Unit { get; set; } = "ADET";
    public decimal UnitPrice { get; set; }
    public decimal VatRate { get; set; }

    /// <summary>Satır iskonto yüzdesi (0-100). WOLVOX: FATURAHR.ISK_TUTAR_STOK.</summary>
    public decimal DiscountRate { get; set; }
}

public sealed class SourceTotals
{
    public decimal? Subtotal { get; set; }
    public decimal? DiscountTotal { get; set; }
    public decimal? VatTotal { get; set; }
    public decimal GrandTotal { get; set; }
}
