using Wolvox.Invoice.Core.Cards;

namespace Wolvox.Invoice.Adapters.Wolvox.Write;

/// <summary>AYAR'daki kart açılış varsayılanları (WOLVOX yeni kartı bunlarla açıyor; referans kartlarla aynı değerler).</summary>
public sealed record CardSettings(
    string? Depot,                // AYAR.DEPO_ADI → STOK.DEPO_ADI (PRODOSMAGAZA)
    string Unit,                  // AYAR.STOK_BIRIMI ('Adet') → STOK.BIRIMI ('ADET', büyük harf)
    int OrderAdd,                 // AYAR.STOK_SIP_EKLE → STOK.SIPARIS_EKLE
    decimal OrderMinimum,         // AYAR.STOK_SIP_MIN_MIKTAR → STOK.SIPARIS_MINIMUM_MIKTAR
    decimal OrderQuantity,        // AYAR.STOK_SIP_EKLN_MIKTAR → STOK.SIPARIS_EKLENECEK_MIKTAR
    int BarcodeType,              // AYAR.STOK_BARKOD_TIPI → STOK.BARKOD_TIPI
    int SerialLotCostMatch,       // AYAR.STOK_SERILOT_MLYESLS → STOK.SERILOT_MALIYET_ESLESTIR
    int CreditLimitWarning,       // AYAR.CARI_KREDI_LIMIT_UYARI → CARI.KREDI_LIMIT_UYARI
    string QrTransfer = "0",      // AYAR.CARI_KAREKOD_TRSALAN → CARI.KAREKOD_TRSALAN (VARCHAR; referanslarda '0')
int BalanceWarning = 0);      // AYAR.STOK_BAKIYE_UYARI → STOK.BAKIYE_UYARI (001: 0 → yazılmaz; 007: 1, referans stok 10189)

/// <summary>
/// Yeni cari / stok kartının WOLVOX'ta ilk kayıtta yazılan satırları. Saf fonksiyon (DB'ye erişmez).
/// Kaynak: WOLVOX'un açtığı referans kartlar (WEB): CARI 7196 (VKN, e-Fatura), 7195 (VKN, e-Arşiv), 7197 (TCKN, TEST_CARI);
/// STOK 12007 (TEST-STOK, fiyatsız), 12006 (8 fiyat satırı, TL), 11841 (8 fiyat satırı, $). Kart açılışında yazılan tek tablolar
/// CARI / STOK (+ fiyat girildiyse STOK_FIYAT); WEBENT_LOG_TABLE'ı trigger yazar (docs/wolvox-diff-test-cards.md).
///
/// Bilinçli farklar: CARI.WEB_USER_PASSW (WOLVOX'un B2B web portalı şifresi; WOLVOX kendisi üretiyor) yazılmaz;
/// CARI.EIRSALIYE_KULLAN yazılmaz (e-İrsaliye mükellefiyeti GİB listesinde yok); POSTA_KODU_1 / CEP_TEL formda yok;
/// TEL1 yalnızca rakam (WOLVOX yazıldığı gibi saklıyor: '0262 333 33 33' / '2623333333').
/// </summary>
public static class CardPlanBuilder
{
    public const string CustomerAlias = "CARI#1";
    public const string StockAlias = "STOK#1";
    public const string CounterAlias = "SAYAC";

    /// <summary>Firmanın döviz takibi: son 300 VKN'li carinin 235'i, son 200 stokun tamamı $ (kullanıcı tercihi: $ takip varsayılan).</summary>
    public const string CurrencySymbol = "$";

    /// <summary>WOLVOX fiyat listesi: 4 alış + 4 satış fiyatı (12006, 11841); satış fiyatı "SATIŞ FİYATI -1" (CARI.STOK_FIYATI = 1).</summary>
    public const int PriceLists = 4;

    /// <summary>e-Fatura carisi: senaryo 2 (TİCARİ; son 300 VKN'li e-Fatura carisinin 134'ü, 1 = TEMEL 20).</summary>
    public const int EFaturaScenario = 2;
    public const int EArsivScenario = 1;

    public sealed record CustomerInput(NormalizedCustomerCard Card, int EInvoiceUsage, CardSettings Settings, InvoiceCounter Counter,
        DateTime Now, string User);

    public sealed record StockInput(NormalizedStockCard Card, CardSettings Settings, InvoiceCounter Counter, DateTime Now, string User, string? ImagePath = null);

    public static WritePlan Customer(CustomerInput input)
    {
        var (c, usage, settings, counter, now, user) = input;
        if (usage is not (1 or 2)) throw new ArgumentOutOfRangeException(nameof(input), "e-belge türü 1 (e-Fatura) ya da 2 (e-Arşiv) olmalı.");
        var plan = new WritePlan();
        var id = plan.Generator("CARI_GEN", CustomerAlias);
        var no = plan.Generator(counter.GeneratorName, CounterAlias);
        plan.Add("CARI", CustomerAlias)
            .Set("BLKODU", id)
            .Set("CARIKODU", new DerivedValue($"'{counter.Prefix}' || LPAD(SAYAC, {counter.Digits})", no.Alias, n => counter.Format(n)))
            .Set("KAYIT_TARIHI", now.Date)                       // referanslarda saatsiz
            .Set("ADI", c.FirstName)                             // yalnızca TCKN (7197)
            .Set("SOYADI", c.LastName)
            .Set("TICARI_UNVANI", c.Name)
            .Set("VERGI_DAIRESI", c.TaxOffice)
            .Set("VERGI_NO", c.TaxNumber)
            .Set("TC_KIMLIK_NO", c.TcNumber)
            .Set("TEL1", c.Phone)
            .Set("E_MAIL", c.Email)
            .Set("DOVIZ_KULLAN", 1)
            .Set("DOVIZ_BIRIMI", CurrencySymbol)
            .Set("KREDI_LIMIT_UYARI", settings.CreditLimitWarning)
            .Set("MUHKODU_ALIS", "120")
            .Set("MUHKODU_SATIS", "320")
            .Set("ADRESI_1", c.Address)
            .Set("ILI_1", c.City)
            .Set("ILCESI_1", c.District)
            .Set("ULKESI_1", "TÜRKİYE")
            .Set("STOK_FIYATI", 1)
            .Set("YASLANDIRMA_GRUBU", 1)
            .Set("ALICI_GRUBU", 1)
            .Set("UYRUGU", "T.C.")
            .Set("KAYDEDEN", Truncate(user, 20))
            .Set("AKTIF", 1)
            .Set("EFATURA_KULLAN", usage)
            .Set("EFATURA_SENARYO", usage == 1 ? EFaturaScenario : EArsivScenario)
            .Set("EFATURA_GONDTIPI", 1)
            .Set("EFATURA_HESAP", 1)                             // TL belge (USD belge faturada seçilir)
            .Set("KAREKOD_TRSALAN", settings.QrTransfer);
        return plan;
    }

    public static WritePlan Stock(StockInput input)
    {
        var (s, settings, counter, now, user, imagePath) = input;
        var plan = new WritePlan();
        var id = plan.Generator("STOK_GEN", StockAlias);
        var no = plan.Generator(counter.GeneratorName, CounterAlias);
        plan.Add("STOK", StockAlias)
            .Set("BLKODU", id)
            .Set("STOKKODU", new DerivedValue($"'{counter.Prefix}' || LPAD(SAYAC, {counter.Digits})", no.Alias, n => counter.Format(n)))
            .Set("STOK_ADI", s.Name)
            .Set("BIRIMI", settings.Unit)
            .Set("KDV_ORANI", s.VatRate)
            .Set("KDV_ORANI_ALIS", s.VatRate)
            .Set("KDV_ORANI_SATIS_TPT", s.VatRate)
            .Set("KAYIT_TARIHI", now.Date)
            .Set("DOVIZ_KULLAN", 1)
            .Set("DOVIZ_BIRIMI", CurrencySymbol)
            .Set("DEPO_ADI", settings.Depot)
            .Set("SIPARIS_EKLE", settings.OrderAdd)
            .Set("SIPARIS_MINIMUM_MIKTAR", settings.OrderMinimum)
            .Set("SIPARIS_EKLENECEK_MIKTAR", settings.OrderQuantity)
            .Set("MUH_ALIS", "153")
            .Set("MUH_SATIS_YI", "600")
            .Set("MUH_SATIS_YD", "601")
            .Set("MUH_IADE_YI", "610")
            .Set("MUH_IADE_YD", "610")
            .Set("MUH_MALIYET_HESABI", "621")
            .Set("KAYDEDEN", Truncate(user, 20))
            .Set("BIRIMLER", "V01")                              // BLOB (metin), tüm referanslarda 'V01'
            .Set("BARKODU", s.Barcode)
            .Set("ENTRYKDVDEPARTMAN", -1)
            .Set("AKTIF", 1)
            .Set("SIPARIS_DURUMU", 1)
            .Set("SERILOT_MALIYET_ESLESTIR", settings.SerialLotCostMatch)
            .Set("BARKOD_TIPI", settings.BarcodeType);
        // Şirket ayarı: sıfırda yazılmaz (001 davranışı değişmez; yazım profili 0 doldurur)
        if (settings.BalanceWarning != 0) plan.RowsOf("STOK").Single().Set("BAKIYE_UYARI", settings.BalanceWarning);
        // İsteğe bağlı: WOLVOX "Web'de görünsün" kutusu ve resim yolu (STOK.RESIM_YOLU VARCHAR(150): WOLVOX yalnızca dosya yolunu tutar)
        if (s.WebVisible) plan.RowsOf("STOK").Single().Set("WEBDE_GORUNSUN", 1);
        if (!string.IsNullOrEmpty(imagePath)) plan.RowsOf("STOK").Single().Set("RESIM_YOLU", imagePath);

        if (s.PriceExclVat is { } price)
        {
            // WOLVOX fiyat sekmesi açılınca 8 satırı birlikte yazıyor (12006: ALIŞ -1..-4, SATIŞ -1..-4; hepsi aynı para biriminde);
            // girilen fiyat sonra UPDATE edilir ve STOK_FIYATUPDATE trigger'ı satışta SF_ETIKET_BASILACAK=1 yapar (11841).
            // FIYAT_DEG_TARIHI'ni STOK_FIYAT_INSERT trigger'ı doldurur.
            var usd = s.PriceCurrency == "USD";
            var n = 0;
            foreach (var (side, label) in new[] { (1, "ALIŞ FİYATI"), (2, "SATIŞ FİYATI") })
                for (var list = 1; list <= PriceLists; list++)
                {
                    var alias = $"STOK_FIYAT#{++n}";
                    var sale = side == 2 && list == 1;
                    plan.Add("STOK_FIYAT", alias)
                        .Set("BLKODU", plan.Generator("STOK_FIYAT_GEN", alias))
                        .Set("BLSTKODU", new GeneratorValue("STOK_GEN", StockAlias))
                        .Set("TANIMI", $"{label} -{list}")
                        .Set("HESAP", usd ? CurrencySymbol : "TL")
                        .Set("FIYATI", sale ? price : 0m)
                        .Set("ALIS_SATIS", side)
                        .Set("KPB_MI", usd ? 2 : 1)
                        .Set("FIYAT_NO", list)
                        .Set("SF_ETIKET_BASILACAK", sale && price != 0 ? 1 : (int?)null);
                }
        }
        return plan;
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
}
