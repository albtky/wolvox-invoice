using Wolvox.Invoice.Api.Web;
using Wolvox.Invoice.Core.Idempotency;

namespace Wolvox.Invoice.Tests;

/// <summary>Üretim modülü: durum geçişleri, mükerrer koruması, stok defteri / rezervasyon, kalite ve sevkiyat zinciri, kapanış kuralı. Bellek içi SQLite; WOLVOX'a dokunmaz.</summary>
public class ProductionTests
{
    private static readonly IReadOnlyDictionary<string, decimal> NoBalance = new Dictionary<string, decimal>();
    private static string Cid() => Guid.NewGuid().ToString("N");

    /// <summary>Talep → inceleme → maliyet → teklif → kabul → iş emri (OPEN).</summary>
    private static (ProdRequest Request, ProdWorkOrder Wo) NewWorkOrder(SubmissionStore s, string orderId = "order-1", bool accept = true)
    {
        var id = Cid();
        var r = s.SaveProdRequest(id, "PBE1", "ACME", "MAMUL1", "Mamul", 10m, "ADET", "açıklama", "u")!;
        Assert.True(s.ReviewProdRequest(id, true, "uygun", "u").Ok);
        Assert.True(s.CostProdRequest(id, 500m, "maliyet", "u").Ok);
        Assert.True(s.AttachProdQuote(id, id, "u").Ok);
        if (!accept) return (r, null!);
        Assert.True(s.DecideProdQuote(id, true, null, "u").Ok);
        var (wo, created, res) = s.CreateProdWorkOrder(id, orderId, "MAMUL1", "Mamul", "ADET", "u");
        Assert.True(res.Ok && created);
        return (s.GetProdRequest(id)!, wo!);
    }

    private static void Plan(SubmissionStore s, string woId, decimal required = 5m) =>
        Assert.True(s.PlanProdWorkOrder(woId, "MERKEZ", null, null, null, [new ProdMaterial("HAM1", "Ham", "KG", required, 0m)], "u").Ok);

    private static ProdWorkOrder ToProduction(SubmissionStore s, string woId, decimal stock = 100m)
    {
        Plan(s, woId);
        var (res, shortages) = s.StartProdWorkOrder(woId, new Dictionary<string, decimal> { ["HAM1"] = stock }, "u");
        Assert.True(res.Ok, res.Message);
        Assert.Empty(shortages);
        return s.GetProdWorkOrder(woId)!;
    }

    private static void Produce(SubmissionStore s, string woId, decimal qty)
    {
        Assert.True(s.RecordProdOutput(woId, qty, null, Cid(), "u").Ok);
        Assert.True(s.CompleteProdWorkOrder(woId, "u").Ok);
    }

    [Fact]
    public void Reddedilen_tekliften_is_emri_acilamaz()
    {
        using var s = SubmissionStore.OpenInMemory();
        var (r, _) = NewWorkOrder(s, accept: false);
        Assert.True(s.DecideProdQuote(r.Id, false, "pahalı", "u").Ok);
        var (wo, created, res) = s.CreateProdWorkOrder(r.Id, "order-x", "MAMUL1", "Mamul", "ADET", "u");
        Assert.Null(wo);
        Assert.False(created);
        Assert.False(res.Ok);
        Assert.Equal(ProdRequestStatus.Rejected, s.GetProdRequest(r.Id)!.Status);
        Assert.Equal("pahalı", s.GetProdRequest(r.Id)!.RejectReason);
        Assert.Empty(s.ListProdWorkOrders(null));
    }

    [Fact]
    public void Is_emri_teklif_basina_tek_ve_tekrar_cagri_cogaltmaz()
    {
        using var s = SubmissionStore.OpenInMemory();
        var (r, wo) = NewWorkOrder(s);
        var (again, created, res) = s.CreateProdWorkOrder(r.Id, "order-1", "MAMUL1", "Mamul", "ADET", "u");
        Assert.True(res.Ok && res.Replayed);
        Assert.False(created);
        Assert.Equal(wo.Id, again!.Id);
        Assert.Single(s.ListProdWorkOrders(null));
        Assert.Equal(ProdRequestStatus.InWork, s.GetProdRequest(r.Id)!.Status);
        Assert.Equal(wo.Id, s.GetProdRequest(r.Id)!.WorkOrderId);
    }

    [Fact]
    public void Maliyet_tekliften_ayri_saklanir_ve_durum_sirasi_zorunlu()
    {
        using var s = SubmissionStore.OpenInMemory();
        var id = Cid();
        s.SaveProdRequest(id, "PBE1", "ACME", "MAMUL1", "Mamul", 1m, null, null, "u");
        Assert.False(s.CostProdRequest(id, 10m, null, "u").Ok);                 // inceleme yok
        Assert.False(s.AttachProdQuote(id, id, "u").Ok);                        // maliyet yok
        Assert.True(s.ReviewProdRequest(id, true, "uygun", "u").Ok);
        Assert.True(s.CostProdRequest(id, 120.5m, "not", "u").Ok);
        Assert.Equal(120.5m, s.GetProdRequest(id)!.EstCost);
        Assert.True(s.AttachProdQuote(id, id, "u").Ok);
        Assert.False(s.CostProdRequest(id, 99m, null, "u").Ok);                  // teklif varken maliyet değişmez
        Assert.Null(s.SaveProdRequest(id, "PBE1", "ACME", "MAMUL1", "Mamul", 2m, null, null, "u"));   // teklife bağlı talep düzenlenemez
        Assert.True(s.AttachProdQuote(id, id, "u").Replayed);                    // aynı teklif tekrar bağlanırsa değişmez
    }

    [Fact]
    public void Uygun_olmayan_inceleme_maliyet_ve_teklife_gecirmez()
    {
        using var s = SubmissionStore.OpenInMemory();
        var id = Cid();
        s.SaveProdRequest(id, "PBE1", "ACME", null, "Özel ürün", 1m, null, null, "u");
        Assert.True(s.ReviewProdRequest(id, false, "teknik olarak yapılamaz", "u").Ok);
        Assert.Equal(ProdRequestStatus.NotFeasible, s.GetProdRequest(id)!.Status);
        Assert.False(s.CostProdRequest(id, 10m, null, "u").Ok);
    }

    [Fact]
    public void Eksik_malzemede_uretime_gecilmez_kabulden_sonra_gecilir_ve_kabul_tekrari_cogaltmaz()
    {
        using var s = SubmissionStore.OpenInMemory();
        var (_, wo) = NewWorkOrder(s);
        Plan(s, wo.Id, 5m);
        var (res, shortages) = s.StartProdWorkOrder(wo.Id, new Dictionary<string, decimal> { ["HAM1"] = 2m }, "u");
        Assert.False(res.Ok);
        Assert.Equal("SHORTAGE", res.Code);
        Assert.Equal(3m, Assert.Single(shortages).Missing);                         // gereken 5, kullanılabilir 2
        Assert.Equal(ProdWoStatus.Open, s.GetProdWorkOrder(wo.Id)!.Status);

        Assert.True(s.AddProdPurchase(wo.Id, "HAM1", "Ham", "KG", 3m, null, null, null, "u", "p1").Ok);
        Assert.False(s.AddProdReceipt("p1", 4m, false, null, Cid(), "u").Ok);          // sipariş edilenden fazla
        var c1 = Cid();
        Assert.True(s.AddProdReceipt("p1", 1m, false, null, c1, "u").Ok);              // kısmi kabul
        Assert.True(s.AddProdReceipt("p1", 1m, false, null, c1, "u").Replayed);        // aynı kimlik: ikinci hareket yok
        Assert.Equal(1m, s.ProdLedgerNet("HAM1"));
        Assert.Equal(2m, Assert.Single(s.ProdShortages(wo.Id, new Dictionary<string, decimal> { ["HAM1"] = 2m })).Missing);   // eksik yeniden hesaplandı: 5 − (2 + 1)
        Assert.Equal("OPEN", s.ListProdPurchases(wo.Id)[0].Status);
        Assert.True(s.AddProdReceipt("p1", 2m, false, null, Cid(), "u").Ok);
        Assert.Equal("RECEIVED", s.ListProdPurchases(wo.Id)[0].Status);
        Assert.Empty(s.ProdShortages(wo.Id, new Dictionary<string, decimal> { ["HAM1"] = 2m }));      // 2 + 3 = 5
        var (ok, none) = s.StartProdWorkOrder(wo.Id, new Dictionary<string, decimal> { ["HAM1"] = 2m }, "u");
        Assert.True(ok.Ok);
        Assert.Empty(none);
        Assert.Equal(2, s.ListProdMoves(wo.Id).Count);                                  // yalnızca 2 kabul hareketi (tekrar ve reddedilen kabul yok)
    }

    [Fact]
    public void WOLVOX_alisi_olan_kabul_stokta_ikinci_kez_sayilmaz()
    {
        using var s = SubmissionStore.OpenInMemory();
        var (_, wo) = NewWorkOrder(s);
        Plan(s, wo.Id, 5m);
        s.AddProdPurchase(wo.Id, "HAM1", "Ham", "KG", 5m, null, null, null, "u", "p1");
        Assert.True(s.AddProdReceipt("p1", 5m, inWolvox: true, null, Cid(), "u").Ok);
        Assert.Equal(0m, s.ProdLedgerNet("HAM1"));
    }

    [Fact]
    public void Tuketim_stogu_asamaz_tekrar_cogaltmaz_ve_baska_uretimin_rezervi_dusulur()
    {
        using var s = SubmissionStore.OpenInMemory();
        var (_, wo1) = NewWorkOrder(s, "order-1");
        ToProduction(s, wo1.Id, stock: 10m);                                          // wo1 üretimde: HAM1 için 5 ihtiyaç rezerv
        var (_, wo2) = NewWorkOrder(s, "order-2");
        Plan(s, wo2.Id, 8m);
        // wo2: WOLVOX 10, wo1 rezervi 5 → kullanılabilir 5; ihtiyaç 8 → eksik 3
        var (res, shortages) = s.StartProdWorkOrder(wo2.Id, new Dictionary<string, decimal> { ["HAM1"] = 10m }, "u");
        Assert.False(res.Ok);
        Assert.Equal(3m, Assert.Single(shortages).Missing);

        var c = Cid();
        Assert.False(s.RecordProdConsumption(wo1.Id, "HAM1", 11m, 10m, null, Cid(), "u").Ok);      // yetersiz stok
        Assert.True(s.RecordProdConsumption(wo1.Id, "HAM1", 4m, 10m, null, c, "u").Ok);
        Assert.True(s.RecordProdConsumption(wo1.Id, "HAM1", 4m, 10m, null, c, "u").Replayed);      // aynı istek: tek hareket
        Assert.Equal(4m, s.ListProdMaterials(wo1.Id)[0].Consumed);
        Assert.Equal(-4m, s.ProdLedgerNet("HAM1"));
        Assert.False(s.RecordProdConsumption(wo1.Id, "HAM1", 7m, 10m, null, Cid(), "u").Ok);        // 10 − 4 (defter) = 6 kullanılabilir
        Assert.False(s.RecordProdConsumption(wo1.Id, "YOK", 1m, 10m, null, Cid(), "u").Ok);         // malzeme listesinde değil
        Assert.False(s.RecordProdConsumption(wo2.Id, "HAM1", 1m, 10m, null, Cid(), "u").Ok);        // wo2 üretimde değil
    }

    [Fact]
    public void Tuketim_ve_uretim_yalnizca_uretimdeki_is_emrinde_final_kalite_yalnizca_uretim_bitince()
    {
        using var s = SubmissionStore.OpenInMemory();
        var (_, wo) = NewWorkOrder(s);
        Assert.False(s.RecordProdOutput(wo.Id, 1m, null, Cid(), "u").Ok);                            // OPEN
        Assert.False(s.CompleteProdWorkOrder(wo.Id, "u").Ok);
        ToProduction(s, wo.Id);
        Assert.False(s.CompleteProdWorkOrder(wo.Id, "u").Ok);                                         // üretilen 0
        Assert.True(s.AddProdQuality(wo.Id, final: false, 3m, 0m, "ara kontrol", Cid(), "u").Ok);   // ara kontrol üretimde
        Assert.False(s.AddProdQuality(wo.Id, final: true, 3m, 0m, null, Cid(), "u").Ok);            // final: üretim bitmedi
        var c = Cid();
        Assert.True(s.RecordProdOutput(wo.Id, 6m, null, c, "u").Ok);
        Assert.True(s.RecordProdOutput(wo.Id, 6m, null, c, "u").Replayed);
        Assert.Equal(6m, s.GetProdWorkOrder(wo.Id)!.Produced);
        Assert.True(s.CompleteProdWorkOrder(wo.Id, "u").Ok);
        Assert.False(s.AddProdQuality(wo.Id, final: false, 1m, 0m, null, Cid(), "u").Ok);           // ara kontrol artık değil
    }

    [Fact]
    public void Uygunsuz_miktar_sevk_edilemez_onay_ve_sevkiyat_zinciri_asilamaz()
    {
        using var s = SubmissionStore.OpenInMemory();
        var (_, wo) = NewWorkOrder(s);
        ToProduction(s, wo.Id);
        Produce(s, wo.Id, 10m);
        Assert.False(s.AddProdShipApproval(wo.Id, 1m, null, Cid(), "u").Ok);                         // final kalite yok
        Assert.False(s.AddProdQuality(wo.Id, true, 8m, 3m, "x", Cid(), "u").Ok);                      // 11 > 10 üretilen
        Assert.True(s.AddProdQuality(wo.Id, true, 7m, 3m, "3 adet çizik", Cid(), "u").Ok);            // 7 uygun, 3 uygunsuz
        var t = s.ProdTotalsOf(wo.Id);
        Assert.Equal((10m, 7m, 3m), (t.Produced, t.FinalOk, t.FinalNok));
        Assert.False(s.AddProdShipApproval(wo.Id, 8m, null, Cid(), "u").Ok);                         // uygundan fazla onay yok
        Assert.False(s.AddProdShipment(wo.Id, 1m, null, null, null, Cid(), "u").Ok);                  // onaysız sevkiyat yok
        var a1 = Cid();
        Assert.True(s.AddProdShipApproval(wo.Id, 5m, null, a1, "u").Ok);
        Assert.True(s.AddProdShipApproval(wo.Id, 5m, null, a1, "u").Replayed);                        // aynı onay tekrarı: çoğalmaz
        Assert.Equal(5m, s.ProdTotalsOf(wo.Id).Approved);
        Assert.False(s.AddProdShipment(wo.Id, 6m, null, null, null, Cid(), "u").Ok);                  // onaylı 5'i aşamaz
        var sh = Cid();
        Assert.True(s.AddProdShipment(wo.Id, 4m, "2 koli", "Yurtiçi", null, sh, "u").Ok);
        Assert.True(s.AddProdShipment(wo.Id, 4m, "2 koli", "Yurtiçi", null, sh, "u").Replayed);       // aynı sevkiyat tekrarı: çoğalmaz
        Assert.Equal(4m, s.ProdTotalsOf(wo.Id).Shipped);
        Assert.False(s.AddProdShipment(wo.Id, 2m, null, null, null, Cid(), "u").Ok);                  // 4 + 2 > 5
        Assert.True(s.AddProdShipApproval(wo.Id, 2m, null, Cid(), "u").Ok);                           // kalan uygun 2 daha onaylanabilir (toplam 7)
        Assert.False(s.AddProdShipApproval(wo.Id, 1m, null, Cid(), "u").Ok);                          // 7 uygun bitti; 3 uygunsuz sevke kapalı
        Assert.Single(s.ListProdShipments(wo.Id));
    }

    [Fact]
    public void Onay_siparis_miktarini_asamaz_fazla_uretim_sevk_edilmez()
    {
        using var s = SubmissionStore.OpenInMemory();
        var (_, wo) = NewWorkOrder(s);                       // iş emri / sipariş: 10
        ToProduction(s, wo.Id);
        Produce(s, wo.Id, 12m);                              // fazla üretim
        Assert.True(s.AddProdQuality(wo.Id, true, 12m, 0m, null, Cid(), "u").Ok);
        var over = s.AddProdShipApproval(wo.Id, 11m, null, Cid(), "u");
        Assert.False(over.Ok);
        Assert.Equal("OVER_ORDER", over.Code);
        Assert.True(s.AddProdShipApproval(wo.Id, 10m, null, Cid(), "u").Ok);
        Assert.False(s.AddProdShipApproval(wo.Id, 1m, null, Cid(), "u").Ok);   // 12 uygun olsa da sipariş 10
        Assert.Equal(10m, s.ProdTotalsOf(wo.Id).Approved);
        Assert.False(s.AddProdShipment(wo.Id, 11m, null, null, null, Cid(), "u").Ok);   // onaylanan 10'u aşamaz
    }

    [Fact]
    public void Tumu_uygunsuz_ise_onay_verilemez()
    {
        using var s = SubmissionStore.OpenInMemory();
        var (_, wo) = NewWorkOrder(s);
        ToProduction(s, wo.Id);
        Produce(s, wo.Id, 4m);
        Assert.True(s.AddProdQuality(wo.Id, true, 0m, 4m, "hepsi hatalı", Cid(), "u").Ok);
        var r = s.AddProdShipApproval(wo.Id, 1m, null, Cid(), "u");
        Assert.False(r.Ok);
        Assert.Equal("NO_QUALITY_OK", r.Code);
    }

    [Fact]
    public void Tahsilat_tek_is_emrine_baglanir_ve_kapanis_tekrari_degistirmez()
    {
        using var s = SubmissionStore.OpenInMemory();
        var (_, wo1) = NewWorkOrder(s, "order-1");
        var (_, wo2) = NewWorkOrder(s, "order-2");
        Assert.True(s.LinkProdCollection(wo1.Id, "tahsilat-1", "u").Ok);
        Assert.True(s.LinkProdCollection(wo1.Id, "tahsilat-1", "u").Replayed);
        var other = s.LinkProdCollection(wo2.Id, "tahsilat-1", "u");
        Assert.False(other.Ok);
        Assert.Equal("ALREADY_LINKED", other.Code);
        Assert.Single(s.ListProdCollectionLinks(wo1.Id));

        ToProduction(s, wo1.Id);
        Assert.False(s.CloseProdWorkOrder(wo1.Id, null, "u").Ok);                                     // üretimde: kapanmaz
        Produce(s, wo1.Id, 2m);
        Assert.True(s.CloseProdWorkOrder(wo1.Id, "tamam", "yetkili").Ok);
        Assert.True(s.CloseProdWorkOrder(wo1.Id, "tekrar", "baska").Replayed);
        var closed = s.GetProdWorkOrder(wo1.Id)!;
        Assert.Equal(ProdWoStatus.Closed, closed.Status);
        Assert.Equal("yetkili", closed.ClosedBy);
        Assert.Equal("tamam", closed.CloseNote);
    }

    [Fact]
    public void Gecmis_kullanici_tarih_ve_gerekce_ile_tutulur_ve_uretimdeki_is_emri_iptal_edilemez()
    {
        using var s = SubmissionStore.OpenInMemory();
        var (r, wo) = NewWorkOrder(s);
        var hist = s.ListProdHistory("REQUEST", r.Id);
        Assert.Contains(hist, h => h.Action == "QUOTE_ACCEPTED" && h.By == "u");
        Assert.Contains(hist, h => h.Action == "REVIEW" && h.Reason == "uygun");
        ToProduction(s, wo.Id);
        Assert.False(s.CancelProdWorkOrder(wo.Id, "vazgeçtik", "u").Ok);                             // üretimde
        var (_, wo2) = NewWorkOrder(s, "order-2");
        Assert.True(s.CancelProdWorkOrder(wo2.Id, "vazgeçtik", "u").Ok);
        Assert.Contains(s.ListProdHistory("WORK_ORDER", wo2.Id), h => h.Action == "CANCELLED" && h.Reason == "vazgeçtik");
        Assert.False(s.StartProdWorkOrder(wo2.Id, NoBalance, "u").Result.Ok);
    }

    [Fact]
    public void Numaralar_tur_ve_yil_bazinda_artar()
    {
        using var s = SubmissionStore.OpenInMemory();
        var (r1, w1) = NewWorkOrder(s, "o1");
        var (r2, w2) = NewWorkOrder(s, "o2");
        var year = DateTime.Now.Year;
        Assert.Equal($"TLP-{year}-0001", r1.No);
        Assert.Equal($"TLP-{year}-0002", r2.No);
        Assert.Equal($"IE-{year}-0001", w1.No);
        Assert.Equal($"IE-{year}-0002", w2.No);
    }
}

/// <summary>Aşama / sonraki işlem / engel nedenleri ve kapanış kuralı (saf fonksiyonlar).</summary>
public class ProductionStageTests
{
    private static ProdWorkOrder Wo(string status, decimal produced = 0m) => new("w", "IE-1", "r", "q", "o", "PBE1", "ACME", "MAMUL1", "Mamul", 10m, "ADET", null, null, null, status, produced,
        null, "u", DateTimeOffset.Now, DateTimeOffset.Now, null, null, null);

    private static ProdMaterialStatus Mat(decimal missing) => new("HAM1", "Ham", "KG", 5m, 0m, 5m, 5m - missing, 0m, 0m, 5m - missing, missing, 0m, 0m);

    private static ProdStageInfo Describe(ProdWorkOrder wo, ProdTotals t, bool invoiced = false, decimal? payable = null, decimal collected = 0m, IReadOnlyList<ProdMaterialStatus>? mats = null) =>
        ProductionStage.Describe(wo, mats ?? [], t, invoiced, ProductionStage.Close(wo, t, invoiced, payable, collected), 0);

    [Fact]
    public void Acik_is_emri_planlama_eksik_ve_hazir_asamalari()
    {
        var t = new ProdTotals(0, 0, 0, 0, 0, 0);
        Assert.Equal("PLANNING", Describe(Wo(ProdWoStatus.Open), t).Stage);
        var shortage = Describe(Wo(ProdWoStatus.Open), t, mats: [Mat(3m)]);
        Assert.Equal("MATERIAL_SHORTAGE", shortage.Stage);
        Assert.Contains("eksik 3", Assert.Single(shortage.Blockers));
        Assert.Equal("READY", Describe(Wo(ProdWoStatus.Open), t, mats: [Mat(0m)]).Stage);
    }

    [Fact]
    public void Uretimden_sevkiyata_asamalar_sirayla_ilerler()
    {
        var wo = Wo(ProdWoStatus.Produced, 10m);
        Assert.Equal("QUALITY", Describe(wo, new ProdTotals(10, 0, 0, 0, 0, 0)).Stage);
        var nok = Describe(wo, new ProdTotals(10, 0, 10, 1, 0, 0));
        Assert.Equal("QUALITY", nok.Stage);
        Assert.Contains(nok.Blockers, b => b.Contains("uygunsuz"));
        Assert.Equal("SHIP_APPROVAL", Describe(wo, new ProdTotals(10, 7, 3, 1, 0, 0)).Stage);
        var shipping = Describe(wo, new ProdTotals(10, 7, 3, 1, 7, 5));
        Assert.Equal("SHIPPING", shipping.Stage);
        Assert.Contains(shipping.Blockers, b => b.Contains("sevkiyata kapalı"));
        Assert.Equal("INVOICING", Describe(wo, new ProdTotals(10, 7, 3, 1, 7, 7)).Stage);
    }

    [Fact]
    public void Fazla_uretimde_onay_bekleyen_siparis_miktariyla_sinirlanir()
    {
        var wo = Wo(ProdWoStatus.Produced, 12m);                                   // iş emri 10, üretilen 12, final uygun 12
        Assert.Equal(10m, ProductionStage.ToApprove(wo, new ProdTotals(12, 12, 0, 1, 0, 0)));
        Assert.Equal(3m, ProductionStage.ToApprove(wo, new ProdTotals(12, 12, 0, 1, 7, 0)));
        Assert.Equal(0m, ProductionStage.ToApprove(wo, new ProdTotals(12, 12, 0, 1, 10, 0)));          // onay tamam: fazlası için tekrar onay istenmez
        Assert.Equal("SHIPPING", Describe(wo, new ProdTotals(12, 12, 0, 1, 10, 4)).Stage);
        Assert.Equal("INVOICING", Describe(wo, new ProdTotals(12, 12, 0, 1, 10, 10)).Stage);
    }

    [Fact]
    public void Kapanis_tam_tahsilatta_serbest_kismi_tahsilatta_yetkili_onayi_ister()
    {
        var wo = Wo(ProdWoStatus.Produced, 10m);
        var t = new ProdTotals(10, 10, 0, 1, 10, 10);
        var paid = ProductionStage.Close(wo, t, true, 1000m, 1000m);
        Assert.True(paid.Allowed);
        Assert.False(paid.NeedsPartialAck);
        Assert.Equal("PAID", paid.PaymentStatus);
        Assert.Equal("CLOSABLE", Describe(wo, t, true, 1000m, 1000m).Stage);

        var partial = ProductionStage.Close(wo, t, true, 1000m, 400m);
        Assert.True(partial.Allowed);
        Assert.True(partial.NeedsPartialAck);
        Assert.Equal("PARTIAL", partial.PaymentStatus);
        Assert.Equal("COLLECTION", Describe(wo, t, true, 1000m, 400m).Stage);
        Assert.Equal("UNPAID", ProductionStage.Close(wo, t, true, 1000m, 0m).PaymentStatus);
    }

    [Fact]
    public void Faturasiz_ya_da_sevkiyatsiz_is_kapatilamaz()
    {
        var wo = Wo(ProdWoStatus.Produced, 10m);
        Assert.False(ProductionStage.Close(wo, new ProdTotals(10, 10, 0, 1, 10, 10), false, null, 0m).Allowed);        // fatura yok
        Assert.False(ProductionStage.Close(wo, new ProdTotals(10, 10, 0, 1, 10, 0), true, 100m, 100m).Allowed);       // sevkiyat yok
        Assert.False(ProductionStage.Close(Wo(ProdWoStatus.InProduction), new ProdTotals(0, 0, 0, 0, 0, 0), true, 1m, 1m).Allowed);
        Assert.False(ProductionStage.Close(Wo(ProdWoStatus.Closed), new ProdTotals(10, 10, 0, 1, 10, 10), true, 1m, 1m).Allowed);
    }
}
