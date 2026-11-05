using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Wolvox.Invoice.Adapters.Wolvox;
using Wolvox.Invoice.Api;
using Wolvox.Invoice.Api.Web;
using Wolvox.Invoice.Core.Auth;
using Wolvox.Invoice.Core.Config;
using Wolvox.Invoice.Core.Idempotency;

namespace Wolvox.Invoice.Tests;

/// <summary>
/// Üretim servisi uçtan uca (Firebird'siz): talep → inceleme → maliyet → teklif → kabul → sipariş + iş emri → malzeme / satın alma / kabul → üretim →
/// kalite → sevkiyat onayı → sevkiyat → fatura kapısı → tahsilat → kapanış. Bellek içi SQLite; WOLVOX bakiyesi sahtedir, WOLVOX'a hiçbir şey yazılmaz.
/// Yetki (PRODUCTION_ADMINS), mükerrer / eşzamanlı istek ve mevcut Teklifler / Siparişler akışıyla birlikte çalışma burada doğrulanır.
/// </summary>
public class ProductionServiceTests
{
    private sealed class Fixture : IDisposable
    {
        public readonly SubmissionStore Store = SubmissionStore.OpenInMemory();
        public readonly WebUserStore Users = WebUserStore.OpenInMemory();
        public readonly DocumentService Documents;
        public readonly TestProduction Svc;
        /// <summary>Sahte WOLVOX bakiyesi (stok kodu → miktar).</summary>
        public readonly Dictionary<string, decimal> Balances = new() { ["HAM1"] = 100m, ["HAM2"] = 100m };

        public Fixture(string admins = "admin, boss")
        {
            var dir = new WolvoxDirectory(null!, TimeSpan.FromDays(1));
            dir.Prime(
                [new WolvoxDirectory.CustomerEntry(1, "PBE1", "ACME LTD", "1234567890", null, "KOCAELİ", 1, false),
                 new WolvoxDirectory.CustomerEntry(2, "TED1", "TEDARİKÇİ A.Ş.", "9876543210", null, "İSTANBUL", 1, false)],
                [new WolvoxDirectory.StockEntry(1, "MAMUL1", "Mamul", null, "ADET", 20),
                 new WolvoxDirectory.StockEntry(2, "HAM1", "Ham madde 1", null, "KG", 20),
                 new WolvoxDirectory.StockEntry(3, "HAM2", "Ham madde 2", null, "ADET", 20)]);
            Documents = new DocumentService(Store, dir, new IntegrationOptions(), Users, NullLogger<DocumentService>.Instance);
            Svc = new TestProduction(this, dir, new Dictionary<string, string> { ["PRODUCTION_ADMINS"] = admins });
        }

        public void Dispose() { Store.Dispose(); Users.Dispose(); }

        public Task<object> R(string action, string? id, ProdInput? i = null, string user = "admin") => Svc.DispatchRequestAsync(id, action, i ?? new ProdInput(), user, null, default);
        public Task<object> W(string action, string id, ProdInput? i = null, string user = "admin") => Svc.DispatchWorkOrderAsync(id, action, i ?? new ProdInput(), user, null, default);
    }

    private sealed class TestProduction(Fixture f, WolvoxDirectory dir, IReadOnlyDictionary<string, string> env)
        : ProductionService(f.Store, null!, dir, f.Documents, f.Users, env)
    {
        protected override Task<IReadOnlyList<string>> DepotNamesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>(["MERKEZ", "ATÖLYE"]);
        protected override Task<Dictionary<string, decimal>> BalancesAsync(IEnumerable<string> stockCodes, string? depo, CancellationToken ct) =>
            Task.FromResult(stockCodes.Distinct().ToDictionary(c => c, c => f.Balances.GetValueOrDefault(c), StringComparer.Ordinal));
    }

    private static readonly JsonSerializerOptions Snake = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private static JsonElement J(object o) => JsonSerializer.SerializeToElement(o, Snake);
    private static string? Err(object o) => o is InvoiceResponse e ? e.ErrorCode : null;
    private static string Cid() => Guid.NewGuid().ToString("N");

    /// <summary>Talep → inceleme → maliyet → teklif → karar (kabul / ret). Talep kimliğini döner.</summary>
    private static async Task<string> Quoted(Fixture f, bool accept)
    {
        var id = Cid();
        Assert.Null(Err(await f.R("save", null, new ProdInput { Id = id, CustomerCode = "PBE1", ProductCode = "MAMUL1", ProductName = "Mamul", Quantity = 10m, Unit = "ADET", Description = "müşteri isteği" })));
        Assert.Null(Err(await f.R("review", id, new ProdInput { Feasible = true, Note = "üretilebilir" })));
        Assert.Null(Err(await f.R("cost", id, new ProdInput { EstimatedCost = 600m, Note = "ham madde + işçilik" })));
        Assert.Null(Err(await f.R("quote", id, new ProdInput { UnitPrice = 100m, VatRate = 20m, Currency = "TRY" })));
        Assert.Null(Err(await f.R("decision", id, accept ? new ProdInput { Accepted = true } : new ProdInput { Accepted = false, Reason = "bütçe yetersiz" })));
        return id;
    }

    /// <summary>Kabul edilen tekliften sipariş + iş emri (OPEN) açar; iş emri kimliğini döner.</summary>
    private static async Task<string> OpenWorkOrder(Fixture f)
    {
        var id = await Quoted(f, accept: true);
        var res = await f.R("start-order", id);
        Assert.Null(Err(res));
        return J(res).GetProperty("item").GetProperty("id").GetString()!;
    }

    private static async Task PlanHam(Fixture f, string woId, decimal required = 5m) =>
        Assert.Null(Err(await f.W("plan", woId, new ProdInput { Depo = "MERKEZ", PlannedStart = "2026-11-10", PlannedEnd = "2026-11-20", Note = "plan",
            Materials = [new ProdMaterialInput { StockCode = "HAM1", Required = required }] })));

    [Fact]
    public async Task Tam_akis_yeterli_stokla_talepten_kapanisa()
    {
        using var f = new Fixture();
        var reqId = await Quoted(f, accept: true);

        // maliyet teklif fiyatından ayrı saklanır; teklif mevcut Teklifler belgesidir (10 × 100 = 1.000 + %20 KDV)
        var detail = J(f.Svc.GetRequest(reqId, "admin"));
        Assert.Equal(600m, detail.GetProperty("item").GetProperty("est_cost").GetDecimal());
        Assert.Equal(1000m, detail.GetProperty("quote").GetProperty("total_excl").GetDecimal());
        Assert.Equal(1200m, detail.GetProperty("quote").GetProperty("total_gross").GetDecimal());
        Assert.Equal(400m, detail.GetProperty("margin").GetDecimal());
        Assert.Equal("ACCEPTED", detail.GetProperty("status").GetString());

        // kabul → sipariş + iş emri; ikinci çağrı aynısını döner
        var first = J(await f.R("start-order", reqId));
        var woId = first.GetProperty("item").GetProperty("id").GetString()!;
        Assert.False(first.GetProperty("replayed").GetBoolean());
        var second = J(await f.R("start-order", reqId));
        Assert.True(second.GetProperty("replayed").GetBoolean());
        Assert.Equal(woId, second.GetProperty("item").GetProperty("id").GetString());
        Assert.Single(f.Store.ListDocuments(DocumentType.Order, null, null));
        Assert.Single(f.Store.ListProdWorkOrders(null));
        var wo = f.Store.GetProdWorkOrder(woId)!;
        Assert.Equal(f.Store.GetDocument(reqId)!.ToId, wo.OrderId);
        Assert.Equal(DocumentStatus.Ordered, f.Store.GetDocument(reqId)!.Status);

        // planlama: planlanan tarihler + malzeme listesi
        await PlanHam(f, woId);
        var planned = J(await f.W("start", woId, null, "u1"));
        Assert.Equal("IN_PRODUCTION", planned.GetProperty("item").GetProperty("status").GetString());

        // fiili tüketim + üretim; ara kalite kontrolü üretim sırasında ayrı kayıt olarak girilir
        Assert.Null(Err(await f.W("consume", woId, new ProdInput { ClientId = Cid(), StockCode = "HAM1", Qty = 5m })));
        Assert.Null(Err(await f.W("output", woId, new ProdInput { ClientId = Cid(), Qty = 10m })));
        Assert.Null(Err(await f.W("quality", woId, new ProdInput { ClientId = Cid(), Final = false, QtyOk = 10m, QtyNok = 0m, Note = "ara ölçüm" })));
        Assert.Equal("INTERMEDIATE", Assert.Single(f.Store.ListProdQuality(woId)).Kind);
        var done = J(await f.W("complete", woId));
        Assert.Equal("PRODUCED", done.GetProperty("item").GetProperty("status").GetString());
        // iş emrine bağlı iki stok hareketi (tüketim + üretim)
        Assert.Equal(2, f.Store.ListProdMoves(woId).Count);

        // final kalite ayrı kayıt: 9 uygun, 1 uygunsuz
        Assert.Null(Err(await f.W("quality", woId, new ProdInput { ClientId = Cid(), Final = true, QtyOk = 9m, QtyNok = 1m, Note = "çizik" })));
        Assert.Equal(["INTERMEDIATE", "FINAL"], f.Store.ListProdQuality(woId).Select(q => q.Kind).ToArray());

        // sevkiyat onayı yalnızca yetkili kullanıcıda; onay uygun miktarı aşamaz
        Assert.Equal("NOT_AUTHORIZED", Err(await f.W("approve-shipment", woId, new ProdInput { ClientId = Cid(), Qty = 9m }, user: "php:operator")));
        Assert.Equal(0m, f.Store.ProdTotalsOf(woId).Approved);
        Assert.NotNull(Err(await f.W("approve-shipment", woId, new ProdInput { ClientId = Cid(), Qty = 10m }, user: "php:admin")));   // uygun 9, 10 onaylanamaz
        Assert.Null(Err(await f.W("approve-shipment", woId, new ProdInput { ClientId = Cid(), Qty = 9m }, user: "php:admin")));
        Assert.Equal(9m, f.Store.ProdTotalsOf(woId).Approved);

        // fatura kapısı: sevkiyat yokken sipariş faturalanamaz
        var orderId = wo.OrderId;
        Assert.Contains("sevkiyat", f.Documents.CheckForInvoice(orderId)!);

        // paketleme + sevkiyat: onaylanan miktarı aşamaz
        Assert.NotNull(Err(await f.W("ship", woId, new ProdInput { ClientId = Cid(), Qty = 10m })));
        Assert.Null(Err(await f.W("ship", woId, new ProdInput { ClientId = Cid(), Qty = 9m, Packages = "2 koli", Carrier = "Yurtiçi" })));
        Assert.NotNull(Err(await f.W("ship", woId, new ProdInput { ClientId = Cid(), Qty = 1m })));   // onaylı miktar bitti
        Assert.Equal(9m, f.Store.ProdTotalsOf(woId).Shipped);

        // sevkiyat sonrası mevcut fatura akışı açılır; fatura kesilince sipariş INVOICED olur ve tekrar faturalanamaz
        Assert.Null(f.Documents.CheckForInvoice(orderId));
        Assert.True(f.Documents.RecordInvoiced(orderId, "EXT-1", "PBE2026000000999", "admin"));
        Assert.Contains("zaten faturalanmış", f.Documents.CheckForInvoice(orderId)!);

        // kapanış: tahsilat yok → yetkili onayı + gerekçe şart; yetkisiz kullanıcı kapatamaz
        Assert.Equal("NOT_AUTHORIZED", Err(await f.W("close", woId, new ProdInput { AcknowledgePartial = true, Reason = "x" }, user: "php:operator")));
        Assert.Equal("PARTIAL_PAYMENT_ACK_REQUIRED", Err(await f.W("close", woId, new ProdInput())));
        var view = J(await f.Svc.GetWorkOrderAsync(woId, "admin", default));
        Assert.Equal("UNPAID", view.GetProperty("payment").GetProperty("payment_status").GetString());
        Assert.True(view.GetProperty("close").GetProperty("needs_partial_ack").GetBoolean());

        // tahsilat (Tahsilat modülünde işlenmiş) iş emrine bağlanır; tam tahsilatta onay kutusu gerekmez
        f.Store.TryBeginCollection(new CollectionEntry("col-1", "collection", 1, "PBE1", "ACME LTD", 1200m, null, null, null, "KASA", "tahsilat",
            DateTimeOffset.Now, CollectionStatus.Posting, null, null, "u", DateTimeOffset.Now, null));
        f.Store.FinishCollection("col-1", 99, "CH0001", null);
        Assert.Null(Err(await f.W("link-collection", woId, new ProdInput { CollectionClientId = "col-1" })));
        Assert.Null(Err(await f.W("link-collection", woId, new ProdInput { CollectionClientId = "col-1" })));   // tekrar: çoğaltmaz
        Assert.Single(f.Store.ListProdCollectionLinks(woId));
        var paid = J(await f.Svc.GetWorkOrderAsync(woId, "admin", default));
        Assert.Equal("PAID", paid.GetProperty("payment").GetProperty("payment_status").GetString());
        Assert.False(paid.GetProperty("close").GetProperty("needs_partial_ack").GetBoolean());

        var closed = J(await f.W("close", woId, new ProdInput { Reason = "tamamlandı" }));
        Assert.Equal("CLOSED", closed.GetProperty("item").GetProperty("status").GetString());
        var historyCount = f.Store.ListProdHistory("WORK_ORDER", woId).Count;
        Assert.Null(Err(await f.W("close", woId, new ProdInput { Reason = "tekrar" })));   // tekrar çağrı: değişmez
        Assert.Equal(historyCount, f.Store.ListProdHistory("WORK_ORDER", woId).Count);
        Assert.Equal("CLOSED", f.Store.GetProdWorkOrder(woId)!.Status);
    }

    [Fact]
    public async Task Reddedilen_teklif_siparis_ve_is_emri_acmaz_teklifler_sayfasindan_da_cevrilemez()
    {
        using var f = new Fixture();
        var id = await Quoted(f, accept: false);
        Assert.Equal("REJECTED", f.Store.GetProdRequest(id)!.Status);

        Assert.Equal("QUOTE_REJECTED", Err(await f.R("start-order", id)));
        Assert.NotNull(Err(f.Documents.ToOrder(id, "admin", null)));        // mevcut Teklifler → "Siparişe çevir" de reddedilir
        Assert.Empty(f.Store.ListDocuments(DocumentType.Order, null, null));
        Assert.Empty(f.Store.ListProdWorkOrders(null));
        var detail = J(f.Svc.GetRequest(id, "admin"));
        Assert.Equal("REJECTED", detail.GetProperty("status").GetString());
        Assert.Contains("bütçe yetersiz", detail.GetProperty("blockers")[0].GetString());
        Assert.Equal(JsonValueKind.Null, detail.GetProperty("work_order").ValueKind);
    }

    [Fact]
    public async Task Teklifler_sayfasindan_verilen_ret_talebe_yansir_ve_is_emri_acilmaz()
    {
        using var f = new Fixture();
        var id = Cid();
        Assert.Null(Err(await f.R("save", null, new ProdInput { Id = id, CustomerCode = "PBE1", ProductCode = "MAMUL1", ProductName = "Mamul", Quantity = 2m })));
        await f.R("review", id, new ProdInput { Feasible = true, Note = "ok" });
        await f.R("cost", id, new ProdInput { EstimatedCost = 10m });
        await f.R("quote", id, new ProdInput { UnitPrice = 50m });
        // karar Üretim ekranında değil, Teklifler sayfasında verilir
        Assert.Null(Err(f.Documents.SetStatus(id, new DocumentStatusDto { Status = "REJECTED" }, "admin", null)));
        Assert.Equal("QUOTE_REJECTED", Err(await f.R("start-order", id)));
        Assert.Equal("REJECTED", J(f.Svc.GetRequest(id, "admin")).GetProperty("status").GetString());
        Assert.Empty(f.Store.ListProdWorkOrders(null));
    }

    [Fact]
    public async Task Uygun_olmayan_inceleme_ve_eksik_alanlar_ilerletmez()
    {
        using var f = new Fixture();
        var id = Cid();
        Assert.Equal("CUSTOMER_NOT_FOUND", Err(await f.R("save", null, new ProdInput { Id = id, CustomerCode = "YOK", ProductName = "x", Quantity = 1m })));
        Assert.Equal("STOCK_NOT_FOUND", Err(await f.R("save", null, new ProdInput { Id = id, CustomerCode = "PBE1", ProductCode = "YOK", ProductName = "x", Quantity = 1m })));
        Assert.Equal("VALIDATION_ERROR", Err(await f.R("save", null, new ProdInput { Id = id, CustomerCode = "PBE1", ProductName = "x", Quantity = 0m })));
        Assert.Null(Err(await f.R("save", null, new ProdInput { Id = id, CustomerCode = "PBE1", ProductName = "Ürün", Quantity = 3m })));   // ürün kartı yok
        Assert.Equal("VALIDATION_ERROR", Err(await f.R("review", id, new ProdInput { Feasible = true })));                                // not zorunlu
        Assert.Null(Err(await f.R("review", id, new ProdInput { Feasible = false, Note = "teknik olarak yapılamaz" })));
        Assert.Equal("NOT_FEASIBLE", f.Store.GetProdRequest(id)!.Status);
        Assert.NotNull(Err(await f.R("cost", id, new ProdInput { EstimatedCost = 5m })));                                                 // uygun değil → maliyete geçilmez
        Assert.NotNull(Err(await f.R("quote", id, new ProdInput { UnitPrice = 5m })));
        Assert.NotNull(Err(await f.R("start-order", id)));
    }

    [Fact]
    public async Task Urun_karti_olmayan_talepte_teklif_hazirlanmaz()
    {
        using var f = new Fixture();
        var id = Cid();
        await f.R("save", null, new ProdInput { Id = id, CustomerCode = "PBE1", ProductName = "Özel ürün", Quantity = 1m });
        await f.R("review", id, new ProdInput { Feasible = true, Note = "ok" });
        await f.R("cost", id, new ProdInput { EstimatedCost = 1m });
        Assert.Equal("PRODUCT_REQUIRED", Err(await f.R("quote", id, new ProdInput { UnitPrice = 5m })));
    }

    [Fact]
    public async Task Eksik_malzeme_satin_alma_ve_kismi_kabulle_tamamlanir_sonra_uretime_gecilir()
    {
        using var f = new Fixture();
        var woId = await OpenWorkOrder(f);
        f.Balances["HAM1"] = 2m;                                 // gereken 5, mevcut 2 → eksik 3
        await PlanHam(f, woId, 5m);

        var view = J(await f.Svc.GetWorkOrderAsync(woId, "admin", default));
        Assert.Equal("MATERIAL_SHORTAGE", view.GetProperty("stage").GetProperty("stage").GetString());
        var mat = view.GetProperty("materials")[0];
        Assert.Equal(5m, mat.GetProperty("required").GetDecimal());
        Assert.Equal(2m, mat.GetProperty("available").GetDecimal());
        Assert.Equal(3m, mat.GetProperty("missing").GetDecimal());

        // eksik varken üretime geçilmez (sunucu yeniden doğrular)
        Assert.Equal("SHORTAGE", Err(await f.W("start", woId)));
        Assert.Equal("OPEN", f.Store.GetProdWorkOrder(woId)!.Status);

        // satın alma + kısmi kabul → kalan eksik yeniden hesaplanır
        var pur = J(await f.W("purchase", woId, new ProdInput { ClientId = Cid(), StockCode = "HAM1", Qty = 3m, SupplierCode = "TED1", Note = "acil" }));
        var purchaseId = pur.GetProperty("purchases")[0].GetProperty("id").GetString()!;
        var receiptCid = Cid();
        var r1 = J(await f.W("receipt", woId, new ProdInput { ClientId = receiptCid, PurchaseId = purchaseId, Qty = 1m }));
        Assert.Equal(2m, r1.GetProperty("materials")[0].GetProperty("missing").GetDecimal());
        Assert.Equal("OPEN", r1.GetProperty("purchases")[0].GetProperty("status").GetString());
        Assert.Equal("SHORTAGE", Err(await f.W("start", woId)));

        // aynı kabul tekrar gönderilirse (çift tıklama / yeniden deneme) stok iki kez sayılmaz
        var again = J(await f.W("receipt", woId, new ProdInput { ClientId = receiptCid, PurchaseId = purchaseId, Qty = 1m }));
        Assert.Equal(2m, again.GetProperty("materials")[0].GetProperty("missing").GetDecimal());
        Assert.Single(f.Store.ListProdReceipts(woId));

        // sipariş edilenden fazla kabul edilemez; kalanı kabul edince eksik kapanır ve üretime geçilir
        Assert.NotNull(Err(await f.W("receipt", woId, new ProdInput { ClientId = Cid(), PurchaseId = purchaseId, Qty = 5m })));
        var r2 = J(await f.W("receipt", woId, new ProdInput { ClientId = Cid(), PurchaseId = purchaseId, Qty = 2m }));
        Assert.Equal(0m, r2.GetProperty("materials")[0].GetProperty("missing").GetDecimal());
        Assert.Equal("RECEIVED", r2.GetProperty("purchases")[0].GetProperty("status").GetString());
        Assert.Equal("READY", r2.GetProperty("stage").GetProperty("stage").GetString());
        var started = J(await f.W("start", woId));
        Assert.Equal("IN_PRODUCTION", started.GetProperty("item").GetProperty("status").GetString());
    }

    [Fact]
    public async Task Tuketim_yazilirken_stok_yeniden_dogrulanir_ve_ayni_istek_cogaltmaz()
    {
        using var f = new Fixture();
        var woId = await OpenWorkOrder(f);
        await PlanHam(f, woId, 5m);
        Assert.Null(Err(await f.W("start", woId)));

        var cid = Cid();
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => f.W("consume", woId, new ProdInput { ClientId = cid, StockCode = "HAM1", Qty = 2m }))));
        Assert.All(results, r => Assert.Null(Err(r)));
        Assert.Equal(1, f.Store.ListProdMoves(woId).Count(m => m.Kind == ProdMoveKind.Consumption));       // eşzamanlı tekrarlar tek hareket
        Assert.Equal(2m, f.Store.ListProdMaterials(woId)[0].Consumed);

        // WOLVOX'ta başka biri stoğu tüketti: kayıt anında bakiye yeniden doğrulanır, hareket yazılmaz
        f.Balances["HAM1"] = 0m;
        var denied = await f.W("consume", woId, new ProdInput { ClientId = Cid(), StockCode = "HAM1", Qty = 3m });
        Assert.NotNull(Err(denied));
        Assert.Equal(1, f.Store.ListProdMoves(woId).Count(m => m.Kind == ProdMoveKind.Consumption));
        Assert.Equal(2m, f.Store.ListProdMaterials(woId)[0].Consumed);
    }

    [Fact]
    public async Task Eszamanli_siparis_ve_is_emri_acma_tek_kayit_olusturur()
    {
        using var f = new Fixture();
        var id = await Quoted(f, accept: true);
        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Task.Run(() => f.R("start-order", id))));
        Assert.All(results, r => Assert.Null(Err(r)));
        Assert.Single(f.Store.ListDocuments(DocumentType.Order, null, null));
        Assert.Single(f.Store.ListProdWorkOrders(null));
        Assert.Single(results.Select(r => J(r).GetProperty("item").GetProperty("id").GetString()).Distinct());
    }

    [Fact]
    public async Task Yetkisiz_kullanici_sevkiyat_onaylayamaz_ve_isi_kapatamaz_yetki_listesi_bos_ise_kimse_yetkili_degil()
    {
        using var f = new Fixture(admins: "admin");
        var woId = await OpenWorkOrder(f);
        await PlanHam(f, woId);
        await f.W("start", woId);
        await f.W("output", woId, new ProdInput { ClientId = Cid(), Qty = 10m });
        await f.W("complete", woId);
        await f.W("quality", woId, new ProdInput { ClientId = Cid(), Final = true, QtyOk = 10m });

        Assert.False(f.Svc.IsAuthorized("operator"));
        Assert.True(f.Svc.IsAuthorized("php:ADMIN"));     // geçit öneki ve büyük/küçük harf
        Assert.Equal("NOT_AUTHORIZED", Err(await f.W("approve-shipment", woId, new ProdInput { ClientId = Cid(), Qty = 10m }, user: "operator")));
        Assert.Equal("NOT_AUTHORIZED", Err(await f.W("close", woId, new ProdInput { Reason = "x" }, user: "operator")));
        Assert.Equal(0m, f.Store.ProdTotalsOf(woId).Approved);
        Assert.Equal("PRODUCED", f.Store.GetProdWorkOrder(woId)!.Status);
        var view = J(await f.Svc.GetWorkOrderAsync(woId, "operator", default));
        Assert.False(view.GetProperty("authorized").GetBoolean());

        using var none = new Fixture(admins: "");
        Assert.False(none.Svc.IsAuthorized("admin"));
        Assert.False(none.Svc.IsAuthorized(""));
    }

    [Fact]
    public async Task Tamamen_uygunsuz_uretim_sevk_edilemez_ve_neden_gosterilir()
    {
        using var f = new Fixture();
        var woId = await OpenWorkOrder(f);
        await PlanHam(f, woId);
        await f.W("start", woId);
        await f.W("output", woId, new ProdInput { ClientId = Cid(), Qty = 10m });
        await f.W("complete", woId);
        Assert.Equal("VALIDATION_ERROR", Err(await f.W("quality", woId, new ProdInput { ClientId = Cid(), Final = true, QtyOk = 0m, QtyNok = 10m })));   // neden zorunlu
        Assert.Null(Err(await f.W("quality", woId, new ProdInput { ClientId = Cid(), Final = true, QtyOk = 0m, QtyNok = 10m, Note = "ölçü dışı" })));

        Assert.NotNull(Err(await f.W("approve-shipment", woId, new ProdInput { ClientId = Cid(), Qty = 1m })));
        Assert.NotNull(Err(await f.W("ship", woId, new ProdInput { ClientId = Cid(), Qty = 1m })));
        var view = J(await f.Svc.GetWorkOrderAsync(woId, "admin", default));
        Assert.Equal(10m, view.GetProperty("totals").GetProperty("final_nok").GetDecimal());
        Assert.Contains(view.GetProperty("stage").GetProperty("blockers").EnumerateArray().Select(x => x.GetString()), b => b!.Contains("uygunsuz"));
        // uygunsuz miktar için otomatik yeniden işleme / hurda / iade kaydı AÇILMAZ
        Assert.Equal(0m, f.Store.ProdTotalsOf(woId).Approved);
        Assert.Empty(f.Store.ListProdShipments(woId));
    }

    [Fact]
    public async Task Sevkiyat_oncesi_fatura_kapisi_kapali_sonrasi_acik_ve_siparis_iki_kez_faturalanmaz()
    {
        using var f = new Fixture();
        var woId = await OpenWorkOrder(f);
        var orderId = f.Store.GetProdWorkOrder(woId)!.OrderId;
        Assert.Contains("iş emrine bağlı", f.Documents.CheckForInvoice(orderId)!);      // üretim siparişi sevkiyatsız faturalanamaz
        // iş emrine bağlı olmayan sıradan sipariş etkilenmez
        var plain = Cid();
        Assert.Null(Err(await f.Documents.SaveAsync(new DocumentInputDto { Id = plain, Type = "order", CustomerCode = "PBE1", Date = DateTime.Today.ToString("yyyy-MM-dd"),
            Lines = [new DocumentLineDto { StockCode = "MAMUL1", Quantity = 1m, Price = 10m, VatRate = 20m }] }, "admin", null, default)));
        Assert.Null(f.Documents.CheckForInvoice(plain));
    }

    [Fact]
    public async Task Kismi_tahsilatta_kapanis_yetkili_onayi_ve_gerekce_ister()
    {
        using var f = new Fixture();
        var woId = await OpenWorkOrder(f);
        await PlanHam(f, woId);
        await f.W("start", woId);
        await f.W("output", woId, new ProdInput { ClientId = Cid(), Qty = 10m });
        await f.W("complete", woId);
        await f.W("quality", woId, new ProdInput { ClientId = Cid(), Final = true, QtyOk = 10m });
        await f.W("approve-shipment", woId, new ProdInput { ClientId = Cid(), Qty = 10m });
        await f.W("ship", woId, new ProdInput { ClientId = Cid(), Qty = 10m });
        f.Documents.RecordInvoiced(f.Store.GetProdWorkOrder(woId)!.OrderId, "EXT-2", "PBE2026000000998", "admin");
        f.Store.TryBeginCollection(new CollectionEntry("col-2", "collection", 1, "PBE1", "ACME LTD", 500m, null, null, null, "KASA", "kısmi", DateTimeOffset.Now,
            CollectionStatus.Posting, null, null, "u", DateTimeOffset.Now, null));
        f.Store.FinishCollection("col-2", 98, "CH0002", null);
        await f.W("link-collection", woId, new ProdInput { CollectionClientId = "col-2" });

        var view = J(await f.Svc.GetWorkOrderAsync(woId, "admin", default));
        Assert.Equal("PARTIAL", view.GetProperty("payment").GetProperty("payment_status").GetString());
        Assert.Equal("COLLECTION", view.GetProperty("stage").GetProperty("stage").GetString());
        Assert.Equal("PARTIAL_PAYMENT_ACK_REQUIRED", Err(await f.W("close", woId, new ProdInput { Reason = "kapat" })));                         // onay kutusu yok
        Assert.Equal("PARTIAL_PAYMENT_ACK_REQUIRED", Err(await f.W("close", woId, new ProdInput { AcknowledgePartial = true })));              // gerekçe yok
        Assert.Equal("PRODUCED", f.Store.GetProdWorkOrder(woId)!.Status);
        Assert.Null(Err(await f.W("close", woId, new ProdInput { AcknowledgePartial = true, Reason = "kalan bakiye vadeli" })));
        var wo = f.Store.GetProdWorkOrder(woId)!;
        Assert.Equal("CLOSED", wo.Status);
        Assert.Contains("Tahsilat tamamlanmadan kapatıldı", wo.CloseNote);
    }

    [Fact]
    public async Task Islenmemis_ya_da_baska_musterinin_tahsilati_baglanamaz()
    {
        using var f = new Fixture();
        var woId = await OpenWorkOrder(f);
        f.Store.TryBeginCollection(new CollectionEntry("col-x", "collection", 2, "TED1", "TEDARİKÇİ", 10m, null, null, null, "KASA", null, DateTimeOffset.Now,
            CollectionStatus.Posting, null, null, "u", DateTimeOffset.Now, null));
        Assert.Equal("NOT_ALLOWED", Err(await f.W("link-collection", woId, new ProdInput { CollectionClientId = "col-x" })));   // henüz işlenmemiş
        f.Store.FinishCollection("col-x", 5, "CH0005", null);
        Assert.Equal("NOT_ALLOWED", Err(await f.W("link-collection", woId, new ProdInput { CollectionClientId = "col-x" })));   // başka müşteri
        Assert.Equal("NOT_FOUND", Err(await f.W("link-collection", woId, new ProdInput { CollectionClientId = "yok" })));
        Assert.Empty(f.Store.ListProdCollectionLinks(woId));
    }

    [Fact]
    public async Task Teklif_satiri_talepten_farkliysa_siparis_ve_is_emri_acilmaz_duzeltilince_acilir()
    {
        using var f = new Fixture();
        var id = await Quoted(f, accept: true);
        // teklif Teklifler sayfasından düzenlendi: miktar 10 → 12
        Task<object> EditQuote(decimal qty) => f.Documents.SaveAsync(new DocumentInputDto { Id = id, Type = "quote", CustomerCode = "PBE1", Date = DateTime.Today.ToString("yyyy-MM-dd"),
            Lines = [new DocumentLineDto { StockCode = "MAMUL1", Description = "Mamul", Quantity = qty, Price = 100m, VatRate = 20m }] }, "admin", null, default);
        Assert.Null(Err(await EditQuote(12m)));
        Assert.Equal("QUOTE_CHANGED", Err(await f.R("start-order", id)));
        Assert.Empty(f.Store.ListDocuments(DocumentType.Order, null, null));
        Assert.Empty(f.Store.ListProdWorkOrders(null));
        Assert.Null(Err(await EditQuote(10m)));                            // talebe uygun hale getirildi (fiyat değişebilir)
        Assert.Null(Err(await f.R("start-order", id)));
        Assert.Single(f.Store.ListProdWorkOrders(null));
    }

    [Fact]
    public async Task Teklifler_sayfasindan_siparise_cevrilen_teklif_icin_iptal_engellenir_is_emri_mevcut_siparise_baglanir()
    {
        using var f = new Fixture();
        var id = await Quoted(f, accept: true);
        var converted = J(f.Documents.ToOrder(id, "admin", null));         // Teklifler → "Siparişe çevir"
        var orderId = converted.GetProperty("item").GetProperty("id").GetString()!;
        Assert.Equal("NOT_ALLOWED", Err(await f.R("cancel", id, new ProdInput { Reason = "vazgeçildi" })));
        Assert.Equal("ACCEPTED", f.Store.GetProdRequest(id)!.Status);
        var res = J(await f.R("start-order", id));                          // iş emri aynı siparişe bağlanır, ikinci sipariş açılmaz
        Assert.Equal(orderId, f.Store.GetProdWorkOrder(res.GetProperty("item").GetProperty("id").GetString()!)!.OrderId);
        Assert.Single(f.Store.ListDocuments(DocumentType.Order, null, null));
    }

    [Fact]
    public async Task Is_emrine_bagli_siparis_iptal_edilemez_iptal_edilen_is_emrinden_sonra_edilebilir_serbest_siparis_etkilenmez()
    {
        using var f = new Fixture();
        var woId = await OpenWorkOrder(f);
        var orderId = f.Store.GetProdWorkOrder(woId)!.OrderId;
        Assert.Equal("NOT_EDITABLE", Err(f.Documents.SetStatus(orderId, new DocumentStatusDto { Status = "CANCELLED" }, "admin", null)));
        Assert.Equal(DocumentStatus.Open, f.Store.GetDocument(orderId)!.Status);
        Assert.Null(Err(await f.W("cancel", woId, new ProdInput { Reason = "müşteri vazgeçti" })));
        Assert.Null(Err(f.Documents.SetStatus(orderId, new DocumentStatusDto { Status = "CANCELLED" }, "admin", null)));
        Assert.Equal(DocumentStatus.Cancelled, f.Store.GetDocument(orderId)!.Status);
        // iş emriyle ilgisi olmayan sipariş eskisi gibi iptal edilir
        var plain = Cid();
        Assert.Null(Err(await f.Documents.SaveAsync(new DocumentInputDto { Id = plain, Type = "order", CustomerCode = "PBE1", Date = DateTime.Today.ToString("yyyy-MM-dd"),
            Lines = [new DocumentLineDto { StockCode = "MAMUL1", Quantity = 1m, Price = 10m, VatRate = 20m }] }, "admin", null, default)));
        Assert.Null(Err(f.Documents.SetStatus(plain, new DocumentStatusDto { Status = "CANCELLED" }, "admin", null)));
    }

    [Fact]
    public void Yetkili_listesi_007_icin_ayri_verilmezse_001_degerini_miras_alir_verilirse_kendininkini_kullanir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "kf-prod-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var env = new Dictionary<string, string>
            {
                ["WOLVOX_API_TARGET"] = "test", ["WOLVOX_TEST_HOST"] = "127.0.0.1", ["WOLVOX_TEST_DB"] = "/tmp/a.fdb", ["WOLVOX_TEST_USER"] = "SYSDBA", ["WOLVOX_TEST_PASSWORD"] = "x",
                ["COMPANIES"] = "001,007", ["DEFAULT_COMPANY"] = "001", ["COMPANY_001_NAME"] = "A", ["COMPANY_007_NAME"] = "B",
                ["COMPANY_007_WOLVOX_API_TARGET"] = "test", ["COMPANY_007_WOLVOX_TEST_HOST"] = "127.0.0.1", ["COMPANY_007_WOLVOX_TEST_DB"] = "/tmp/b.fdb",
                ["COMPANY_007_WOLVOX_TEST_USER"] = "SYSDBA", ["COMPANY_007_WOLVOX_TEST_PASSWORD"] = "y",
                ["PRODUCTION_ADMINS"] = "ali",
            };
            Assert.Equal("ali", CompanyCatalog.FromEnv(env, dir).Find("007")!.Env["PRODUCTION_ADMINS"]);       // WOLVOX_* gibi yasaklı anahtar değil: miras alınır
            env["COMPANY_007_PRODUCTION_ADMINS"] = "veli";
            var catalog = CompanyCatalog.FromEnv(env, dir);
            Assert.Equal("veli", catalog.Find("007")!.Env["PRODUCTION_ADMINS"]);
            Assert.Equal("ali", catalog.Default.Env["PRODUCTION_ADMINS"]);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Gecersiz_kimlikler_ve_bilinmeyen_eylemler_acik_hata_verir()
    {
        using var f = new Fixture();
        Assert.Equal("VALIDATION_ERROR", Err(await f.W("start", "../etc/passwd")));
        Assert.Equal("NOT_FOUND", Err(await f.W("start", Cid())));
        Assert.Equal("NOT_FOUND", Err(await f.W("yok-eylem", Cid())));
        Assert.Equal("NOT_FOUND", Err(await f.R("yok-eylem", Cid())));
        Assert.Equal("VALIDATION_ERROR", Err(f.Svc.GetRequest("x", "admin")));
        Assert.Equal("NOT_FOUND", Err(await f.Svc.GetWorkOrderAsync(Cid(), "admin", default)));
    }
}
