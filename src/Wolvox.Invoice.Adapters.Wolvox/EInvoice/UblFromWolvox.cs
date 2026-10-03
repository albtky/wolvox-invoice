using System.Globalization;
using Wolvox.Invoice.Adapters.Wolvox.Write;
using Wolvox.Invoice.Edm.Ubl;

namespace Wolvox.Invoice.Adapters.Wolvox.EInvoice;

/// <summary>
/// WOLVOX'a kaydedilmiş satış faturası (FATURA/FATURAHR/FATURA_KDV) → <see cref="UblInvoice"/>.
/// Kurallar WOLVOX'un EDM'ye gönderdiği referans XML'lerden (docs/edm-integration.md):
///   - Profil: EFATURA_TURU 2 → EARSIVFATURA; 1 → EFATURA_SENARYO 1 TEMELFATURA (harcama birimi doluysa KAMU) / 2 TICARIFATURA
///   - Notlar: [ACIKLAMA_2], DVZ_KUR, Fatura Vadesi, ACIKLAMA, E_MAIL, YAZI_ILE (CARI_BAKIYE kullanıcı kararıyla yok)
///   - DVZ_KUR: WOLVOX döviz kartındaki (eski) kuru yazıyor; kullanıcı kararıyla fatura anındaki kur yazılır
///   - Alıcı: VKN → PartyName; TCKN → Person(FirstName = unvan, FamilyName = ".")
///   - Satır notu: [FATURAHR.BARKODU|](Memo)||| (WOLVOX'un gönderdiği biçim)
/// </summary>
public static class UblFromWolvox
{
    private static readonly CultureInfo Tr = CultureInfo.GetCultureInfo("tr-TR");

    public const string InternetSaleStatement = "Bu satış internet üzerinden yapılmıştır.";

    public sealed record Options(
        UblParty Supplier,
        byte[]? Xslt,
        IReadOnlyList<(string Symbol, decimal Sell)> Rates,   // DVZ_KUR notu (fatura anındaki kurlar)
        string? Id = null,                                     // GİB no; null → FATURA.EFATURA_FATURANO
        Guid? Uuid = null,                                     // null → FATURA.EFATURA_GUID, o da yoksa yeni
        string? SendingType = null,                            // e-Arşiv; null → EFATURA_GONDTIPI (1 = KAGIT)
        DateTime? XsltDate = null,
        int PricePrecision = 3,                                // AYAR.STOK_FIYAT_HASSASIYETI
        UblInternetSale? InternetSale = null,                 // web satışı: gönderim tipi ELEKTRONIK + GİB internet satışı alanları
        UblKamu? Kamu = null,                                  // KAMU: alıcı kurum (harcama birimi carisi) + firma IBAN'ı
        CustomerDetails? CustomerCard = null);                 // alıcı bilgisi gönderim anındaki cari kartından (WOLVOX gibi); null → FATURA kopyası

    /// <summary>İstekteki internet satışı bilgisi → UBL modeli (doğrulama InvoiceValidator'da yapılmış olmalı).</summary>
    public static UblInternetSale? InternetSaleFrom(global::Wolvox.Invoice.Core.Invoice.InvoiceRequest request)
    {
        if (request.Invoice.InternetSale is not { } s) return null;
        var c = s.Carrier!;
        var vkn = !string.IsNullOrWhiteSpace(c.TaxNumber);
        return new UblInternetSale(
            s.WebAddress!.Trim(), s.PaymentMethod!, global::Wolvox.Invoice.Core.Validation.InvoiceValidator.PaymentMeansCodes[s.PaymentMethod!],
            s.PaymentIntermediary?.Trim(), s.PaymentNote?.Trim(), s.PaymentDate!.Value, s.ShipmentDate!.Value,
            vkn ? "VKN" : "TCKN", (vkn ? c.TaxNumber : c.TcNumber)!.Trim(), c.Name!.Trim());
    }

    public static UblInvoice Build(GoldenInvoiceReader.GoldenInvoice src, Options o)
    {
        var f = src.Tables["FATURA"][0];
        var lines = src.Tables["FATURAHR"];
        var kdv = src.Tables["FATURA_KDV"];

        // KAMU (PBE2026000000401–427 / 15949…16017): e-Fatura + temel senaryo + EFATURA_HBIRIMI_VERGINO dolu → ProfileID KAMU
        // + BuyerCustomerParty + PaymentMeans (30, IBAN). Harcama birimi TICARI senaryoda yok sayılıyor (16031 → PBE2026000000429).
        var isKamu = IsKamu(f);
        if (isKamu)
        {
            var hbirimi = Str(f, "EFATURA_HBIRIMI_VERGINO")!;
            // 342 KAMU faturasının 341'inde harcama birimi = faturanın carisi; farklı olan tek fatura (14963) gönderilmemiş → doğrulanmadı
            if (hbirimi != Str(f, "VERGI_NO"))
                throw new NotSupportedException("KAMU faturası: harcama birimi VKN'si faturanın carisinden farklı; bu durum doğrulanmadı.");
            if (hbirimi.Length != 10)
                throw new NotSupportedException("KAMU faturası: harcama birimi TCKN; bu durum doğrulanmadı (yalnızca VKN).");
            if (o.Kamu is null)
                throw new InvalidOperationException("KAMU faturası: alıcı kurum ve ödeme hesabı (IBAN) verilmedi.");
            if (o.Kamu.BuyerVkn != hbirimi)
                throw new InvalidOperationException("KAMU faturası: alıcı kurum VKN'si harcama birimi VKN'siyle aynı değil.");
        }

        // Döviz (USD) belge: EFATURA_HESAP=2 (PBE2026000000396/398/399/404/423 ↔ 15924/15941/15942/15960/16016).
        // Tutarlar *_DVZ alanlarından, kur FATURA_KUR $ satış (PricingExchangeRate), başlık KDV alt toplamı TL / kur.
        var usd = Int(f, "EFATURA_HESAP") == 2;
        double fx = 0;
        if (usd)
        {
            if (Int(f, "DOVIZ_KULLAN") != 1 || Str(f, "DOVIZ_BIRIMI") != "$")
                throw new NotSupportedException("Döviz belge yalnızca dolar ($) takipli faturada doğrulandı.");
            var kur = src.Tables.GetValueOrDefault("FATURA_KUR")?.FirstOrDefault(r => Str(r, "DOVIZ_BIRIMI") == "$")
                      ?? throw new InvalidOperationException("Döviz belgede FATURA_KUR ($) satırı yok.");
            fx = Convert.ToDouble(kur["DOVIZ_SATIS"], CultureInfo.InvariantCulture);
            if (fx <= 0) throw new InvalidOperationException("Döviz belgede kur sıfır.");
            if (lines.Any(h => Dec(h, "DVZ_ARA_TUTAR") != Dec(h, "DVZ_TOPLAM_TUTAR")))
                throw new NotSupportedException("İskontolu döviz belge doğrulanmadı.");
            if (isKamu) throw new NotSupportedException("Döviz cinsinden KAMU faturası doğrulanmadı.");
            if (o.InternetSale is not null) throw new NotSupportedException("Döviz cinsinden internet satışı doğrulanmadı.");
        }
        string C(string tl, string dvz) => usd ? dvz : tl;   // TL / döviz kolonu

        // Tutar bazlı fatura (cari) iskontosu satırlara dağıtılınca WOLVOX iskontoyu yuvarlamadan yazıyor (15873 → PBE2026000000383:
        // 457.7465 / 26666.6666666667); yüzde iskontoda 2 hane (PBE2026000000429). API yalnızca yüzde iskonto üretir.
        if (lines.Any(h => Dec(h, "ISK_TUTAR_CARI") != 0 && Dec(h, "ISK_ORAN_CARI") == 0))
            throw new NotSupportedException("Tutar bazlı fatura iskontosu (ISK_TUTAR_CARI, oransız) için UBL doğrulanmadı.");

        var turu = Int(f, "EFATURA_TURU");
        var profile = turu switch
        {
            2 => UblProfile.EArsivFatura,
            1 => Int(f, "EFATURA_SENARYO") switch
            {
                1 => isKamu ? UblProfile.Kamu : UblProfile.TemelFatura,
                2 => UblProfile.TicariFatura,
                var s => throw new NotSupportedException($"EFATURA_SENARYO={s} için UBL profili doğrulanmadı."),
            },
            _ => throw new InvalidOperationException($"EFATURA_TURU={turu}: e-belge faturası değil."),
        };

        if (o.InternetSale is not null && profile != UblProfile.EArsivFatura)
            throw new NotSupportedException("İnternet satışı bilgisi yalnızca e-Arşiv faturada doğrulandı (alıcı e-Fatura mükellefi).");
        if (o.InternetSale is not null && Str(f, "E_MAIL") is null)
            throw new InvalidOperationException("İnternet satışında fatura elektronik teslim edilir: carinin e-posta adresi (FATURA.E_MAIL) boş.");

        // İade (16046 / PBE2025000000605): EFATURA_TIPI IADE → InvoiceTypeCode IADE + BillingReference (FATURA_TEVKIFAT_IADE)
        var isReturn = string.Equals(Str(f, "EFATURA_TIPI"), "IADE", StringComparison.Ordinal);
        if (isReturn && usd) throw new NotSupportedException("Döviz cinsinden iade faturası doğrulanmadı.");
        if (isReturn && src.Tables.GetValueOrDefault("FATURA_TEVKIFAT_IADE") is not { Count: > 0 })
            throw new InvalidOperationException("İade faturasında iadeye konu fatura (FATURA_TEVKIFAT_IADE) yok.");
        if (!isReturn && Str(f, "EFATURA_TIPI") is { } tip && tip != "SATIS")
            throw new NotSupportedException($"EFATURA_TIPI={tip} için UBL üretimi doğrulanmadı.");

        var at = (DateTime)f["TARIHI"]!;
        var payable = Dec(f, C("TOPLAM_GENEL_KPB", "TOPLAM_GENEL_DVZ"));
        var currency = usd ? "USD" : "TRY";
        var notes = new List<string>();
        // Fatura notu satır satır ayrı Note (PBS2026000000123: 4 satırlık not → 4 Note)
        if (Str(f, "ACIKLAMA_2") is { } note)
            notes.AddRange(note.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.None).Select(s => s.Trim()).Where(s => s.Length > 0));   // WOLVOX satır sonu boşluğunu siler (PBE2025000000605)
        notes.Add("DVZ_KUR:" + string.Join(",", o.Rates.Select(r => $"{r.Symbol}=S_{r.Sell.ToString("0.0000", Tr)}")));
        if (f["VADESI"] is DateTime vade) notes.Add($"Fatura Vadesi : {vade.ToString("d.MM.yyyy", CultureInfo.InvariantCulture)}");
        // Baştaki boşluk korunur, sondaki silinir (PBB2026000000022 "ACIKLAMA: MSI MB …"; PBE2026000000404 "EPSON 103 " → "EPSON 103")
        notes.Add($"ACIKLAMA:{Raw(f, "ACIKLAMA")?.TrimEnd()}");
        notes.Add($"E_MAIL:{Str(f, "E_MAIL")}");
        notes.Add($"YAZI_ILE:{TurkishAmountInWords.Format(payable, currency)}");   // kuruş/sent kesilir
        // İnternet satışı (VUK 433/509): faturada bu ifade bulunmalı; WOLVOX şablonu yazmıyor (kullanıcı kararı 2026-10-02).
        // EDM iade bölümü notlarını bundan sonra kendisi ekler.
        if (o.InternetSale is not null) notes.Add(InternetSaleStatement);

        var ublLines = lines.Select((h, i) =>
        {
            var gross = Dec(h, C("KPB_ARA_TUTAR", "DVZ_ARA_TUTAR"));
            var net = Dec(h, C("KPB_TOPLAM_TUTAR", "DVZ_TOPLAM_TUTAR"));
            var rate = Dec(h, "KDV_ORANI");
            return new UblLine(
                No: i + 1,
                Quantity: Dec(h, "MIKTARI"),
                UnitCode: UnitCodes.For(Str(h, "BIRIMI")),
                LineExtension: R2(net),
                Allowance: Allowance(h, gross, net),
                VatRate: rate,
                // ham, double farkı (WOLVOX: 183.333333333333, 33.3333333333333; USD 3540.2496 − 2950.208 = 590.0416)
                VatAmount: LineVat(h, C("KPB_KDVLI_TUTAR", "DVZ_KDVLI_TUTAR"), C("KPB_TOPLAM_TUTAR", "DVZ_TOPLAM_TUTAR")),
                ItemName: Str(h, "STOK_ADI") ?? "",
                ItemCode: Str(h, "STOKKODU"),
                // KDV hariç birim fiyat, stok fiyat hassasiyetine (KDV dahil girişte 1100 → 916.667, PBB2026000000024; USD 184.388)
                Price: Math.Round(Dec(h, C("KPB_KDV_HARICFY", "DVZ_KDV_HARICFY")) is var hf and not 0 ? hf : Dec(h, C("KPB_FIYATI", "DVZ_FIYATI")),
                    o.PricePrecision, MidpointRounding.AwayFromZero),
                Note: (Raw(h, "BARKODU") is { } bc ? bc + "|" : "") + "(Memo)|||");   // barkod kırpılmaz ("SSDDİSK |", PBB2026000000022)
        }).ToList();

        var erpNo = Str(f, "FATURA_NO_ERP") ?? Str(f, "FATURA_NO") ?? "";
        var uuid = o.Uuid ?? (Guid.TryParse(Str(f, "EFATURA_GUID"), out var g) ? g : Guid.NewGuid());
        return new UblInvoice(
            Profile: profile,
            Id: o.Id ?? Str(f, "EFATURA_FATURANO"),
            Uuid: uuid,
            IssueAt: at,
            Notes: notes,
            SendingType: profile == UblProfile.EArsivFatura
                ? o.InternetSale is not null ? "ELEKTRONIK" : o.SendingType ?? (Int(f, "EFATURA_GONDTIPI") == 1 ? "KAGIT" : "ELEKTRONIK")
                : null,
            ErpNumber: erpNo,
            Xslt: o.Xslt is null ? null : new UblXslt(Guid.NewGuid(), DateOnly.FromDateTime(o.XsltDate ?? DateTime.Now), o.Xslt),
            Supplier: o.Supplier,
            Customer: Customer(f, o.CustomerCard),
            // Matrah ve toplamlar 2 hane, KDV alt toplamı veritabanındaki gibi (4 hane; PBB2026000000024: 916.67 / 183.3333).
            // USD: FATURA_KDV (TL) / kur — matrah 2 hane, KDV ham double bölümü (PBE2026000000423: 144200/48.878 → 2950.2, 28840/48.878 → 590.040509022464)
            Taxes: kdv.Select(k => usd
                ? new UblTaxSubtotal(Dec(k, "KDV_ORANI"), R2(G15(Dbl(k, "KDV_MATRAHI") / fx)), G15(Dbl(k, "KDV_TUTARI") / fx))
                : new UblTaxSubtotal(Dec(k, "KDV_ORANI"), R2(Dec(k, "KDV_MATRAHI")), Dec(k, "KDV_TUTARI"))).ToList(),
            LineExtensionTotal: R2(Dec(f, C("TOPLAM_ALT_KPB", "TOPLAM_ALT_DVZ"))),
            TaxExclusive: R2(Dec(f, C("TOPLAM_ARA_KPB", "TOPLAM_ARA_DVZ"))),
            TaxInclusive: R2(payable),
            AllowanceTotal: R2(Dec(f, C("TOPLAM_ISK_KPB", "TOPLAM_ISK_DVZ"))),
            Payable: R2(payable),
            Currency: currency,
            ExchangeRate: usd ? new UblExchangeRate("USD", "TRY", G15(fx)) : null,
            Lines: ublLines,
            InternetSale: o.InternetSale,
            InvoiceTypeCode: isReturn ? "IADE" : "SATIS",
            BillingReferences: isReturn
                ? src.Tables.GetValueOrDefault("FATURA_TEVKIFAT_IADE", new())
                    .Select(r => new UblBillingReference(Str(r, "EVRAK_NO") ?? "", DateOnly.FromDateTime((DateTime)r["TARIHI"]!))).ToList()
                : null,
            Kamu: isKamu ? o.Kamu : null);
    }

    /// <summary>KAMU profili: e-Fatura (EFATURA_TURU 1) + temel senaryo + harcama birimi VKN'si dolu.</summary>
    public static bool IsKamu(Dictionary<string, object?> fatura) =>
        Str(fatura, "EFATURA_HBIRIMI_VERGINO") is not null && Int(fatura, "EFATURA_TURU") == 1 && Int(fatura, "EFATURA_SENARYO") == 1;

    private static UblAllowance? Allowance(Dictionary<string, object?> h, decimal gross, decimal net)
    {
        var disc = gross - net;
        if (disc == 0) return null;   // döviz belgede iskonto yukarıda reddedilir (doğrulanmadı)
        // Oranlı: hareket iskontosu 1 veya cari iskontosu (PBE2026000000429: MultiplierFactorNumeric 0.1); tutar (stok) iskontosu oransız (PBS2026000000125)
        var rate = Dec(h, "ISK_ORAN_1") is var r1 and not 0 ? r1 : Dec(h, "ISK_ORAN_CARI") is var rc and not 0 ? rc : (decimal?)null;
        return new UblAllowance(rate / 100m, R2(disc), R2(gross));
    }

    /// <summary>
    /// Alıcı. WOLVOX ad/vergi dairesi/adresi gönderim anındaki cari kartından alıyor, faturadaki kopyadan değil
    /// (15998 → PBE2026000000419: kart fatura kaydından sonra değişmiş, UBL'de kartın son hali; 15964 → 405: "ALEMDAR").
    /// Adresteki satır sonu tek boşluk (16017 → PBE2026000000424). Kimlik (VKN/TCKN) faturadan; kartla uyuşmazsa durur.
    /// </summary>
    private static UblParty Customer(Dictionary<string, object?> f, CustomerDetails? card)
    {
        var taxNo = Str(f, "VERGI_NO") ?? throw new InvalidOperationException("Faturada VERGI_NO (VKN/TCKN) yok.");
        if (card is not null && taxNo != card.TaxNumber?.Trim() && taxNo != card.TcNumber?.Trim())
            throw new InvalidOperationException("Faturadaki VKN/TCKN cari kartındakiyle aynı değil (kart fatura sonrası değişmiş); e-belge durduruldu.");
        var isVkn = taxNo.Length == 10;
        var name = card is not null
            ? T(card.TradeName) ?? T(string.Join(' ', new[] { card.FirstName, card.LastName }.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!.Trim()))) ?? ""
            : Str(f, "TICARI_UNVANI") ?? Str(f, "ADI_SOYADI") ?? "";
        return new UblParty(
            SchemeId: isVkn ? "VKN" : "TCKN",
            Id: taxNo,
            PartyName: isVkn ? name : null,
            FirstName: isVkn ? null : name,
            FamilyName: isVkn ? null : ".",
            Address: card is not null
                ? new UblAddress(OneLine(card.Address), T(card.District), T(card.City), T(card.Country))
                : new UblAddress(OneLine(Str(f, "ADRESI")), Str(f, "ILCESI"), Str(f, "ILI"), Str(f, "ULKESI")),
            TaxOffice: card is not null ? T(card.TaxOffice) : Str(f, "VERGI_DAIRESI"),
            Phone: card is not null ? T(card.Phone) : Str(f, "TEL1"),
            Email: card is not null ? T(card.Email) : Str(f, "E_MAIL"),
            AddressHasIdElement: true);
    }

    private static string? T(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static string? OneLine(string? s) =>
        T(s)?.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ');

    /// <summary>Satır KDV'si: WOLVOX double farkını 15 anlamlı haneyle yazıyor (35000 − 29166.6666666667 → 5833.33333333333).</summary>
    private static decimal LineVat(Dictionary<string, object?> h, string withVatCol, string netCol)
    {
        var (a, b) = (h.GetValueOrDefault(withVatCol), h.GetValueOrDefault(netCol));
        if (a is not double && b is not double) return Dec(h, withVatCol) - Dec(h, netCol);
        return G15(Convert.ToDouble(a ?? 0d, CultureInfo.InvariantCulture) - Convert.ToDouble(b ?? 0d, CultureInfo.InvariantCulture));
    }

    /// <summary>double → decimal, 15 anlamlı hane (WOLVOX'un yazdığı biçim).</summary>
    private static decimal G15(double d) =>
        decimal.Parse(d.ToString("G15", CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture);

    private static double Dbl(Dictionary<string, object?> row, string col) =>
        row.GetValueOrDefault(col) is { } v ? Convert.ToDouble(v, CultureInfo.InvariantCulture) : 0d;

    /// <summary>UBL tutarları 2 hane (WOLVOX: satır/matrah/toplamlar; satır KDV'si hariç).</summary>
    private static decimal R2(decimal v) => Math.Round(v, 2, MidpointRounding.AwayFromZero);

    private static string? Str(Dictionary<string, object?> row, string col) =>
        row.GetValueOrDefault(col) is { } v && v.ToString()!.Trim() is { Length: > 0 } s ? s : null;

    /// <summary>Saklandığı gibi (kırpmadan); yalnızca boşluksa null. WOLVOX bazı alanları XML'e olduğu gibi koyuyor.</summary>
    private static string? Raw(Dictionary<string, object?> row, string col) =>
        row.GetValueOrDefault(col) is string s && !string.IsNullOrWhiteSpace(s) ? s : null;

    private static int Int(Dictionary<string, object?> row, string col) =>
        row.GetValueOrDefault(col) is { } v ? Convert.ToInt32(v, CultureInfo.InvariantCulture) : 0;

    /// <summary>DOUBLE kolonlar: 15 anlamlı haneye yuvarlayarak decimal (WolvoxReadOnlyDb.GetDecimalFromDouble ile aynı amaç).</summary>
    private static decimal Dec(Dictionary<string, object?> row, string col) => row.GetValueOrDefault(col) switch
    {
        null => 0m,
        double d => decimal.Parse(d.ToString("G15", CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture),
        float s => decimal.Parse(s.ToString("G7", CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture),
        var v => Convert.ToDecimal(v, CultureInfo.InvariantCulture),
    };
}
