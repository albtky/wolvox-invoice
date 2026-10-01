using System.Globalization;
using Wolvox.Invoice.Adapters.Wolvox.Write;
using Wolvox.Invoice.Edm.Ubl;

namespace Wolvox.Invoice.Adapters.Wolvox.EInvoice;

/// <summary>
/// WOLVOX'a kaydedilmiş satış faturası (FATURA/FATURAHR/FATURA_KDV) → <see cref="UblInvoice"/>.
/// Kurallar WOLVOX'un EDM'ye gönderdiği referans XML'lerden (docs/edm-integration.md):
///   - Profil: EFATURA_TURU 2 → EARSIVFATURA; 1 → EFATURA_SENARYO 1 TEMELFATURA / 2 TICARIFATURA (KAMU doğrulanmadı)
///   - Notlar: [ACIKLAMA_2], DVZ_KUR, Fatura Vadesi, ACIKLAMA, E_MAIL, YAZI_ILE (CARI_BAKIYE kullanıcı kararıyla yok)
///   - DVZ_KUR: WOLVOX döviz kartındaki (eski) kuru yazıyor; kullanıcı kararıyla fatura anındaki kur yazılır
///   - Alıcı: VKN → PartyName; TCKN → Person(FirstName = unvan, FamilyName = ".")
///   - Satır notu: [FATURAHR.BARKODU|](Memo)||| (WOLVOX'un gönderdiği biçim)
/// </summary>
public static class UblFromWolvox
{
    private static readonly CultureInfo Tr = CultureInfo.GetCultureInfo("tr-TR");

    public sealed record Options(
        UblParty Supplier,
        byte[]? Xslt,
        IReadOnlyList<(string Symbol, decimal Sell)> Rates,   // DVZ_KUR notu (fatura anındaki kurlar)
        string? Id = null,                                     // GİB no; null → FATURA.EFATURA_FATURANO
        Guid? Uuid = null,                                     // null → FATURA.EFATURA_GUID, o da yoksa yeni
        string? SendingType = null,                            // e-Arşiv; null → EFATURA_GONDTIPI (1 = KAGIT)
        DateTime? XsltDate = null,
        UblInternetSale? InternetSale = null);                // web satışı: gönderim tipi ELEKTRONIK + GİB internet satışı alanları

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

        // KAMU (PBE2026000000401 / 15949): EFATURA_HBIRIMI_VERGINO dolu → ProfileID KAMU + BuyerCustomerParty (harcama birimi)
        // + PaymentMeans (30, IBAN). Alıcı kurum adı/adresi ve IBAN kaynağı doğrulanmadı → üretilmez.
        if (Str(f, "EFATURA_HBIRIMI_VERGINO") is not null)
            throw new NotSupportedException("KAMU faturası (harcama birimi VKN dolu) için UBL üretimi henüz doğrulanmadı.");

        var turu = Int(f, "EFATURA_TURU");
        var profile = turu switch
        {
            2 => UblProfile.EArsivFatura,
            1 => Int(f, "EFATURA_SENARYO") switch
            {
                1 => UblProfile.TemelFatura,
                2 => UblProfile.TicariFatura,
                var s => throw new NotSupportedException($"EFATURA_SENARYO={s} için UBL profili doğrulanmadı."),
            },
            _ => throw new InvalidOperationException($"EFATURA_TURU={turu}: e-belge faturası değil."),
        };

        if (o.InternetSale is not null && profile != UblProfile.EArsivFatura)
            throw new NotSupportedException("İnternet satışı bilgisi yalnızca e-Arşiv faturada doğrulandı (alıcı e-Fatura mükellefi).");
        if (o.InternetSale is not null && Str(f, "E_MAIL") is null)
            throw new InvalidOperationException("İnternet satışında fatura elektronik teslim edilir: carinin e-posta adresi (FATURA.E_MAIL) boş.");

        var at = (DateTime)f["TARIHI"]!;
        var payable = Dec(f, "TOPLAM_GENEL_KPB");
        var notes = new List<string>();
        // Fatura notu satır satır ayrı Note (PBS2026000000123: 4 satırlık not → 4 Note)
        if (Str(f, "ACIKLAMA_2") is { } note)
            notes.AddRange(note.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.None).Where(s => s.Length > 0));
        notes.Add("DVZ_KUR:" + string.Join(",", o.Rates.Select(r => $"{r.Symbol}=S_{r.Sell.ToString("0.0000", Tr)}")));
        if (f["VADESI"] is DateTime vade) notes.Add($"Fatura Vadesi : {vade.ToString("d.MM.yyyy", CultureInfo.InvariantCulture)}");
        notes.Add($"ACIKLAMA:{Str(f, "ACIKLAMA")}");
        notes.Add($"E_MAIL:{Str(f, "E_MAIL")}");
        notes.Add($"YAZI_ILE:{TurkishAmountInWords.Format(payable)}");

        var ublLines = lines.Select((h, i) =>
        {
            var gross = Dec(h, "KPB_ARA_TUTAR");
            var net = Dec(h, "KPB_TOPLAM_TUTAR");
            var rate = Dec(h, "KDV_ORANI");
            return new UblLine(
                No: i + 1,
                Quantity: Dec(h, "MIKTARI"),
                UnitCode: UnitCodes.For(Str(h, "BIRIMI")),
                LineExtension: net,
                Allowance: Allowance(h, gross, net),
                VatRate: rate,
                VatAmount: Dec(h, "KPB_KDVLI_TUTAR") - net,
                ItemName: Str(h, "STOK_ADI") ?? "",
                ItemCode: Str(h, "STOKKODU"),
                Price: Dec(h, "KPB_FIYATI"),
                Note: (Str(h, "BARKODU") is { } bc ? bc + "|" : "") + "(Memo)|||");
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
            Customer: Customer(f),
            Taxes: kdv.Select(k => new UblTaxSubtotal(Dec(k, "KDV_ORANI"), Dec(k, "KDV_MATRAHI"), Dec(k, "KDV_TUTARI"))).ToList(),
            LineExtensionTotal: Dec(f, "TOPLAM_ALT_KPB"),
            TaxExclusive: Dec(f, "TOPLAM_ARA_KPB"),
            TaxInclusive: payable,
            AllowanceTotal: Dec(f, "TOPLAM_ISK_KPB"),
            Payable: payable,
            Lines: ublLines,
            InternetSale: o.InternetSale);
    }

    private static UblAllowance? Allowance(Dictionary<string, object?> h, decimal gross, decimal net)
    {
        var disc = gross - net;
        if (disc == 0) return null;
        // Oranlı: hareket iskontosu 1 veya cari iskontosu (PBE2026000000429: MultiplierFactorNumeric 0.1); tutar (stok) iskontosu oransız (PBS2026000000125)
        var rate = Dec(h, "ISK_ORAN_1") is var r1 and not 0 ? r1 : Dec(h, "ISK_ORAN_CARI") is var rc and not 0 ? rc : (decimal?)null;
        return new UblAllowance(rate / 100m, disc, gross);
    }

    private static UblParty Customer(Dictionary<string, object?> f)
    {
        var taxNo = Str(f, "VERGI_NO") ?? throw new InvalidOperationException("Faturada VERGI_NO (VKN/TCKN) yok.");
        var isVkn = taxNo.Length == 10;
        var name = Str(f, "TICARI_UNVANI") ?? Str(f, "ADI_SOYADI") ?? "";
        return new UblParty(
            SchemeId: isVkn ? "VKN" : "TCKN",
            Id: taxNo,
            PartyName: isVkn ? name : null,
            FirstName: isVkn ? null : name,
            FamilyName: isVkn ? null : ".",
            Address: new UblAddress(Str(f, "ADRESI"), Str(f, "ILCESI"), Str(f, "ILI"), Str(f, "ULKESI")),
            TaxOffice: Str(f, "VERGI_DAIRESI"),
            Phone: Str(f, "TEL1"),
            Email: Str(f, "E_MAIL"),
            AddressHasIdElement: true);
    }

    private static string? Str(Dictionary<string, object?> row, string col) =>
        row.GetValueOrDefault(col) is { } v && v.ToString()!.Trim() is { Length: > 0 } s ? s : null;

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
