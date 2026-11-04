using Wolvox.Invoice.Adapters.Wolvox.Write;
using Wolvox.Invoice.Core.Cards;
using Wolvox.Invoice.Core.Idempotency;
using Wolvox.Invoice.Core.StockCount;

namespace Wolvox.Invoice.Tests;

/// <summary>
/// Stok sayımından mevcut WOLVOX stok kartını düzenleme (StockCardUpdater.Plan, saf fonksiyon) ve açık sayım oturumlarındaki ad / barkod kopyasının
/// yenilenmesi. WOLVOX'a dokunmaz; gerçek UPDATE yalnızca WEB test veritabanında, kullanıcı yedeğiyle denenir.
/// </summary>
public class StockCardUpdateTests
{
    private static readonly HashSet<decimal> Vat = new() { 0m, 1m, 10m, 20m };
    private static readonly string[] NoOwners = [];

    private static ExistingStock Existing(Action<Dictionary<string, object?>>? edit = null)
    {
        var v = new Dictionary<string, object?>
        {
            ["name"] = "EPSON ECOTANK L5290", ["barcode"] = "8715946684604", ["vat"] = 20m, ["vatBuy"] = 20m, ["vatSale"] = 20m, ["web"] = false, ["active"] = true,
            ["sale"] = new ExistingSalePrice(900, 8000m, "TL", 1),
        };
        edit?.Invoke(v);
        return new ExistingStock(1, "ST02070", (string)v["name"]!, (string?)v["barcode"], (decimal)v["vat"]!, (decimal?)v["vatBuy"], (decimal?)v["vatSale"],
            (bool)v["web"]!, (bool)v["active"]!, (ExistingSalePrice?)v["sale"]);
    }

    private static NormalizedStockCard Card(Action<StockCardRequest>? edit = null)
    {
        var r = new StockCardRequest { Name = "EPSON ECOTANK L5290", Barcode = "8715946684604", VatRate = 20m, PriceCurrency = "TRY" };
        edit?.Invoke(r);
        var (card, errors) = CardValidator.Stock(r, Vat);
        Assert.Empty(errors);
        return card!;
    }

    [Fact]
    public void DegisiklikYoksa_PlanBos()
    {
        var plan = StockCardUpdater.Plan(Existing(), Card(), NoOwners);
        Assert.Empty(plan.Errors);
        Assert.False(plan.HasChanges);
    }

    [Fact]
    public void AdSadeceBosluktaFarkliysa_DegisiklikSayilmaz()
    {
        var plan = StockCardUpdater.Plan(Existing(v => v["name"] = "  EPSON   ECOTANK L5290 "), Card(), NoOwners);
        Assert.False(plan.HasChanges);
    }

    [Fact]
    public void AdBarkodKdvWebFiyat_HepsiDegisir_AlisVeSatisKdvdeEskisiyleAyniysaBirlikteGider()
    {
        var plan = StockCardUpdater.Plan(Existing(), Card(r =>
        {
            r.Name = "  EPSON ECOTANK L5290 WIFI "; r.Barcode = "8715946684611"; r.VatRate = 10m; r.WebVisible = true; r.Price = 8500m;
        }), NoOwners);
        Assert.Empty(plan.Errors);
        var cols = plan.Changes.Select(c => $"{c.Table}.{c.Column}").ToList();
        Assert.Equal(new[] { "STOK.STOK_ADI", "STOK.BARKODU", "STOK.KDV_ORANI", "STOK.KDV_ORANI_ALIS", "STOK.KDV_ORANI_SATIS_TPT", "STOK.WEBDE_GORUNSUN", "STOK_FIYAT.FIYATI" }, cols);
        Assert.Equal("EPSON ECOTANK L5290 WIFI", plan.Changes.Single(c => c.Column == "STOK_ADI").New);   // fazla boşluk temizlenir
        Assert.Equal(1, plan.Changes.Single(c => c.Column == "WEBDE_GORUNSUN").New);
        Assert.Equal(8500m, plan.Changes.Single(c => c.Column == "FIYATI").New);
    }

    [Fact]
    public void AlisKdvFarkliysa_YalnizcaSatisKdvDegisir_UyariVerir()
    {
        var plan = StockCardUpdater.Plan(Existing(v => v["vatBuy"] = 10m), Card(r => r.VatRate = 1m), NoOwners);
        Assert.Contains(plan.Changes, c => c.Column == "KDV_ORANI");
        Assert.DoesNotContain(plan.Changes, c => c.Column == "KDV_ORANI_ALIS");
        Assert.Single(plan.Warnings, w => w.Contains("Alış KDV", StringComparison.Ordinal));
    }

    [Fact]
    public void Barkod_BaskaStoktaVarsa_Hata()
    {
        var plan = StockCardUpdater.Plan(Existing(), Card(r => r.Barcode = "8806097120988"), ["ST06187"]);
        Assert.Contains("Bu barkod başka stokta kayıtlı: ST06187", plan.Errors);
    }

    [Fact]
    public void Barkod_DegismediyseBaskaStokDenetimiPlandaYok_DegisiklikDeYok()
    {
        // çağıran barkod değişmediyse sahip sorgulamaz; Plan da yeni hata üretmez
        var plan = StockCardUpdater.Plan(Existing(), Card(), NoOwners);
        Assert.Empty(plan.Errors);
        Assert.DoesNotContain(plan.Changes, c => c.Column == "BARKODU");
    }

    [Fact]
    public void Barkod_Bosaltilamaz_AmaBarkodsuzKartBarkodsuzKalabilir()
    {
        var cleared = StockCardUpdater.Plan(Existing(), Card(r => r.Barcode = null), NoOwners);
        Assert.Contains(cleared.Errors, e => e.Contains("Barkod boş bırakılamaz", StringComparison.Ordinal));
        var none = StockCardUpdater.Plan(Existing(v => v["barcode"] = null), Card(r => r.Barcode = null), NoOwners);
        Assert.Empty(none.Errors);
        Assert.False(none.HasChanges);
    }

    [Fact]
    public void Fiyat_SatiriYoksaYaDaCokluysa_Hata_ParaBirimiDegistirilemez()
    {
        var none = StockCardUpdater.Plan(Existing(v => v["sale"] = null), Card(r => r.Price = 100m), NoOwners);
        Assert.Contains(none.Errors, e => e.Contains("satış fiyatı satırı yok", StringComparison.Ordinal));
        var many = StockCardUpdater.Plan(Existing(v => v["sale"] = new ExistingSalePrice(900, 8000m, "TL", 2)), Card(r => r.Price = 100m), NoOwners);
        Assert.Contains(many.Errors, e => e.Contains("2 satış fiyatı satırı", StringComparison.Ordinal));
        var usd = StockCardUpdater.Plan(Existing(), Card(r => { r.Price = 100m; r.PriceCurrency = "USD"; }), NoOwners);
        Assert.Contains(usd.Errors, e => e.Contains("para birimi değiştirilemez", StringComparison.Ordinal));
    }

    [Fact]
    public void Fiyat_BosBirakilirsaDegismez_AyniFiyatDegisiklikSayilmaz()
    {
        Assert.False(StockCardUpdater.Plan(Existing(), Card(), NoOwners).HasChanges);
        Assert.False(StockCardUpdater.Plan(Existing(), Card(r => r.Price = 8000m), NoOwners).HasChanges);
    }

    [Fact]
    public void DolarKart_DolarFiyatlaGuncellenir()
    {
        var plan = StockCardUpdater.Plan(Existing(v => v["sale"] = new ExistingSalePrice(901, 199.9m, "$", 1)), Card(r => { r.Price = 209.9m; r.PriceCurrency = "USD"; }), NoOwners);
        Assert.Empty(plan.Errors);
        Assert.Equal(209.9m, plan.Changes.Single(c => c.Column == "FIYATI").New);
    }

    [Fact]
    public void PasifKart_UyariVerir()
    {
        var plan = StockCardUpdater.Plan(Existing(v => v["active"] = false), Card(r => r.WebVisible = true), NoOwners);
        Assert.Contains(plan.Warnings, w => w.Contains("pasif", StringComparison.Ordinal));
    }

    [Fact]
    public void SayimSatirlari_KartDuzenlenince_YalnizAcikOturumlardaAdVeBarkodYenilenir()
    {
        using var store = SubmissionStore.OpenInMemory();
        var now = DateTimeOffset.Now;
        var open = new StockCountSession(Guid.NewGuid().ToString("N"), "Açık", "CARSIYAPI", StockCountStatus.Open, "u", now, now);
        var closed = new StockCountSession(Guid.NewGuid().ToString("N"), "Kapalı", "CARSIYAPI", StockCountStatus.Open, "u", now, now);
        store.InsertStockCountSession(open);
        store.InsertStockCountSession(closed);
        store.UpsertStockCountItem(open.Id, 1, "ST02070", "ESKİ AD", "111", 2m, add: true, "u");
        store.UpsertStockCountItem(closed.Id, 1, "ST02070", "ESKİ AD", "111", 3m, add: true, "u");
        Assert.True(store.CancelStockCountSession(closed.Id));   // kapalı oturum sayıldığı andaki halini korur

        Assert.Equal(1, store.RefreshStockCountItemCard(1, "YENİ AD", "222"));
        var o = Assert.Single(store.ListStockCountItems(open.Id));
        Assert.Equal(("YENİ AD", "222", 2m), (o.StockName, o.Barcode, o.Counted));   // adet ve okutma sayısı değişmez
        var c = Assert.Single(store.ListStockCountItems(closed.Id));
        Assert.Equal(("ESKİ AD", "111"), (c.StockName, c.Barcode));
        Assert.Equal(0, store.RefreshStockCountItemCard(999, "X", "Y"));   // oturumda olmayan stok
    }
}
