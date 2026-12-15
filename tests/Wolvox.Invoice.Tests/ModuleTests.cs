using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Wolvox.Invoice.Api;
using Wolvox.Invoice.Api.Web;
using Wolvox.Invoice.Core.Auth;
using Wolvox.Invoice.Core.Idempotency;
using Wolvox.Invoice.Core.Modules;

namespace Wolvox.Invoice.Tests;

/// <summary>Modül kaydı (merkezi tanım), modül ayarları (şirket başına, bağımlılık, kalıcılık) ve sunucu erişim koruması.</summary>
public class ModuleTests
{
    private static ModuleService Svc(SubmissionStore store, WebUserStore? users = null) => new(store, users ?? WebUserStore.OpenInMemory(), NullLogger<ModuleService>.Instance);

    private static ModuleSaveInput Toggle(params (string Key, bool Active)[] items) =>
        new() { Modules = items.Select(i => new ModuleToggleDto { Key = i.Key, Active = i.Active }).ToList() };

    private static string? Code(object o) => o is InvoiceResponse r ? r.ErrorCode : null;

    // ---------- kayıt ----------

    [Fact]
    public void Kayit_tutarli_anahtarlar_benzersiz_bagimliliklar_tanimli_ve_cevrimsiz()
    {
        Assert.Empty(ModuleRegistry.Validate());
        Assert.Contains(ModuleRegistry.All, m => m.Key == ModuleRegistry.Teklifler);
        Assert.Contains(ModuleRegistry.Find(ModuleRegistry.Uretim)!.Dependencies, d => d == ModuleRegistry.Siparisler);
        // çekirdek modüller var ve bağımlı değil
        Assert.All(ModuleRegistry.All.Where(m => m.Core), m => Assert.Empty(m.Dependencies));
        Assert.True(ModuleRegistry.Find(ModuleRegistry.ModulAyarlari)!.Core);
        Assert.Equal(ModulePermission.Admin, ModuleRegistry.Find(ModuleRegistry.ModulAyarlari)!.Permission);
    }

    [Theory]
    [InlineData("/production/requests", "uretim")]
    [InlineData("/production/work-orders/abc/start", "uretim")]
    [InlineData("/stockcount", "sayim")]
    [InlineData("/stockcount/find", "sayim")]
    [InlineData("/stockcount/ab12/commit", "sayim")]
    [InlineData("/customers/list", "cari")]
    [InlineData("/cards/customers/12/update", "cari")]
    [InlineData("/stocks/list", "stok")]
    [InlineData("/cards/stocks/label", "stok")]
    [InlineData("/prices/lookup", "fiyat")]
    [InlineData("/invoices/recent", "fatura")]
    [InlineData("/invoices/WEB-abc/pdf", "fatura")]
    [InlineData("/preview", "fatura")]
    [InlineData("/parse", "fatura")]
    [InlineData("/incoming/purchase", "gelen-faturalar")]
    [InlineData("/incoming/pdfs", "gelen-faturalar")]          // toplu PDF: modül pasifse 423
    [InlineData("/recurring/summary", "periyodik")]
    [InlineData("/collections", "tahsilat")]
    [InlineData("/bank/accounts", "banka")]
    [InlineData("/reports/invoices/zirve", "rapor")]
    [InlineData("/PRODUCTION/Requests/", "uretim")]        // büyük harf ve sondaki eğik çizgi
    public void Yol_dogru_module_eslenir(string path, string key)
    {
        Assert.Equal(key, Assert.Single(ModuleRegistry.ModulesFor(path)).Key);
    }

    [Theory]
    [InlineData("/me")]
    [InlineData("/config")]
    [InlineData("/csrf")]
    [InlineData("/companies")]
    [InlineData("/customers")]          // ortak arama (fatura sihirbazı, tahsilat, banka… hepsi kullanır)
    [InlineData("/stocks")]
    [InlineData("/rate")]
    [InlineData("/stockcount/depots")]  // Üretim planı da kullanır: Sayım kapalıyken çalışmalı
    [InlineData("/settings/accountant")]
    [InlineData("/settings/modules")]   // çekirdek: kendi kendini kapatamaz
    [InlineData("/modules")]
    [InlineData("/bilinmeyen/yol")]
    [InlineData("/productionx")]        // parça sınırı: önek tam segment olmalı
    public void Ortak_ya_da_bilinmeyen_yol_hicbir_kapatilabilir_module_bagli_degildir(string path)
    {
        Assert.Empty(ModuleRegistry.ModulesFor(path));
    }

    [Fact]
    public void Belge_yolu_teklif_ve_siparis_ortak_ucudur_iki_modul_doner()
    {
        var m = ModuleRegistry.ModulesFor("/documents/abc/pdf").Select(x => x.Key).OrderBy(x => x).ToArray();
        Assert.Equal(["siparisler", "teklifler"], m);
    }

    [Fact]
    public void Rota_module_eslenir_ana_sayfa_fatura()
    {
        Assert.Equal("fatura", ModuleRegistry.ForRoute("")!.Key);
        Assert.Equal("fatura", ModuleRegistry.ForRoute("#")!.Key);
        Assert.Equal("fatura", ModuleRegistry.ForRoute("#faturalar")!.Key);
        Assert.Equal("cari", ModuleRegistry.ForRoute("#cari-listesi")!.Key);
        Assert.Equal("sayim", ModuleRegistry.ForRoute("#sayim-silinenler")!.Key);
        Assert.Null(ModuleRegistry.ForRoute("#yok"));
    }

    // ---------- ayarlar ----------

    [Fact]
    public void Kayit_yoksa_tum_moduller_aktif_cekirdek_her_zaman_aktif()
    {
        using var s = SubmissionStore.OpenInMemory();
        var svc = Svc(s);
        Assert.All(ModuleRegistry.All, m => Assert.True(svc.IsActive(m.Key)));
        Assert.True(svc.IsActive("henuz-eklenmemis-yeni-modul"));                                                  // bilinmeyen anahtar çökmez; kayıtsız = aktif
        Assert.True(s.IsModuleActive("yeni-modul"));                                                                // kayıtsız = aktif
        Assert.Equal(ModuleRegistry.All.Count(m => !m.Core), svc.Client().Count);
    }

    [Fact]
    public void Pasife_alma_kalici_veri_korunur_tekrar_aktif_edilince_geri_gelir()
    {
        var path = Path.Combine(Path.GetTempPath(), "kf-mod-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            string requestId = Guid.NewGuid().ToString("N");
            using (var s = SubmissionStore.OpenFile(path))
            {
                Assert.NotNull(s.SaveProdRequest(requestId, "PBE1", "ACME", null, "Mamul", 5m, "ADET", "not", "u"));   // Üretim verisi
                var svc = Svc(s);
                Assert.Null(Code(svc.Save(Toggle(("uretim", false)), "admin", null)));
                Assert.False(svc.IsActive("uretim"));
                Assert.NotNull(s.GetProdRequest(requestId));                                                           // veri silinmedi
            }
            using (var s = SubmissionStore.OpenFile(path))                                                              // servis yeniden başladı
            {
                var svc = Svc(s);
                Assert.False(svc.IsActive("uretim"));                                                                   // durum kalıcı
                Assert.True(svc.IsActive("teklifler"));
                Assert.NotNull(s.GetProdRequest(requestId));
                Assert.Null(Code(svc.Save(Toggle(("uretim", true)), "admin", null)));
                Assert.True(svc.IsActive("uretim"));
                Assert.Equal("ACME", s.GetProdRequest(requestId)!.CustomerName);                                         // her şey olduğu gibi
                var row = s.GetModuleSettings()["uretim"];
                Assert.True(row.IsActive);
                Assert.Equal("admin", row.UpdatedBy);                                                                    // kim / ne zaman izi
            }
        }
        finally { foreach (var f in Directory.GetFiles(Path.GetTempPath(), Path.GetFileName(path) + "*")) try { File.Delete(f); } catch (IOException) { } }
    }

    [Fact]
    public void Bagimli_aktifken_ana_modul_kapatilamaz_ana_modul_kapaliyken_bagimli_acilamaz()
    {
        using var s = SubmissionStore.OpenInMemory();
        var svc = Svc(s);
        // Teklif → Sipariş → Fatura
        var r1 = svc.Save(Toggle(("fatura", false)), "a", null);
        Assert.Equal("MODULE_DEPENDENCY", Code(r1));
        Assert.Contains("Siparişler", string.Join(" ", ((InvoiceResponse)r1).Errors));
        Assert.True(svc.IsActive("fatura"));                                                                              // hiçbir şey değişmedi
        Assert.Equal("MODULE_DEPENDENCY", Code(svc.Save(Toggle(("siparisler", false)), "a", null)));                      // Teklifler + Üretim ona bağlı
        Assert.Equal("MODULE_DEPENDENCY", Code(svc.Save(Toggle(("teklifler", false)), "a", null)));                      // Üretim ona bağlı
        // doğru sıra (tek istekte tüm zincir)
        Assert.Equal("MODULE_DEPENDENCY", Code(svc.Save(Toggle(("uretim", false), ("teklifler", false), ("siparisler", false), ("fatura", false)), "a", null)));   // Periyodik de Fatura'ya bağlı
        Assert.Equal("MODULE_DEPENDENCY", Code(svc.Save(Toggle(("uretim", false), ("teklifler", false), ("siparisler", false), ("periyodik", false), ("fatura", false)), "a", null)));   // Uzaktan Destek de Fatura'ya bağlı
        Assert.Equal("MODULE_DEPENDENCY", Code(svc.Save(Toggle(("uretim", false), ("teklifler", false), ("siparisler", false), ("periyodik", false), ("uzaktan-destek", false), ("fatura", false)), "a", null)));   // Satış kapısı da Fatura'ya bağlı
        Assert.Null(Code(svc.Save(Toggle(("uretim", false), ("teklifler", false), ("siparisler", false), ("periyodik", false), ("uzaktan-destek", false), ("satis-kapisi", false), ("fatura", false)), "a", null)));
        Assert.False(svc.IsActive("fatura"));
        Assert.True(svc.IsActive("cari"));                                                                                 // ilgisiz modül etkilenmez
        // ana modül kapalıyken bağımlıyı açmak
        Assert.Equal("MODULE_DEPENDENCY", Code(svc.Save(Toggle(("siparisler", true)), "a", null)));
        Assert.False(svc.IsActive("siparisler"));
        Assert.Null(Code(svc.Save(Toggle(("fatura", true), ("siparisler", true)), "a", null)));                            // ana + bağımlı birlikte açılabilir
        Assert.True(svc.IsActive("siparisler"));
    }

    [Fact]
    public void Cekirdek_modul_pasife_alinamaz_bilinmeyen_anahtar_ve_bos_istek_reddedilir_hata_hicbir_seyi_degistirmez()
    {
        using var s = SubmissionStore.OpenInMemory();
        var svc = Svc(s);
        Assert.Equal("VALIDATION_ERROR", Code(svc.Save(Toggle(("modul-ayarlari", false)), "a", null)));                   // kendi kendini kapatamaz
        Assert.Equal("VALIDATION_ERROR", Code(svc.Save(Toggle(("ayarlar", false)), "a", null)));
        Assert.Equal("VALIDATION_ERROR", Code(svc.Save(Toggle(("yok-boyle-modul", false)), "a", null)));
        Assert.Equal("VALIDATION_ERROR", Code(svc.Save(new ModuleSaveInput(), "a", null)));
        Assert.Equal("VALIDATION_ERROR", Code(svc.Save(new ModuleSaveInput { Modules = [new ModuleToggleDto { Key = "cari" }] }, "a", null)));   // durum yok
        Assert.Equal("VALIDATION_ERROR", Code(svc.Save(Toggle(("cari", false), ("cari", true)), "a", null)));                                  // çelişkili
        // karışık geçerli + geçersiz: hepsi ya da hiçbiri
        Assert.Equal("VALIDATION_ERROR", Code(svc.Save(Toggle(("banka", false), ("modul-ayarlari", false)), "a", null)));
        Assert.True(svc.IsActive("banka"));
        Assert.Empty(s.GetModuleSettings());
    }

    [Fact]
    public void Onbellek_degisiklikten_sonra_guncellenir_ve_iki_sirket_birbirini_etkilemez()
    {
        using var s1 = SubmissionStore.OpenInMemory();
        using var s2 = SubmissionStore.OpenInMemory();
        var a = Svc(s1); var b = Svc(s2);
        Assert.True(a.IsActive("banka"));                                      // önbellek ısındı
        Assert.Null(Code(a.Save(Toggle(("banka", false)), "a", null)));
        Assert.False(a.IsActive("banka"));                                     // anında güncel
        Assert.True(b.IsActive("banka"));                                      // ikinci şirket etkilenmedi
        Assert.Contains(a.Client(), c => (string)c.GetType().GetProperty("Key")!.GetValue(c)! == "banka" && !(bool)c.GetType().GetProperty("Active")!.GetValue(c)!);
    }

    [Fact]
    public void Ayni_durumu_tekrar_kaydetmek_kayit_yazmaz()
    {
        using var s = SubmissionStore.OpenInMemory();
        var svc = Svc(s);
        Assert.Equal(0, s.SetModuleStates(new Dictionary<string, bool> { ["banka"] = true }, "a"));         // kayıtsız + aktif: satır açılmaz
        Assert.Empty(s.GetModuleSettings());
        Assert.Equal(1, s.SetModuleStates(new Dictionary<string, bool> { ["banka"] = false }, "a"));
        Assert.Equal(0, s.SetModuleStates(new Dictionary<string, bool> { ["banka"] = false }, "a"));
        Assert.Equal(1, s.SetModuleStates(new Dictionary<string, bool> { ["banka"] = true }, "a"));
        Assert.True(svc.IsActive("banka"));
    }

    [Fact]
    public void Erisim_koruma_belge_turune_gore_karar_verir()
    {
        using var s = SubmissionStore.OpenInMemory();
        var svc = Svc(s);
        Assert.Null(Code(svc.Save(Toggle(("uretim", false), ("teklifler", false)), "a", null)));
        Assert.Equal("teklifler", svc.InactiveFor("/documents", "quote", null)!.Key);
        Assert.Null(svc.InactiveFor("/documents", "order", null));                                          // sipariş açık
        Assert.Null(svc.InactiveFor("/documents", null, null));                                              // tür yok: işleyici doğrulama hatası döner
        var lines = new DocumentLine[] { new("ST1", null, null, "ADET", 1m, 10m, false, 20m) };
        var quote = s.SaveDocument(Guid.NewGuid().ToString("N"), DocumentType.Quote, DocumentStatus.Draft, "PBE1", "ACME", new DateOnly(2026, 11, 5), null, "TRY", null, lines, 10m, 2m, 12m, null, "u");
        var order = s.SaveDocument(Guid.NewGuid().ToString("N"), DocumentType.Order, DocumentStatus.Open, "PBE1", "ACME", new DateOnly(2026, 11, 5), null, "TRY", null, lines, 10m, 2m, 12m, null, "u");
        Assert.Equal("teklifler", svc.InactiveFor("/documents/" + quote.Id + "/pdf", null, quote.Id)!.Key);   // kayıttaki türe bakılır
        Assert.Null(svc.InactiveFor("/documents/" + order.Id + "/pdf", null, order.Id));
        Assert.Equal("uretim", svc.InactiveFor("/production/requests", null, null)!.Key);
        Assert.Null(svc.InactiveFor("/customers", null, null));
        // satır fiyatı ucu belge türüne bağlıdır (Fiyat Gör'e değil)
        Assert.Equal("teklifler", svc.InactiveFor("/documents/price", "quote", null)!.Key);
        Assert.Null(svc.InactiveFor("/documents/price", "order", null));
    }

    [Fact]
    public void Fiyat_Gor_pasifken_belge_satir_fiyati_ucu_calisir_Fiyat_Gor_ucu_kapanir()
    {
        using var s = SubmissionStore.OpenInMemory();
        var svc = Svc(s);
        Assert.Null(Code(svc.Save(Toggle(("fiyat", false)), "a", null)));
        Assert.Equal("fiyat", svc.InactiveFor("/prices/lookup", null, null)!.Key);        // Fiyat Gör'ün kendi ucu kapalı
        Assert.Null(svc.InactiveFor("/documents/price", "quote", null));                    // teklif / sipariş fiyatı bundan etkilenmez
        Assert.Null(svc.InactiveFor("/documents/price", "order", null));
        Assert.True(DocumentService.IsKnownType("quote") && DocumentService.IsKnownType(" ORDER "));
        Assert.False(DocumentService.IsKnownType(null) || DocumentService.IsKnownType("invoice") || DocumentService.IsKnownType(""));
    }

    // ---------- arayüz ↔ kayıt tutarlılığı ----------

    private static string RepoFile(string relative, [System.Runtime.CompilerServices.CallerFilePath] string here = "")
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", ".."));
        return Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
    }

    [Fact]
    public void Menu_baglantilari_ve_arayuz_rotalari_modul_kaydiyla_tutarli()
    {
        var htmlPath = RepoFile("src/Wolvox.Invoice.Api/wwwroot/index.html");
        var jsPath = RepoFile("src/Wolvox.Invoice.Api/wwwroot/js/app.js");
        if (!File.Exists(htmlPath) || !File.Exists(jsPath)) return;   // yalnızca derleme çıktısı çalıştırılıyorsa atla
        var html = File.ReadAllText(htmlPath);
        var js = File.ReadAllText(jsPath);

        // 1) her menü bağlantısı kayıtlı, kapatılabilir bir modüle bağlı ve adresi o modülün rotalarından biri
        var navs = System.Text.RegularExpressions.Regex.Matches(html, "<a id=\"nav-[a-z-]+\" class=\"nav-btn\"([^>]*)href=\"(?<href>[^\"]*)\"");
        Assert.NotEmpty(navs);
        var navModules = new HashSet<string>();
        foreach (System.Text.RegularExpressions.Match n in navs)
        {
            if (n.Groups["href"].Value.StartsWith("https://", StringComparison.Ordinal)) continue;   // dış bağlantı (EDM portalı) bir modül rotası değil
            var tag = n.Value + n.Groups[1].Value;
            var mk = System.Text.RegularExpressions.Regex.Match(html[n.Index..(n.Index + 400)], "data-module=\"([a-z-]+)\"");
            Assert.True(mk.Success, "data-module eksik: " + n.Groups["href"].Value);
            var def = ModuleRegistry.Find(mk.Groups[1].Value);
            Assert.NotNull(def);
            Assert.False(def!.Core);
            Assert.Contains(n.Groups["href"].Value, def.Routes);
            navModules.Add(def.Key);
        }
        // 2) her kapatılabilir modülün en az bir menü bağlantısı var
        foreach (var m in ModuleRegistry.All.Where(m => !m.Core)) Assert.Contains(m.Key, navModules);

        // 3) sayfadaki her data-module değeri kayıtlı bir modül
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(html, "data-module=\"([^\"]+)\""))
            Assert.NotNull(ModuleRegistry.Find(m.Groups[1].Value));

        // 4) app.js VIEWS içindeki her rota bir modüle (ya da çekirdek Ayarlar'a) bağlı; kayıttaki her rota VIEWS'te (ana sayfa hariç)
        var views = System.Text.RegularExpressions.Regex.Match(js, "const VIEWS = \\{(.*?)\\};", System.Text.RegularExpressions.RegexOptions.Singleline).Groups[1].Value;
        var viewRoutes = System.Text.RegularExpressions.Regex.Matches(views, "\"(#[a-z-]+)\":").Select(m => m.Groups[1].Value).ToList();
        Assert.NotEmpty(viewRoutes);
        foreach (var r in viewRoutes) Assert.NotNull(ModuleRegistry.ForRoute(r));
        foreach (var r in ModuleRegistry.All.Where(m => m.Key != ModuleRegistry.ModulAyarlari).SelectMany(m => m.Routes).Where(r => r.Length > 0))
            Assert.Contains(r, viewRoutes);
    }

    // ---------- gerçek sunucuda uç filtresi (423) ----------

    [Fact]
    public async Task Uc_filtresi_pasif_modulun_uclarini_423_ile_kapatir_ortak_uclar_ve_aktif_moduller_calisir_CanliSunucu()
    {
        using var store = SubmissionStore.OpenInMemory();
        var svc = Svc(store);
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        builder.Services.AddSingleton(svc);
        await using var app = builder.Build();
        foreach (var prefix in new[] { "/gateway/v1", "/web/api" })
        {
            var g = app.MapGroup(prefix).AddEndpointFilter(ModuleGuard.Filter);
            g.MapGet("/production/requests", () => Results.Json(new { ok = "uretim" }));
            g.MapGet("/stockcount/depots", () => Results.Json(new { ok = "depo" }));
            g.MapGet("/customers", () => Results.Json(new { ok = "arama" }));
            g.MapGet("/documents", (string? type) => Results.Json(new { ok = "belge", type }));
            g.MapPost("/documents", (DocumentInputDto i) => Results.Json(new { ok = "kaydet", i.Type }));
            g.MapGet("/documents/{id}/pdf", (string id) => Results.Json(new { ok = "pdf" }));
            g.MapGet("/documents/price", (string? type) => Results.Json(new { ok = "fiyat-belge", type }));
            g.MapGet("/prices/lookup", () => Results.Json(new { ok = "fiyat-gor" }));
        }
        await app.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
        async Task<(HttpStatusCode Status, string Body)> Get(string p) { var r = await http.GetAsync(p); return (r.StatusCode, await r.Content.ReadAsStringAsync()); }

        Assert.Equal(HttpStatusCode.OK, (await Get("/gateway/v1/production/requests")).Status);
        Assert.Null(Code(svc.Save(Toggle(("uretim", false)), "a", null)));
        foreach (var prefix in new[] { "/gateway/v1", "/web/api" })
        {
            var (st, body) = await Get(prefix + "/production/requests");
            Assert.Equal((HttpStatusCode)423, st);                                    // 403 DEĞİL: PHP geçidin 403'ünü yapılandırma hatası sayar
            Assert.Contains("MODULE_INACTIVE", body);
            Assert.Contains("Üretim", body);
            Assert.Equal(HttpStatusCode.OK, (await Get(prefix + "/customers")).Status);          // ortak arama açık
            Assert.Equal(HttpStatusCode.OK, (await Get(prefix + "/stockcount/depots")).Status);  // ortak depo listesi açık
        }

        // belge uçları türe duyarlı: Teklifler kapalı, Siparişler açık
        Assert.Null(Code(svc.Save(Toggle(("teklifler", false)), "a", null)));
        Assert.Equal((HttpStatusCode)423, (await Get("/gateway/v1/documents?type=quote")).Status);
        Assert.Equal(HttpStatusCode.OK, (await Get("/gateway/v1/documents?type=order")).Status);
        var post = await http.PostAsJsonAsync("/gateway/v1/documents", new { type = "quote" });
        Assert.Equal((HttpStatusCode)423, post.StatusCode);                          // gövdedeki türe bakılır
        var postOrder = await http.PostAsJsonAsync("/gateway/v1/documents", new { type = "order" });
        Assert.Equal(HttpStatusCode.OK, postOrder.StatusCode);
        var lines = new DocumentLine[] { new("ST1", null, null, "ADET", 1m, 10m, false, 20m) };
        var quoteDoc = store.SaveDocument(Guid.NewGuid().ToString("N"), DocumentType.Quote, DocumentStatus.Draft, "PBE1", "ACME", new DateOnly(2026, 11, 5), null, "TRY", null, lines, 10m, 2m, 12m, null, "u");
        Assert.Equal((HttpStatusCode)423, (await Get($"/gateway/v1/documents/{quoteDoc.Id}/pdf")).Status);   // kayıttaki türe bakılır

        // belge satır fiyatı ucu türe bağlı; Fiyat Gör'den bağımsız
        Assert.Equal((HttpStatusCode)423, (await Get("/gateway/v1/documents/price?type=quote&code=X")).Status);   // Teklifler kapalı
        Assert.Equal(HttpStatusCode.OK, (await Get("/gateway/v1/documents/price?type=order&code=X")).Status);
        Assert.Null(Code(svc.Save(Toggle(("fiyat", false)), "a", null)));
        Assert.Equal((HttpStatusCode)423, (await Get("/web/api/prices/lookup?code=X")).Status);                    // Fiyat Gör'ün kendi ucu kapalı
        Assert.Equal(HttpStatusCode.OK, (await Get("/web/api/documents/price?type=order&code=X")).Status);        // sipariş fiyatı etkilenmez
        Assert.Null(Code(svc.Save(Toggle(("fiyat", true)), "a", null)));

        // tekrar aktif: erişim geri gelir, veri yerinde
        Assert.Null(Code(svc.Save(Toggle(("teklifler", true), ("uretim", true)), "a", null)));
        Assert.Equal(HttpStatusCode.OK, (await Get("/gateway/v1/production/requests")).Status);
        Assert.Equal(HttpStatusCode.OK, (await Get($"/gateway/v1/documents/{quoteDoc.Id}/pdf")).Status);
        Assert.NotNull(store.GetDocument(quoteDoc.Id));
        await app.StopAsync();
    }
}
