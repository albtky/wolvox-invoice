namespace Wolvox.Invoice.Core.Invoice;

public sealed record CalculatedLine(
    int LineNo,
    string StockCode,
    decimal Quantity,
    decimal UnitPrice,
    decimal VatRate,
    decimal DiscountRate,       // hareket iskontosu 1 oranı            (FATURAHR.ISK_ORAN_1)
    decimal Gross,              // miktar × fiyat                       (FATURAHR.KPB_ARA_TUTAR)
    decimal LineDiscount,       // hareket iskontosu 1 tutarı           (FATURAHR.ISK_TUTAR_1)
    decimal InvoiceDiscount,    // fatura altı iskonto payı (şimdilik doğrulayıcı reddeder)
    decimal Net,                // iskonto sonrası matrah               (FATURAHR.KPB_TOPLAM_TUTAR)
    decimal Vat,                // yuvarlanmamış satır KDV'si
    decimal Total);             // net + KDV, yuvarlanmamış             (FATURAHR.KPB_KDVLI_TUTAR)

public sealed record VatGroup(decimal Rate, decimal Base, decimal Amount); // FATURA_KDV

public sealed record CalculatedInvoice(
    IReadOnlyList<CalculatedLine> Lines,
    IReadOnlyList<VatGroup> VatGroups,
    decimal Subtotal,       // FATURA.TOPLAM_ALT_KPB
    decimal DiscountTotal,  // FATURA.TOPLAM_ISK_KPB
    decimal NetTotal,       // FATURA.TOPLAM_ARA_KPB
    decimal VatTotal,       // FATURA.HESAPLANAN_KDV_KPB (tevkifat öncesi KDV)
    decimal GrandTotal,     // FATURA.TOPLAM_GENEL_KPB (Net + KDV - Tevkifat)
    int Precision,
    decimal WithholdingTotal = 0m); // FATURA.TEVKIFAT_TUTARI_KPB

/// <summary>
/// Fatura tutarlarını WOLVOX'un kaydettiği şekilde, yalnızca decimal ile hesaplar.
/// Kurallar referans faturalardan (16028, 16029) doğrulandı; bkz. docs/wolvox-invoice-write-model.md:
///   - satır tutarları, iskonto ve satır KDV'si yuvarlanmaz (3 × 33.335 = 100.005; KDV'li 104.505225)
///   - KDV oran bazında toplanır ve AYAR.PARA_HASSASIYETI (4) haneye yuvarlanır (FATURA_KDV.KDV_TUTARI)
///   - genel toplam = ara toplam + KDV, aynı hassasiyete yuvarlanır (126.00475 + 15.7005 → 141.7053)
/// Kaynak sistemin toplamıyla karşılaştırma kuruş (2 hane) düzeyinde yapılır.
/// </summary>
public static class InvoiceCalculator
{
    /// <summary>WOLVOX AYAR.PARA_HASSASIYETI (WEB/production: 4).</summary>
    public const int DefaultPrecision = 4;

    public static decimal Round(decimal value, int digits) => Math.Round(value, digits, MidpointRounding.AwayFromZero);
    public static decimal Round2(decimal value) => Round(value, 2);

    /// <param name="eBelgeRounding">
    /// e-belge (e-Arşiv/e-Fatura kutusu işaretli) faturada WOLVOX iskonto tutarını hassasiyete yuvarlıyor
    /// (16041: 100.005 × %5 = 5.00025 → 5.0003, net 95.0047; işaretsiz 16029'da 5.00025). Fatura (cari) iskontosuna
    /// da aynı kural uygulanır — o kısım ayrıca doğrulanmadı.
    /// </param>
    public static CalculatedInvoice Calculate(InvoiceRequest request, int precision = DefaultPrecision, bool eBelgeRounding = false)
    {
        var lines = new List<CalculatedLine>(request.Items.Count);
        var invoiceDiscountRate = request.Invoice.DiscountRate;
        decimal Disc(decimal v) => eBelgeRounding ? Round(v, precision) : v;

        for (var i = 0; i < request.Items.Count; i++)
        {
            var item = request.Items[i];
            var gross = item.Quantity * item.UnitPrice;
            var lineDiscount = Disc(gross * item.DiscountRate / 100m);
            var afterLineDiscount = gross - lineDiscount;
            var invoiceDiscount = Disc(afterLineDiscount * invoiceDiscountRate / 100m);
            var net = afterLineDiscount - invoiceDiscount;
            var vat = net * item.VatRate / 100m;

            lines.Add(new CalculatedLine(
                i + 1, item.StockCode, item.Quantity, item.UnitPrice, item.VatRate, item.DiscountRate,
                gross, lineDiscount, invoiceDiscount, net, vat, net + vat));
        }

        var vatGroups = lines
            .GroupBy(l => l.VatRate)
            .OrderBy(g => g.Key)
            .Select(g => new VatGroup(g.Key, g.Sum(l => l.Net), Round(g.Sum(l => l.Vat), precision)))
            .ToList();

        var subtotal = lines.Sum(l => l.Gross);
        var discountTotal = lines.Sum(l => l.LineDiscount + l.InvoiceDiscount);
        var netTotal = lines.Sum(l => l.Net);
        var vatTotal = vatGroups.Sum(g => g.Amount);
        var whNum = request.Invoice.WithholdingNumerator;
        var whDen = request.Invoice.WithholdingDenominator;
        var withholdingTotal = whNum > 0 && whDen > 0 ? Round(vatTotal * whNum / whDen, precision) : 0m;

        return new CalculatedInvoice(lines, vatGroups, subtotal, discountTotal, netTotal, vatTotal,
            Round(netTotal + vatTotal - withholdingTotal, precision), precision, withholdingTotal);
    }

    /// <summary>Kaynak toplamlarını kuruş düzeyinde karşılaştırır; farklı alanların listesini döner (boş = eşleşti).</summary>
    public static IReadOnlyList<string> CompareTotals(CalculatedInvoice calc, SourceTotals? source)
    {
        var diffs = new List<string>();
        if (source is null) return diffs;

        void Check(string name, decimal? expected, decimal actual)
        {
            if (expected is { } e && Round2(e) != Round2(actual))
                diffs.Add($"{name}: kaynak={e} hesaplanan={actual} (kuruş düzeyinde {Round2(actual)})");
        }

        Check("subtotal", source.Subtotal, calc.Subtotal);
        Check("discount_total", source.DiscountTotal, calc.DiscountTotal);
        Check("vat_total", source.VatTotal, calc.VatTotal);
        Check("grand_total", source.GrandTotal, calc.GrandTotal);
        return diffs;
    }
}
