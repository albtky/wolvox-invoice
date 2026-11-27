using Wolvox.Invoice.Core.Invoice;

namespace Wolvox.Invoice.Adapters.Wolvox.Write;

/// <summary>
/// Normalize fatura + WOLVOX ana verisinden, WOLVOX arayüzünün bir satış faturasını ilk kaydında yazdığı
/// satırların planını üretir. Kurallar docs/wolvox-invoice-write-model.md ve referans fatura 16028'den çıkarıldı.
/// Saf fonksiyondur: DB'ye erişmez.
///
/// Doğrulanmamış / bilinçli olarak yazılmayanlar:
///   - FATURAHR.BIRIMLER (BLOB) STOK.BIRIMLER'den kopyalanıyor varsayımı (16028'de 'V01' ile eşleşti)
///   - STOKHR.*_M ve CARIHR.*2 kolonları trigger'lar tarafından dolduruluyor (STOKHR_ONINSERT, CARIHRK_ONINSERT)
///   - Döviz takibi kapalı cari (TL-only) yolu referans faturayla doğrulanmadı
///   - İskonto kolonlarının döviz karşılıklarının yuvarlaması doğrulanmadı
/// </summary>
public static class InvoicePlanBuilder
{
    public const string InvoiceAlias = "FATURA#1";
    public const string CounterAlias = "SAYAC";

    /// <summary>FATURA/STOKHR/CARIHR.ACIKLAMA VARCHAR(100) (production şeması); uzun stok adlarında yazım reddedilmesin.</summary>
    public const int DescriptionMaxLength = 100;

    /// <summary>Alış faturası otomatik açıklamasında stok adı başına karakter (AF_OTO_ACIKLAMA_BSL=1; 001 referansları 15513/15510).</summary>
    public const int PurchaseDescriptionNameLength = 10;

    /// <summary>Satırda görünen ad: istekte <c>items[].description</c> varsa o (fatura satırına elle yazılan ad), yoksa stok kartı adı (FATURAHR.STOK_ADI).</summary>
    public static string LineName(InvoiceItem item, StockDetails stock) =>
        string.IsNullOrWhiteSpace(item.Description) ? stock.Name : item.Description.Trim();

    public sealed record Input(
        InvoiceRequest Request,
        CalculatedInvoice Calc,
        CustomerDetails Customer,
        IReadOnlyDictionary<string, StockDetails> Stocks,
        WolvoxSettings Settings,
        InvoiceCounter Counter,
        ExchangeRate? Rate,
        DateTime InvoiceTime,
        string User,
        bool CurrencyTracking = true,   // false: dövizsiz fatura (DOVIZ_KULLAN=0, döviz alanları yazılmaz)
        string? CashName = null,        // kapalı fatura kasası (KASA_ADI)
        DateTime? RecordTime = null,    // kayıt anı (KAYIT_TARIHI); null = InvoiceTime (aynı gün fatura)
        bool EBelge = false,            // e-Arşiv/e-Fatura kutusu işaretli (EFATURA_KULLAN=1) + e-belge yuvarlaması (16041)
        string DocumentCurrency = "TRY"); // e-belge para birimi → EFATURA_HESAP (TRY 1, USD 2; 16016 → PBE2026000000423)

    /// <summary>Satırın döviz karşılıkları (tek yerde hesaplanır; iki mod).</summary>
    private sealed record LineDvz(decimal Price, decimal Gross, decimal LineDisc, decimal InvDisc, decimal Net, decimal NetUnit, decimal Vat);

    public static WritePlan Build(Input input)
    {
        var (req, calc, cust, stocks, settings, counter, kur, time, user, wantTracking, cashName, recordTime, eBelge, documentCurrency) = input;
        var plan = new WritePlan();
        var timeSec = TruncateToSecond(time);
        var day = time.Date;

        // Geriye tarihli fatura (production geçmişi, docs/schema/backdated-invoices-web-raw.txt):
        //   TARIHI = fatura günü + kayıt saati, KAYIT_TARIHI = kayıt anı (FATURA, CARIHR, STOKHR, KASAHR);
        //   FATURA.VADESI ve borç kaydının VADESI = kayıt günü (60 geriye tarihli faturanın 45'i); kur fatura anına göre.
        var rec = recordTime ?? time;
        var recSec = TruncateToSecond(rec);
        var dueDay = rec.Date;
        if (day > rec.Date)
            throw new InvalidOperationException($"Fatura tarihi ({day:yyyy-MM-dd}) kayıt gününden ({rec:yyyy-MM-dd}) sonra olamaz.");
        var isPurchase = req.Invoice.Type == "PURCHASE";   // alış faturası (gelen e-faturadan), 001 referansları 15513 / 15660
        if (day < rec.Date && !isPurchase)
            plan.Warnings.Add($"Fatura {(rec.Date - day).Days} gün geriye tarihli ({day:dd.MM.yyyy}). EDM'de gönderirken son fatura tarihi " +
                $"en geç {day:dd.MM.yyyy} olan bir seri seçilmeli (ana seride daha ileri tarihli fatura varsa yan seri).");

        // Döviz alanları yalnızca takip açıksa yazılır; FATURA_KUR ise kur varsa her durumda (16028, 16030).
        var tracking = wantTracking && cust.CurrencyTracking;
        var rate = tracking ? kur : null;
        if (tracking && kur is null)
            plan.Warnings.Add($"Carinin döviz birimi '{cust.CurrencySymbol}' için DOVIZ_HAREKET kuru bulunamadı; döviz alanları boş.");
        if (!tracking)
            plan.Warnings.Add("Dövizsiz fatura: döviz alanları yazılmadı (WOLVOX arayüzü bu durumda tutarsız kalıntı değerler bırakıyor, taklit edilmedi).");
        if (req.Invoice.Closed && string.IsNullOrWhiteSpace(cashName))
            throw new InvalidOperationException("Kapalı fatura için kasa adı (WOLVOX_CASH_NAME) gerekli.");
        if (calc.Precision != settings.MoneyPrecision)
            plan.Warnings.Add($"Tutarlar {calc.Precision} haneyle hesaplandı, AYAR.PARA_HASSASIYETI={settings.MoneyPrecision}.");

        decimal? Dvz(decimal kpb) => rate is null ? null : kpb / rate.Sell;
        decimal? Dvz4(decimal kpb) => rate is null ? null : Round(kpb / rate.Sell, settings.CurrencyPrecision);

        // ---- generator değerleri ----
        var faturaId = plan.Generator("FATURA_GEN", InvoiceAlias);
        PlanValue faturaNo;
        if (isPurchase)
        {
            // Alış: FATURA_NO = tedarikçinin e-fatura numarası (kullanıcı kararı 2026-10-08; 001'de 15371 'KBE…', sayaç 25 değil 3);
            // AF sayacı (25) tüketilmez, BLSAYACKODU sayacın kimliği.
            faturaNo = new Literal(req.Invoice.SupplierInvoiceNo?.Trim()
                ?? throw new InvalidOperationException("Alış faturasında tedarikçinin fatura numarası gerekli."));
        }
        else
        {
            plan.Generator(counter.GeneratorName, CounterAlias);
            faturaNo = new DerivedValue($"'{counter.Prefix}' || LPAD({CounterAlias}, {counter.Digits}, '0'){(counter.Suffix is null ? "" : $" || '{counter.Suffix}'")}",
                CounterAlias, v => counter.Format(v));
        }
        if (isPurchase && settings.Purchase is null)
            throw new InvalidOperationException("Alış faturası ayarları (AYAR.AF_*) okunamadı.");
        var refFatura = new DerivedValue(InvoiceAlias, InvoiceAlias, v => v);

        // ACIKLAMA: AYAR.SF_OTO_ACIKLAMA ile stok adlarından; fatura notu ayrı alanda (ACIKLAMA_2, 16030)
        var (autoDesc, autoDescLines) = isPurchase
            ? (settings.Purchase!.AutoDescription, settings.Purchase.AutoDescriptionMaxLines)   // AYAR.AF_OTO_ACIKLAMA(_ADET)
            : (settings.AutoDescription, settings.AutoDescriptionMaxLines);
        // Alışta (AF_OTO_ACIKLAMA_BSL=1) her stok adının ilk 10 karakteri (15513: 2 × 10, 15510: 7 × 10; boşluklar korunur)
        var shortNames = isPurchase && settings.Purchase!.AutoDescriptionShort;
        var description = autoDesc
            ? Fit(string.Join(",", req.Items.Take(autoDescLines).Select(i => LineName(i, stocks[i.StockCode.Trim()]))
                .Select(n => shortNames && n.Length > PurchaseDescriptionNameLength ? n[..PurchaseDescriptionNameLength] : n)), DescriptionMaxLength)
            : null;
        var note = string.IsNullOrWhiteSpace(req.Invoice.Description) ? null : req.Invoice.Description!.Trim();

        // ---- e-belge (16041): kutu işaretli; EFATURA_AYAR.FATURA_HAREKET_FIYAT_YUVARLA ise döviz birim fiyatı
        //      AYAR.STOK_FIYAT_HASSASIYETI'ne yuvarlanır ve diğer döviz tutarları yuvarlanmış fiyattan türetilir ----
        var eRound = eBelge && settings.EBelgePriceRounding;
        // Alıştan iade (16046): FATURA/CARIHR.FATURA_DURUMU 6, EFATURA_TIPI IADE, STOKHR.IADE 1, FATURA_TEVKIFAT_IADE satırı
        var isReturn = req.Invoice.Type == "PURCHASE_RETURN";
        if (isReturn && req.Invoice.ReturnOf is not { InvoiceNo: not null, InvoiceDate: not null })
            throw new InvalidOperationException("İade faturasında iadeye konu fatura no ve tarihi gerekli.");
        var faturaDurumu = isReturn ? 6 : isPurchase ? 5 : 1;
        if (isPurchase && (eBelge || req.Invoice.Closed))
            throw new InvalidOperationException("Alış faturası e-belge işaretli ya da kapalı yazılamaz (doğrulanmadı).");
        if (eBelge && calc.Lines.Any(l => l.LineDiscount != Round(l.LineDiscount, calc.Precision) || l.InvoiceDiscount != Round(l.InvoiceDiscount, calc.Precision)))
            throw new InvalidOperationException("e-belge faturada iskonto tutarları hassasiyete yuvarlanmış olmalı (InvoiceCalculator eBelgeRounding).");
        if (eBelge && counter.Type is not ("ESF" or "EASF"))
            plan.Warnings.Add($"e-belge fatura e-belge sayacı olmayan sayaçla ({counter.Id} {counter.Type}) yazılıyor.");
        if (eRound && req.Invoice.Closed)
            plan.Warnings.Add("e-belge yuvarlamalı kapalı faturada tahsilat döviz tutarı genel döviz toplamı alındı (referansla doğrulanmadı).");

        var dv = calc.Lines.Select(l =>
        {
            if (rate is null) return null;
            if (!eRound)
                return new LineDvz(l.UnitPrice / rate.Sell, l.Gross / rate.Sell, l.LineDiscount / rate.Sell, l.InvoiceDiscount / rate.Sell,
                    l.Net / rate.Sell, (l.Quantity == 0 ? 0 : l.Net / l.Quantity) / rate.Sell, l.Vat / rate.Sell);
            var price = Round(l.UnitPrice / rate.Sell, settings.PricePrecision);      // 33.335 / 49.0184 → 0.68
            var gross = l.Quantity * price;                                            // 3 × 0.68 = 2.04
            var lineDisc = Round(gross * l.DiscountRate / 100m, settings.CurrencyPrecision);   // 0.102
            var invDisc = Round((gross - lineDisc) * req.Invoice.DiscountRate / 100m, settings.CurrencyPrecision);
            var net = gross - lineDisc - invDisc;                                      // 1.938
            return new LineDvz(price, gross, lineDisc, invDisc, net, l.Quantity == 0 ? 0 : net / l.Quantity, net * l.VatRate / 100m);
        }).ToList();

        // ---- başlık döviz toplamları ----
        //   e-belgesiz (16028 + 16029): ALT = Σ round4(brüt/kur), ISK = Σ iskonto/kur, KDV = Σ round4(KDV/kur)
        //   e-belge (16041): ALT = Σ (miktar × yuvarlanmış fiyat), ISK = Σ satır iskontosu, KDV = Σ round4(net × oran)
        //   ARA = ALT − ISK, GENEL = ARA + KDV
        var lineDiscountTotal = calc.Lines.Sum(l => l.LineDiscount);
        var invoiceDiscountTotal = calc.Lines.Sum(l => l.InvoiceDiscount);
        decimal? altDvz = null, iskDvz = null, araDvz = null, kdvDvz = null;
        if (rate is not null)
        {
            altDvz = eRound ? dv.Sum(d => d!.Gross) : calc.Lines.Sum(l => Dvz4(l.Gross)!.Value);
            iskDvz = eRound ? dv.Sum(d => d!.LineDisc + d.InvDisc) : calc.DiscountTotal / rate.Sell;
            araDvz = altDvz - iskDvz;
            kdvDvz = eRound ? dv.Sum(d => Round(d!.Vat, settings.CurrencyPrecision))
                : isPurchase ? Round(calc.Lines.Sum(l => l.Vat / rate.Sell), settings.CurrencyPrecision)   // alış: Σ sonra yuvarla (15513)
                : calc.Lines.Sum(l => Dvz4(l.Vat)!.Value);
        }
        var genelDvz = araDvz + kdvDvz;
        var lineDiscountDvz = rate is null ? (decimal?)null : dv.Sum(d => d!.LineDisc);
        var invoiceDiscountDvz = rate is null ? (decimal?)null : dv.Sum(d => d!.InvDisc);

        // ---- FATURA ----
        var f = plan.Add("FATURA", InvoiceAlias)
            .Set("BLKODU", faturaId)
            .Set("FATURA_DURUMU", faturaDurumu)            // 1 satış, 5 alış, 6 alıştan iade
            .Set("FATURA_TIPI", 1)
            .Set("BLCRKODU", cust.Id)
            .Set("CARIKODU", cust.Code)
            .Set("TICARI_UNVANI", cust.TradeName)
            .Set("ADI_SOYADI", JoinName(cust.FirstName, cust.LastName))
            .Set("VERGI_NO", cust.TaxNumber ?? cust.TcNumber)
            .Set("VERGI_DAIRESI", cust.TaxOffice)
            .Set("TEL1", cust.Phone)
            .Set("ADRESI", cust.Address)
            .Set("ILI", cust.City)
            .Set("ILCESI", cust.District)
            .Set("ULKESI", cust.Country)
            .Set("E_MAIL", cust.Email)
            .Set("KUL_STOK_FIYATI", cust.PriceList)
            .Set("FATURA_NO", faturaNo)
            .Set("FATURA_SERI", counter.Series)
            .Set("BLSAYACKODU", counter.Id)
            .Set("TARIHI", time)
            .Set("VADESI", dueDay)
            .Set("KAYIT_TARIHI", rec)
            .Set("KAYDEDEN", user)
            .Set("ACIKLAMA", description)
            .Set("ACIKLAMA_2", note)
            .Set("KDV_ORANI", isPurchase ? settings.Purchase!.DefaultVatRate : settings.DefaultVatRate)
            .Set("CARIHRK_ISLE", settings.PostCustomerMovement ? 1 : 0)
            .Set("STOKHRK_ISLE", settings.PostStockMovement ? 1 : 0)
            .Set("DOVIZ_KULLAN", tracking ? 1 : 0)
            .Set("DOVIZ_BIRIMI", tracking ? cust.CurrencySymbol : null)
            .Set("KPBDVZ_CARI", isPurchase ? settings.Purchase!.CustomerCurrencyMode : settings.CustomerCurrencyMode)
            .Set("TOPLAM_ALT_KPB", calc.Subtotal)
            .Set("TOPLAM_ISK_KPB", calc.DiscountTotal)
            .Set("TOPLAM_ARA_KPB", calc.NetTotal)
            .Set("TOPLAM_KDV_KPB", calc.VatTotal - calc.WithholdingTotal)
            .Set("HESAPLANAN_KDV_KPB", calc.VatTotal)
            .Set("TEVKIFAT_TUTARI_KPB", calc.WithholdingTotal)
            .Set("TEVKIFAT_TUTARI_DVZ", calc.WithholdingTotal > 0 ? (Dvz(calc.WithholdingTotal) ?? 0m) : 0m)
            .Set("TOPLAM_GENEL_KPB", calc.GrandTotal)
            .Set("MIKTAR1_TOPLAM", calc.Lines.Sum(l => l.Quantity))
            .Set("MIKTAR2_TOPLAM", calc.Lines.Sum(l => l.Quantity))
            .Set("TOPLAM_ALT_DVZ", altDvz ?? 0m)
            .Set("TOPLAM_ISK_DVZ", iskDvz ?? 0m)
            .Set("TOPLAM_ARA_DVZ", araDvz ?? 0m)
            .Set("TOPLAM_KDV_DVZ", kdvDvz ?? 0m)
            .Set("HESAPLANAN_KDV_DVZ", kdvDvz ?? 0m)
            .Set("TOPLAM_GENEL_DVZ", genelDvz ?? 0m)
            // e-belge: gönderimi WOLVOX yapar; biz "gönderilecek" durumunda bırakırız
            .Set("EFATURA_DURUM", 1)
            .Set("EFATURA_TURU", isPurchase ? 1 : cust.EInvoiceUsage)
            .Set("EFATURA_TIPI", isReturn || isPurchase ? "IADE" : "SATIS")   // alışta WOLVOX varsayılanı 'IADE' (2025+ alışların tamamı)
            .Set("EFATURA_SENARYO", isPurchase ? null : Scenario(req, cust))
            .Set("EFATURA_HBIRIMI_VERGINO", string.IsNullOrWhiteSpace(req.Invoice.SpendingUnitTaxNumber) ? null : req.Invoice.SpendingUnitTaxNumber.Trim())
            .Set("EFATURA_GONDTIPI", isPurchase ? null : cust.EInvoiceSendType)
            // EFATURA_HESAP: e-belge para birimi, 1 = TL, 2 = USD (EDM'de USD olan tüm belgelerde 2; 2025+ 337 belge)
            .Set("EFATURA_HESAP", documentCurrency == "USD" ? 2 : 1);
        if (cust.EInvoiceAccount == 2 && documentCurrency != "USD" && !isPurchase)
            plan.Warnings.Add("Cari kartında e-belge para birimi USD; bu fatura TL belge olarak kesiliyor.");
        // Şirket ayarları (AYAR.SF/AF_KDV_DURUMU, BONUS_KULLAN): WOLVOX yeni faturaya aynı değeri yazar. 001: 0/0 (yazılmaz; yazım
        // profili 0 doldurur, 001 davranışı değişmez); 007: 1/1 (2026'da 007 satış faturalarının 100/101'i, referans 14041/14038).
        var vatStatus = isPurchase ? settings.Purchase!.VatStatus : settings.VatStatus;
        if (vatStatus != 0) f.Set("KDV_DURUMU", vatStatus);
        if (settings.UseBonus) f.Set("BONUS_ISLE", 1);
        if (eBelge) f.Set("EFATURA_KULLAN", 1);         // ekrandaki e-Arşiv/e-Fatura kutusu (16039/16040)
        if (eRound) f.Set("YUVARLAMA_KULLAN", 1);

        // Satır iskontosu = hareket iskontosu 1 (16029): FATURA'da toplamı ve ISK_KUL_1 bayrağı
        if (calc.DiscountTotal != 0)
        {
            f.Set("TOPLAM_ISK_STOK", calc.DiscountTotal)
             .Set("TOPLAM_ISK_STOK_DVZ", iskDvz)
             .Set("TOPLAM_ISK_YUZDESI", calc.Subtotal == 0 ? 0 : Round(calc.DiscountTotal / calc.Subtotal * 100m, 2));
        }
        if (lineDiscountTotal != 0)
            f.Set("ISK_KUL_1", 1).Set("ISK_TUTAR_1", lineDiscountTotal).Set("ISK_TUTAR_1_DVZ", eRound ? lineDiscountDvz : Dvz(lineDiscountTotal));
        // Fatura yüzde iskontosu = cari iskontosu (16031)
        if (invoiceDiscountTotal != 0)
            f.Set("ISK_KUL_CARI", 1).Set("ISK_ORAN_CARI", req.Invoice.DiscountRate)
             .Set("ISK_TUTAR_CARI", invoiceDiscountTotal).Set("ISK_TUTAR_CARI_DVZ", eRound ? invoiceDiscountDvz : Dvz(invoiceDiscountTotal));

        // ---- FATURAHR ----
        var hrAliases = new List<string>();
        foreach (var l in calc.Lines)
        {
            var item = req.Items[l.LineNo - 1];
            var st = stocks[item.StockCode.Trim()];
            var alias = $"FATURAHR#{l.LineNo}";
            hrAliases.Add(alias);
            var unit = st.Unit ?? item.Unit;
            var netUnit = l.Quantity == 0 ? 0 : l.Net / l.Quantity;
            var d = dv[l.LineNo - 1];

            var hr = plan.Add("FATURAHR", alias)
                .Set("BLKODU", plan.Generator("FATURAHR_GEN", alias))
                .Set("BLFTKODU", refFatura)
                .Set("SIRA_NO", l.LineNo)
                .Set("BLSTKODU", st.Id)
                .Set("STOKKODU", st.Code)
                .Set("STOK_ADI", LineName(item, st))
                .Set("BIRIMI", unit)
                .Set("BIRIMI_2", unit)
                .Set("BIRIM_CARPANI", 1m)
                .Set("BIRIMLER", st.UnitsBlob)
                .Set("BARKODU", st.Barcode)                 // stok kartındaki ana barkod (UBL satır notu da buradan)
                .Set("MIKTARI", l.Quantity)
                .Set("MIKTARI_2", l.Quantity)
                .Set("KDV_ORANI", l.VatRate)
                .Set("DEPO_ADI", st.Depot ?? settings.DefaultDepot)
                .Set("KPB_FIYATI", l.UnitPrice)
                .Set("KPB_FIYATI_2", l.UnitPrice)
                .Set("KPB_KDV_HARICFY", l.UnitPrice)
                .Set("KPB_IND_FIYAT", netUnit)
                .Set("KPB_ARA_TUTAR", l.Gross)
                .Set("KPB_IND_TUTAR", l.Net)
                .Set("KPB_TOPLAM_TUTAR", l.Net)
                .Set("KPB_KDVLI_TUTAR", l.Total)
                .Set("ISK_SNTUTAR_PRM", l.Net)
                .Set("KPBDVZ", item.UnitPriceFx is null ? 1 : (int?)null);   // alışta fiyat dövizden girildiyse 0 (15660)

            // Hareket iskontosu 1: faturada herhangi bir satırda varsa tüm satırlara ISK_SNTUTAR_1 yazılıyor (16029)
            if (lineDiscountTotal != 0)
            {
                var afterDisc1 = l.Gross - l.LineDiscount;
                hr.Set("ISK_SNTUTAR_1", afterDisc1).Set("ISK_SNTUTAR_1_DVZ", eRound ? d!.Gross - d.LineDisc : Dvz(afterDisc1));
                if (l.LineDiscount != 0)
                    hr.Set("ISK_ORAN_1", l.DiscountRate).Set("ISK_TUTAR_1", l.LineDiscount).Set("ISK_TUTAR_1_DVZ", eRound ? d!.LineDisc : Dvz(l.LineDiscount));
            }
            if (invoiceDiscountTotal != 0)
                hr.Set("ISK_ORAN_CARI", req.Invoice.DiscountRate).Set("ISK_TUTAR_CARI", l.InvoiceDiscount).Set("ISK_SNTUTAR_CARI", l.Net)
                  .Set("ISK_TUTAR_CARI_DVZ", eRound ? d!.InvDisc : Dvz(l.InvoiceDiscount)).Set("ISK_SNTUTAR_CARI_DVZ", eRound ? d!.Net : Dvz(l.Net));
            if (req.Invoice.WithholdingNumerator > 0 && req.Invoice.WithholdingDenominator > 0)
                hr.Set("TEVKIFAT_ORANI_1", req.Invoice.WithholdingNumerator).Set("TEVKIFAT_ORANI_2", req.Invoice.WithholdingDenominator);

            if (rate is not null)
            {
                var dvzNet = eRound ? d!.Net : Dvz(l.Net)!.Value;
                hr.Set("DOVIZ_BIRIMI", rate.Symbol)
                  .Set("DOVIZ_ALIS", rate.Buy)
                  .Set("DOVIZ_SATIS", rate.Sell)
                  .Set("DVZ_FIYATI", eRound ? d!.Price : Dvz(l.UnitPrice))
                  .Set("DVZ_FIYATI_2", eRound ? d!.Price : Dvz(l.UnitPrice))
                  .Set("DVZ_KDV_HARICFY", eRound ? d!.Price : Dvz(l.UnitPrice))
                  .Set("DVZ_IND_FIYAT", eRound ? d!.NetUnit : Dvz(netUnit))
                  .Set("DVZ_ARA_TUTAR", eRound ? d!.Gross : Dvz(l.Gross))
                  .Set("DVZ_IND_TUTAR", dvzNet)
                  .Set("DVZ_TOPLAM_TUTAR", dvzNet)
                  .Set("DVZ_KDVLI_TUTAR", dvzNet * (1 + l.VatRate / 100m))
                  .Set("ISK_SNTUTAR_PRM_DVZ", dvzNet);
            }
        }

        // ---- FATURA_KDV (oran başına) ----
        foreach (var g in calc.VatGroups)
        {
            var alias = $"FATURA_KDV#{g.Rate}";
            var groupWh = req.Invoice.WithholdingNumerator > 0 && req.Invoice.WithholdingDenominator > 0
                ? Round(g.Amount * req.Invoice.WithholdingNumerator / req.Invoice.WithholdingDenominator, calc.Precision)
                : 0m;
            plan.Add("FATURA_KDV", alias)
                .Set("BLKODU", plan.Generator("FATURA_KDV_GEN", alias))
                .Set("BLFTKODU", refFatura)
                .Set("KDV_ORANI", g.Rate)
                .Set("KDV_MATRAHI", g.Base)
                .Set("KDV_TUTARI", g.Amount)
                .Set("SON_KDV", g.Amount - groupWh);
        }

        // ---- FATURA_KUR (kur varsa dövizsiz faturada da yazılıyor, 16030) ----
        if (kur is not null)
        {
            plan.Add("FATURA_KUR", "FATURA_KUR#1")
                .Set("BLKODU", plan.Generator("FATURA_KUR_GEN", "FATURA_KUR#1"))
                .Set("BLFTKODU", refFatura)
                .Set("DOVIZ_BIRIMI", kur.Symbol)
                .Set("DOVIZ_ALIS", kur.Buy)
                .Set("DOVIZ_SATIS", kur.Sell);
        }

        // ---- FATURA_TEVKIFAT_IADE: iadeye konu fatura (WOLVOX "e-Fatura Detaylar → Fatura Bilgileri"), 16046 ----
        if (isReturn)
        {
            plan.Add("FATURA_TEVKIFAT_IADE", "FATURA_TEVKIFAT_IADE#1")
                .Set("BLKODU", plan.Generator("FATURA_TEVKIFAT_IADE_GEN", "FATURA_TEVKIFAT_IADE#1"))
                .Set("BLFTKODU", refFatura)
                .Set("TARIHI", req.Invoice.ReturnOf!.InvoiceDate!.Value.ToDateTime(TimeOnly.MinValue))
                .Set("EVRAK_NO", req.Invoice.ReturnOf.InvoiceNo!.Trim());
        }

        // ---- STOKHR (satır başına, çıkış) ----
        if (settings.PostStockMovement)
        {
            foreach (var l in calc.Lines)
            {
                var item = req.Items[l.LineNo - 1];
                var st = stocks[item.StockCode.Trim()];
                var alias = $"STOKHR#{l.LineNo}";
                var netUnit = l.Quantity == 0 ? 0 : l.Net / l.Quantity;
                var sh = plan.Add("STOKHR", alias)
                    .Set("BLKODU", plan.Generator("STOKHR_GEN", alias))
                    .Set("BLSTKODU", st.Id)
                    .Set("BLFHKODU", new DerivedValue(hrAliases[l.LineNo - 1], hrAliases[l.LineNo - 1], v => v))
                    .Set("ENTEGRASYON", new DerivedValue($"'FT_' || {InvoiceAlias}", InvoiceAlias, v => $"FT_{v}"))
                    .Set("EVRAK_NO", faturaNo)
                    .Set("TARIHI", timeSec)
                    .Set("KAYIT_TARIHI", recSec)
                    .Set("KAYDEDEN", user)
                    .Set("ACIKLAMA", description)
                    .Set("CARIKODU", cust.Code)
                    .Set("DEPO_ADI", st.Depot ?? settings.DefaultDepot)
                    .Set("MIKTARI", l.Quantity)
                    .Set("MIKTAR_2", l.Quantity)
                    .Set("BIRIM_2", st.Unit ?? item.Unit)
                    .Set("KPB_FIYATI", netUnit)
                    .Set("KPB_TUTARI", l.Net)
                    .Set(isPurchase ? "KPB_GMIK" : "KPB_CMIK", l.Quantity)   // alış: giriş (TUTAR_TURU 1); satış: çıkış (boş)
                    .Set(isPurchase ? "KPB_GTUT" : "KPB_CTUT", l.Net)
                    .Set("TUTAR_TURU", isPurchase ? 1 : (int?)null)
                    .Set("MALIYETE_EKLE", 1)
                    .Set("KPBDVZ", item.UnitPriceFx is null ? 1 : (int?)null);
                if (isReturn) sh.Set("IADE", 1);
                if (rate is not null)
                {
                    sh.Set("DOVIZ_KULLAN", 1)
                      .Set("DOVIZ_BIRIMI", rate.Symbol)
                      .Set("DOVIZ_ALIS", rate.Buy)
                      .Set("DOVIZ_SATIS", rate.Sell)
                      .Set("DOVIZ_FIYATI", eRound ? dv[l.LineNo - 1]!.NetUnit : Dvz(netUnit))
                      .Set("DOVIZ_TUTARI", eRound ? dv[l.LineNo - 1]!.Net : Dvz(l.Net));
                }
            }
        }

        // ---- CARIHR (borç) ----
        if (settings.PostCustomerMovement)
        {
            var ch = plan.Add("CARIHR", "CARIHR#1")
                .Set("BLKODU", plan.Generator("CARIHR_GEN", "CARIHR#1"))
                .Set("BLCRKODU", cust.Id)
                .Set("ENTEGRASYON", new DerivedValue($"'FTO_' || {InvoiceAlias}", InvoiceAlias, v => $"FTO_{v}"))
                .Set("EVRAK_NO", faturaNo)
                .Set("TARIHI", timeSec)
                .Set("VADESI", dueDay)                 // FATURA.VADESI ile aynı
                .Set("KAYIT_TARIHI", recSec)
                .Set("KAYDEDEN", user)
                .Set("ACIKLAMA", description)
                .Set("ISLEM_TURU", 9)
                .Set("FATURA_DURUMU", faturaDurumu)
                .Set(isPurchase ? "KPB_ATUT" : "KPB_BTUT", calc.GrandTotal)   // alış: tedarikçiye alacak (15513)
                .Set("KPBDVZ", isPurchase ? (int?)null : 1)                    // alışta yazılmıyor (15513)
                .Set("MUH_DURUM", isPurchase ? 1 : (int?)null);                // alışta 1 (15513)
            if (rate is not null)
            {
                ch.Set("DOVIZ_KULLAN", 1)
                  .Set("DOVIZ_BIRIMI", rate.Symbol)
                  .Set("DOVIZ_ALIS", rate.Buy)
                  .Set("DOVIZ_SATIS", rate.Sell)
                  .Set(isPurchase ? "DVZ_ATUT" : "DVZ_BTUT", genelDvz);
            }
        }

        // ---- Kapalı fatura: tahsilat (CARIHR alacak, FTK_) + kasa girişi (KASAHR), 16030 ile doğrulandı ----
        if (req.Invoice.Closed)
        {
            const string tahsilatAlias = "CARIHR#TAHSILAT";
            // Dövizli kapalı fatura (16032): tahsilat ve kasa tutarının dövizi = round4(genel toplam / satış kuru)
            var tahsilatDvz = rate is null ? (decimal?)null : eRound ? Round(genelDvz!.Value, settings.CurrencyPrecision) : Round(calc.GrandTotal / rate.Sell, settings.CurrencyPrecision);
            var th = plan.Add("CARIHR", tahsilatAlias)
                .Set("BLKODU", plan.Generator("CARIHR_GEN", tahsilatAlias))
                .Set("BLCRKODU", cust.Id)
                .Set("ENTEGRASYON", new DerivedValue($"'FTK_' || {InvoiceAlias}", InvoiceAlias, v => $"FTK_{v}"))
                .Set("EVRAK_NO", faturaNo)
                .Set("TARIHI", time)                   // borç kaydından farklı olarak milisaniyeli
                .Set("VADESI", day)                    // tahsilat: fatura günü (geriye tarihli 2 örnek)
                .Set("KAYIT_TARIHI", rec)
                .Set("KAYDEDEN", user)
                .Set("ACIKLAMA", description)
                .Set("KASA_ADI", cashName)
                .Set("ISLEM_TURU", 3)                  // kasa tahsilatı
                .Set("KPB_ATUT", calc.GrandTotal)      // alacak
                .Set("KPBDVZ", 1);

            var kh = plan.Add("KASAHR", "KASAHR#1")
                .Set("BLKODU", plan.Generator("KASAHR_GEN", "KASAHR#1"))
                .Set("BLCHKODU", new DerivedValue(tahsilatAlias, tahsilatAlias, v => v))
                .Set("BLCRKODU", cust.Id)
                .Set("KASA_ADI", cashName)
                .Set("EVRAK_NO", faturaNo)
                .Set("TARIHI", timeSec)
                .Set("KAYIT_TARIHI", recSec)
                .Set("KAYDEDEN", user)
                .Set("ACIKLAMA", description)
                .Set("KPB_GLTUT", calc.GrandTotal)     // kasa girişi
                .Set("KPBDVZ", 1);

            if (rate is not null)
            {
                th.Set("DOVIZ_KULLAN", 1).Set("DOVIZ_BIRIMI", rate.Symbol).Set("DOVIZ_ALIS", rate.Buy).Set("DOVIZ_SATIS", rate.Sell)
                  .Set("DVZ_ATUT", tahsilatDvz);
                kh.Set("DOVIZ_KULLAN", 1).Set("DOVIZ_BIRIMI", rate.Symbol).Set("DOVIZ_ALIS", rate.Buy).Set("DOVIZ_SATIS", rate.Sell)
                  .Set("DVZ_GLTUT", tahsilatDvz);
            }
        }

        return plan;
    }

    /// <summary>FATURA.EFATURA_SENARYO: istekteki senaryo (TEMEL 1 / TICARI 2), yoksa cari kartı.</summary>
    public static int? Scenario(InvoiceRequest req, CustomerDetails cust) =>
        req.Invoice.Scenario switch { "TEMEL" => 1, "TICARI" => 2, _ => cust.EInvoiceScenario };

    private static string Fit(string s, int max) => s.Length <= max ? s : s[..max];

    private static DateTime TruncateToSecond(DateTime t) => new(t.Year, t.Month, t.Day, t.Hour, t.Minute, t.Second);

    private static decimal Round(decimal v, int digits) => Math.Round(v, digits, MidpointRounding.AwayFromZero);
    private static decimal? Round(decimal? v, int digits) => v is null ? null : Round(v.Value, digits);

    private static string? JoinName(string? first, string? last)
    {
        var s = string.Join(' ', new[] { first, last }.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!.Trim()));
        return s.Length == 0 ? null : s;
    }
}
