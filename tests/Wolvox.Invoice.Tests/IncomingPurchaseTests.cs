using System.Text;
using Wolvox.Invoice.Adapters.Wolvox;
using Wolvox.Invoice.Adapters.Wolvox.Write;
using Wolvox.Invoice.Api.Web;
using Wolvox.Invoice.Core.Idempotency;
using Wolvox.Invoice.Edm.Ubl;

namespace Wolvox.Invoice.Tests;

/// <summary>Gelen e-fatura → alış faturası isteği, mükerrer kontrolü, eşleme deposu. Veriler sentetik.</summary>
public class IncomingPurchaseTests
{
    private static readonly Guid Uuid = Guid.Parse("0f4e1c52-3a8b-4d77-9e21-6b0c5d8a1f93");

    private static WolvoxDirectory.CustomerEntry Supplier(string? currency = null) =>
        new(4532, "PBE0001", "TEDARİKÇİ A.Ş.", "1234567890", null, "KOCAELİ", 1, false, currency);

    private static readonly WolvoxDirectory.StockEntry Ink = new(11848, "ST05902", "MÜREKKEP SİYAH", null, "ADET", 20m);
    private static readonly WolvoxDirectory.StockEntry Paper = new(11849, "ST05903", "KAĞIT A4", "8690000000017", "PAKET", 20m);

    private static IncomingLine Line(int no, decimal qty, decimal price, string? sellerCode = "C13T11E140", string? name = "Mürekkep Siyah") =>
        new(no, sellerCode, null, name, qty, "C62", price, Math.Round(qty * price, 2), 20m, Math.Round(qty * price * 0.2m, 2));

    private static IncomingInvoice Invoice(string currency = "TRY", decimal? rate = null, params IncomingLine[] lines) =>
        new(Uuid.ToString(), "KBE2026000009999", new DateOnly(2026, 10, 5), "TICARIFATURA", "SATIS", currency, rate,
            "1234567890", "VKN", "TEDARİKÇİ A.Ş.", 0, 0, 0, 0, 1200m, 200m, lines, []);

    [Fact]
    public void TlFatura_TlCari_FiyatAynen_KurYok()
    {
        var inv = Invoice("TRY", null, Line(1, 2, 450.5m), Line(2, 1.000000m, 99.125m));
        var (req, errors, _) = IncomingPurchaseMapper.ToRequest(inv, Supplier(),
            new[] { new IncomingPurchaseMapper.LineChoice(inv.Lines[0], Ink), new IncomingPurchaseMapper.LineChoice(inv.Lines[1], Paper) },
            null, IncomingPurchaseMapper.ExternalId(Uuid));
        Assert.Empty(errors);
        Assert.Equal("PURCHASE", req!.Invoice.Type);
        Assert.Equal("KBE2026000009999", req.Invoice.SupplierInvoiceNo);
        Assert.Equal(new DateOnly(2026, 10, 5), req.Invoice.InvoiceDate);
        Assert.Null(req.Invoice.ExchangeRate);
        Assert.Equal("GELEN-0f4e1c523a8b4d779e216b0c5d8a1f93", req.ExternalId);
        Assert.Equal(450.5m, req.Items[0].UnitPrice);
        Assert.Null(req.Items[0].UnitPriceFx);
        Assert.Equal("PAKET", req.Items[1].Unit);                 // birim stok kartından
        Assert.True(req.Items[1].Quantity.Scale <= 3);            // 1.000000 → doğrulayıcı 3 haneyi geçmez
    }

    [Fact]
    public void UsdFatura_DolarCari_FiyatDovizden_KurEfaturadan()
    {
        var inv = Invoice("USD", 41.1234m, Line(1, 3, 69m));
        var (req, errors, warnings) = IncomingPurchaseMapper.ToRequest(inv, Supplier("$"),
            new[] { new IncomingPurchaseMapper.LineChoice(inv.Lines[0], Ink) }, 41.1234m, "GELEN-x");
        Assert.Empty(errors);
        Assert.Empty(warnings);
        Assert.Equal(41.1234m, req!.Invoice.ExchangeRate);
        Assert.Equal(69m, req.Items[0].UnitPriceFx);
        Assert.Equal(2837.5146m, req.Items[0].UnitPrice);         // 69 × 41,1234
    }

    [Fact]
    public void UsdFatura_TlCari_TlyeCevrilir_Uyari()
    {
        var inv = Invoice("USD", 41.5m, Line(1, 1, 10.25m));
        var (req, errors, warnings) = IncomingPurchaseMapper.ToRequest(inv, Supplier(),
            new[] { new IncomingPurchaseMapper.LineChoice(inv.Lines[0], Ink) }, 41.5m, "GELEN-x");
        Assert.Empty(errors);
        Assert.Single(warnings);
        Assert.Null(req!.Invoice.ExchangeRate);
        Assert.Null(req.Items[0].UnitPriceFx);
        Assert.Equal(425.375m, req.Items[0].UnitPrice);
    }

    [Fact]
    public void TlFatura_DolarCari_KurYoksaHata()
    {
        var inv = Invoice("TRY", null, Line(1, 1, 10m));
        var choice = new[] { new IncomingPurchaseMapper.LineChoice(inv.Lines[0], Ink) };
        Assert.Contains(IncomingPurchaseMapper.ToRequest(inv, Supplier("$"), choice, null, "x").Errors, e => e.Contains("kur gerekli"));
        var (req, errors, _) = IncomingPurchaseMapper.ToRequest(inv, Supplier("$"), choice, 41.9876m, "x");
        Assert.Empty(errors);
        Assert.Equal(41.9876m, req!.Invoice.ExchangeRate);        // TCMB / elle kur → alış = satış = kur
        Assert.Null(req.Items[0].UnitPriceFx);                     // fiyat TL'den (KPBDVZ 1, 15513)
    }

    [Fact]
    public void DevirliFiyat_HassasiyeteYuvarlanir()
    {
        // HFT…296: 3.500 ₺ KDV dahil → e-faturada KDV hariç fiyat 2916.666666666666666666666667 (devirli kesir)
        var tl = Invoice("TRY", null, Line(1, 1, 2916.666666666666666666666667m));
        var (req, errors, _) = IncomingPurchaseMapper.ToRequest(tl, Supplier(),
            new[] { new IncomingPurchaseMapper.LineChoice(tl.Lines[0], Ink) }, null, "x");
        Assert.Empty(errors);
        Assert.Equal(2916.66666667m, req!.Items[0].UnitPrice);
        Assert.Equal(3500.00m, Math.Round(Wolvox.Invoice.Core.Invoice.InvoiceCalculator.Calculate(req).GrandTotal, 2));

        var usd = Invoice("USD", 41.5m, Line(1, 3, 33.3333333333333m));
        var (req2, errors2, _) = IncomingPurchaseMapper.ToRequest(usd, Supplier("$"),
            new[] { new IncomingPurchaseMapper.LineChoice(usd.Lines[0], Ink) }, 41.5m, "x");
        Assert.Empty(errors2);
        Assert.Equal(33.333333m, req2!.Items[0].UnitPriceFx);
        Assert.Equal(1383.3333195m, req2.Items[0].UnitPrice);
    }

    [Fact]
    public void DogrulanmamisDurumlar_AcikHata()
    {
        var inv = Invoice("TRY", null, Line(1, 1.2345m, 10m));
        var choice = new[] { new IncomingPurchaseMapper.LineChoice(inv.Lines[0], Ink) };
        Assert.Contains(IncomingPurchaseMapper.ToRequest(inv, Supplier("€"), choice, 45m, "x").Errors, e => e.Contains("€ takipli"));
        Assert.Contains(IncomingPurchaseMapper.ToRequest(inv, Supplier(), choice, null, "x").Errors, e => e.Contains("3 ondalık"));
        var usd = Invoice("USD", 41.12345m, Line(1, 1, 10m));
        Assert.Contains(IncomingPurchaseMapper.ToRequest(usd, Supplier("$"), new[] { new IncomingPurchaseMapper.LineChoice(usd.Lines[0], Ink) },
            41.12345m, "x").Errors, e => e.Contains("4 haneden"));
    }

    [Fact]
    public void UrunAnahtari_SaticiKodu_YoksaAd()
    {
        Assert.Equal("KOD:C13T11E140", IncomingPurchaseMapper.ItemKey(Line(1, 1, 1, " C13T11E140 ")));
        Assert.Equal("AD:MUREKKEP SIYAH", IncomingPurchaseMapper.ItemKey(Line(1, 1, 1, null, "mürekkep   siyah")));
        Assert.Null(IncomingPurchaseMapper.ItemKey(Line(1, 1, 1, null, null)));
    }

    private static WolvoxWriteContextReader.PurchaseInvoice Found(string no, long cari, DateTime date, decimal total, string? guid = null) =>
        new(16013, no, date, cari, total, null, guid, false);

    [Fact]
    public void Mukerrer_EttnVeAyniNoEngel_AyniGunTutarOnay()
    {
        var inv = Invoice("TRY", null, Line(1, 1, 1000m));
        var day = new DateTime(2026, 10, 5, 14, 0, 0);

        var (b1, _, _) = IncomingPurchaseMapper.Duplicates(inv, Uuid, 4532, 1200m, new[] { Found("AF00001", 1, day, 5m, "{" + Uuid.ToString().ToUpperInvariant() + "}") });
        Assert.Single(b1);                                                         // aynı ETTN (WOLVOX'un kendi aktarımı)
        var (b2, _, _) = IncomingPurchaseMapper.Duplicates(inv, Uuid, 4532, 1200m, new[] { Found("kbe2026000009999", 4532, day.AddDays(-3), 5m) });
        Assert.Single(b2);                                                         // aynı tedarikçi + aynı no
        var (b3, c3, i3) = IncomingPurchaseMapper.Duplicates(inv, Uuid, 4532, 1200m, new[] { Found("KBE2026000009999", 77, day, 1200m) });
        Assert.Empty(b3); Assert.Empty(c3); Assert.Single(i3);                     // aynı no başka caride: bilgi
        var (b4, c4, _) = IncomingPurchaseMapper.Duplicates(inv, Uuid, 4532, 1200m, new[] { Found("AF00002", 4532, day, 1200m) });
        Assert.Empty(b4); Assert.Single(c4);                                       // 16013 gibi elle girilmiş: onay
        var (_, c5, i5) = IncomingPurchaseMapper.Duplicates(inv, Uuid, 4532, 1200m, new[] { Found("AF00003", 4532, day, 300m) });
        Assert.Empty(c5); Assert.Single(i5);                                       // aynı gün başka tutar: bilgi
    }

    [Fact]
    public void EslemeDeposu_KaydetGuncelleOku()
    {
        using var store = SubmissionStore.OpenInMemory();
        Assert.Empty(store.GetItemMappings("1234567890"));
        store.SaveItemMapping("1234567890", "KOD:C13T11E140", "ST05902", "u");
        store.SaveItemMapping("1234567890", "KOD:C13T11E140", "ST05903", "u");
        store.SaveItemMapping("9999999999", "KOD:C13T11E140", "ST00001", "u");
        var map = store.GetItemMappings("1234567890");
        Assert.Single(map);
        Assert.Equal("ST05903", map["KOD:C13T11E140"]);
    }

    [Fact]
    public void AlisSatirDovizi_StokKartiCaridenFarkliysaHata()
    {
        // 001: € takipli stok $ caride satıra € yazılıyor (15475); plan carinin dövizini yazar → doğrulanmadı, açık hata
        CustomerDetails Cari(bool tracking, string? sym) => new(4532, "PBE0001", "TEDARİKÇİ A.Ş.", null, null, "1234567890", null, "VD", null,
            "ADRES", "KOCAELİ", "İZMİT", "TÜRKİYE", null, tracking, sym, 1, 1, 2, 1, 1);
        StockDetails Stok(string? sym) => new(11848, "ST05902", "MÜREKKEP", "ADET", "PRODOSMAGAZA", sym is not null, sym, "V01");

        InvoiceWriteService.CheckPurchaseLineCurrency(Cari(true, "$"), new[] { Stok("$"), Stok(null) });   // 2025+ satırların çoğu
        InvoiceWriteService.CheckPurchaseLineCurrency(Cari(true, null), new[] { Stok(null) });
        var ex = Assert.Throws<DocumentTypeException>(() => InvoiceWriteService.CheckPurchaseLineCurrency(Cari(true, "$"), new[] { Stok("€") }));
        Assert.Contains("ST05902 (€)", ex.Message);
        Assert.Throws<DocumentTypeException>(() => InvoiceWriteService.CheckPurchaseLineCurrency(Cari(false, "$"), new[] { Stok("$") }));
    }

    [Fact]
    public void TcmbArsivAdresi() =>
        Assert.Equal("https://www.tcmb.gov.tr/kurlar/202609/05092026.xml", TcmbRates.ArchiveUrl(new DateOnly(2026, 9, 5)));

    [Fact]
    public void Ubl_ZipIcindenXml()
    {
        var xml = Encoding.UTF8.GetBytes("<Invoice/>");
        Assert.Same(xml, IncomingPurchaseService.ExtractXml(xml));
        using var ms = new MemoryStream();
        using (var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, true))
        using (var s = zip.CreateEntry("x.xml").Open()) s.Write(xml);
        Assert.Equal(xml, IncomingPurchaseService.ExtractXml(ms.ToArray()));
    }
}
