using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Wolvox.Invoice.Adapters.Wolvox;
using Wolvox.Invoice.Api.Web;
using Wolvox.Invoice.Core.Auth;
using Wolvox.Invoice.Core.Text;

namespace Wolvox.Invoice.Tests;

/// <summary>Web arayüzü: giriş güvenliği, arama, KDV dahil çevirme, yapay zekâ yanıtı, güvensiz ayar reddi.</summary>
public class WebTests
{
    // ---- TOTP (RFC 6238 Ek B, SHA1, 8 hanenin son 6'sı) ----
    private static readonly byte[] RfcKey = Encoding.ASCII.GetBytes("12345678901234567890");

    [Theory]
    [InlineData(59L, "287082")]
    [InlineData(1111111109L, "081804")]
    [InlineData(1234567890L, "005924")]
    [InlineData(2000000000L, "279037")]
    public void Totp_RfcTestVektorleri(long unixTime, string expected) =>
        Assert.Equal(expected, Totp.Code(RfcKey, unixTime / Totp.PeriodSeconds));

    [Fact]
    public void Totp_DogrulamaVeTekrarKullanimEngeli()
    {
        var secret = Totp.Base32Encode(RfcKey);
        Assert.Equal(RfcKey, Totp.Base32Decode(secret));
        var now = DateTimeOffset.FromUnixTimeSeconds(1111111109);
        var step = Totp.Verify(secret, "081804", now, lastUsedStep: 0);
        Assert.Equal(1111111109L / 30, step);
        Assert.Null(Totp.Verify(secret, "081804", now, lastUsedStep: step!.Value));   // aynı kod ikinci kez geçmez
        Assert.Null(Totp.Verify(secret, "000000", now, 0));
        Assert.Null(Totp.Verify(secret, "12345", now, 0));
    }

    // ---- Şifre ve kullanıcı deposu ----
    [Fact]
    public void Sifre_HashVeDogrulama()
    {
        var h = PasswordHasher.Hash("Uzun-ve-guclu-sifre-42");
        Assert.StartsWith("pbkdf2-sha256$600000$", h);
        Assert.True(PasswordHasher.Verify("Uzun-ve-guclu-sifre-42", h));
        Assert.False(PasswordHasher.Verify("uzun-ve-guclu-sifre-42", h));
        Assert.NotEqual(h, PasswordHasher.Hash("Uzun-ve-guclu-sifre-42"));   // tuzlu
        Assert.NotNull(PasswordHasher.Weakness("kisa", "ali"));
        Assert.NotNull(PasswordHasher.Weakness("ali-uzun-sifre-123", "ali"));
        Assert.Null(PasswordHasher.Weakness("Uzun-ve-guclu-sifre-42", "ali"));
    }

    /// <summary>PHP sürümüyle (php/kolay-fatura/tests/run.php) aynı sabit vektör: kullanıcı veritabanı iki yönde taşınabilir.</summary>
    [Fact]
    public void Sifre_PhpSurumuyleAyniBicim() =>
        Assert.True(PasswordHasher.Verify("Deneme-Sifre-2026!", "pbkdf2-sha256$10000$AQIDBAUGBwgJCgsMDQ4PEA==$XPr+SNLCXfvMD5TccqrGiIS5s1VLbWRBwf5ADLQZcQI="));

    [Fact]
    public void Giris_SifreVeKod_HataliDenemeKilit_DamgaYenilenir()
    {
        using var store = WebUserStore.OpenInMemory();
        var secret = Totp.Base32Encode(RfcKey);
        var user = store.Create("muhasebe", "Muhasebe", "Uzun-ve-guclu-sifre-42", secret);
        var now = DateTimeOffset.FromUnixTimeSeconds(1111111109);

        Assert.Null(store.Login("muhasebe", "Uzun-ve-guclu-sifre-42", null, requireTotp: true, now, out var r1));   // kod yok
        Assert.Equal("BAD_CODE", r1);
        Assert.NotNull(store.Login("muhasebe", "Uzun-ve-guclu-sifre-42", "081804", requireTotp: true, now, out var r2));
        Assert.Equal("OK", r2);
        Assert.Null(store.Login("yok", "x", null, true, now, out var r3));
        Assert.Equal("NO_USER", r3);

        // 5 hatalı deneme → 15 dk kilit; doğru şifre de geçmez
        for (var i = 0; i < WebUserStore.MaxFailures; i++) store.Login("muhasebe", "yanlis-sifre-000", null, false, now, out _);
        Assert.Null(store.Login("muhasebe", "Uzun-ve-guclu-sifre-42", null, false, now.AddMinutes(1), out var r4));
        Assert.Equal("LOCKED", r4);
        Assert.NotNull(store.Login("muhasebe", "Uzun-ve-guclu-sifre-42", null, false, now.AddMinutes(16), out _));

        // Şifre değişince güvenlik damgası değişir (açık oturumlar düşer)
        store.SetPassword("muhasebe", "Yeni-uzun-sifre-2026");
        Assert.NotEqual(user.SecurityStamp, store.Find("muhasebe")!.SecurityStamp);
        store.SetActive("muhasebe", false);
        Assert.Null(store.Login("muhasebe", "Yeni-uzun-sifre-2026", null, false, now.AddHours(1), out var r5));
        Assert.Equal("INACTIVE", r5);
        Assert.Throws<InvalidOperationException>(() => store.Create("MUHASEBE", null, "Uzun-ve-guclu-sifre-42", null));   // büyük/küçük harf duyarsız tekil
    }

    // ---- Türkçe arama ----
    [Fact]
    public void TurkceArama_HarfDuyarsiz()
    {
        Assert.Equal("SEKER ISTANBUL ILIK CICEK", TurkishSearch.Normalize("şeker İstanbul ılık  Çiçek!"));
        Assert.Equal(TurkishSearch.Normalize("ISTANBUL"), TurkishSearch.Normalize("istanbul"));
        var name = TurkishSearch.Normalize("ABC YAPI MALZEMELERİ LTD. ŞTİ.");
        Assert.True(TurkishSearch.NameScore(TurkishSearch.Tokens("abc yapı"), name) > 0);
        Assert.Equal(0, TurkishSearch.NameScore(TurkishSearch.Tokens("abc inşaat"), name));
        Assert.True(TurkishSearch.NameScore(TurkishSearch.Tokens("abc yapı malzemeleri ltd şti"), name) >= 600);   // birebir
        Assert.True(TurkishSearch.ExactKey("st 06042", "ST06042"));
    }

    [Theory]
    [InlineData("ABS Yapı")]                // yazım hatası
    [InlineData("ABC Yapı Market")]         // fazladan kelime
    [InlineData("abc yapi limited sirketi")] // şirket eki farklı yazılmış
    [InlineData("ABC Yapı Malzemesi")]      // Türkçe ek farkı
    public void BunuMuDemekIstediniz_BenzerAdBulunur(string query)
    {
        var target = TurkishSearch.Normalize("ABC YAPI MALZEMELERİ LTD. ŞTİ.");
        var other = TurkishSearch.Normalize("XYZ YAPI MARKET LTD. ŞTİ.");
        var tokens = TurkishSearch.Tokens(query);
        Assert.Equal(0, TurkishSearch.NameScore(tokens, target));   // kesin aramada yok
        var s = TurkishSearch.SimilarityScore(tokens, target);
        Assert.True(s >= TurkishSearch.SuggestionThreshold, $"{query}: {s}");
        Assert.True(s > TurkishSearch.SimilarityScore(tokens, other) || query.Contains("Market"), $"{query}: hedef önde değil");
    }

    [Fact]
    public void BunuMuDemekIstediniz_AlakasizAdOnerilmez()
    {
        var name = TurkishSearch.Normalize("ÖRNEK İLÇE MİLLİ EĞİTİM MÜDÜRLÜĞÜ");
        Assert.True(TurkishSearch.SimilarityScore(TurkishSearch.Tokens("ABC Yapı"), name) < TurkishSearch.SuggestionThreshold);
        Assert.Equal(0.85, TurkishSearch.TokenSimilarity("KAGIDI", "KAGIT"));
        Assert.Equal(1, TurkishSearch.Levenshtein("ABS", "ABC"));
    }

    [Fact]
    public void AdaySecimi_OneriAsalaOtomatikSecilmez()
    {
        var a = new WolvoxDirectory.StockEntry(1, "A", "A4 KAĞIT", null, "ADET", 20);
        Assert.Null(WebInvoiceService.Confident(new[] { new WolvoxDirectory.Hit<WolvoxDirectory.StockEntry>(a, 90, false, Suggested: true) }));
    }

    [Fact]
    public void AdaySecimi_YalnizcaTekVeyaBirebirse()
    {
        var a = new WolvoxDirectory.StockEntry(1, "A", "A4 KAĞIT", null, "ADET", 20);
        var b = new WolvoxDirectory.StockEntry(2, "B", "A4 KAĞIT 80 GR", null, "ADET", 20);
        Assert.Same(a, WebInvoiceService.Confident(new[] { new WolvoxDirectory.Hit<WolvoxDirectory.StockEntry>(a, 110, false) }));
        Assert.Null(WebInvoiceService.Confident(new[]
        {
            new WolvoxDirectory.Hit<WolvoxDirectory.StockEntry>(a, 150, false), new WolvoxDirectory.Hit<WolvoxDirectory.StockEntry>(b, 140, false),
        }));
        Assert.Same(a, WebInvoiceService.Confident(new[]
        {
            new WolvoxDirectory.Hit<WolvoxDirectory.StockEntry>(a, 650, false), new WolvoxDirectory.Hit<WolvoxDirectory.StockEntry>(b, 140, false),
        }));
    }

    // ---- Taslak → istek ----
    [Fact]
    public void KdvDahilFiyat_KdvHariceCevrilir_KamuHarcamaBirimi()
    {
        Assert.Equal(916.6667m, WebInvoiceMapper.ExclusivePrice(1100m, includesVat: true, 20m));
        Assert.Equal(100m, WebInvoiceMapper.ExclusivePrice(100m, includesVat: false, 20m));
        var d = new WebInvoiceDraft
        {
            CustomerCode = "CR1", InvoiceDate = new DateOnly(2026, 10, 1), Note = "  not  ", Closed = true,
            Lines = { new WebInvoiceLine { StockCode = "ST1", Quantity = 1000, Price = 1100, PriceIncludesVat = true, VatRate = 20 },
                      new WebInvoiceLine { StockCode = "ST2", Quantity = 2, Price = 50, PriceIncludesVat = false, VatRate = 10 } },
            ExpectedGrandTotal = 1100110.04m,
        };
        Assert.Equal(1100110.00m, WebInvoiceMapper.IntendedGrandTotal(d));
        var kamu = new WolvoxDirectory.CustomerEntry(5, "CR1", "TEST KURUM", "1234567890", null, "KOCAELİ", 1, true);
        var stocks = new Dictionary<string, WolvoxDirectory.StockEntry> { ["ST1"] = new(1, "ST1", "X", null, "KG", 20), ["ST2"] = new(2, "ST2", "Y", null, null, 10) };
        var req = WebInvoiceMapper.ToRequest(d, "WEB-x", kamu, stocks);
        Assert.Equal("CR1", req.Customer.Code);
        Assert.Equal("1234567890", req.Invoice.SpendingUnitTaxNumber);
        Assert.Equal("not", req.Invoice.Description);
        Assert.True(req.Invoice.Closed);
        Assert.Equal(916.6667m, req.Items[0].UnitPrice);
        Assert.Equal("KG", req.Items[0].Unit);
        Assert.Equal("ADET", req.Items[1].Unit);
        Assert.Equal(1100110.04m, req.Totals!.GrandTotal);
        Assert.Null(WebInvoiceMapper.ToRequest(d, "WEB-x", kamu with { PublicInstitution = false }, stocks).Invoice.SpendingUnitTaxNumber);
        Assert.True(WebInvoiceMapper.IsValidClientId("0123456789abcdef0123456789abcdef"));
        Assert.False(WebInvoiceMapper.IsValidClientId("0123456789ABCDEF0123456789ABCDEF"));
        Assert.False(WebInvoiceMapper.IsValidClientId("../../etc"));
    }

    /// <summary>Dolar fiyat: KDV hariç $ (3 hane) × kur → TL 4 hane; WOLVOX'un türettiği döviz fiyatı (TL / kur, 3 hane) girilen $'a döner.</summary>
    [Theory]
    [InlineData(184.388, false, 48.878, 9012.5167)]   // 16016'daki $ fiyat
    [InlineData(120, true, 48.878, 4887.8)]           // 120 $ KDV dahil %20 → 100 $ → 4887.8 ₺
    [InlineData(0.995, false, 49.0184, 48.7733)]
    public void DolarFiyat_TlyeCevrilir_GeriDoner(decimal usd, bool incl, decimal rate, decimal expectedTl)
    {
        var line = new WebInvoiceLine { StockCode = "X", Quantity = 1, Price = usd, PriceIncludesVat = incl, VatRate = 20 };
        var tl = WebInvoiceMapper.TlUnitPrice(line, "USD", rate);
        Assert.Equal(expectedTl, tl);
        var excl = WebInvoiceMapper.ExclusivePrice(usd, incl, 20, WebInvoiceMapper.UsdPricePrecision);
        Assert.Equal(excl, Math.Round(tl / rate, 3, MidpointRounding.AwayFromZero));   // WOLVOX: DVZ_FIYATI
    }

    [Fact]
    public void DolarFatura_KurYalnizcaDolarTakipliCariye()
    {
        var d = new WebInvoiceDraft
        {
            CustomerCode = "C", PriceCurrency = "USD", DocumentCurrency = "USD", ExchangeRate = 48.878m,
            Lines = { new WebInvoiceLine { StockCode = "S", Quantity = 2, Price = 100, VatRate = 20 } },
        };
        var stocks = new Dictionary<string, WolvoxDirectory.StockEntry> { ["S"] = new(1, "S", "X", null, "ADET", 20) };
        var usdCari = new WolvoxDirectory.CustomerEntry(1, "C", "A", "1234567890", null, null, 1, false, "$", 2);
        var req = WebInvoiceMapper.ToRequest(d, "WEB-x", usdCari, stocks);
        Assert.Equal("USD", req.Invoice.DocumentCurrency);
        Assert.Equal(48.878m, req.Invoice.ExchangeRate);
        Assert.Equal(4887.8m, req.Items[0].UnitPrice);
        // TL caride kur WOLVOX'a gitmez (fiyat burada çevrilir)
        var tlCari = usdCari with { CurrencySymbol = null, EInvoiceAccount = 1 };
        var tlDraft = new WebInvoiceDraft { CustomerCode = "C", PriceCurrency = "USD", ExchangeRate = 48.878m, Lines = d.Lines };
        var tlReq = WebInvoiceMapper.ToRequest(tlDraft, "WEB-x", tlCari, stocks);
        Assert.Null(tlReq.Invoice.ExchangeRate);
        Assert.Equal(4887.8m, tlReq.Items[0].UnitPrice);
    }

    // ---- Kur denetimi (production 2026-10: WOLVOX eski kuru 45,2714 yeniden yazıyor; gerçek kur ~49) ----
    private static Wolvox.Invoice.Adapters.Wolvox.Write.ExchangeRate Kur(decimal sell, DateTime at) => new("$", sell - 0.08m, sell, at);

    [Fact]
    public void KurDenetimi_EskiKurUyarisi()
    {
        var now = new DateTime(2026, 10, 5, 10, 0, 0);
        var history = new[]
        {
            Kur(45.2714m, new DateTime(2026, 10, 3, 9, 4, 1)), Kur(45.2714m, new DateTime(2026, 10, 2, 16, 52, 26)),
            Kur(49.0184m, new DateTime(2026, 10, 1, 0, 10, 3)), Kur(49.0013m, new DateTime(2026, 9, 30, 11, 16, 28)),
        };
        var w = RateCheck.Warnings(history[0], history, futureCount: 2, firstFuture: new DateTime(2027, 4, 3), now);
        Assert.Contains(w, x => x.Contains("2 gün önceye ait"));
        Assert.Contains(w, x => x.Contains("49,0184") && x.Contains("düşük"));        // %7,6 düşüş
        Assert.Contains(w, x => x.Contains("ileri tarihli 2") && x.Contains("03.04.2027"));
    }

    [Fact]
    public void KurDenetimi_GuncelKurdaUyariYok()
    {
        var now = new DateTime(2026, 10, 1, 12, 0, 0);
        var history = new[] { Kur(49.0184m, new DateTime(2026, 10, 1, 0, 10, 3)), Kur(48.9889m, new DateTime(2026, 9, 29, 3, 59, 22)) };
        Assert.Empty(RateCheck.Warnings(history[0], history, 0, null, now));
        // Aynı gün yeniden yazılmış eski kur: tarih güncel ama değer düşük → yine uyarı
        var stale = new[] { Kur(45.2714m, now.AddHours(-1)), history[0], history[1] };
        Assert.Single(RateCheck.Warnings(stale[0], stale, 0, null, now));
        Assert.Contains("kuru kaydı yok", Assert.Single(RateCheck.Warnings(null, Array.Empty<Wolvox.Invoice.Adapters.Wolvox.Write.ExchangeRate>(), 0, null, now)));
    }

    [Fact]
    public void DolarTakipliCari_TlFaturadaElleKurYazilir()
    {
        var stocks = new Dictionary<string, WolvoxDirectory.StockEntry> { ["S"] = new(1, "S", "X", null, "ADET", 20) };
        var usdCari = new WolvoxDirectory.CustomerEntry(1, "C", "A", "1234567890", null, null, 1, false, "$", 1);
        var tlFatura = new WebInvoiceDraft { CustomerCode = "C", ExchangeRate = 49.0184m, Lines = { new WebInvoiceLine { StockCode = "S", Quantity = 1, Price = 100, VatRate = 20 } } };
        var req = WebInvoiceMapper.ToRequest(tlFatura, "WEB-x", usdCari, stocks);
        Assert.Equal(49.0184m, req.Invoice.ExchangeRate);   // alış = satış = girilen (WOLVOX'ta elle kur)
        Assert.Equal(100m, req.Items[0].UnitPrice);          // fiyat TL, çevrilmez
        Assert.Null(WebInvoiceMapper.ToRequest(new WebInvoiceDraft { CustomerCode = "C", Lines = tlFatura.Lines }, "WEB-x", usdCari, stocks).Invoice.ExchangeRate);
    }

    /// <summary>EDM PDF içeriği doğrudan PDF ya da içinde PDF olan ZIP; başka içerik reddedilir.</summary>
    [Fact]
    public void EdmPdf_DogrudanYaDaZipIcinden()
    {
        var pdf = Encoding.ASCII.GetBytes("%PDF-1.7\n%test");
        Assert.Equal(pdf, WebInvoiceService.ExtractPdf(pdf));
        using var ms = new MemoryStream();
        using (var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        {
            using var s = zip.CreateEntry("PBE2026000000434.pdf").Open();
            s.Write(pdf);
        }
        Assert.Equal(pdf, WebInvoiceService.ExtractPdf(ms.ToArray()));
        Assert.Null(WebInvoiceService.ExtractPdf(Encoding.ASCII.GetBytes("<Invoice/>")));
        Assert.Null(WebInvoiceService.ExtractPdf(null));
    }

    // ---- Yapay zekâ ----
    [Fact]
    public void YapayZeka_IstekSemasiVeYanitCozumu()
    {
        var body = AiInvoiceParser.BuildRequestBody("model-x", "ABC'ye 3 kağıt", new DateOnly(2026, 10, 2));
        Assert.Contains("\"json_schema\"", body);
        Assert.Contains("\"strict\":true", body);
        Assert.Contains("2026-10-02", body);
        Assert.Contains("\"json_object\"", AiInvoiceParser.BuildRequestBody("model-x", "x", new DateOnly(2026, 10, 2), strictSchema: false));
        Assert.Contains("/no_think", body);   // Qwen düşünme modu kapalı (varsayılan)
        Assert.DoesNotContain("reasoning_effort", body);
        Assert.Contains("\"reasoning_effort\":\"low\"", AiInvoiceParser.BuildRequestBody("model-x", "x", new DateOnly(2026, 10, 2), reasoningEffort: "low"));
        Assert.Equal("low", AiOptions.FromEnv(new Dictionary<string, string>()).ReasoningEffort);
        Assert.Null(AiOptions.FromEnv(new Dictionary<string, string> { ["AI_REASONING_EFFORT"] = "none" }).ReasoningEffort);
        Assert.DoesNotContain("/no_think", AiInvoiceParser.BuildRequestBody("model-x", "x", new DateOnly(2026, 10, 2), noThink: false));

        var content = "<think>düşünüyorum {}</think>\n```json\n{\"customer_name\":\"ABC Yapı\",\"customer_tax_number\":null,\"invoice_date\":\"2026-10-01\"," +
                      "\"note\":null,\"closed\":true,\"items\":[{\"product_name\":\"A4 kağıt\",\"product_code\":null,\"quantity\":3,\"unit\":\"adet\"," +
                      "\"unit_price\":150.5,\"price_includes_vat\":true,\"vat_rate\":null}]}\n```";
        var response = System.Text.Json.JsonSerializer.Serialize(new { choices = new[] { new { message = new { role = "assistant", content } } } });
        var ai = AiInvoiceParser.ParseResponse(response);
        Assert.Equal("ABC Yapı", ai.CustomerName);
        Assert.Equal("2026-10-01", ai.InvoiceDate);
        Assert.True(ai.Closed);
        Assert.Single(ai.Items);
        Assert.Equal(3m, ai.Items[0].Quantity);
        Assert.Equal(150.5m, ai.Items[0].UnitPrice);
        Assert.True(ai.Items[0].PriceIncludesVat);
        Assert.Null(ai.Items[0].VatRate);
        Assert.Throws<AiUnavailableException>(() => AiInvoiceParser.ExtractJson("JSON yok"));
    }

    // ---- Güvensiz yapılandırma reddi ----
    [Theory]
    [InlineData("http://0.0.0.0:8080", false)]          // dışarıya düz HTTP
    [InlineData("https://0.0.0.0:8443", false)]         // sertifika yok
    [InlineData("http://localhost:5080", false)]        // API portuyla aynı
    [InlineData("http://localhost:8080", true)]         // yerel geliştirme
    public void WebAyarlari_GuvensizseBaslamaz(string url, bool ok)
    {
        var o = new WebOptions(true, new[] { url }, null, null, false, true, 30, "web.db", "x");
        var api = new[] { "http://localhost:5080" };
        if (ok) o.Validate(api);
        else Assert.Throws<InvalidOperationException>(() => o.Validate(api));
    }

    // ---- TLS sertifikası (Let's Encrypt tipi PEM: certificate.crt + private.key [+ ca_bundle.crt]) ----
    private static (string Dir, string Crt, string Key) SelfSignedPem(DateTimeOffset notBefore, DateTimeOffset notAfter)
    {
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        var req = new System.Security.Cryptography.X509Certificates.CertificateRequest(
            "CN=fatura.ornek.test", rsa, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        using var cert = req.CreateSelfSigned(notBefore, notAfter);
        var dir = Path.Combine(Path.GetTempPath(), "wolvox-cert-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var crt = Path.Combine(dir, "certificate.crt");
        var key = Path.Combine(dir, "private.key");
        File.WriteAllText(crt, cert.ExportCertificatePem());
        File.WriteAllText(key, rsa.ExportPkcs8PrivateKeyPem());
        return (dir, crt, key);
    }

    [Fact]
    public void Sertifika_PemDosyalari_YukleniyorSuresiDolmusReddediliyor()
    {
        var now = DateTime.Now;
        var (dir, crt, key) = SelfSignedPem(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(10));
        try
        {
            var loaded = WebCertificate.Load(crt, key, null, chainPath: crt, now);   // zincir = aynı sertifika → tekrar ayıklanır
            Assert.True(loaded.Certificate.HasPrivateKey);
            Assert.Empty(loaded.Chain);
            Assert.Equal("fatura.ornek.test", loaded.Subject);
            Assert.InRange(loaded.DaysLeft(now), 9, 10);
            Assert.Throws<InvalidOperationException>(() => WebCertificate.Load(crt, key, null, null, now.AddDays(11)));   // süresi dolmuş

            // HTTPS + PEM: anahtar dosyası yoksa servis başlamaz
            var api = new[] { "http://localhost:5080" };
            Assert.Throws<InvalidOperationException>(() =>
                new WebOptions(true, new[] { "https://0.0.0.0:8443" }, crt, null, false, true, 30, "web.db", "x").Validate(api));
            new WebOptions(true, new[] { "https://0.0.0.0:8443" }, crt, null, false, true, 30, "web.db", "x", CertKeyPath: key).Validate(api);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    /// <summary>PEM sertifikayla Kestrel gerçekten TLS el sıkışması yapabiliyor mu (Windows SChannel geçici anahtar sorunu).</summary>
    [Fact]
    public async Task Sertifika_PemIleHttpsSunucuCalisir()
    {
        var (dir, crt, key) = SelfSignedPem(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(30));
        try
        {
            var tls = WebCertificate.Load(crt, key, null, null, DateTime.Now);
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.ConfigureKestrel(k => k.Listen(System.Net.IPAddress.Loopback, 0, l => l.UseHttps(tls.Certificate)));
            await using var app = builder.Build();
            app.MapGet("/", () => "ok");
            await app.StartAsync();
            var url = app.Urls.First();
            using var handler = new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, c, _, _) => c?.Thumbprint == tls.Certificate.Thumbprint };
            using var http = new HttpClient(handler);
            Assert.Equal("ok", await http.GetStringAsync(url));
            Assert.StartsWith("https://", url);
            await app.StopAsync();
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void WebAyarlari_VekilArkasindaYalnizcaLocalhost()
    {
        var api = new[] { "http://localhost:5080" };
        new WebOptions(true, new[] { "http://127.0.0.1:8080" }, null, null, true, true, 30, "web.db", "x").Validate(api);
        Assert.Throws<InvalidOperationException>(() =>
            new WebOptions(true, new[] { "http://*:8080" }, null, null, true, true, 30, "web.db", "x").Validate(api));
        Assert.Equal(("http", "*", 8080), WebOptions.ParseUrl("http://*:8080"));
    }
}
