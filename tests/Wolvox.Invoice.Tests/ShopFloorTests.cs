using System.Text.Json;
using Wolvox.Invoice.Api;
using Wolvox.Invoice.Api.Print;
using Wolvox.Invoice.Api.Web;
using Wolvox.Invoice.Core.Auth;
using Wolvox.Invoice.Core.Idempotency;
using Wolvox.Invoice.Core.Production;

namespace Wolvox.Invoice.Tests;

/// <summary>Atölye modülü: iş emri / operasyon / sağlam-fire / barkod / idempotency / yetki / PDF / Excel içe aktarma (WOLVOX'a yazılmaz; bellek içi SQLite).</summary>
public class ShopFloorTests(Xunit.Abstractions.ITestOutputHelper output) : IDisposable
{
    private readonly SubmissionStore _store = SubmissionStore.OpenInMemory();
    private readonly WebUserStore _users = WebUserStore.OpenInMemory();
    private int _n;

    private ShopFloorService _svc => _s ??= new ShopFloorService(_store, _users, new Dictionary<string, string> { ["PRODUCTION_ADMINS"] = "admin", ["COMPANY_NAME"] = "Test A.Ş." });
    private ShopFloorService? _s;
    public void Dispose() { _store.Dispose(); _users.Dispose(); }

    private string Cid() => $"client-{++_n:D12}-abcd";
    private static T J<T>(object o, string name) => (T)o.GetType().GetProperty(name)!.GetValue(o)!;
    private static string? Code(object? o) => o is InvoiceResponse r ? r.ErrorCode : null;

    private (string Id, string No, string[] OpIds) NewOrder(decimal qty = 150, string unit = "ADET", params string[] ops)
    {
        _svc.AddOpTypes(new ShopInput(), true, "admin", null);
        if (ops.Length == 0) ops = new[] { "Testere", "CNC Torna", "Son Kontrol" };
        var r = _svc.Dispatch(null, "save", new ShopInput
        {
            ClientId = Cid(), CustomerName = "ÇOLAKOĞLU METALURJİ", ProductName = "M16 SOMUN", Drawing = "2104426", TargetQty = qty, Unit = unit, DueDate = "2030-01-01",
            Ops = ops.Select(o => new ShopOpInput { OpType = o, PlannedMinutes = 35 }).ToList(),
        }, "ali", null);
        var id = J<string>(r, "Id");
        var opIds = _store.SfOps(id).Select(o => o.Id).ToArray();
        return (id, J<string>(r, "No"), opIds);
    }

    private object Ev(string orderId, string opId, string kind, decimal good = 0, decimal scrap = 0, decimal rework = 0, string? reason = null, string? cid = null, string user = "ali") =>
        _svc.Dispatch(orderId, "event", new ShopInput { ClientId = cid ?? Cid(), OpId = opId, Kind = kind, Good = good, Scrap = scrap, Rework = rework, Reason = reason }, user, null);

    private void Approve(string id) => Assert.Null(Code(_svc.Dispatch(id, "approve", new ShopInput(), "admin", null)));

    [Fact]
    public void Emir_numarasi_otomatik_ve_ayni_istemci_kimligi_ikinci_emir_acmaz()
    {
        var cid = Cid();
        var i = new ShopInput { ClientId = cid, ProductName = "X", TargetQty = 5, Unit = "ADET" };
        var a = _svc.Dispatch(null, "save", i, "ali", null);
        var b = _svc.Dispatch(null, "save", i, "ali", null);
        Assert.Matches(@"^UE-\d{4}-0001$", J<string>(a, "No"));
        Assert.Equal(J<string>(a, "Id"), J<string>(b, "Id"));
        Assert.True(J<bool>(b, "Replayed"));
        Assert.Single(_store.SfListOrders(null, null));
    }

    [Theory]
    [InlineData(0, "ADET")] [InlineData(-3, "ADET")] [InlineData(2.5, "ADET")]
    public void Gecersiz_hedef_miktar_reddedilir(double qty, string unit)
    {
        var r = _svc.Dispatch(null, "save", new ShopInput { ClientId = Cid(), ProductName = "X", TargetQty = (decimal)qty, Unit = unit }, "ali", null);
        Assert.Equal("VALIDATION_ERROR", Code(r));
    }

    [Fact]
    public void Onay_icin_rota_gerekir_ve_yalniz_yetkili_onaylar()
    {
        var empty = _svc.Dispatch(null, "save", new ShopInput { ClientId = Cid(), ProductName = "X", TargetQty = 5 }, "ali", null);
        var id = J<string>(empty, "Id");
        Assert.Equal("NOT_AUTHORIZED", Code(_svc.Dispatch(id, "approve", new ShopInput(), "ali", null)));
        Assert.Equal("NO_ROUTE", Code(_svc.Dispatch(id, "approve", new ShopInput(), "admin", null)));
    }

    [Fact]
    public void Sirali_rota_150_hedef_60_saglam_5_fire_kalan_90()
    {
        var (id, _, ops) = NewOrder(150);
        Approve(id);
        Assert.Null(Code(Ev(id, ops[0], "START")));
        Assert.Null(Code(Ev(id, ops[0], "REPORT", good: 60, scrap: 5, reason: "ölçü hatası")));
        Assert.Null(Code(Ev(id, ops[0], "COMPLETE")));
        Assert.Null(Code(Ev(id, ops[1], "START")));
        Assert.Null(Code(Ev(id, ops[1], "REPORT", good: 60)));
        Assert.Null(Code(Ev(id, ops[1], "COMPLETE")));
        Assert.Null(Code(Ev(id, ops[2], "START")));
        Assert.Null(Code(Ev(id, ops[2], "REPORT", good: 60)));
        Assert.Null(Code(_svc.Dispatch(id, "accept", new ShopInput { ClientId = Cid(), Qty = 60 }, "admin", null)));
        var t = _store.SfTotalsOf(id);
        Assert.Equal(60m, t.Accepted); Assert.Equal(90m, t.Remaining); Assert.Equal(0m, t.Over);
        Assert.Equal(5m, t.ScrapTotal);                      // fire ayrı izlenir
        Assert.Equal(0.027m, t.ScrapRate);                    // fire / işlenen (5 / 185; operasyon bazlı işlenen toplamı)
    }

    [Fact]
    public void Alti_operasyonda_birer_adet_6_mamul_degil_1_mamul()
    {
        var (id, _, ops) = NewOrder(10, "ADET", "Testere", "CNC Torna", "Tesviye", "Son Kontrol", "Paketleme", "Sevkiyat");
        Approve(id);
        foreach (var op in ops)
        {
            Assert.Null(Code(Ev(id, op, "START")));
            Assert.Null(Code(Ev(id, op, "REPORT", good: 1)));
            Assert.Null(Code(Ev(id, op, "COMPLETE")));
        }
        Assert.Equal(1m, _store.SfTotalsOf(id).LastOpGood);
        Assert.Equal(0m, _store.SfTotalsOf(id).Accepted);                              // operasyon toplamı mamul değildir
        Assert.Equal("QTY_EXCEEDED", Code(_svc.Dispatch(id, "accept", new ShopInput { ClientId = Cid(), Qty = 2 }, "admin", null)));
        Assert.Null(Code(_svc.Dispatch(id, "accept", new ShopInput { ClientId = Cid(), Qty = 1 }, "admin", null)));
        Assert.Equal(9m, _store.SfTotalsOf(id).Remaining);
    }

    [Fact]
    public void Ayni_olay_iki_kez_gelirse_bir_kez_islenir()
    {
        var (id, _, ops) = NewOrder(10);
        Approve(id);
        Ev(id, ops[0], "START");
        var cid = Cid();
        var a = Ev(id, ops[0], "REPORT", good: 4, cid: cid);
        var b = Ev(id, ops[0], "REPORT", good: 4, cid: cid);
        Assert.False(J<bool>(a, "Replayed")); Assert.True(J<bool>(b, "Replayed"));
        Assert.Equal(4m, _store.SfOps(id)[0].Good);
    }

    [Fact]
    public void Onceki_adim_atlanamaz_miktar_onceki_ciktiyi_asamaz_negatif_ve_kesirli_reddedilir()
    {
        var (id, _, ops) = NewOrder(10);
        Approve(id);
        Assert.Equal("PREVIOUS_NOT_READY", Code(Ev(id, ops[1], "START")));
        Ev(id, ops[0], "START");
        Assert.Equal("INVALID_QTY", Code(Ev(id, ops[0], "REPORT", good: -1)));
        Assert.Equal("INVALID_QTY", Code(Ev(id, ops[0], "REPORT", good: 1.5m)));
        Assert.Equal("INVALID_QTY", Code(Ev(id, ops[0], "REPORT")));
        Assert.Equal("REASON_REQUIRED", Code(Ev(id, ops[0], "REPORT", scrap: 1)));
        Assert.Equal("QTY_EXCEEDED", Code(Ev(id, ops[0], "REPORT", good: 13)));        // %20 fazla üretim sınırı = 12
        Assert.Null(Code(Ev(id, ops[0], "REPORT", good: 5)));
        Ev(id, ops[1], "START");
        Assert.Equal("QTY_EXCEEDED", Code(Ev(id, ops[1], "REPORT", good: 6)));         // önceki sağlam çıkış 5
        Assert.Null(Code(Ev(id, ops[1], "REPORT", good: 1)));
        Assert.Equal("PREVIOUS_NOT_COMPLETED", Code(Ev(id, ops[1], "COMPLETE")));
    }

    [Fact]
    public void Beklemedeki_veya_taslak_emre_saha_islemi_yapilamaz_ve_baska_emrin_operasyonu_kullanilamaz()
    {
        var (id, _, ops) = NewOrder(10);
        Assert.Equal("ORDER_NOT_ACTIVE", Code(Ev(id, ops[0], "START")));                // taslak
        Approve(id);
        Assert.Equal("REASON_REQUIRED", Code(_svc.Dispatch(id, "hold", new ShopInput(), "admin", null)));
        Assert.Null(Code(_svc.Dispatch(id, "hold", new ShopInput { Reason = "malzeme" }, "admin", null)));
        Assert.Equal("ORDER_NOT_ACTIVE", Code(Ev(id, ops[0], "START")));
        var (other, _, otherOps) = NewOrder(10);
        Approve(other);
        Assert.Equal("NOT_FOUND", Code(Ev(other, ops[0], "START")));                    // operasyon başka emre ait
    }

    [Fact]
    public void Duraklatma_nedeni_zorunlu_ve_saha_hareketli_emir_iptal_edilemez()
    {
        var (id, _, ops) = NewOrder(10);
        Approve(id);
        Ev(id, ops[0], "START");
        Assert.Equal("REASON_REQUIRED", Code(Ev(id, ops[0], "PAUSE")));
        Assert.Null(Code(Ev(id, ops[0], "PAUSE", reason: "tezgâh arızası")));
        Assert.Null(Code(Ev(id, ops[0], "RESUME")));
        Assert.Equal("INVALID_STATE", Code(_svc.Dispatch(id, "cancel", new ShopInput { Reason = "x" }, "admin", null)));
    }

    [Fact]
    public void Tamamlama_kabul_ister_ve_hedef_altinda_gerekce_ister()
    {
        var (id, _, ops) = NewOrder(10, "ADET", "Testere");
        Approve(id);
        Ev(id, ops[0], "START"); Ev(id, ops[0], "REPORT", good: 6);
        Assert.Equal("NOTHING_ACCEPTED", Code(_svc.Dispatch(id, "complete", new ShopInput(), "admin", null)));
        _svc.Dispatch(id, "accept", new ShopInput { ClientId = Cid(), Qty = 6 }, "admin", null);
        Assert.Equal("REASON_REQUIRED", Code(_svc.Dispatch(id, "complete", new ShopInput(), "admin", null)));
        Assert.Null(Code(_svc.Dispatch(id, "complete", new ShopInput { Reason = "müşteri kabul etti" }, "admin", null)));
        Assert.Equal(SfOrderState.Completed, _store.SfGetOrder(id)!.State);
    }

    [Fact]
    public void Rota_degisikligi_surum_catismasini_yakalar()
    {
        var (id, _, _) = NewOrder(10);
        var o = _store.SfGetOrder(id)!;
        var ok = _svc.Dispatch(id, "route", new ShopInput { Version = o.Version, Ops = new() { new ShopOpInput { OpType = "Freze" } } }, "ali", null);
        Assert.Null(Code(ok));
        Assert.Equal("CONFLICT", Code(_svc.Dispatch(id, "route", new ShopInput { Version = o.Version, Ops = new() { new ShopOpInput { OpType = "Freze" } } }, "ali", null)));
    }

    [Fact]
    public void Barkod_cozumleme_emir_ve_operasyon_sahte_barkod_reddedilir()
    {
        var (id, no, ops) = NewOrder(10);
        var r = _svc.Resolve(no, "ali"); Assert.Equal(id, J<string>(r, "OrderId"));
        var r2 = _svc.Resolve($"{no}/20", "ali"); Assert.Equal(ops[1], J<string>(r2, "OpId"));
        Assert.Equal("NOT_FOUND", Code(_svc.Resolve($"{no}/99", "ali")));
        Assert.Equal("INVALID_CODE", Code(_svc.Resolve("<script>", "ali")));
        Assert.Equal("NOT_FOUND", Code(_svc.Resolve("UE-1999-0001", "ali")));
    }

    [Fact]
    public void Iki_sirket_deposu_birbirinden_yalitilmistir()
    {
        using var other = SubmissionStore.OpenInMemory();
        var (_, no, _) = NewOrder(10);
        var svc2 = new ShopFloorService(other, _users, new Dictionary<string, string>());
        Assert.Equal("NOT_FOUND", Code(svc2.Resolve(no, "ali")));
    }

    [Fact]
    public void Code128_gecerli_png_ve_bilinen_sagama()
    {
        // "A" (kod 33), START B (104): sağlama = (104 + 33*1) % 103 = 34
        var mods = Code128.Modules("A");
        Assert.Equal(11 * 3 + 13, mods.Length);                  // START + A + sağlama + STOP
        var png = Code128.Png("UE-2026-0001/10");
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, png.Take(4).ToArray());
        Assert.Throws<ArgumentException>(() => Code128.Modules("Türkçe"));
        Assert.False(Code128.IsEncodable(""));
    }

    [Fact]
    public void Barkodlu_A4_PDF_turkce_karakterle_uretilir()
    {
        var (id, no, _) = NewOrder(150);
        var (bytes, name, err) = _svc.Pdf(id, "ali", null);
        Assert.Null(err);
        Assert.Equal($"is-emri-{no}.pdf", name);
        Assert.Equal("%PDF-", System.Text.Encoding.ASCII.GetString(bytes!, 0, 5));
        Assert.True(bytes!.Length > 3000);
        Assert.Equal("NOT_FOUND", Code(_svc.Pdf("yok", "ali", null).Error));
    }

    // ---------- Excel ----------

    [Theory]
    [InlineData("8 ADET", 8, "ADET")] [InlineData("150", 150, null)] [InlineData("1,5 KG", 1.5, "KG")] [InlineData("1.500 adet", 1500, "ADET")] [InlineData(" 2 AD. ", 2, "AD.")]
    public void Miktar_cozumleme(string raw, double qty, string? unit)
    {
        var p = ShopImport.ParseQty(raw);
        Assert.NotNull(p); Assert.Equal((decimal)qty, p!.Value.Qty); Assert.Equal(unit, p.Value.Unit);
    }

    [Theory] [InlineData("")] [InlineData("ADET")] [InlineData("0")] [InlineData("-4")] [InlineData("abc 5")]
    public void Miktar_cozumlenemezse_null(string raw) => Assert.Null(ShopImport.ParseQty(raw));

    [Fact]
    public void Tarih_excel_seri_sayisi_ve_metin()
    {
        Assert.Equal(new DateOnly(2025, 11, 18), ShopImport.ParseDate(45979d));       // Excel seri 45979 = 18.11.2025
        Assert.Equal(new DateOnly(2026, 1, 13), ShopImport.ParseDate("13.01.2026"));
        Assert.Null(ShopImport.ParseDate(12d));                                         // makul aralık dışı
        Assert.Null(ShopImport.ParseDate("yarın"));
    }

    [Fact]
    public void Alt_kalem_ust_emir_onerisi_ve_cari_anahtari()
    {
        Assert.Equal("HAM-2025-007", ShopImport.ParentSuggestion("HAM-2025-007-01"));
        Assert.Null(ShopImport.ParentSuggestion("HAM-2026-001"));
        Assert.Equal(ShopImport.CustomerKey("ISISO SAVUNMA SANAYİ A.Ş."), ShopImport.CustomerKey("Isiso Savunma Sanayi"));
    }

    private static List<List<JsonElement>> Sheet(params object?[][] rows) =>
        rows.Select(r => r.Select(c => JsonSerializer.SerializeToElement(c)).ToList()).ToList();

    private static ShopImportRowsInput Isiso() => new()
    {
        Sheet = "ISISO", FileName = "uretim.xlsx", Rows = Sheet(
            new object?[] { "İŞ EMRİ NO", "ÜRETİM İŞ EMRİ VE TAKİP FORMU", null, null, null, null, null, null, null, null },
            new object?[] { null, "FİRMA ADI", "G.TARİHİ", "T.TARİHİ", "SEVK NO", "SİPARİŞ NO.", "RESİM  NO.", "İŞ TANIMI", "MİKTAR", "SEVK TARİHİ" },
            new object?[] { "HAM-2025-007-01", "ISISO SAVUNMA SANAYİ", 45931, 46034, null, null, "01.TABAN.REV001", "5KW FREZE", "8 ADET", null },
            new object?[] { "HAM-2025-007-02", "ISISO SAVUNMA SANAYİ", 45931, 46034, null, null, "02.ONSAGDİREK.REV001", "5KW FREZE", "belli değil", null },
            new object?[] { "HAM-2025-007-03", "ISISO SAVUNMA SANAYİ", 45931, 46034, null, null, "03", "5KW FREZE", null, null },
            new object?[] { "HAM-2025-007-01", "ISISO SAVUNMA SANAYİ", 45931, 46034, null, null, "01", "5KW FREZE", "8 ADET", null })
    };

    [Fact]
    public void Onizleme_yazmaz_belirsiz_miktar_inceleme_mukerrer_ayrilir()
    {
        var o = _svc.ImportPreview(Isiso());
        Assert.Equal(4, J<int>(o, "Total"));
        Assert.Equal(1, J<int>(o, "Ok"));
        Assert.Equal(1, J<int>(o, "Duplicate"));                                              // aynı iş emri no ikinci kez
        Assert.Equal(2, J<int>(o, "Warning") + J<int>(o, "Review"));                                // çözümlenemeyen + boş miktar: uydurma yok
        Assert.Empty(_store.SfListOrders(null, null));                                  // önizleme veritabanına yazmaz
    }

    [Fact]
    public void Ice_aktarma_yetkili_ister_tekrar_cogaltmaz_cariyi_otomatik_baglamaz()
    {
        Assert.Equal("NOT_AUTHORIZED", Code(_svc.ImportCommit(Isiso(), "ali", null)));
        var c1 = _svc.ImportCommit(Isiso(), "admin", null);
        Assert.Equal(1, J<int>(c1, "Created"));
        var c2 = _svc.ImportCommit(Isiso(), "admin", null);
        Assert.Equal(0, J<int>(c2, "Created"));
        var o = _store.SfListOrders(null, null).Single();
        Assert.Equal("HAM-2025-007-01", o.No); Assert.Equal("HAM-2025-007", o.ParentNo);
        Assert.Equal(8m, o.TargetQty); Assert.Equal("ADET", o.Unit); Assert.Null(o.CustomerCode); // cari serbest metin
        Assert.Equal(SfOrderState.Draft, o.State);
    }

    [Fact]
    public void Gercek_calisma_kitabi_kopyasi_cozumlenir_atlanan_sayfa_yoksa_atlanir()
    {
        var path = Environment.GetEnvironmentVariable("KF_SHOP_XLSX_JSON");               // python ile üretilen ham hücre dökümü (isteğe bağlı gerçek dosya denemesi)
        if (path is null || !File.Exists(path)) return;
        var doc = JsonDocument.Parse(File.ReadAllText(path));
        foreach (var sheet in doc.RootElement.EnumerateObject())
        {
            var inp = new ShopImportRowsInput { Sheet = sheet.Name, Rows = sheet.Value.EnumerateArray().Select(r => r.EnumerateArray().Select(c => c.Clone()).ToList()).ToList() };
            var o = _svc.ImportPreview(inp);
            Assert.True(J<int>(o, "Total") > 0, sheet.Name);
            output.WriteLine($"{sheet.Name}: başlık satırı {J<int>(o, "HeaderRow")}, toplam {J<int>(o, "Total")}, ok {J<int>(o, "Ok")}, uyarılı {J<int>(o, "Warning")}, inceleme {J<int>(o, "Review")}, mükerrer {J<int>(o, "Duplicate")}, hatalı {J<int>(o, "Error")}");
        }
    }
}
