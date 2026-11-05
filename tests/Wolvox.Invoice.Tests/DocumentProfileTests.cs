using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Wolvox.Invoice.Adapters.Wolvox;
using Wolvox.Invoice.Api;
using Wolvox.Invoice.Api.Web;
using Wolvox.Invoice.Core.Auth;
using Wolvox.Invoice.Core.Config;
using Wolvox.Invoice.Core.Idempotency;
using Wolvox.Invoice.Edm.Ubl;

namespace Wolvox.Invoice.Tests;

/// <summary>
/// Şirket profili + logo, belge satır iskontosu / toplamları ve belge PDF servisi (Firebird'siz: sahte cari kartı okuyucu, bellek içi SQLite).
/// Şirket sınırı: her şirketin kendi deposu; bir şirketin belgesi başka şirketin servisinde bulunamaz.
/// </summary>
public class DocumentProfileTests
{
    internal static readonly byte[] ValidPng = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAADAAAAAYCAYAAAC8/X7cAAAAPklEQVR4nO3PQQ3AIADAQEAESrCEfwmbiD0uS3oK2rnvecaPLR3wVQNaA1oDWgNaA1oDWgNaA1oDWgNaA9oLJRAB3hHIUq0AAAAASUVORK5CYII=");
    private static readonly byte[] ValidJpeg = Convert.FromBase64String("/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAA0JCgsKCA0LCgsODg0PEyAVExISEyccHhcgLikxMC4pLSwzOko+MzZGNywtQFdBRkxOUlNSMj5aYVpQYEpRUk//2wBDAQ4ODhMREyYVFSZPNS01T09PT09PT09PT09PT09PT09PT09PT09PT09PT09PT09PT09PT09PT09PT09PT09PT0//wAARCAAQACADASIAAhEBAxEB/8QAHwAAAQUBAQEBAQEAAAAAAAAAAAECAwQFBgcICQoL/8QAtRAAAgEDAwIEAwUFBAQAAAF9AQIDAAQRBRIhMUEGE1FhByJxFDKBkaEII0KxwRVS0fAkM2JyggkKFhcYGRolJicoKSo0NTY3ODk6Q0RFRkdISUpTVFVWV1hZWmNkZWZnaGlqc3R1dnd4eXqDhIWGh4iJipKTlJWWl5iZmqKjpKWmp6ipqrKztLW2t7i5usLDxMXGx8jJytLT1NXW19jZ2uHi4+Tl5ufo6erx8vP09fb3+Pn6/8QAHwEAAwEBAQEBAQEBAQAAAAAAAAECAwQFBgcICQoL/8QAtREAAgECBAQDBAcFBAQAAQJ3AAECAxEEBSExBhJBUQdhcRMiMoEIFEKRobHBCSMzUvAVYnLRChYkNOEl8RcYGRomJygpKjU2Nzg5OkNERUZHSElKU1RVVldYWVpjZGVmZ2hpanN0dXZ3eHl6goOEhYaHiImKkpOUlZaXmJmaoqOkpaanqKmqsrO0tba3uLm6wsPExcbHyMnK0tPU1dbX2Nna4uPk5ebn6Onq8vP09fb3+Pn6/9oADAMBAAIRAxEAPwDDooorA8UKKKKAP//Z");
    private static readonly byte[] Gif = Convert.FromBase64String("R0lGODdhIAAQAIEAAAAAAP///wAAAAAAACwAAAAAIAAQAEAIJwABCBxIsKDBgwgTKlzIsKHDhxAjSpxIsaLFixgzatzIsaPHjxADAgA7");
    private static string B64(byte[] b) => Convert.ToBase64String(b);

    private sealed class FakeContacts : ICustomerContactReader
    {
        public bool Throw;
        public Task<CustomerContact?> ReadAsync(long customerId, CancellationToken ct) =>
            Throw ? throw new InvalidOperationException("WOLVOX'a ulaşılamadı") : Task.FromResult<CustomerContact?>(new CustomerContact("Organize Sanayi Bölgesi 4. Cad. No:7\nGebze / KOCAELİ", "Gebze", "0262 555 00 11", "satinalma@acme.com"));
    }

    private sealed class Co : IDisposable
    {
        public readonly SubmissionStore Store = SubmissionStore.OpenInMemory();
        public readonly WebUserStore Users = WebUserStore.OpenInMemory();
        public readonly string Root = Path.Combine(Path.GetTempPath(), "kf-prof-" + Guid.NewGuid().ToString("N"));
        public readonly FakeContacts Contacts = new();
        public readonly DocumentService Docs;
        public readonly CompanyProfileService Profiles;
        public readonly DocumentPdfService Pdf;

        public Co(string code = "001", string name = "Prodos Bilişim")
        {
            Directory.CreateDirectory(Root);
            var dir = new WolvoxDirectory(null!, TimeSpan.FromDays(1));
            dir.Prime([new WolvoxDirectory.CustomerEntry(1, "PBE1", "ACME ENDÜSTRİ LTD. ŞTİ.", "9876543210", null, "KOCAELİ", 1, false)],
                [new WolvoxDirectory.StockEntry(1, "ST1", "Sunucu Kasası 2U", null, "ADET", 20), new WolvoxDirectory.StockEntry(2, "ST2", "Ağ Anahtarı 24 Port", null, "ADET", 20),
                 new WolvoxDirectory.StockEntry(3, "ST3", "Kablo Cat6", null, "METRE", 20)]);
            Docs = new DocumentService(Store, dir, new IntegrationOptions(), Users, NullLogger<DocumentService>.Instance);
            Profiles = new CompanyProfileService(Store, new ApiPaths(Root), new CompanyInfo(code, name, code == "001"), new Dictionary<string, string>(), Users, NullLogger<CompanyProfileService>.Instance);
            Pdf = new DocumentPdfService(Store, Profiles, dir, Contacts, Users, NullLogger<DocumentPdfService>.Instance);
        }

        public async Task<string> MakeDoc(string type, int lines = 3, string? validUntil = null, decimal discount = 10m, string? note = "Not metni")
        {
            var id = Guid.NewGuid().ToString("N");
            var dto = new DocumentInputDto
            {
                Id = id, Type = type, CustomerCode = "PBE1", Date = DateTime.Today.ToString("yyyy-MM-dd"), ValidUntil = validUntil, Note = note,
                Lines = Enumerable.Range(1, lines).Select(n => new DocumentLineDto
                {
                    StockCode = "ST" + (n % 3 + 1), Quantity = n % 4 + 1, Price = 1000m + n * 25.5m, VatRate = n % 5 == 0 ? 1 : n % 3 == 0 ? 10 : 20, PriceIncludesVat = n % 2 == 1,
                    DiscountRate = n % 2 == 0 ? discount : 0m,
                }).ToList(),
            };
            var r = await Docs.SaveAsync(dto, "admin", null, default);
            Assert.False(r is InvoiceResponse, r is InvoiceResponse e ? string.Join("; ", e.Errors) : "");
            return id;
        }

        public void Dispose()
        {
            Store.Dispose(); Users.Dispose();
            try { Directory.Delete(Root, true); } catch (IOException) { /* yoksay */ }
        }
    }

    private static string? Code(object o) => o is InvoiceResponse r ? r.ErrorCode : null;
    private static string Errors(object o) => o is InvoiceResponse r ? string.Join(" | ", r.Errors) : "";
    private static JsonElement J(object o) => JsonSerializer.SerializeToElement(o, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower });

    private static CompanyProfileInput Input(string name = "PRODOS BİLİŞİM A.Ş.") => new()
    {
        TradeName = name, Address = "Örnek Mah. 1. Cad. No:5\nİzmit / KOCAELİ", Phone = "0262 123 45 67", Email = "info@prodos.com.tr", Website = "www.prodos.com.tr",
        TaxOffice = "İzmit", TaxNumber = "1234567890", Mersis = "0123 4567 8901 2345", BankInfo = "Garanti BBVA\nTR33 0006 1005 1978 6457 8413 26", PaymentTerms = "30 gün vadeli", DeliveryTerms = "5 iş günü",
        ValidityTerms = "Fiyatlar KDV hariçtir.",
    };

    // ---------- şirket profili ----------

    [Fact]
    public void Profil_kaydedilmemisse_EDM_satici_bilgisinden_oneri_dosya_yoksa_yalnizca_sirket_adi()
    {
        using var c = new Co("007", "Yz Robotik");
        var none = J(c.Profiles.Get());
        Assert.Equal("suggested", none.GetProperty("source").GetString());
        Assert.False(none.GetProperty("configured").GetBoolean());
        Assert.Equal("Yz Robotik", none.GetProperty("fields").GetProperty("trade_name").GetString());
        Assert.Equal(JsonValueKind.Null, none.GetProperty("fields").GetProperty("address").ValueKind);

        // git dışı EDM satıcı JSON'u varsa öneri onunla dolar
        Directory.CreateDirectory(Path.Combine(c.Root, "config"));
        var supplier = new UblParty("TCKN", "29134321904", "Yz Robotik Emrullah Yolasığmaz", null, null, new UblAddress("Teknokent Cad.", "Gebze", "KOCAELİ", "Türkiye", BuildingNumber: "12"), "Gebze", "0262 000 00 00", "yz@yzrobotik.com", "www.yzrobotik.com");
        File.WriteAllText(EdmLocalConfig.SupplierPath(c.Root), JsonSerializer.Serialize(supplier, new JsonSerializerOptions { WriteIndented = true }));
        var f = J(c.Profiles.Get()).GetProperty("fields");
        Assert.Equal("Yz Robotik Emrullah Yolasığmaz", f.GetProperty("trade_name").GetString());
        Assert.Equal("Teknokent Cad. No: 12\nGebze / KOCAELİ", f.GetProperty("address").GetString());
        Assert.Equal("Gebze", f.GetProperty("tax_office").GetString());
        Assert.Equal("29134321904", f.GetProperty("tax_number").GetString());
        Assert.Equal("yz@yzrobotik.com", f.GetProperty("email").GetString());
        // çıktı da kaydedilene kadar aynı öneriyi kullanır
        Assert.Equal("Yz Robotik Emrullah Yolasığmaz", c.Profiles.ResolveForPrint().TradeName);
    }

    [Fact]
    public void Profil_kaydedilir_kayitli_deger_esastir_bos_birakilan_alan_oneriyle_dolmaz()
    {
        using var c = new Co();
        Directory.CreateDirectory(Path.Combine(c.Root, "config"));
        File.WriteAllText(EdmLocalConfig.SupplierPath(c.Root), JsonSerializer.Serialize(new UblParty("VKN", "1234567890", "EDM ÜNVAN", null, null, new UblAddress("Sokak", null, "KOCAELİ", "TR"), "İzmit", "0262 111 11 11", "edm@x.com")));
        Assert.Null(Code(c.Profiles.Save(new CompanyProfileInput { TradeName = "KAYITLI ÜNVAN", Email = "k@x.com" }, "admin", null)));
        var p = c.Profiles.ResolveForPrint();
        Assert.Equal("KAYITLI ÜNVAN", p.TradeName);
        Assert.Equal("k@x.com", p.Email);
        Assert.Null(p.Phone);                    // EDM önerisindeki telefon DOLMAZ: boş bırakılan alan çıktıda gizli kalır
        Assert.Null(p.Address);
        Assert.Null(p.TaxOffice);
        var got = J(c.Profiles.Get());
        Assert.Equal("saved", got.GetProperty("source").GetString());
        Assert.True(got.GetProperty("configured").GetBoolean());
        Assert.Equal("admin", got.GetProperty("updated_by").GetString());
    }

    [Fact]
    public void Profil_dogrulama_gecersiz_degerleri_reddeder_ve_hicbir_sey_kaydetmez()
    {
        using var c = new Co();
        void Bad(Action<CompanyProfileInput> mutate, string expectedPart)
        {
            var i = Input(); mutate(i);
            var r = c.Profiles.Save(i, "admin", null);
            Assert.Equal("VALIDATION_ERROR", Code(r));
            Assert.Contains(expectedPart, Errors(r));
        }
        Bad(i => i.TradeName = " ", "Unvan boş");
        Bad(i => i.Email = "gecersiz", "E-posta");
        Bad(i => i.Website = "boşluklu adres", "Web sitesi");
        Bad(i => i.TaxNumber = "12345", "Vergi no");
        Bad(i => i.TaxNumber = "12345abcde", "Vergi no");
        Bad(i => i.Mersis = "123", "MERSİS");
        Bad(i => i.BankInfo = "Banka\nTR33 0006 1005 1978 6457 8413 27", "IBAN geçersiz");   // kontrol hanesi tutmuyor
        Bad(i => i.TradeName = new string('A', 151), "Unvan: en çok 150");
        Bad(i => i.Address = "1\n2\n3\n4\n5", "Adres: en çok 4 satır");
        Bad(i => i.PaymentTerms = new string('x', 601), "Ödeme koşulları: en çok 600");
        Assert.Null(c.Store.GetCompanyProfile());                                              // hiçbiri kaydedilmedi
        // geçerli IBAN (boşluklu / boşluksuz) ve IBAN içermeyen banka satırı kabul edilir
        var ok = Input(); ok.BankInfo = "Garanti BBVA Gebze Şubesi\nTR330006100519786457841326";
        Assert.Null(Code(c.Profiles.Save(ok, "admin", null)));
        Assert.Equal(10, c.Store.GetCompanyProfile()!.Fields.TaxNumber!.Length);
        Assert.Equal("0123 4567 8901 2345", c.Store.GetCompanyProfile()!.Fields.Mersis);
    }

    [Fact]
    public void Logo_PNG_ve_JPEG_kabul_edilir_digerleri_anlasilir_mesajla_reddedilir()
    {
        using var c = new Co();
        var png = J(c.Profiles.SetLogo(new CompanyLogoInput { DataBase64 = B64(ValidPng) }, "admin", null));
        Assert.True(png.GetProperty("has_logo").GetBoolean());
        Assert.StartsWith("data:image/png;base64,", png.GetProperty("logo_data_url").GetString());
        Assert.Equal("image/png", c.Store.GetCompanyLogo()!.ContentType);
        var jpeg = J(c.Profiles.SetLogo(new CompanyLogoInput { DataBase64 = "data:image/jpeg;base64," + B64(ValidJpeg) }, "admin", null));   // data URL öneki kabul
        Assert.StartsWith("data:image/jpeg;base64,", jpeg.GetProperty("logo_data_url").GetString());

        void Bad(string? b64, string expected)
        {
            var r = c.Profiles.SetLogo(new CompanyLogoInput { DataBase64 = b64 }, "admin", null);
            Assert.Equal("VALIDATION_ERROR", Code(r));
            Assert.Contains(expected, Errors(r));
        }
        Bad(null, "okunamadı");
        Bad("***geçersiz base64***", "okunamadı");
        Bad(B64(Gif), "PNG ya da JPEG");                                                        // GIF desteklenmiyor
        Bad(B64([1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12]), "PNG ya da JPEG");
        Bad(B64(ValidPng.Take(40).ToArray()), "okunamadı");                                     // PNG imzası var ama bozuk
        Bad(B64(new byte[600 * 1024]), "512 KB");                                               // çok büyük
        Bad(B64(Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==")), "boyutu");   // 1×1: çok küçük
        Assert.Equal("image/jpeg", c.Store.GetCompanyLogo()!.ContentType);                       // reddedilenler önceki logoyu bozmadı
    }

    [Fact]
    public void Logo_metin_alanlari_kaydedilince_korunur_silinince_kalkar_sirketler_ayri()
    {
        using var a = new Co("001", "A");
        using var b = new Co("007", "B");
        a.Profiles.SetLogo(new CompanyLogoInput { DataBase64 = B64(ValidPng) }, "admin", null);
        Assert.Null(Code(a.Profiles.Save(Input("A ŞİRKETİ"), "admin", null)));
        Assert.NotNull(a.Store.GetCompanyLogo());                                              // metin kaydı logoyu silmez
        Assert.True(a.Store.GetCompanyProfile()!.HasLogo);
        Assert.Null(b.Store.GetCompanyLogo());                                                 // diğer şirket etkilenmez
        Assert.Null(b.Store.GetCompanyProfile());
        Assert.False(J(a.Profiles.ClearLogo("admin", null)).GetProperty("has_logo").GetBoolean());
        Assert.Null(a.Store.GetCompanyLogo());
        Assert.Equal("A ŞİRKETİ", a.Store.GetCompanyProfile()!.Fields.TradeName);             // metin alanları yerinde
        Assert.False(J(a.Profiles.ClearLogo("admin", null)).GetProperty("has_logo").GetBoolean());   // tekrar silme zararsız
    }

    // ---------- iskonto ve toplamlar ----------

    [Fact]
    public void Iskonto_sifirken_eski_hesapla_ayni_KDV_haric_ve_dahil_fiyatta_iskonto_dogru()
    {
        DocumentLine L(decimal qty, decimal price, bool incl, decimal vat, decimal disc = 0m) => new("ST1", null, null, "ADET", qty, price, incl, vat, disc);
        // eski sözleşme (DocumentTests): 3 × 1000 (+%20) ve 120 KDV dahil
        var (excl, vat, gross) = DocumentTotals.Compute([L(3m, 1000m, false, 20m), L(1m, 120m, true, 20m)]);
        Assert.Equal((3100m, 620m, 3720m), (excl, vat, gross));

        var a = DocumentTotals.Line(L(3m, 1000m, false, 20m, 10m));                         // 3000 − %10 = 2700; KDV 540; toplam 3240
        Assert.Equal((3000m, 300m, 2700m, 540m, 3240m, 1000m), (a.BaseExcl, a.DiscountExcl, a.NetExcl, a.Vat, a.Gross, a.UnitPriceExcl));
        var b = DocumentTotals.Line(L(2m, 120m, true, 20m, 25m));                           // KDV dahil 240 − %25 = 180; matrah 150; KDV 30
        Assert.Equal((200m, 50m, 150m, 30m, 180m, 100m), (b.BaseExcl, b.DiscountExcl, b.NetExcl, b.Vat, b.Gross, b.UnitPriceExcl));

        var t = DocumentTotals.Detail([L(3m, 1000m, false, 20m, 10m), L(2m, 120m, true, 20m, 25m), L(1m, 500m, false, 10m)]);
        Assert.Equal(3000m + 200m + 500m, t.Subtotal);
        Assert.Equal(300m + 50m, t.Discount);
        Assert.Equal(2700m + 150m + 500m, t.NetBase);
        Assert.Equal([(10m, 500m, 50m), (20m, 2850m, 570m)], t.VatGroups.ToArray());       // oran bazında kırılım
        Assert.Equal(t.NetBase + t.Vat, t.Grand);
        Assert.Equal(t.Subtotal - t.Discount, t.NetBase);
    }

    [Fact]
    public async Task Iskonto_dogrulanir_kaydedilir_toplamlara_yansir_eski_kayit_alansiz_okunur()
    {
        using var c = new Co();
        DocumentInputDto Dto(decimal? disc) => new()
        {
            Id = Guid.NewGuid().ToString("N"), Type = "quote", CustomerCode = "PBE1", Date = DateTime.Today.ToString("yyyy-MM-dd"),
            Lines = [new DocumentLineDto { StockCode = "ST1", Quantity = 2, Price = 100m, VatRate = 20, DiscountRate = disc }],
        };
        foreach (var bad in new decimal?[] { -1m, 100.5m, 101m, 12.345m })
            Assert.Equal("VALIDATION_ERROR", Code(await c.Docs.SaveAsync(Dto(bad), "a", null, default)));
        var ok = Dto(12.5m);
        Assert.False(await c.Docs.SaveAsync(ok, "a", null, default) is InvoiceResponse);
        var d = c.Store.GetDocument(ok.Id!)!;
        Assert.Equal(12.5m, d.Lines[0].DiscountRate);
        Assert.Equal(175m, d.TotalExcl);                                                    // 200 − %12,5 = 175
        Assert.Equal(35m, d.TotalVat);
        Assert.Equal(210m, d.TotalGross);
        // iskonto verilmediyse 0
        var none = Dto(null);
        await c.Docs.SaveAsync(none, "a", null, default);
        Assert.Equal(0m, c.Store.GetDocument(none.Id!)!.Lines[0].DiscountRate);
        // eski kayıt (iskonto alanı yok) okunur
        var legacy = JsonSerializer.Deserialize<DocumentLine>("""{"stockCode":"ST1","description":null,"barcode":null,"unit":"ADET","quantity":3,"price":10,"priceIncludesVat":false,"vatRate":20}""",
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal(0m, legacy.DiscountRate);
    }

    [Fact]
    public async Task Siparis_teslim_tarihi_belge_tarihinden_once_olamaz_mesaj_siparise_gore()
    {
        using var c = new Co();
        var r = await c.Docs.SaveAsync(new DocumentInputDto
        {
            Id = Guid.NewGuid().ToString("N"), Type = "order", CustomerCode = "PBE1", Date = DateTime.Today.ToString("yyyy-MM-dd"), ValidUntil = DateTime.Today.AddDays(-1).ToString("yyyy-MM-dd"),
            Lines = [new DocumentLineDto { StockCode = "ST1", Quantity = 1, Price = 1m, VatRate = 20 }],
        }, "a", null, default);
        Assert.Equal("VALIDATION_ERROR", Code(r));
        Assert.Contains("Teslim tarihi", Errors(r));
    }

    // ---------- belge PDF servisi ----------

    [Fact]
    public async Task Teklif_PDF_sirket_profili_cari_karti_iskonto_ve_guvenli_dosya_adiyla_uretilir()
    {
        using var c = new Co();
        Assert.Null(Code(c.Profiles.Save(Input(), "admin", null)));
        c.Profiles.SetLogo(new CompanyLogoInput { DataBase64 = B64(ValidPng) }, "admin", null);
        var id = await c.MakeDoc("quote", lines: 6, validUntil: DateTime.Today.AddDays(30).ToString("yyyy-MM-dd"));
        var res = await c.Pdf.BuildAsync(id, "admin", null, default);
        Assert.Null(res.ErrorCode);
        Assert.Equal($"Teklif_TKL-{DateTime.Now.Year}-0001_ACME_ENDUSTRI_LTD_STI.pdf", res.FileName);
        var pages = DocumentPrintTests.Pages(res.Content!);
        var t = string.Join(" ", pages);
        foreach (var s in new[] { "PRODOS BİLİŞİM A.Ş.", "Örnek Mah. 1. Cad. No:5", "Tel: 0262 123 45 67", "Vergi Dairesi: İzmit", "VKN: 1234567890", "TR33 0006 1005 1978 6457 8413 26",
            "TEKLİF", $"TKL-{DateTime.Now.Year}-0001", "ACME ENDÜSTRİ LTD. ŞTİ.", "Organize Sanayi Bölgesi 4. Cad. No:7", "Gebze / KOCAELİ", "VKN / TCKN: 9876543210", "satinalma@acme.com",
            "Sunucu Kasası 2U", "Ağ Anahtarı 24 Port", "Kablo Cat6", "Toplam İskonto", "Not metni", "30 gün vadeli", "5 iş günü", "Fiyatlar KDV hariçtir.", "Teklif Geçerlilik Şartları" })
            Assert.Contains(s, t);
        using var doc = UglyToad.PdfPig.PdfDocument.Open(res.Content!);
        Assert.Single(doc.GetPage(1).GetImages());                                           // şirket logosu PDF'te
        // genel toplam belgedeki toplamla birebir
        var rec = c.Store.GetDocument(id)!;
        Assert.Contains(Wolvox.Invoice.Api.Print.PrintFormat.Money(rec.TotalGross) + " ₺", t);
        Assert.Equal(rec.TotalGross, DocumentTotals.Detail(rec.Lines).Grand);
    }

    [Fact]
    public async Task Siparis_PDF_ayni_servisle_teslim_tarihi_ve_siparis_dosya_adi()
    {
        using var c = new Co();
        var id = await c.MakeDoc("order", lines: 2, validUntil: DateTime.Today.AddDays(7).ToString("yyyy-MM-dd"));
        var res = await c.Pdf.BuildAsync(id, "admin", null, default);
        Assert.StartsWith("Siparis_SIP-", res.FileName);
        var t = DocumentPrintTests.All(res.Content!);
        Assert.Contains("SİPARİŞ", t);
        Assert.Contains("Teslim Tarihi", t);
        Assert.Contains(Wolvox.Invoice.Api.Print.PrintFormat.Date(DateOnly.FromDateTime(DateTime.Today.AddDays(7))), t);
        Assert.DoesNotContain("Teklif Geçerlilik Şartları", t);
        // profil yoksa (öneri de yok): firma bloğunda yalnızca şirket adı; hiçbir sabit firma bilgisi yok
        Assert.Contains("Prodos Bilişim", t);
        Assert.DoesNotContain("Tel:", t.Replace("Tel: 0262 555 00 11", ""));                 // müşterinin telefonu dışında telefon satırı yok
    }

    [Fact]
    public async Task Cok_kalemli_belge_cok_sayfa_olur_ve_her_sayfada_baslik_var()
    {
        using var c = new Co();
        var id = await c.MakeDoc("quote", lines: 120);
        var pages = DocumentPrintTests.Pages((await c.Pdf.BuildAsync(id, "admin", null, default)).Content!);
        Assert.True(pages.Length >= 3);
        Assert.All(pages.Where((p, i) => i < pages.Length - 1 || p.Contains("STK")), p => Assert.Contains("Satır Toplamı", p));   // tablo satırı olan her sayfada başlık
        Assert.Contains($"Sayfa {pages.Length}/{pages.Length}", pages[^1]);
    }

    [Fact]
    public async Task Kayit_yok_ya_da_kimlik_gecersizse_Turkce_hata_PDF_yok()
    {
        using var c = new Co();
        var missing = await c.Pdf.BuildAsync(Guid.NewGuid().ToString("N"), "admin", null, default);
        Assert.Null(missing.Content);
        Assert.Equal(404, missing.Status);
        Assert.Equal("NOT_FOUND", missing.ErrorCode);
        Assert.Contains("bulunamadı", missing.Error);
        var bad = await c.Pdf.BuildAsync("../etc/passwd", "admin", null, default);
        Assert.Equal(400, bad.Status);
        Assert.Contains("Geçersiz", bad.Error);
    }

    [Fact]
    public async Task Cari_karti_okunamazsa_PDF_yine_uretilir_yalniz_unvan_yazilir()
    {
        using var c = new Co();
        c.Contacts.Throw = true;
        var id = await c.MakeDoc("quote", lines: 2);
        var res = await c.Pdf.BuildAsync(id, "admin", null, default);
        Assert.Null(res.ErrorCode);
        var t = DocumentPrintTests.All(res.Content!);
        Assert.Contains("ACME ENDÜSTRİ LTD. ŞTİ.", t);
        Assert.Contains("VKN / TCKN: 9876543210", t);                                       // dizinden (önbellek) gelen vergi no yine var
        Assert.DoesNotContain("Organize Sanayi", t);
    }

    [Fact]
    public async Task Iki_sirket_kendi_bilgisiyle_basar_baska_sirketin_belgesi_bulunamaz()
    {
        using var a = new Co("001", "Prodos");
        using var b = new Co("007", "Yz Robotik");
        Assert.Null(Code(a.Profiles.Save(Input("BİRİNCİ ŞİRKET A.Ş."), "admin", null)));
        var other = Input("İKİNCİ ŞİRKET LTD."); other.BankInfo = "Ziraat Bankası\nTR33 0006 1005 1978 6457 8413 26"; other.Phone = null;
        Assert.Null(Code(b.Profiles.Save(other, "admin", null)));
        b.Profiles.SetLogo(new CompanyLogoInput { DataBase64 = B64(ValidJpeg) }, "admin", null);
        var idA = await a.MakeDoc("quote", 2);
        var idB = await b.MakeDoc("quote", 2);
        var ta = DocumentPrintTests.All((await a.Pdf.BuildAsync(idA, "admin", null, default)).Content!);
        var rb = await b.Pdf.BuildAsync(idB, "admin", null, default);
        var tb = DocumentPrintTests.All(rb.Content!);
        Assert.Contains("BİRİNCİ ŞİRKET A.Ş.", ta); Assert.DoesNotContain("İKİNCİ", ta);
        Assert.Contains("İKİNCİ ŞİRKET LTD.", tb); Assert.DoesNotContain("BİRİNCİ", tb);
        Assert.Contains("Tel: 0262 123 45 67", ta);                                        // A'nın telefonu
        Assert.DoesNotContain("Tel: 0262 123 45 67", tb);                                   // B'de telefon boş → gizli
        Assert.Contains("Ziraat Bankası", tb); Assert.DoesNotContain("Ziraat", ta);
        using (var docB = UglyToad.PdfPig.PdfDocument.Open(rb.Content!)) Assert.Single(docB.GetPage(1).GetImages());
        // şirket sınırı: A'nın belge kimliği B'nin servisinde yok
        var cross = await b.Pdf.BuildAsync(idA, "admin", null, default);
        Assert.Equal(404, cross.Status);
        Assert.Null(cross.Content);
    }
}
