using System.Text.RegularExpressions;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using Wolvox.Invoice.Api.Print;
using Wolvox.Invoice.Edm.Ubl;

namespace Wolvox.Invoice.Tests;

/// <summary>Teklif / Sipariş PDF şablonu: tek ortak şablon, Türkçe karakterler, çok sayfa, KDV kırılımı, iskonto, boş alanların gizlenmesi, şirket başına logo / bilgi, biçimler.</summary>
public class DocumentPrintTests
{
    /// <summary>1×1 PNG (şablon düzeyinde logo denemesi; yükleme doğrulaması 16 piksel ister: <see cref="DocumentProfileTests.ValidPng"/>).</summary>
    private static readonly byte[] TinyPng = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    internal static PrintCompany FullCompany(string name = "PRODOS BİLİŞİM TEKNOLOJİLERİ A.Ş.", byte[]? logo = null) => new(
        name, "Örnek Mah. Teknoloji Cad. No:12 Kat:3\nİzmit / KOCAELİ", "0262 123 45 67", "info@prodos.com.tr", "www.prodos.com.tr", "İzmit", "1234567890", "0123456789012345",
        "Garanti BBVA\nTR33 0006 1005 1978 6457 8413 26", "Peşin ya da 30 gün vadeli (mutabakata göre).", "Sipariş onayından sonra 5 iş günü içinde teslim.", "Fiyatlar KDV hariçtir. Stok durumuna göre değişebilir.", logo);

    internal static PrintCompany BareCompany(string name) => new(name, null, null, null, null, null, null, null, null, null, null, null, null);

    internal static PrintCustomer Customer() => new("ACME ENDÜSTRİ LTD. ŞTİ.", "Organize Sanayi Bölgesi 4. Cad. No:7\nGebze / KOCAELİ", "Gebze", "9876543210", "0262 555 00 11", "satinalma@acme.com");

    /// <summary>n kalem; her 3. kalem %10, her 5. kalem %1 KDV; iskonto isteğe bağlı. Toplamlar satırlardan türetilir (tutarlı).</summary>
    internal static DocumentPrintModel Sample(DocumentPrintKind kind = DocumentPrintKind.Quote, int lines = 3, bool discount = false, PrintCompany? company = null, PrintCustomer? customer = null,
        string currency = "TRY", string? note = "Teslimat kargo ile yapılacaktır.", DateOnly? second = null, bool longDescriptions = false, bool noSecondDate = false)
    {
        var list = new List<PrintLine>();
        for (var n = 1; n <= lines; n++)
        {
            var qty = n % 4 + 1m;
            var unit = 1000m + n * 25.5m;
            var rate = discount && n % 2 == 0 ? 10m : 0m;
            var vat = n % 5 == 0 ? 1m : n % 3 == 0 ? 10m : 20m;
            var @base = Math.Round(qty * unit, 2);
            var disc = Math.Round(@base * rate / 100m, 2);
            var net = @base - disc;
            var vatAmt = Math.Round(net * vat / 100m, 2);
            var desc = longDescriptions && n % 4 == 0
                ? $"SATIR{n:00}BAS Yüksek performanslı endüstriyel sunucu kasası, 2U raf tipi, çift güç kaynağı, yedekli soğutma, 12 adet hot-swap disk yuvası, uzaktan yönetim kartı dahil. Garanti 3 yıl yerinde servis. ığüşöçİĞÜŞÖÇ SATIR{n:00}SON"
                : $"SATIR{n:00}BAS Ürün kalemi {n} SATIR{n:00}SON";
            list.Add(new PrintLine(n, $"STK{1000 + n}", desc, qty, "ADET", unit, rate, disc, vat, vatAmt, net));
        }
        var groups = list.GroupBy(l => l.VatRate).OrderBy(g => g.Key).Select(g => new PrintVatGroup(g.Key, g.Sum(l => l.LineTotal), g.Sum(l => l.VatAmount))).ToList();
        var subtotal = list.Sum(l => l.LineTotal + l.DiscountAmount);
        var discountTotal = list.Sum(l => l.DiscountAmount);
        var netBase = list.Sum(l => l.LineTotal);
        var vatTotal = list.Sum(l => l.VatAmount);
        return new DocumentPrintModel(kind, kind == DocumentPrintKind.Quote ? "TKL-2026-0001" : "SIP-2026-0001", new DateOnly(2026, 11, 5), noSecondDate ? null : second ?? new DateOnly(2026, 12, 5), currency,
            company ?? FullCompany(), customer ?? Customer(), list, new PrintTotals(subtotal, discountTotal, netBase, groups, vatTotal, netBase + vatTotal), note);
    }

    /// <summary>PDF sayfa metinleri (boşluklar tekleştirilmiş; sıfır genişlikli boşluklar atılmış).</summary>
    internal static string[] Pages(byte[] pdf)
    {
        using var doc = PdfDocument.Open(pdf);
        // PDFsharp sözcükleri boşluk karakteri yazmadan aralıklı çizer: boşlukları harf aralıklarından çıkaran sözcük çıkarıcı kullanılır
        return doc.GetPages().Select(p => Regex.Replace(ContentOrderTextExtractor.GetText(p).Replace("\u200B", ""), @"\s+", " ").Trim()).ToArray();
    }

    internal static string All(byte[] pdf) => string.Join(" ", Pages(pdf));

    [Fact]
    public void Gorsel_inceleme_icin_PDF_ve_metin_yazar_KF_PDF_OUT_tanimliysa()
    {
        var dir = Environment.GetEnvironmentVariable("KF_PDF_OUT");
        if (string.IsNullOrEmpty(dir)) return;
        Directory.CreateDirectory(dir);
        var quote = DocumentPrintTemplate.Render(Sample(lines: 4, discount: true, company: FullCompany(logo: TinyPng)));
        File.WriteAllBytes(Path.Combine(dir, "teklif-kisa.pdf"), quote);
        File.WriteAllText(Path.Combine(dir, "teklif-kisa.pdfpig.txt"), string.Join("\n=====SAYFA=====\n", Pages(quote)));
        File.WriteAllBytes(Path.Combine(dir, "siparis-uzun.pdf"), DocumentPrintTemplate.Render(Sample(DocumentPrintKind.Order, lines: 70, discount: true, longDescriptions: true)));
    }

    // ---------- içerik ----------

    [Fact]
    public void Kisa_teklif_tek_sayfada_tum_bolumleri_ve_Turkce_karakterleri_icerir()
    {
        var m = Sample(lines: 4, discount: true, company: FullCompany(logo: TinyPng), note: "Not: ığüşöçİĞÜŞÖÇ — teslimat kargo ile yapılacaktır.");
        var pdf = DocumentPrintTemplate.Render(m);
        Assert.StartsWith("%PDF", System.Text.Encoding.ASCII.GetString(pdf, 0, 5));
        var pages = Pages(pdf);
        Assert.Single(pages);
        var t = pages[0];
        // firma
        foreach (var s in new[] { "PRODOS BİLİŞİM TEKNOLOJİLERİ A.Ş.", "Örnek Mah. Teknoloji Cad. No:12 Kat:3", "İzmit / KOCAELİ", "Tel: 0262 123 45 67", "E-posta: info@prodos.com.tr", "Web: www.prodos.com.tr",
            "Vergi Dairesi: İzmit", "VKN: 1234567890", "MERSİS: 0123456789012345", "Banka Bilgileri", "TR33 0006 1005 1978 6457 8413 26" })
            Assert.Contains(s, t);
        // başlık ve tarihler
        foreach (var s in new[] { "TEKLİF", "Belge No", "TKL-2026-0001", "Düzenleme Tarihi", "05.11.2026", "Geçerlilik Tarihi", "05.12.2026", "Para Birimi", "Türk Lirası (₺)" })
            Assert.Contains(s, t);
        // müşteri
        foreach (var s in new[] { "SAYIN", "ACME ENDÜSTRİ LTD. ŞTİ.", "Organize Sanayi Bölgesi 4. Cad. No:7", "Gebze / KOCAELİ", "Vergi Dairesi: Gebze", "VKN / TCKN: 9876543210", "Tel: 0262 555 00 11", "E-posta: satinalma@acme.com" })
            Assert.Contains(s, t);
        // kalem tablosu sütunları
        foreach (var s in new[] { "Sıra", "Ürün / Hizmet Kodu", "Açıklama", "Miktar", "Birim", "Birim Fiyat (₺)", "İskonto (%/Tutar)", "KDV Oranı", "KDV Tutarı (₺)", "Satır Toplamı (₺)" })
            Assert.Contains(s, t);
        Assert.Contains("ığüşöçİĞÜŞÖÇ", t);                                  // Türkçe karakterler doğru gömüldü ve çıkarılabiliyor
        // toplamlar, yazıyla tutar, notlar, imza, sayfa
        foreach (var s in new[] { "Ara Toplam (KDV hariç)", "Toplam İskonto", "KDV Matrahı Toplamı", "Toplam KDV", "GENEL TOPLAM", PrintFormat.Money(m.Totals.Grand) + " ₺",
            "Yazıyla Tutar", TurkishAmountInWords.Sentence(m.Totals.Grand), "Notlar", "teslimat kargo ile yapılacaktır.", "Ödeme Koşulları", "Teslimat Koşulları", "Teklif Geçerlilik Şartları",
            "Bu teklif 05.12.2026 tarihine kadar geçerlidir.", "Teklifi Hazırlayan (Kaşe / İmza)", "Müşteri Onayı (Kaşe / İmza)", "Sayfa 1/1" })
            Assert.Contains(s, t);
    }

    [Fact]
    public void Cok_sayfali_baslik_her_sayfada_tekrarlanir_satirlar_bolunmez_sayfa_numarasi_dogru()
    {
        var m = Sample(lines: 90, discount: true, longDescriptions: true);
        var pages = Pages(DocumentPrintTemplate.Render(m));
        Assert.True(pages.Length >= 3, $"90 uzun kalem en az 3 sayfa olmalı (bulunan: {pages.Length}).");
        for (var i = 0; i < pages.Length; i++)
        {
            if (i < pages.Length - 1 || pages[i].Contains("STK1"))           // son sayfa yalnızca toplamlardan oluşabilir (tablo bir önceki sayfada bitti)
            {
                Assert.Contains("Sıra", pages[i]);                           // tablo başlığı tablo satırı olan HER sayfada
                Assert.Contains("Satır Toplamı", pages[i]);
            }
            Assert.Contains($"Sayfa {i + 1}/{pages.Length}", pages[i]);      // sayfa numarası
            if (i > 0) Assert.Contains("TEKLİF TKL-2026-0001", pages[i]);    // koşu başlığı
        }
        // satır sayfa sonunda bölünmez: BAS ve SON işaretçisi aynı sayfada
        for (var n = 1; n <= 90; n++)
        {
            var start = Array.FindIndex(pages, p => p.Contains($"SATIR{n:00}BAS"));
            var end = Array.FindIndex(pages, p => p.Contains($"SATIR{n:00}SON"));
            Assert.True(start >= 0 && start == end, $"Satır {n} sayfa sonunda bölündü ({start} ≠ {end}).");
        }
        // toplamlar ve imza yalnızca son sayfada
        Assert.Contains("GENEL TOPLAM", pages[^1]);
        Assert.Contains("Teklifi Hazırlayan", pages[^1]);
        Assert.All(pages[..^1], p => Assert.DoesNotContain("GENEL TOPLAM", p));
    }

    [Fact]
    public void KDV_oran_bazinda_kirilir_ve_toplamlar_birbirini_tutar()
    {
        var m = Sample(lines: 12, discount: true);
        var t = All(DocumentPrintTemplate.Render(m));
        foreach (var g in m.Totals.VatGroups)
        {
            Assert.Contains($"{PrintFormat.Percent(g.Rate)} KDV Matrahı {PrintFormat.Money(g.Base)}", t);
            Assert.Contains($"{PrintFormat.Percent(g.Rate)} KDV {PrintFormat.Money(g.Vat)}", t);
        }
        Assert.Equal([1m, 10m, 20m], m.Totals.VatGroups.Select(g => g.Rate).ToArray());   // 3 farklı oran
        Assert.Equal(m.Totals.Subtotal - m.Totals.Discount, m.Totals.NetBase);
        Assert.Equal(m.Totals.NetBase + m.Totals.Vat, m.Totals.Grand);
        Assert.Equal(m.Totals.VatGroups.Sum(g => g.Base), m.Totals.NetBase);
    }

    [Fact]
    public void Iskontosuz_belgede_toplam_iskonto_satiri_yok_iskontoluda_var()
    {
        Assert.DoesNotContain("Toplam İskonto", All(DocumentPrintTemplate.Render(Sample(lines: 5, discount: false))));
        var withDisc = All(DocumentPrintTemplate.Render(Sample(lines: 5, discount: true)));
        Assert.Contains("Toplam İskonto", withDisc);
        Assert.Contains("%10", withDisc);
    }

    [Fact]
    public void Siparis_ayni_sablonla_basligi_teslim_tarihi_ve_imza_etiketleri_farkli()
    {
        var order = All(DocumentPrintTemplate.Render(Sample(DocumentPrintKind.Order, lines: 3)));
        foreach (var s in new[] { "SİPARİŞ", "SIP-2026-0001", "Teslim Tarihi", "05.12.2026", "Siparişi Alan (Kaşe / İmza)", "Siparişi Veren (Kaşe / İmza)", "Ödeme Koşulları" })
            Assert.Contains(s, order);
        foreach (var s in new[] { "Geçerlilik Tarihi", "Teklif Geçerlilik Şartları", "TEKLİF", "Müşteri Onayı" })
            Assert.DoesNotContain(s, order);
        var quote = All(DocumentPrintTemplate.Render(Sample(DocumentPrintKind.Quote, lines: 3)));
        Assert.Contains("Geçerlilik Tarihi", quote);
        Assert.DoesNotContain("Teslim Tarihi", quote);
    }

    [Fact]
    public void Eksik_alanlar_hic_gosterilmez_bos_satir_ve_etiket_kalmaz()
    {
        var m = Sample(lines: 2, company: BareCompany("SADECE ÜNVAN LTD."), customer: new PrintCustomer("MÜŞTERİ A.Ş.", null, null, null, null, null), note: null, noSecondDate: true);
        var t = All(DocumentPrintTemplate.Render(m));
        Assert.Contains("SADECE ÜNVAN LTD.", t);
        Assert.Contains("MÜŞTERİ A.Ş.", t);
        foreach (var s in new[] { "Tel:", "E-posta:", "Web:", "Vergi Dairesi", "VKN", "MERSİS", "Banka Bilgileri", "Notlar", "Ödeme Koşulları", "Teslimat Koşulları", "Teklif Geçerlilik Şartları", "Geçerlilik Tarihi" })
            Assert.DoesNotContain(s, t);
        // dolu firma + boşluk içeren alan: yalnızca boşluk olan alan da gizlenir
        var spaces = Sample(lines: 1, company: FullCompany() with { Phone = "   ", BankInfo = " \n ", Mersis = "" }, customer: new PrintCustomer("MÜŞTERİ A.Ş.", null, null, null, null, null));
        var t2 = All(DocumentPrintTemplate.Render(spaces));
        Assert.DoesNotContain("Tel:", t2);
        Assert.DoesNotContain("Banka Bilgileri", t2);
        Assert.DoesNotContain("MERSİS", t2);
        Assert.Contains("E-posta: info@prodos.com.tr", t2);
    }

    [Fact]
    public void Her_sirket_kendi_unvani_ve_logosuyla_basilir()
    {
        var a = DocumentPrintTemplate.Render(Sample(company: FullCompany("BİRİNCİ ŞİRKET A.Ş.", TinyPng)));
        var b = DocumentPrintTemplate.Render(Sample(company: FullCompany("İKİNCİ ŞİRKET LTD.")));
        Assert.Contains("BİRİNCİ ŞİRKET A.Ş.", All(a));
        Assert.DoesNotContain("İKİNCİ", All(a));
        Assert.Contains("İKİNCİ ŞİRKET LTD.", All(b));
        Assert.DoesNotContain("BİRİNCİ", All(b));
        using var da = PdfDocument.Open(a);
        using var db = PdfDocument.Open(b);
        Assert.Single(da.GetPage(1).GetImages());                       // logo çizildi
        Assert.Empty(db.GetPage(1).GetImages());                         // logosu olmayan şirkette resim yok
    }

    [Fact]
    public void Bozuk_logo_cizimi_bozmaz_logo_atlanir()
    {
        var pdf = DocumentPrintTemplate.Render(Sample(company: FullCompany(logo: [1, 2, 3, 4, 5, 6, 7, 8, 9, 10])));
        using var doc = PdfDocument.Open(pdf);
        Assert.Empty(doc.GetPage(1).GetImages());
        Assert.Contains("PRODOS", All(pdf));
    }

    [Fact]
    public void Yazi_tipi_gomulu_Noto_Sans_sunucu_yazi_tiplerine_bagli_degil()
    {
        var pdf = DocumentPrintTemplate.Render(Sample(lines: 2));
        using var doc = PdfDocument.Open(pdf);
        var fonts = doc.GetPage(1).Letters.Select(l => l.FontName).Distinct().ToList();
        Assert.NotEmpty(fonts);
        Assert.All(fonts, f => Assert.Contains("Noto Sans", f!));
    }

    [Fact]
    public void Cok_uzun_sozcuk_hucreyi_tasirmaz_ve_belge_olusur()
    {
        var m = Sample(lines: 1);
        var longWord = new string('X', 160);
        m = m with { Lines = [m.Lines[0] with { Description = "BAS " + longWord + " SON" }] };
        var t = All(DocumentPrintTemplate.Render(m));
        Assert.Contains("BAS", t);
        Assert.Contains("SON", t);
        Assert.Contains(longWord, t.Replace(" ", ""));                   // tüm karakterler yerinde (yalnızca görünmez kırılma noktası eklendi)
    }

    [Fact]
    public void USD_belgede_para_birimi_ve_yazi_dogru()
    {
        var m = Sample(lines: 2, currency: "USD");
        var t = All(DocumentPrintTemplate.Render(m));
        Assert.Contains("Amerikan Doları ($)", t);
        Assert.Contains("Birim Fiyat ($)", t);
        Assert.Contains(PrintFormat.Money(m.Totals.Grand) + " $", t);
        Assert.Contains("Amerikan Doları", TurkishAmountInWords.Sentence(m.Totals.Grand, "USD"));
    }

    // ---------- biçimler ----------

    [Fact]
    public void Turkce_sayi_tarih_ve_yuzde_bicimleri()
    {
        Assert.Equal("1.234,50", PrintFormat.Money(1234.5m));
        Assert.Equal("0,00", PrintFormat.Money(0m));
        Assert.Equal("-1.234.567,89", PrintFormat.Money(-1234567.89m));
        Assert.Equal("1.250", PrintFormat.Qty(1250m));
        Assert.Equal("12,5", PrintFormat.Qty(12.5000m));
        Assert.Equal("0,125", PrintFormat.Qty(0.125m));
        Assert.Equal("10,00", PrintFormat.Price(10m));
        Assert.Equal("12,3456", PrintFormat.Price(12.3456m));
        Assert.Equal("1.000,50", PrintFormat.Price(1000.5m));
        Assert.Equal("%20", PrintFormat.Percent(20m));
        Assert.Equal("%7,5", PrintFormat.Percent(7.5m));
        Assert.Equal("05.11.2026", PrintFormat.Date(new DateOnly(2026, 11, 5)));
        Assert.Equal("₺", PrintFormat.Symbol("TRY"));
        Assert.Equal("$", PrintFormat.Symbol("USD"));
    }

    [Theory]
    [InlineData(DocumentPrintKind.Quote, "TKL-2026-0001", "ACME ENDÜSTRİ LTD. ŞTİ.", "Teklif_TKL-2026-0001_ACME_ENDUSTRI_LTD_STI.pdf")]
    [InlineData(DocumentPrintKind.Order, "SIP-2026-0007", "Çağrı Işık Ğ/Ş Ö-Ü", "Siparis_SIP-2026-0007_Cagri_Isik_G_S_O-U.pdf")]
    [InlineData(DocumentPrintKind.Quote, "TKL-2026-0001", "  ", "Teklif_TKL-2026-0001.pdf")]                          // müşteri adı boşsa sondaki alt çizgi yok
    [InlineData(DocumentPrintKind.Quote, "TKL-2026-0001", "../../etc/passwd", "Teklif_TKL-2026-0001_etc_passwd.pdf")]   // yol gezinme karakterleri temizlenir
    [InlineData(DocumentPrintKind.Quote, "TKL-2026-0001", "Café Müller & Söhne", "Teklif_TKL-2026-0001_Cafe_Muller_Sohne.pdf")]
    public void Dosya_adi_guvenli_ASCII_ve_beklenen_bicimde(DocumentPrintKind kind, string no, string customer, string expected)
    {
        var name = PrintFormat.FileName(kind, no, customer);
        Assert.Equal(expected, name);
        Assert.Matches("^[A-Za-z0-9_.-]+$", name);
    }

    [Fact]
    public void Dosya_adindaki_musteri_kismi_kisaltilir()
    {
        var name = PrintFormat.FileName(DocumentPrintKind.Quote, "TKL-2026-0001", new string('A', 200));
        Assert.True(name.Length <= "Teklif_TKL-2026-0001_".Length + 40 + ".pdf".Length);
    }

    [Theory]
    [InlineData(1234.56, "TRY", "Yalnız Bin İki Yüz Otuz Dört Türk Lirası Elli Altı Kuruştur.")]
    [InlineData(100, "TRY", "Yalnız Yüz Türk Lirasıdır.")]
    [InlineData(0, "TRY", "Yalnız Sıfır Türk Lirasıdır.")]
    [InlineData(1000, "TRY", "Yalnız Bin Türk Lirasıdır.")]
    [InlineData(1001000, "TRY", "Yalnız Bir Milyon Bin Türk Lirasıdır.")]
    [InlineData(1000000, "TRY", "Yalnız Bir Milyon Türk Lirasıdır.")]
    [InlineData(11793.20, "TRY", "Yalnız On Bir Bin Yedi Yüz Doksan Üç Türk Lirası Yirmi Kuruştur.")]
    [InlineData(2.5, "USD", "Yalnız İki Amerikan Doları Elli Senttir.")]
    [InlineData(1, "USD", "Yalnız Bir Amerikan Dolarıdır.")]
    [InlineData(0.99, "TRY", "Yalnız Sıfır Türk Lirası Doksan Dokuz Kuruştur.")]
    [InlineData(21345678.9, "TRY", "Yalnız Yirmi Bir Milyon Üç Yüz Kırk Beş Bin Altı Yüz Yetmiş Sekiz Türk Lirası Doksan Kuruştur.")]
    public void Tutar_yazi_cumlesi_dogru_Turkce(double amount, string currency, string expected)
    {
        Assert.Equal(expected, TurkishAmountInWords.Sentence((decimal)amount, currency));
    }

    [Fact]
    public void Tutar_yazi_cumlesi_kurusu_yuvarlar_ve_negatifi_reddeder()
    {
        Assert.Equal("Yalnız Bir Türk Lirası Yirmi Kuruştur.", TurkishAmountInWords.Sentence(1.195m));   // 1,195 → 1,20
        Assert.Throws<ArgumentOutOfRangeException>(() => TurkishAmountInWords.Sentence(-1m));
        Assert.Throws<NotSupportedException>(() => TurkishAmountInWords.Sentence(1m, "EUR"));
    }
}
